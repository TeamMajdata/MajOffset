# Putting MajOffset into MajdataPlay

MajOffset is a plain library: it takes PCM, the chart's note times and the `&first` the chart
declares, and returns how far that offset is from the audio. MajdataPlay supplies the PCM and the
chart, decides when to measure, and remembers the answer.

This document describes the integration that ships on the `feature/auto-offset` branch: the
package, the PCM outlet in Play's audio layer, the service that writes the result into the chart
settings, and the switch that turns it on.

Everything below is written against the current `TeamMajdata/MajdataPlay` layout
(`Assets/Scripts/IO/Base/Audio`, `Assets/Scripts/Utils`, `Assets/Packages`).

---

## 1. Reference the package

`TeamMajdata.MajOffset` is published on NuGet and consumed here the same way as every other
package in this repository — as an unpacked folder under `Assets/Packages`:

```
Assets/Packages/TeamMajdata.MajOffset.0.1.0/
    TeamMajdata.MajOffset.0.1.0.meta
    lib.meta
    lib/netstandard2.1.meta
    lib/netstandard2.1/MajOffset.dll
    lib/netstandard2.1/MajOffset.dll.meta
```

Nothing else has to be configured:

- the DLL targets `netstandard2.1` and references nothing but the BCL, so Unity loads it into
  `Assembly-CSharp-*` automatically;
- `MajOffset.dll.meta` is a `PluginImporter` without `isExplicitlyReferenced`, which is what makes
  the automatic reference work — a DLL dropped in by hand without that `.meta` stays unreferenced;
- the package is pure managed code, so it works on every desktop platform Unity builds Mono or
  IL2CPP for.

Commit the three folder `.meta` files together with the DLL. Unity generates them on first import;
if they are missing from version control every clone invents new GUIDs and the import churns.

### Source mode (optional)

If you would rather compile the library yourself, drop the repository at
`Assets/Plugins/MajOffset` (submodule or plain copy) and let `Runtime/MajOffset.asmdef` build it.
The assembly has no references and no engine references, so no asmdef needs updating. Do not keep
both copies: the DLL and the source would define the same types twice.

---

## 2. Give the audio layer a PCM outlet

`AudioSampleWrap` exposes playback only. Both BASS samples already hold the whole encoded track in
a pinned `byte[]` (`_dataHandle`), and `BassSimpleAudioSample` also owns a decode channel
(`_decode`). Either is enough to produce samples without touching the file, so the outlet is one
interface and one helper.

### 2.1 New interface

`Assets/Scripts/IO/Base/Audio/IPcmSource.cs`

```csharp
using System.Threading;
using System.Threading.Tasks;

namespace MajdataPlay.IO
{
    /// <summary>Exposes the audio behind a sample as raw PCM, for analysis that needs the waveform.</summary>
    public interface IPcmSource
    {
        /// <summary>Decodes the whole track to mono float at the given sample rate.</summary>
        ValueTask<float[]> DecodeMonoAsync(int sampleRate, CancellationToken token = default);
    }
}
```

### 2.2 Shared decoder

`Assets/Scripts/Utils/BassTrackPcm.cs`

Two entry points, because the two samples hold the track differently:

- `FromDecodeChannel(channel, sampleRate, token)` — for a decode channel nobody is playing. It
  saves the channel's decode cursor, rewinds it, reads the whole track through a temporary mono
  mixer, and **restores the cursor in `finally`**. Without the save/restore the caller's next read
  would start at the end of the track.
- `FromMemory(data, sampleRate, token)` — opens a throwaway decode stream on the pinned bytes, so
  the sample's own channels are never touched at all.

```csharp
public static float[] FromDecodeChannel(int channel, int sampleRate, CancellationToken token = default)
{
    var savedPosition = Bass.ChannelGetPosition(channel, PositionFlags.Decode | PositionFlags.Bytes);
    var mixer = 0;
    try
    {
        if (!Bass.ChannelSetPosition(channel, 0, PositionFlags.Decode | PositionFlags.Bytes))
        {
            throw new InvalidOperationException($"Cannot rewind the decode channel: {Bass.LastError}");
        }

        var bytes = Bass.ChannelGetLength(channel, PositionFlags.Decode);
        var seconds = Bass.ChannelBytes2Seconds(channel, bytes);
        mixer = BassMix.CreateMixerStream(sampleRate, 1, BassFlags.Float | BassFlags.Decode);
        if (mixer == 0 || !BassMix.MixerAddChannel(mixer, channel, BassFlags.Default))
        {
            throw new InvalidOperationException($"Cannot mix the decode channel: {Bass.LastError}");
        }

        return Read(mixer, sampleRate, seconds, token);
    }
    finally
    {
        if (mixer != 0)
        {
            // Detach first, or freeing the mixer would leave the source channel ended.
            BassMix.MixerRemoveChannel(mixer);
            Bass.StreamFree(mixer);
        }

        Bass.ChannelSetPosition(channel, savedPosition, PositionFlags.Decode | PositionFlags.Bytes);
    }
}
```

`Read` is the loop both entry points share: it pulls 1 s blocks out of the mixer, grows a
`float[]`, and resizes it to the exact length at the end. `FromMemory` is `FromDecodeChannel`
without the save/restore, opening `BassHelper.CreateStream(data, 0, data.LongLength, Decode | Prescan)`
first and freeing it afterwards.

### 2.3 Implement it on the BASS samples

`BassSimpleAudioSample` prefers its decode channel and falls back to the pinned bytes:

```csharp
public ValueTask<float[]> DecodeMonoAsync(int sampleRate, CancellationToken token = default)
{
    ThrowIfDisposed();
    var decode = _decode;
    if (decode > 0)
    {
        return new ValueTask<float[]>(
            Task.Run(() => BassTrackPcm.FromDecodeChannel(decode, sampleRate, token), token));
    }
    if (_dataHandle.IsAllocated && _dataHandle.Target is byte[] data)
    {
        return new ValueTask<float[]>(
            Task.Run(() => BassTrackPcm.FromMemory(data, sampleRate, token), token));
    }
    throw new NotSupportedException("The track is not held in memory.");
}
```

`BassAudioSample` decodes from the pinned bytes only. Its `_decode` is a source of the playback
mixer (`MixerAddChannel` + `MixerChanPause`), so rewinding it — even briefly — would be visible to
the mixer; the throwaway stream from `FromMemory` avoids that entirely:

```csharp
public ValueTask<float[]> DecodeMonoAsync(int sampleRate, CancellationToken token = default)
{
    ThrowIfDisposed();
    if (_dataHandle.IsAllocated && _dataHandle.Target is byte[] data)
    {
        return new ValueTask<float[]>(
            Task.Run(() => BassTrackPcm.FromMemory(data, sampleRate, token), token));
    }
    throw new NotSupportedException("The track is not held in memory.");
}
```

`UnityAudioSample` keeps no PCM and does not implement the interface; the service below skips it.

Measured cost: **0.16–0.32 s** to decode a 3-minute track (BASS decodes at roughly 875× real
time). It runs on a pool thread, so no frame is stalled by the decode itself.

---

## 3. The Play-facing service

`Assets/Scripts/Utils/OffsetAnalysis/OffsetAnalysisService.cs` measures one difficulty and, when
the result is trustworthy, writes it into the chart settings:

```csharp
public static async UniTask<OffsetAnalysisResult?> AnalyzeAndStoreAsync(
    ISongDetail detail,
    int levelIndex,
    ChartSetting chartSetting,
    AudioSampleWrap? sample,
    CancellationToken token = default)
{
    if (chartSetting.OffsetAutoAnalyzed)
    {
        return null;                       // measured once already, keep the stored value
    }

    if (sample is not IPcmSource pcmSource)
    {
        MajDebug.LogInfo(nameof(OffsetAnalysisService), "[Offset] the audio backend does not expose PCM");
        return null;                       // UnityAudioSample, or no track at all
    }

    var file = await detail.GetMaidataAsync(token: token);
    if (levelIndex < 0 || levelIndex >= file.Charts.Length)
    {
        return null;
    }

    var chart = file.Charts[levelIndex];
    if (chart.NoteTimings.Length == 0)
    {
        return null;                       // a chart without notes has nothing to line up
    }

    // chart-relative seconds; &first is applied by the analyzer
    var notes = new double[chart.NoteTimings.Length];
    for (var i = 0; i < notes.Length; i++)
    {
        notes[i] = chart.NoteTimings[i].Timing;
    }

    var pcm = await pcmSource.DecodeMonoAsync(OffsetAnalyzer.SampleRate, token);
    await UniTask.SwitchToThreadPool();

    using var analyzer = new OffsetAnalyzer();
    var result = analyzer.Measure(pcm, notes, file.Offset);

    MajDebug.LogInfo(nameof(OffsetAnalysisService),
        $"[Offset] Δ={result.DeltaMilliseconds:+0.0;-0.0} ms  {result.Confidence}  " +
        $"contrast={result.CombContrast:F2} spread={result.NoteScatterMilliseconds:F1} " +
        $"drift={result.DriftMilliseconds:F1} notes={result.NoteCount}");

    if (result.Confidence is OffsetConfidence.Unreliable)
    {
        return result;                     // measurement only; leave the chart untouched
    }

    var seconds = (float)(result.DeltaMilliseconds / 1000.0);
    chartSetting.Unit = MajEnv.UserSettings.Judge.OffsetUnit;
    chartSetting.AudioOffset = chartSetting.Unit == OffsetUnitOption.Second
        ? seconds
        : seconds / MajEnv.FRAME_LENGTH_SEC;
    chartSetting.OffsetAutoAnalyzed = true;
    ChartSettingStorage.Save();

    return result;
}
```

Four decisions are worth calling out:

- **`OffsetAutoAnalyzed` is a flag, not `AudioOffset != 0`.** A measured offset of exactly `0` is
  a legitimate, common answer; keying the cache off the value would re-measure that chart forever.
- **`Unreliable` writes nothing.** The chart stays as it is and the next load measures again, so a
  chart that later gets corrected is picked up without any cleanup.
- **The unit follows the user's setting.** `AudioOffset` is stored in whatever
  `Judge.OffsetUnit` currently is, exactly like a value the player typed; storing seconds while the
  user works in frames would make the number 60× too small.
- **`ChartSettingStorage.Save()`** flushes the whole `ChartSetting.db` immediately instead of
  waiting for the next global save, which may only happen on a clean exit.

---

## 4. The switch

| Where | What |
|---|---|
| `JudgeOptions.AutoAdjustAudioOffset` | user setting, `SettingDefaults.Judge.AutoAdjustAudioOffset = false` |
| `ChartSetting.OffsetAutoAnalyzed` | per-chart cache flag, `[HideInSettingUI, Preserve]`, default `false` |
| `Langs/*.json` | `MAJSETTING_PROPERTY_AutoAdjustAudioOffset` and `_DESC` in all five files |

Default off: the feature changes what the player hears on the first load of every chart, so it is
opt-in. The chart-level flag is hidden from the settings UI and survives a settings reset, because
it describes the chart, not the user.

Translations that ship with the branch:

```json
"MAJSETTING_PROPERTY_AutoAdjustAudioOffset": "自动调节A判",
"MAJSETTING_PROPERTY_AutoAdjustAudioOffset_DESC": "进入歌曲时分析谱面偏移，并把结果写入谱面设置"
```

`template.tpl.json` is a **flat array of key names**, not an object; add the two keys as array
entries there or the template stops parsing.

---

## 5. Where it is called

`GamePlayManager.ParseChart()`, after the chart is parsed and before the offsets are folded into
the chart:

```csharp
// Setting - Judge - AutoAdjustAudioOffset: measure the chart once, remember the result in
// the chart settings, and let later loads reuse it instead of measuring again.
if (_userSettings.Judge.AutoAdjustAudioOffset)
{
    var analysis = await OffsetAnalysisService.AnalyzeAndStoreAsync(
        _songDetail, levelIndex, _chartSetting, _audioSample, _cts.Token);
    if (analysis is not null && analysis.Confidence is not OffsetConfidence.Unreliable)
    {
        _audioTimeOffsetSec += (float)(analysis.DeltaMilliseconds / 1000.0);
    }
}
_chart = _chart.AddOffset(_chartOffset + _audioTimeOffsetSec);
```

The delta is added to `_audioTimeOffsetSec` — the same channel the user's A判 and the stored
`ChartSetting.AudioOffset` already flow through — so the result applies on this load and is
indistinguishable from a hand-tuned offset. Because the service writes the value back before
returning, adding it here does not double-apply it on the next load: the second call returns
`null` at the flag check.

`ParseChart()` is already async and already runs behind the loading screen, which is why the
0.2–0.5 s analysis fits there without a special progress UI.

---

## 6. Reading the result

| Field | Use |
|---|---|
| `DeltaMilliseconds` | how far the declared offset is from the audio; keep the sign |
| `Confidence` | `Unreliable` means do not touch the chart |
| `NoteScatterMilliseconds` | above ~20 ms the chart's notes do not sit on attacks |
| `DriftMilliseconds` | above ~25 ms the chart contradicts itself across the track |
| `BeyondWindow` | the answer hit the search radius; the real error is probably larger |
| `Candidates` | rival offsets, if you want to offer a choice |

### Why a chart comes back `Unreliable`

- the chart's tempo value is wrong, so its notes drift against the audio;
- the chart's tempo change is misplaced, so its notes jump;
- the notes avoid the attacks (pads, holds, rubato), so nothing lines up;
- there are fewer than 8 notes, or the search radius was too small for the error.

In all those cases a single number would be a lie. Show the reason, not the number.

---

## 7. Verify the integration

1. Turn the setting on, enter a chart, and read the player log:

   ```
   [Offset] Δ=+6.2 ms  High  contrast=2.31 spread=7.4 drift=9.1 notes=214
   ```

2. Compare with the standalone runner on the same folder — the two must agree within a few
   milliseconds:

   ```
   dotnet majoffset/tools/Runner/bin/Release/net8.0/MajOffsetRunner.dll --root <folder> --repeat 2
   ```

   A systematic difference means the Play side is not decoding what the runner decodes (different
   backend, or a resampling difference), not that the analysis is wrong.

3. Leave the song and enter it again. The log line must not appear a second time, and the chart's
   `AudioOffset` in `ChartSetting.db` must already carry the value.

4. Check a chart known to be broken (for example one with a wrong tempo value). It must report
   `Unreliable` and leave `OffsetAutoAnalyzed` at `false`.

5. With `UnityAudioSample` as the backend, the only output is
   `[Offset] the audio backend does not expose PCM`; nothing is written.

---

## 8. Notes

- **Measure on the timeline the player hears.** BASS and ffmpeg disagree by up to 12 ms on MP3s
  without gapless metadata (a 529-sample decoder delay), which is why the decode goes through BASS
  and not a file-based decoder.
- **The analyzer expects 16 kHz mono.** The mixer in `BassTrackPcm` does the resampling; do not
  pass anything else.
- **No BPM is involved.** The search radius comes from the note spacing, so charts with tempo
  changes need no special handling and the BPM in the chart is never read.
- **The search radius is the median note gap, clamped to 100–200 ms.** Below that the analysis
  cannot see errors the chart actually has; above it the answer starts locking onto the wrong beat
  on dense charts.
- **Restore what you borrow.** The decode cursor is saved and restored around the read, and the
  temporary mixer is detached before it is freed — otherwise the playback channel is left ended or
  rewound mid-song.
- **Zero steady-state allocation.** After warm-up one analysis allocates 200–248 bytes (its result
  object); the analyzer reuses its FFT, windows and score buffers, so no per-chart garbage lands in
  the middle of a loading screen.
