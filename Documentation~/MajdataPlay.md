# Putting MajOffset into MajdataPlay

MajOffset is a plain library: it takes PCM, the chart's note times and the `&first` the chart
declares, and returns how far that offset is from the audio. MajdataPlay supplies the PCM and the
chart, which takes one small addition to Play's audio layer plus a service.

Everything below is written against the current `TeamMajdata/MajdataPlay` layout
(`Assets/Scripts/IO/Base/Audio`, `Assets/Scripts/Utils`, `Assets/Plugins`).

---

## 1. Vendor the package

Place this repository at `Assets/Plugins/MajOffset`, next to `MajRadar`:

```powershell
cd <MajdataPlay>
git submodule add https://github.com/TeamMajdata/MajOffset.git Assets/Plugins/MajOffset
```

or copy the folder if you do not want a submodule. No entry in `Packages/manifest.json` is needed:
a folder under `Assets/` is imported as project assets, and Unity generates the `.meta` files on
first import (this repository ignores them, so the submodule stays clean).

`Runtime/MajOffset.asmdef` has no references and no engine references, so nothing else has to be
configured.

---

## 2. Give the audio layer a PCM outlet

`AudioSampleWrap` exposes playback only. The two BASS samples already hold the whole track in a
pinned `byte[]` (`_dataHandle`), so decoding it costs no file I/O — only a short-lived BASS decode
stream. `BassAudioSample._decode` must **not** be touched: it is the channel mixed into playback.

### 2.1 New interface

`Assets/Scripts/IO/Base/Audio/IPcmSource.cs`

```csharp
using System.Threading;
using System.Threading.Tasks;

namespace MajdataPlay.IO
{
    /// <summary>Exposes the track behind an audio sample as raw samples.</summary>
    public interface IPcmSource
    {
        /// <summary>Decodes the whole track to mono float at the given sample rate.</summary>
        /// <param name="sampleRate">The sample rate of the returned samples.</param>
        /// <param name="token">Cancels the decode between blocks.</param>
        /// <returns>The mono samples.</returns>
        ValueTask<float[]> DecodeMonoAsync(int sampleRate, CancellationToken token = default);
    }
}
```

### 2.2 Shared decoder

`Assets/Scripts/Utils/BassTrackPcm.cs`

```csharp
using MajdataPlay.IO.Storage;
using ManagedBass;
using ManagedBass.Mix;
using System;
using System.Threading;

namespace MajdataPlay.Utils
{
    /// <summary>Decodes in-memory audio to mono float with BASS, resampling through a mixer.</summary>
    public static class BassTrackPcm
    {
        /// <summary>Decodes an encoded track to mono float at the given rate.</summary>
        /// <param name="data">The encoded file.</param>
        /// <param name="sampleRate">The sample rate of the returned samples.</param>
        /// <param name="token">Cancels the decode between blocks.</param>
        /// <returns>The mono samples.</returns>
        /// <exception cref="BassException">BASS could not open or mix the track.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="token"/> was cancelled.</exception>
        public static float[] DecodeMono(byte[] data, int sampleRate, CancellationToken token = default)
        {
            var decode = BassHelper.CreateStream(data, 0, data.LongLength, BassFlags.Decode | BassFlags.Prescan);
            var mixer = 0;
            try
            {
                var seconds = Bass.ChannelBytes2Seconds(decode, Bass.ChannelGetLength(decode));
                mixer = BassMix.CreateMixerStream(sampleRate, 1, BassFlags.Float | BassFlags.Decode);
                if (mixer == 0 || !BassMix.MixerAddChannel(mixer, decode, BassFlags.Default))
                {
                    throw new InvalidOperationException($"Mixer setup failed: {Bass.LastError}");
                }

                var pcm = new float[(int)Math.Ceiling(seconds * sampleRate) + sampleRate];
                var chunk = new float[sampleRate];
                var written = 0;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var bytes = Bass.ChannelGetData(mixer, chunk, chunk.Length * sizeof(float));
                    if (bytes <= 0)
                    {
                        break;
                    }

                    var count = bytes / sizeof(float);
                    if (written + count > pcm.Length)
                    {
                        Array.Resize(ref pcm, written + count + sampleRate);
                    }

                    Array.Copy(chunk, 0, pcm, written, count);
                    written += count;
                }

                Array.Resize(ref pcm, written);
                return pcm;
            }
            finally
            {
                if (mixer != 0)
                {
                    Bass.StreamFree(mixer);
                }

                Bass.StreamFree(decode);
            }
        }
    }
}
```

### 2.3 Implement it on the two BASS samples

Add `IPcmSource` to `BassSimpleAudioSample` and `BassAudioSample` and give each the same body:

```csharp
/// <inheritdoc />
public async ValueTask<float[]> DecodeMonoAsync(int sampleRate, CancellationToken token = default)
{
    ThrowIfDisposed();
    if (!_dataHandle.IsAllocated || _dataHandle.Target is not byte[] data)
    {
        throw new NotSupportedException("The track is not held in memory.");
    }

    return await Task.Run(() => BassTrackPcm.DecodeMono(data, sampleRate, token), token);
}
```

`UnityAudioSample` keeps no PCM; the service below simply skips it.

Measured cost on a 3-minute track: **0.16–0.32 s** per decode (BASS decodes at ~875× real time).

---

## 3. The Play-facing service

`Assets/Scripts/Utils/OffsetAnalysis/OffsetAnalysisService.cs`

```csharp
using Cysharp.Threading.Tasks;
using MajOffset;
using MajdataPlay.IO;
using MajSimai;
using System.Threading;

namespace MajdataPlay.Utils.OffsetAnalysis
{
    /// <summary>Measures a chart's offset against its audio.</summary>
    public static class OffsetAnalysisService
    {
        /// <summary>Measures the offset of one difficulty.</summary>
        /// <param name="detail">The chart the difficulty belongs to.</param>
        /// <param name="levelIndex">The difficulty index in the metadata.</param>
        /// <param name="token">Cancels the decode.</param>
        /// <returns>The measurement, or null when the backend cannot provide PCM.</returns>
        /// <exception cref="OperationCanceledException"><paramref name="token"/> was cancelled.</exception>
        public static async UniTask<OffsetAnalysisResult?> AnalyzeAsync(
            ISongDetail detail,
            int levelIndex,
            CancellationToken token = default)
        {
            var file = await detail.GetMaidataAsync(token: token);
            if (levelIndex < 0 || levelIndex >= file.Charts.Length)
            {
                return null;
            }

            var chart = file.Charts[levelIndex];
            if (chart.NoteTimings.Length == 0)
            {
                return null;
            }

            // chart-relative seconds; &first is applied by the analyzer
            var notes = new double[chart.NoteTimings.Length];
            for (var i = 0; i < notes.Length; i++)
            {
                notes[i] = chart.NoteTimings[i].Timing;
            }

            var sample = await detail.GetAudioTrackAsync(token: token);
            if (sample is not IPcmSource pcmSource)
            {
                return null;
            }

            var pcm = await pcmSource.DecodeMonoAsync(OffsetAnalyzer.SampleRate, token);
            await UniTask.SwitchToThreadPool();
            return OffsetAnalyzer.Analyze(pcm, notes, file.Offset);
        }
    }
}
```

The service returns `null` (not a result) when the audio backend has no PCM; show that as
"not measurable" rather than as an error.

---

## 4. Where to call it

**On demand, from the chart list.** A displayer next to the radar panel is the cheapest option:
run the analysis when a chart is selected, cancel it when the selection changes, and cache the
result by `chart.Sha256`. Follow `MajRadarDisplayer` for the lifecycle.

**Or a debug hotkey** in `GamePlayManager` while a chart is loading. Do not run it on the normal
start path: it costs 0.2–0.5 s per call, and most sessions do not need it.

```csharp
var result = await OffsetAnalysisService.AnalyzeAsync(detail, levelIndex, token);
if (result is null)
{
    MajDebug.LogInfo(nameof(OffsetAnalysisService), "[Offset] the audio backend has no PCM");
}
else
{
    MajDebug.LogInfo(nameof(OffsetAnalysisService),
        $"[Offset] Δ={result.DeltaMilliseconds:+0.0;-0.0} ms  {result.Confidence}  " +
        $"scatter={result.NoteScatterMilliseconds:F1} flatness={result.CombContrast:F2}");
}
```

Writing the value back into `maidata.txt` is a separate, riskier step: the number is a measurement,
not an authority. Prefer showing it and letting a human decide.

---

## 5. Reading the result

| Field | Use |
|---|---|
| `DeltaMilliseconds` | add it to `&first` to fix the chart; keep the sign |
| `Confidence` | `Unreliable` means do not touch the chart |
| `NoteScatterMilliseconds` | above ~20 ms the chart's notes do not sit on attacks |
| `DriftMilliseconds` | above ~25 ms the chart contradicts itself across the track |
| `BeyondWindow` | the answer hit the search radius; the real error is probably larger |
| `Candidates` | rival offsets, if you want to offer a choice |

### Why a chart comes back `Unreliable`

- the chart's tempo value is wrong, so its notes drift against the audio;
- the chart's tempo change is misplaced, so its notes jump;
- the notes avoid the attacks (pads, holds, rubato), so nothing lines up.

In all three cases a single number would be a lie. Show the reason, not the number.

---

## 6. Verify the integration

1. Build in Unity and open a chart that has a known-good offset (for example the local test set
   used by this repository).
2. Compare the log line with the standalone runner on the same folder:

   ```
   dotnet majoffset/tools/Runner/bin/Release/net8.0/MajOffsetRunner.dll --root <folder> --repeat 2
   ```

   The two must agree within a few milliseconds; if they do not, the PCM on the Play side is not
   the PCM the runner uses (different backend, or a resampling difference).
3. Check that a chart already known to be off (for example a chart with a wrong tempo value)
   reports `Unreliable` rather than a confident wrong number.

---

## 7. Notes

- **Measure on the timeline the player hears.** BASS and ffmpeg disagree by up to 12 ms on MP3s
  without gapless metadata; this is why the decode happens through BASS. Do not replace it with a
  file-based decoder and expect the same numbers.
- **The analyzer expects 16 kHz mono.** The mixer in `BassTrackPcm` does the resampling; do not
  pass anything else.
- **No BPM is involved.** The search radius comes from the note spacing, so charts with tempo
  changes need no special handling.
