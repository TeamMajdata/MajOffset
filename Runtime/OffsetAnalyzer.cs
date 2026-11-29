using System;
using System.Collections.Generic;

namespace MajOffset
{
    /// <summary>How much the measured offset can be trusted.</summary>
    public enum OffsetConfidence
    {
        /// <summary>The audio has no usable beat, or the measurement is inconsistent.</summary>
        Unreliable = 0,

        /// <summary>The phase is measurable but a competing peak is nearly as tall, or the phase drifts.</summary>
        Medium = 1,

        /// <summary>The phase is sharp, consistent across the track and unambiguous.</summary>
        High = 2,
    }

    /// <summary>One span of a chart that keeps a single tempo, in chart-relative time.</summary>
    public readonly struct TempoSection
    {
        /// <summary>Creates a section.</summary>
        /// <param name="startSeconds">When the tempo starts, in seconds from the start of the chart.</param>
        /// <param name="bpm">The tempo of the section, in beats per minute.</param>
        public TempoSection(double startSeconds, double bpm)
        {
            StartSeconds = startSeconds;
            Bpm = bpm;
        }

        /// <summary>Gets when the tempo starts, in seconds from the start of the chart.</summary>
        public double StartSeconds { get; }

        /// <summary>Gets the tempo of the section, in beats per minute.</summary>
        public double Bpm { get; }
    }

    /// <summary>Tuning knobs of <see cref="OffsetAnalyzer"/>; the defaults are the calibrated values.</summary>
    public sealed class OffsetAnalysisOptions
    {
        /// <summary>Gets the constant latency of the onset detector, subtracted from the result, in milliseconds.</summary>
        public double DetectorBiasMilliseconds { get; set; } = 0.3;

        /// <summary>Gets the length of the windows whose phases are compared for stability, in seconds.</summary>
        public double StabilityWindowSeconds { get; set; } = 20.0;

        /// <summary>Gets the hop between those windows, in seconds.</summary>
        public double StabilityHopSeconds { get; set; } = 10.0;

        /// <summary>
        /// Gets how many beats a tempo section needs before it is measured on its own.
        /// Shorter sections are reported with no result instead of a noisy one.
        /// </summary>
        public double MinimumSectionBeats { get; set; } = 6.0;
    }

    /// <summary>The result of one tempo section of a chart.</summary>
    public sealed class OffsetSectionResult
    {
        /// <summary>Gets when the section starts, in seconds from the start of the chart.</summary>
        public double StartSeconds { get; internal set; }

        /// <summary>Gets the tempo of the section, in beats per minute.</summary>
        public double Bpm { get; internal set; }

        /// <summary>Gets the beat period of the section, in milliseconds.</summary>
        public double PeriodMilliseconds { get; internal set; }

        /// <summary>Gets the deviation from the declared offset, in milliseconds; NaN when the section was too short.</summary>
        public double DeltaMilliseconds { get; internal set; }

        /// <summary>Gets how consistent the phase of the individual beats is, from 0 to 1.</summary>
        public double Coherence { get; internal set; }

        /// <summary>Gets the number of beats that contributed, or zero when the section was too short.</summary>
        public int BeatCount { get; internal set; }

        /// <summary>Gets whether another peak nearly as tall sits a half or a quarter beat away.</summary>
        public bool HasCompetingPeak { get; internal set; }

        /// <summary>Gets the number of chart notes that contributed to this section.</summary>
        public int NoteCount { get; internal set; }
    }

    /// <summary>The result of comparing a chart's declared offset with the audio.</summary>
    public sealed class OffsetAnalysisResult
    {
        /// <summary>Gets the tempo the analysis used, which for a chart with tempo changes is the first section's.</summary>
        public double Bpm { get; internal set; }

        /// <summary>Gets the beat period in milliseconds of the first tempo section.</summary>
        public double PeriodMilliseconds { get; internal set; }

        /// <summary>Gets the offset the chart declares, in seconds.</summary>
        public double GivenOffsetSeconds { get; internal set; }

        /// <summary>
        /// Gets the measured offset in seconds, moved to the beat closest to
        /// <see cref="GivenOffsetSeconds"/> so the two can be compared directly.
        /// </summary>
        public double EstimatedOffsetSeconds { get; internal set; }

        /// <summary>Gets the deviation of <see cref="EstimatedOffsetSeconds"/> from the chart, in milliseconds.</summary>
        public double DeltaMilliseconds { get; internal set; }

        /// <summary>Gets the deviation of the tallest profile peak from the chart, in milliseconds.</summary>
        public double PeakDeltaMilliseconds { get; internal set; }

        /// <summary>Gets how consistent the phase of the individual beats is, from 0 to 1.</summary>
        public double Coherence { get; internal set; }

        /// <summary>
        /// Gets the spread of the phase measured in successive windows, in milliseconds;
        /// NaN when the track has tempo changes, because the sections are compared instead.
        /// </summary>
        public double WindowStdMilliseconds { get; internal set; }

        /// <summary>Gets how far apart the tempo sections disagree, in milliseconds; NaN without tempo changes.</summary>
        public double SectionSpreadMilliseconds { get; internal set; } = double.NaN;

        /// <summary>Gets the number of beats that contributed to the result.</summary>
        public int BeatCount { get; internal set; }

        /// <summary>Gets the number of chart notes that contributed, or zero when the analysis used the beat grid only.</summary>
        public int NoteCount { get; internal set; }

        /// <summary>
        /// Gets how much the notes score better at the measured offset than at a random offset;
        /// NaN when the analysis used the beat grid only.
        /// </summary>
        public double CombContrast { get; internal set; } = double.NaN;

        /// <summary>
        /// Gets the typical distance between a chart note and the onset it lands on, in milliseconds;
        /// NaN when the analysis used the beat grid only.
        /// </summary>
        public double NoteScatterMilliseconds { get; internal set; } = double.NaN;

        /// <summary>Gets whether the result came from the chart's notes instead of the beat grid.</summary>
        public bool UsesNoteTimes => NoteCount > 0;

        /// <summary>Gets the offset the beat grid alone measured, in milliseconds; NaN when not computed.</summary>
        public double PhaseDeltaMilliseconds { get; internal set; } = double.NaN;

        /// <summary>Gets the offset the chart's notes alone measured, in milliseconds; NaN when not computed.</summary>
        public double NoteDeltaMilliseconds { get; internal set; } = double.NaN;

        /// <summary>Gets how far the two methods disagree, in milliseconds; NaN when only one was computed.</summary>
        public double MethodGapMilliseconds =>
            double.IsNaN(PhaseDeltaMilliseconds) || double.IsNaN(NoteDeltaMilliseconds)
                ? double.NaN
                : NoteDeltaMilliseconds - PhaseDeltaMilliseconds;

        /// <summary>Gets or sets the confidence to report instead of the computed one.</summary>
        internal OffsetConfidence? ForcedConfidence { get; set; }

        /// <summary>Gets the candidate phases of the measured section, tallest first.</summary>
        public IReadOnlyList<OffsetCandidate> Candidates { get; internal set; } = Array.Empty<OffsetCandidate>();

        /// <summary>Gets the measurement of every tempo section, in chart order.</summary>
        public IReadOnlyList<OffsetSectionResult> Sections { get; internal set; } = Array.Empty<OffsetSectionResult>();

        /// <summary>Gets whether the chart changes tempo.</summary>
        public bool HasTempoChange => Sections.Count > 1;

        /// <summary>Gets whether the measurement landed on a competing peak instead of the tallest one.</summary>
        public bool UsedAlternativePeak { get; internal set; }

        /// <summary>Gets whether another peak nearly as tall sits a half or a quarter beat away.</summary>
        public bool HasCompetingPeak { get; internal set; }

        /// <summary>Gets the trustworthiness of the result.</summary>
        public OffsetConfidence Confidence
        {
            get
            {
                if (ForcedConfidence is { } forced)
                {
                    return forced;
                }

                var unstable = HasTempoChange
                    ? !double.IsNaN(SectionSpreadMilliseconds) && SectionSpreadMilliseconds > 12
                    : !double.IsNaN(WindowStdMilliseconds) && WindowStdMilliseconds > 8;

                if (UsesNoteTimes)
                {
                    if (NoteCount < 8 || !(CombContrast >= 1.10) || Coherence < 0.5)
                    {
                        return OffsetConfidence.Unreliable;
                    }

                    if (HasCompetingPeak || unstable || Coherence < 0.85 ||
                        CombContrast < 1.25 || NoteScatterMilliseconds > 8)
                    {
                        return OffsetConfidence.Medium;
                    }

                    return OffsetConfidence.High;
                }

                if (Coherence < 0.5 || BeatCount < 8)
                {
                    return OffsetConfidence.Unreliable;
                }

                if (HasCompetingPeak || unstable || Coherence < 0.85)
                {
                    return OffsetConfidence.Medium;
                }

                return OffsetConfidence.High;
            }
        }
    }

    /// <summary>
    /// Measures the phase of a beat grid in a track. The tempo map is taken as exact, so the
    /// only unknown is one number: where the grid starts. The analysis is a single STFT pass plus
    /// a one-dimensional phase search per tempo section, which is why it needs no beat tracker and
    /// no initial guess.
    /// </summary>
    /// <remarks>
    /// The input must be mono at <see cref="SampleRate"/>. BASS resamples to that rate while it
    /// decodes, so callers never have to resample themselves.
    /// The offset is only identifiable modulo the beat period: an error of whole beats cannot be
    /// told apart from no error, and a track with equally strong off-beat content can make a half
    /// beat shift look just as good. <see cref="OffsetAnalysisResult.HasCompetingPeak"/> reports
    /// the second case instead of hiding it.
    /// A chart that changes tempo is measured one section at a time; every section shares the same
    /// offset, so their disagreement is itself a useful signal that the tempo map is wrong.
    /// </remarks>
    public static class OffsetAnalyzer
    {
        /// <summary>The sample rate the analyzer expects, in hertz.</summary>
        public const int SampleRate = 16000;

        /// <summary>Measures the phase of a grid that keeps one tempo.</summary>
        /// <param name="pcm16kMono">The mono samples at <see cref="SampleRate"/>.</param>
        /// <param name="bpm">The tempo of the chart, in beats per minute.</param>
        /// <param name="givenOffsetSeconds">The offset the chart declares, in seconds.</param>
        /// <param name="options">Overrides for the calibrated defaults; null uses them.</param>
        /// <returns>The comparison.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bpm"/> is not positive.</exception>
        /// <exception cref="ArgumentException">The audio is too short or its sample rate is wrong.</exception>
        public static OffsetAnalysisResult Analyze(
            ReadOnlySpan<float> pcm16kMono,
            double bpm,
            double givenOffsetSeconds,
            OffsetAnalysisOptions? options = null)
        {
            var single = new TempoSection[1];
            single[0] = new TempoSection(0, bpm);
            return Analyze(pcm16kMono, single, givenOffsetSeconds, options);
        }

        /// <summary>Measures the phase of a beat grid that changes tempo.</summary>
        /// <param name="pcm16kMono">The mono samples at <see cref="SampleRate"/>.</param>
        /// <param name="tempo">
        /// The tempo sections in chart order, each starting when its tempo takes effect;
        /// the first one must start at zero.
        /// </param>
        /// <param name="givenOffsetSeconds">The offset the chart declares, in seconds.</param>
        /// <param name="options">Overrides for the calibrated defaults; null uses them.</param>
        /// <returns>The comparison, with one entry per measurable section.</returns>
        /// <exception cref="ArgumentException">The tempo map is empty, misordered or not positive.</exception>
        /// <exception cref="ArgumentOutOfRangeException">A tempo is not positive.</exception>
        public static OffsetAnalysisResult Analyze(
            ReadOnlySpan<float> pcm16kMono,
            ReadOnlySpan<TempoSection> tempo,
            double givenOffsetSeconds,
            OffsetAnalysisOptions? options = null)
        {
            options ??= new OffsetAnalysisOptions();
            ValidateTempo(tempo);

            var envelope = OnsetEnvelopeBuilder.Build(pcm16kMono, SampleRate);
            return tempo.Length == 1
                ? AnalyzeSingle(envelope, tempo[0].Bpm, givenOffsetSeconds, options)
                : AnalyzeSections(envelope, tempo, givenOffsetSeconds, options);
        }

        /// <summary>
        /// Measures the offset against the chart's own notes instead of an evenly spaced beat grid.
        /// </summary>
        /// <param name="pcm16kMono">The mono samples at <see cref="SampleRate"/>.</param>
        /// <param name="noteTimesSeconds">
        /// The chart-relative time of every note, as <c>SimaiTimingPoint.Timing</c> reports it;
        /// <c>&amp;first</c> must not be added, the analyzer applies <paramref name="givenOffsetSeconds"/>.
        /// </param>
        /// <param name="tempo">The tempo sections in chart order; the first one must start at zero.</param>
        /// <param name="givenOffsetSeconds">The offset the chart declares, in seconds.</param>
        /// <param name="options">Overrides for the calibrated defaults; null uses them.</param>
        /// <returns>The comparison.</returns>
        /// <remarks>
        /// The notes are the chart author's own statement of where the beats fall, so they break the
        /// ties the beat grid cannot: an off-beat that is louder than the beat, or a section whose
        /// tempo map is slightly wrong. The notes are scored as they are, so a chart whose notes do
        /// not sit on attacks (a pad-only intro, a rubato section) contributes weak evidence instead
        /// of a wrong answer.
        /// </remarks>
        /// <exception cref="ArgumentException">The tempo map is empty, misordered or not positive.</exception>
        public static OffsetAnalysisResult Analyze(
            ReadOnlySpan<float> pcm16kMono,
            ReadOnlySpan<double> noteTimesSeconds,
            ReadOnlySpan<TempoSection> tempo,
            double givenOffsetSeconds,
            OffsetAnalysisOptions? options = null)
        {
            options ??= new OffsetAnalysisOptions();
            ValidateTempo(tempo);
            if (noteTimesSeconds.Length == 0)
            {
                return Analyze(pcm16kMono, tempo, givenOffsetSeconds, options);
            }

            var envelope = OnsetEnvelopeBuilder.Build(pcm16kMono, SampleRate);
            var end = envelope.Time[^1];
            var notes = new List<float>(noteTimesSeconds.Length);
            foreach (var chartTime in noteTimesSeconds)
            {
                var audioTime = givenOffsetSeconds + chartTime;
                if (audioTime >= 0 && audioTime <= end)
                {
                    notes.Add((float)audioTime);
                }
            }

            if (notes.Count < 8)
            {
                return Analyze(pcm16kMono, tempo, givenOffsetSeconds, options);
            }

            var period0 = 60.0 / tempo[0].Bpm;
            var all = notes.ToArray();
            var scan = Scan(envelope, all, period0 / 2.0, period0);
            var noteDelta = scan.Best - options.DetectorBiasMilliseconds / 1000.0;
            var residuals = NoteResiduals(envelope, all, noteDelta, period0);

            var sections = new List<OffsetSectionResult>(tempo.Length);
            var measured = 0;
            var minDelta = double.MaxValue;
            var maxDelta = double.MinValue;
            var competing = scan.Competing;
            for (var i = 0; i < tempo.Length; i++)
            {
                var from = tempo[i].StartSeconds;
                var to = i + 1 < tempo.Length ? tempo[i + 1].StartSeconds : double.MaxValue;
                var period = 60.0 / tempo[i].Bpm;
                var section = new OffsetSectionResult
                {
                    StartSeconds = from,
                    Bpm = tempo[i].Bpm,
                    PeriodMilliseconds = period * 1000.0,
                    DeltaMilliseconds = double.NaN,
                };
                sections.Add(section);

                var inSection = new List<float>();
                foreach (var audioTime in all)
                {
                    var chartTime = audioTime - givenOffsetSeconds;
                    if (chartTime >= from && chartTime < to)
                    {
                        inSection.Add(audioTime);
                    }
                }

                if (inSection.Count < 8)
                {
                    continue;
                }

                var local = Scan(envelope, inSection.ToArray(), Math.Min(period * 0.15, period0 * 0.15), period, noteDelta);
                var localDelta = local.Best - options.DetectorBiasMilliseconds / 1000.0;
                var localResiduals = NoteResiduals(envelope, inSection.ToArray(), localDelta, period);
                section.DeltaMilliseconds = localDelta * 1000.0;
                section.Coherence = localResiduals.Coherence;
                section.NoteCount = inSection.Count;
                section.HasCompetingPeak = local.Competing;
                competing |= local.Competing;
                minDelta = Math.Min(minDelta, section.DeltaMilliseconds);
                maxDelta = Math.Max(maxDelta, section.DeltaMilliseconds);
                measured++;
            }

            // The notes decide when they are discriminative; otherwise the beat grid takes over.
            var phase = tempo.Length == 1
                ? AnalyzeSingle(envelope, tempo[0].Bpm, givenOffsetSeconds, options)
                : AnalyzeSections(envelope, tempo, givenOffsetSeconds, options);
            var useNotes = scan.Contrast >= 1.10;
            var delta = useNotes ? noteDelta : phase.DeltaMilliseconds / 1000.0;

            var result = new OffsetAnalysisResult
            {
                Bpm = tempo[0].Bpm,
                PeriodMilliseconds = period0 * 1000.0,
                GivenOffsetSeconds = givenOffsetSeconds,
                EstimatedOffsetSeconds = givenOffsetSeconds + delta,
                DeltaMilliseconds = delta * 1000.0,
                PeakDeltaMilliseconds = phase.DeltaMilliseconds,
                Coherence = useNotes ? residuals.Coherence : phase.Coherence,
                WindowStdMilliseconds = useNotes ? double.NaN : phase.WindowStdMilliseconds,
                SectionSpreadMilliseconds = useNotes
                    ? (measured > 1 ? maxDelta - minDelta : double.NaN)
                    : phase.SectionSpreadMilliseconds,
                BeatCount = useNotes ? 0 : phase.BeatCount,
                NoteCount = all.Length,
                CombContrast = scan.Contrast,
                NoteScatterMilliseconds = residuals.ScatterMilliseconds,
                PhaseDeltaMilliseconds = phase.DeltaMilliseconds,
                NoteDeltaMilliseconds = noteDelta * 1000.0,
                Sections = useNotes ? sections : phase.Sections,
                HasCompetingPeak = useNotes ? competing : phase.HasCompetingPeak,
            };

            if (!useNotes)
            {
                result.ForcedConfidence = phase.Confidence;
            }
            else
            {
                var stable = measured <= 1 || !(maxDelta - minDelta > 12);
                var trusted = scan.Contrast >= 1.25 && residuals.ScatterMilliseconds <= 8 && !competing && stable;
                result.ForcedConfidence = trusted ? OffsetConfidence.High : OffsetConfidence.Medium;
            }

            return result;
        }

        /// <summary>Scores every offset in the half-open range and returns the best one.</summary>
        private static (double Best, double Contrast, bool Competing) Scan(
            OnsetEnvelope envelope,
            ReadOnlySpan<float> audioTimes,
            double halfRange,
            double period,
            double center = 0.0)
        {
            const double step = 0.002;
            var steps = Math.Max(1, (int)Math.Ceiling(halfRange / step));
            var scores = new double[steps * 2 + 1];
            var bestIndex = 0;
            for (var i = -steps; i <= steps; i++)
            {
                var score = ScoreAt(envelope, audioTimes, center + i * step);
                scores[i + steps] = score;
                if (score > scores[bestIndex])
                {
                    bestIndex = i + steps;
                }
            }

            var bestScore = scores[bestIndex];
            var best = center + (bestIndex - steps) * step;
            if (bestIndex > 0 && bestIndex < scores.Length - 1)
            {
                var y0 = scores[bestIndex - 1];
                var y1 = scores[bestIndex];
                var y2 = scores[bestIndex + 1];
                var denominator = y0 - 2 * y1 + y2;
                if (Math.Abs(denominator) > 1e-12)
                {
                    best += Math.Clamp(0.5 * (y0 - y2) / denominator, -0.5, 0.5) * step;
                }
            }

            var sorted = (double[])scores.Clone();
            Array.Sort(sorted);
            var median = sorted[sorted.Length / 2];
            var contrast = bestScore / Math.Max(median, 1e-9);

            var competing = false;
            var separation = Math.Max(1, (int)Math.Round(0.2 * period / step));
            for (var i = 0; i < scores.Length; i++)
            {
                if (Math.Abs(i - bestIndex) < separation || scores[i] < 0.95 * bestScore)
                {
                    continue;
                }

                if (i > 0 && i < scores.Length - 1 && scores[i] >= scores[i - 1] && scores[i] >= scores[i + 1])
                {
                    competing = true;
                    break;
                }
            }

            return (best, contrast, competing);
        }

        private static double ScoreAt(OnsetEnvelope envelope, ReadOnlySpan<float> audioTimes, double delta)
        {
            var time = envelope.Time;
            var values = envelope.Full;
            var dt = time[1] - time[0];
            var start = time[0];
            var total = 0.0;
            var counted = 0;
            foreach (var audioTime in audioTimes)
            {
                var x = (audioTime + delta - start) / dt;
                var index = (int)x;
                if (index < 0 || index + 1 >= values.Length)
                {
                    continue;
                }

                var fraction = x - index;
                total += values[index] * (1 - fraction) + values[index + 1] * fraction;
                counted++;
            }

            return counted == 0 ? 0 : total / counted;
        }

        /// <summary>Measures how tightly the onsets sit around the notes at a given offset.</summary>
        private static (double Coherence, double ScatterMilliseconds) NoteResiduals(
            OnsetEnvelope envelope,
            ReadOnlySpan<float> audioTimes,
            double delta,
            double period)
        {
            var time = envelope.Time;
            var values = envelope.Full;
            var dt = time[1] - time[0];
            var start = time[0];
            var window = Math.Min(0.1 * period, 0.04);
            var sin = 0.0;
            var cos = 0.0;
            var weight = 0.0;
            var residuals = new List<double>(audioTimes.Length);

            foreach (var audioTime in audioTimes)
            {
                var center = audioTime + delta;
                var from = (int)((center - window - start) / dt);
                var to = (int)((center + window - start) / dt);
                if (from < 1 || to >= values.Length - 1)
                {
                    continue;
                }

                var index = from;
                var peak = values[from];
                for (var i = from + 1; i < to; i++)
                {
                    if (values[i] > peak)
                    {
                        peak = values[i];
                        index = i;
                    }
                }

                if (peak <= 0)
                {
                    continue;
                }

                var y0 = values[index - 1];
                var y1 = values[index];
                var y2 = values[index + 1];
                var denominator = y0 - 2 * y1 + y2;
                var fraction = Math.Abs(denominator) > 1e-12 ? 0.5 * (y0 - y2) / denominator : 0.0;
                fraction = Math.Clamp(fraction, -0.5, 0.5);
                var residual = PhaseEstimator.Wrap(time[index] + fraction * dt - center, period);
                var angle = 2 * Math.PI * residual / period;
                sin += peak * Math.Sin(angle);
                cos += peak * Math.Cos(angle);
                weight += peak;
                residuals.Add(residual);
            }

            if (residuals.Count == 0 || weight <= 0)
            {
                return (0, double.NaN);
            }

            var coherence = Math.Sqrt(sin * sin + cos * cos) / weight;
            var sorted = residuals.ToArray();
            Array.Sort(sorted);
            var median = sorted[sorted.Length / 2];
            var deviations = new double[sorted.Length];
            for (var i = 0; i < sorted.Length; i++)
            {
                deviations[i] = Math.Abs(sorted[i] - median);
            }

            Array.Sort(deviations);
            return (coherence, deviations[deviations.Length / 2] * 1.4826 * 1000.0);
        }

        private static void ValidateTempo(ReadOnlySpan<TempoSection> tempo)
        {
            if (tempo.Length == 0)
            {
                throw new ArgumentException("The tempo map is empty.", nameof(tempo));
            }

            for (var i = 0; i < tempo.Length; i++)
            {
                if (!(tempo[i].Bpm > 0))
                {
                    throw new ArgumentOutOfRangeException(nameof(tempo), "Every tempo must be positive.");
                }

                if (i > 0 && !(tempo[i].StartSeconds > tempo[i - 1].StartSeconds))
                {
                    throw new ArgumentException("The tempo sections must start in increasing order.", nameof(tempo));
                }
            }

            if (Math.Abs(tempo[0].StartSeconds) > 1e-6)
            {
                throw new ArgumentException("The first tempo section must start at zero.", nameof(tempo));
            }
        }

        private static OffsetAnalysisResult AnalyzeSingle(
            OnsetEnvelope envelope,
            double bpm,
            double givenOffsetSeconds,
            OffsetAnalysisOptions options)
        {
            var period = 60.0 / bpm;
            var estimate = Estimate(envelope.Time, envelope.Full, period);

            var candidates = new List<OffsetCandidate>(estimate.Candidates.Count);
            foreach (var candidate in estimate.Candidates)
            {
                candidates.Add(new OffsetCandidate(
                    ToDeltaMilliseconds(candidate.Phase, givenOffsetSeconds, period, options),
                    candidate.Relative));
            }

            candidates.Sort((a, b) => b.RelativeHeight.CompareTo(a.RelativeHeight));
            var tallest = candidates[0];
            var closest = PickClosest(candidates, tallest);
            var competing = HasCompetingCandidates(candidates, closest, period);

            var phase = PhaseOf(givenOffsetSeconds + closest.DeltaMilliseconds / 1000.0, period, options);
            return new OffsetAnalysisResult
            {
                Bpm = bpm,
                PeriodMilliseconds = period * 1000.0,
                GivenOffsetSeconds = givenOffsetSeconds,
                EstimatedOffsetSeconds = givenOffsetSeconds + closest.DeltaMilliseconds / 1000.0,
                DeltaMilliseconds = closest.DeltaMilliseconds,
                PeakDeltaMilliseconds = tallest.DeltaMilliseconds,
                Coherence = estimate.Coherence,
                WindowStdMilliseconds = Stability(envelope, period, phase, options),
                BeatCount = estimate.Beats,
                Candidates = candidates,
                Sections = new[]
                {
                    new OffsetSectionResult
                    {
                        StartSeconds = 0,
                        Bpm = bpm,
                        PeriodMilliseconds = period * 1000.0,
                        DeltaMilliseconds = closest.DeltaMilliseconds,
                        Coherence = estimate.Coherence,
                        BeatCount = estimate.Beats,
                        HasCompetingPeak = competing,
                    },
                },
                UsedAlternativePeak = Math.Abs(closest.DeltaMilliseconds - tallest.DeltaMilliseconds) > 1e-6,
                HasCompetingPeak = competing,
            };
        }

        private static OffsetAnalysisResult AnalyzeSections(
            OnsetEnvelope envelope,
            ReadOnlySpan<TempoSection> tempo,
            double givenOffsetSeconds,
            OffsetAnalysisOptions options)
        {
            var end = envelope.Time[^1];
            var sections = new List<OffsetSectionResult>(tempo.Length);
            var weightedDelta = 0.0;
            var weightSum = 0.0;
            var coherenceSum = 0.0;
            var beats = 0;
            var competing = false;
            var measured = new List<(OffsetSectionResult Section, double Weight)>();

            for (var i = 0; i < tempo.Length; i++)
            {
                var period = 60.0 / tempo[i].Bpm;
                var start = givenOffsetSeconds + tempo[i].StartSeconds;
                var stop = i + 1 < tempo.Length ? givenOffsetSeconds + tempo[i + 1].StartSeconds : end;
                var section = new OffsetSectionResult
                {
                    StartSeconds = tempo[i].StartSeconds,
                    Bpm = tempo[i].Bpm,
                    PeriodMilliseconds = period * 1000.0,
                    DeltaMilliseconds = double.NaN,
                };
                sections.Add(section);

                var needed = options.MinimumSectionBeats * period;
                stop = Math.Min(stop, end);
                var audible = Math.Max(start, 0.0);
                if (stop - audible < needed || audible >= end)
                {
                    continue;
                }

                var (from, to) = FrameRange(envelope.Time, audible, stop);
                if (to - from < 64)
                {
                    continue;
                }

                var estimate = Estimate(
                    envelope.Time.AsSpan(from, to - from),
                    envelope.Full.AsSpan(from, to - from),
                    period);

                var delta = ToDeltaMilliseconds(estimate.Phase, start, period, options);
                section.DeltaMilliseconds = delta;
                section.Coherence = estimate.Coherence;
                section.BeatCount = estimate.Beats;
                section.HasCompetingPeak = HasCompetingCandidates(estimate.Candidates, period);

                var weight = estimate.Beats * Math.Max(estimate.Coherence, 0.05);
                measured.Add((section, weight));
                weightedDelta += delta * weight;
                weightSum += weight;
                coherenceSum += estimate.Coherence * weight;
                beats += estimate.Beats;
                competing |= section.HasCompetingPeak;
            }

            if (measured.Count == 0 || weightSum <= 0)
            {
                return new OffsetAnalysisResult
                {
                    Bpm = tempo[0].Bpm,
                    PeriodMilliseconds = 60.0 / tempo[0].Bpm * 1000.0,
                    GivenOffsetSeconds = givenOffsetSeconds,
                    EstimatedOffsetSeconds = givenOffsetSeconds,
                    DeltaMilliseconds = double.NaN,
                    PeakDeltaMilliseconds = double.NaN,
                    Coherence = 0,
                    WindowStdMilliseconds = double.NaN,
                    BeatCount = 0,
                    Sections = sections,
                    HasCompetingPeak = false,
                };
            }

            // A weighted median keeps one flipped or drifting section from dragging the whole chart.
            measured.Sort((a, b) => a.Section.DeltaMilliseconds.CompareTo(b.Section.DeltaMilliseconds));
            var half = weightSum / 2;
            var running = 0.0;
            var median = measured[^1].Section.DeltaMilliseconds;
            foreach (var (section, weight) in measured)
            {
                running += weight;
                if (running >= half)
                {
                    median = section.DeltaMilliseconds;
                    break;
                }
            }

            var min = double.MaxValue;
            var max = double.MinValue;
            foreach (var (section, _) in measured)
            {
                min = Math.Min(min, section.DeltaMilliseconds);
                max = Math.Max(max, section.DeltaMilliseconds);
            }

            var period0 = 60.0 / tempo[0].Bpm;
            return new OffsetAnalysisResult
            {
                Bpm = tempo[0].Bpm,
                PeriodMilliseconds = period0 * 1000.0,
                GivenOffsetSeconds = givenOffsetSeconds,
                EstimatedOffsetSeconds = givenOffsetSeconds + median / 1000.0,
                DeltaMilliseconds = median,
                PeakDeltaMilliseconds = median,
                Coherence = coherenceSum / weightSum,
                WindowStdMilliseconds = double.NaN,
                SectionSpreadMilliseconds = max - min,
                BeatCount = beats,
                Sections = sections,
                HasCompetingPeak = competing,
            };
        }

        private static (int From, int To) FrameRange(float[] time, double start, double stop)
        {
            var from = LowerBound(time, start);
            var to = LowerBound(time, stop);
            return (from, to);
        }

        private static int LowerBound(float[] sorted, double value)
        {
            var lo = 0;
            var hi = sorted.Length;
            while (lo < hi)
            {
                var mid = (lo + hi) >> 1;
                if (sorted[mid] < value)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            return lo;
        }

        private static double ToDeltaMilliseconds(
            double phase,
            double gridStart,
            double period,
            OffsetAnalysisOptions options)
        {
            return PhaseEstimator.Wrap(
                phase - options.DetectorBiasMilliseconds / 1000.0 - gridStart % period,
                period) * 1000.0;
        }

        private static double PhaseOf(double gridStart, double period, OffsetAnalysisOptions options)
        {
            return gridStart % period;
        }

        private static OffsetCandidate PickClosest(List<OffsetCandidate> candidates, OffsetCandidate tallest)
        {
            var closest = tallest;
            foreach (var candidate in candidates)
            {
                if (candidate.RelativeHeight >= 0.85 * tallest.RelativeHeight &&
                    Math.Abs(candidate.DeltaMilliseconds) < Math.Abs(closest.DeltaMilliseconds))
                {
                    closest = candidate;
                }
            }

            return closest;
        }

        private static bool HasCompetingCandidates(List<OffsetCandidate> candidates, OffsetCandidate closest, double period)
        {
            var tallest = candidates[0];
            foreach (var candidate in candidates)
            {
                if (candidate.RelativeHeight < 0.85 * tallest.RelativeHeight)
                {
                    continue;
                }

                var distance = Math.Abs(PhaseEstimator.Wrap(
                    (candidate.DeltaMilliseconds - closest.DeltaMilliseconds) / 1000.0, period));
                if (distance >= 0.2 * period)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool HasCompetingCandidates(
            List<(double Phase, double Relative)> candidates,
            double period)
        {
            if (candidates.Count < 2)
            {
                return false;
            }

            var tallest = candidates[0].Relative;
            foreach (var candidate in candidates)
            {
                if (candidate.Relative < 0.85 * tallest)
                {
                    continue;
                }

                var distance = Math.Abs(PhaseEstimator.Wrap(candidate.Phase - candidates[0].Phase, period));
                if (distance >= 0.2 * period)
                {
                    return true;
                }
            }

            return false;
        }

        private static (double Phase, double Coherence, int Beats, double Coarse, List<(double Phase, double Relative)> Candidates)
            Estimate(ReadOnlySpan<float> time, ReadOnlySpan<float> values, double period)
        {
            var (profile, _) = PhaseEstimator.Fold(time, values, period);
            var coarse = PhaseEstimator.ProfilePeak(profile, period);
            var candidates = PhaseEstimator.Candidates(profile, period);
            var refined = PhaseEstimator.Refine(time, values, period, coarse);
            if (refined is null)
            {
                return (coarse, 0.0, 0, coarse, candidates);
            }

            var (phase, coherence, beats) = refined.Value;
            return (PhaseEstimator.Wrap(phase, period), coherence, beats, coarse, candidates);
        }

        private static double Stability(
            OnsetEnvelope envelope,
            double period,
            double phase,
            OffsetAnalysisOptions options)
        {
            var dt = envelope.Time[1] - envelope.Time[0];
            var windowFrames = (int)Math.Round(options.StabilityWindowSeconds / dt);
            var hopFrames = (int)Math.Round(options.StabilityHopSeconds / dt);
            if (windowFrames < 100 || hopFrames < 1)
            {
                return double.NaN;
            }

            var phases = new List<double>();
            for (var from = 0; from + windowFrames <= envelope.Time.Length; from += hopFrames)
            {
                var refined = PhaseEstimator.Refine(
                    envelope.Time.AsSpan(from, windowFrames),
                    envelope.Full.AsSpan(from, windowFrames),
                    period,
                    phase);
                if (refined is null || refined.Value.Beats < 5)
                {
                    continue;
                }

                phases.Add(PhaseEstimator.Wrap(refined.Value.Phase - phase, period) * 1000.0);
            }

            if (phases.Count < 2)
            {
                return double.NaN;
            }

            var mean = 0.0;
            foreach (var value in phases)
            {
                mean += value;
            }

            mean /= phases.Count;
            var variance = 0.0;
            foreach (var value in phases)
            {
                variance += (value - mean) * (value - mean);
            }

            return Math.Sqrt(variance / phases.Count);
        }
    }
}
