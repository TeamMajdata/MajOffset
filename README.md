# MajOffset

Beat-grid offset measurement for Simai charts. Given the PCM of a track, its tempo map and the
`&first` a chart declares, it reports how far the declared offset is from the audio.

The tempo map is taken as exact, so the only unknown is one number: where the grid starts. The
analysis is one spectral-flux pass plus a one-dimensional phase search per tempo section, which
needs no beat tracker, no tempo search and no initial guess.

## Usage

```csharp
// pcm: mono float at 16 kHz (BASS resamples while it decodes, so callers rarely resample)
var result = OffsetAnalyzer.Analyze(pcm, bpm: 135.0, givenOffsetSeconds: 0.0);
Console.WriteLine($"{result.DeltaMilliseconds:+0.0;-0.0} ms, {result.Confidence}");
```

A chart that changes tempo is measured one section at a time, because a single period cannot fold
it. Every section shares the same offset, so their disagreement is a signal that the tempo map
itself is off:

```csharp
var tempo = new[]
{
    new TempoSection(startSeconds: 0.0, bpm: 137.1),
    new TempoSection(startSeconds: 21.01, bpm: 68.3666),
    new TempoSection(startSeconds: 56.11, bpm: 137.1),
};
var result = OffsetAnalyzer.Analyze(pcm, tempo, givenOffsetSeconds: 1.65);

foreach (var section in result.Sections)
{
    Console.WriteLine($"{section.StartSeconds,8:F2}s {section.Bpm,7:0.###} bpm  " +
                      $"Δ={section.DeltaMilliseconds,+6:F1} ms  notes={section.NoteCount}");
}
```

Section starts are **chart-relative** seconds, the same unit `CommaTiming.Timing` uses in MajSimai;
`&first` is applied by the analyzer, so do not add it yourself. Sections shorter than
`OffsetAnalysisOptions.MinimumSectionBeats` (6 by default) are reported with `BeatCount = 0`
instead of a noisy value.

### Using the chart's notes

An even beat grid cannot tell a beat from a loud off-beat, and a section whose tempo map is
slightly wrong drags every later section with it. The chart's own notes do not have that problem,
so pass them in when you have them — `SimaiTimingPoint.Timing` is exactly what this wants:

```csharp
var notes = chart.NoteTimings.ToArray().Select(t => t.Timing).ToArray();
var result = OffsetAnalyzer.Analyze(pcm, notes, tempo, givenOffsetSeconds: file.Offset);
```

The notes are scored as a comb over the onset envelope: the offset that puts the most note times
on attacks wins. They are strong evidence when the chart is dense and percussive, and weak
evidence when it is not (a pad-only intro, a rubato section), so the analyzer also measures the
beat grid and reports both:

- `CombContrast` — how much better the notes score at the chosen offset than at a random one.
  Below 1.10 the notes cannot discriminate, and the beat-grid answer is used instead.
- `NoteScatterMilliseconds` — the typical distance between a note and the onset it lands on.
- `PhaseDeltaMilliseconds` / `NoteDeltaMilliseconds` / `MethodGapMilliseconds` — the two answers
  and their disagreement. A large gap means the chart's notes and its beat grid tell different
  stories, which is itself worth showing to a human.

`OffsetAnalysisResult` exposes:

| Member | Meaning |
|---|---|
| `DeltaMilliseconds` | measured first beat − declared offset, folded into ±P/2 |
| `EstimatedOffsetSeconds` | the beat closest to the declared offset; can be written back to `&first` |
| `PeakDeltaMilliseconds` | the same for the tallest folded-profile peak |
| `Coherence` | how consistent the phase of the individual beats is, 0..1 |
| `WindowStdMilliseconds` | spread of the phase measured in successive 20 s windows |
| `SectionSpreadMilliseconds` | spread between tempo sections; NaN without tempo changes |
| `Sections` | one `OffsetSectionResult` per tempo section |
| `BeatCount` | how many beats fed the estimate; 0 when the notes were used |
| `NoteCount` | how many chart notes fed the estimate; 0 when only the grid was used |
| `CombContrast` | how much better the notes score at the chosen offset than at a random one |
| `NoteScatterMilliseconds` | typical distance between a note and the onset it lands on |
| `PhaseDeltaMilliseconds` / `NoteDeltaMilliseconds` | the two answers separately |
| `Candidates` | up to three competing phases with relative heights |
| `HasCompetingPeak` | another nearly-as-tall peak sits a half or a quarter beat away |
| `Confidence` | `High`, `Medium` or `Unreliable` |

## Limits

- **Input contract**: mono at 16000 Hz. The constants are calibrated for that rate.
- **Whole beats cannot be told apart**: the offset is identifiable only modulo the beat period.
  `EstimatedOffsetSeconds` simply lands on the copy closest to the declared offset.
- **Half beats can be ambiguous**: when the off-beat has equally strong content the analysis
  reports `HasCompetingPeak` instead of pretending to know.
- **Tempo changes** are measured per section; a section that is too short to hold six beats is
  skipped. A large `SectionSpreadMilliseconds` means the chart's tempo map, not the offset, is
  what needs fixing.
- **Notes are optional but better**: without them the beat grid alone is used, which cannot tell a
  beat from an equally loud off-beat.
- **Absolute accuracy** is around ±5 ms; comparisons between two measurements are good to ~2 ms.

The decoder matters: BASS and ffmpeg differ by up to 12 ms on some MP3s because of how each
handles the decoder delay, so measure on the same timeline the player uses.

## Building

```powershell
dotnet build MajOffset.csproj -c Release
```

The Unity assembly definition is `Runtime/MajOffset.asmdef` (no engine references, unsafe code
enabled); the project file is for standalone builds and tests.
