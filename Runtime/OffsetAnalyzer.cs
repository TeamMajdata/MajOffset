using System;
using System.Collections.Generic;

namespace MajOffset
{
    /// <summary>How much the measured offset can be trusted.</summary>
    public enum OffsetConfidence
    {
        /// <summary>The notes do not agree on any single offset; the chart's timing is inconsistent.</summary>
        Unreliable = 0,

        /// <summary>The notes agree, but not tightly, or a rival offset scores nearly as well.</summary>
        Medium = 1,

        /// <summary>The notes agree tightly and no rival offset comes close.</summary>
        High = 2,
    }

    /// <summary>Tuning knobs of <see cref="OffsetAnalyzer"/>; the defaults are the calibrated values.</summary>
    public sealed class OffsetAnalysisOptions
    {
        /// <summary>Gets or sets the constant latency of the onset detector, subtracted from the result, in milliseconds.</summary>
        public double DetectorBiasMilliseconds { get; set; } = 0.3;

        /// <summary>
        /// Gets or sets the search radius in milliseconds. Null, the default, derives it from the
        /// chart's own note spacing; set it to pin the assumption that the declared offset is close.
        /// </summary>
        public double? SearchWindowMilliseconds { get; set; }

        /// <summary>Gets or sets how many notes are needed before a result is reported at all.</summary>
        public int MinimumNotes { get; set; } = 8;

        /// <summary>Gets or sets the scatter above which the notes are considered inconsistent, in milliseconds.</summary>
        public double UnreliableScatterMilliseconds { get; set; } = 20.0;

        /// <summary>Gets or sets the scatter above which the result is only reported as medium, in milliseconds.</summary>
        public double MediumScatterMilliseconds { get; set; } = 8.0;

        /// <summary>Gets or sets how far the four quarters of the chart may disagree before the result drops to medium, in milliseconds.</summary>
        public double MediumDriftMilliseconds { get; set; } = 12.0;
    }

    /// <summary>One offset that scores well, with its score relative to the best one.</summary>
    public readonly struct OffsetCandidate
    {
        /// <summary>Creates a candidate.</summary>
        /// <param name="deltaMilliseconds">The offset to apply to the chart, in milliseconds.</param>
        /// <param name="relativeScore">The score of this offset relative to the best one, from 0 to 1.</param>
        public OffsetCandidate(double deltaMilliseconds, double relativeScore)
        {
            DeltaMilliseconds = deltaMilliseconds;
            RelativeScore = relativeScore;
        }

        /// <summary>Gets the offset to apply to the chart, in milliseconds.</summary>
        public double DeltaMilliseconds { get; }

        /// <summary>Gets the score of this offset relative to the best one, from 0 to 1.</summary>
        public double RelativeScore { get; }
    }

    /// <summary>The result of comparing a chart's declared offset with the audio.</summary>
    public sealed class OffsetAnalysisResult
    {
        /// <summary>Gets the offset the chart declares, in seconds.</summary>
        public double GivenOffsetSeconds { get; internal set; }

        /// <summary>Gets the measured offset in seconds, or NaN when the chart has too few notes.</summary>
        public double EstimatedOffsetSeconds { get; internal set; }

        /// <summary>Gets how far the declared offset is from the measured one, in milliseconds.</summary>
        public double DeltaMilliseconds { get; internal set; }

        /// <summary>Gets how much better the notes score at the measured offset than at a typical one.</summary>
        public double CombContrast { get; internal set; } = double.NaN;

        /// <summary>Gets the typical distance between a chart note and the onset it lands on, in milliseconds.</summary>
        public double NoteScatterMilliseconds { get; internal set; } = double.NaN;

        /// <summary>Gets how far the four quarters of the chart disagree, in milliseconds.</summary>
        public double DriftMilliseconds { get; internal set; } = double.NaN;

        /// <summary>Gets the number of chart notes that landed inside the track.</summary>
        public int NoteCount { get; internal set; }

        /// <summary>Gets the search radius that was used, in milliseconds.</summary>
        public double SearchWindowMilliseconds { get; internal set; }

        /// <summary>Gets whether the best offset sat at the edge of the search window, so the truth may lie beyond it.</summary>
        public bool BeyondWindow { get; internal set; }

        /// <summary>Gets the rival offsets that scored well, best first.</summary>
        public IReadOnlyList<OffsetCandidate> Candidates { get; internal set; } = Array.Empty<OffsetCandidate>();

        /// <summary>Gets whether a rival offset scores nearly as well as the best one.</summary>
        public bool HasCompetingCandidate { get; internal set; }

        /// <summary>Gets the trustworthiness of the result.</summary>
        public OffsetConfidence Confidence
        {
            get
            {
                if (NoteCount < 8 || double.IsNaN(DeltaMilliseconds) || !(CombContrast >= 1.10))
                {
                    return OffsetConfidence.Unreliable;
                }

                if (!(NoteScatterMilliseconds <= 20.0) || BeyondWindow ||
                    (!double.IsNaN(DriftMilliseconds) && DriftMilliseconds > 25.0))
                {
                    return OffsetConfidence.Unreliable;
                }

                if (HasCompetingCandidate || CombContrast < 1.25 || NoteScatterMilliseconds > 8.0 ||
                    (!double.IsNaN(DriftMilliseconds) && DriftMilliseconds > 12.0))
                {
                    return OffsetConfidence.Medium;
                }

                return OffsetConfidence.High;
            }
        }
    }

    /// <summary>
    /// Measures how far a chart's declared offset is from the audio by scoring the chart's own notes
    /// against the onset envelope: the offset that puts the most note times on attacks wins.
    /// </summary>
    /// <remarks>
    /// The tempo is never used. The notes already encode where the author meant every hit to be, and
    /// a uniform shift is the only thing being measured, so the search radius comes from the note
    /// spacing instead: half the median distance between notes keeps the scan inside one cell of the
    /// note pattern, where no shifted copy of the pattern can score as well by accident.
    /// A chart whose notes do not fit any single shift — a wrong tempo value makes them drift, a
    /// wrong tempo-change position makes them jump — is reported as
    /// <see cref="OffsetConfidence.Unreliable"/> instead of being forced into one number.
    /// The input must be mono at <see cref="SampleRate"/>; BASS resamples to that rate while it decodes.
    /// </remarks>
    public static class OffsetAnalyzer
    {
        /// <summary>The sample rate the analyzer expects, in hertz.</summary>
        public const int SampleRate = 16000;

        /// <summary>The smallest search radius, in seconds, used when the notes are very dense.</summary>
        private const double MinWindowSeconds = 0.10;

        /// <summary>The largest search radius, in seconds. Beyond this the answer is not a small correction any more.</summary>
        private const double MaxWindowSeconds = 0.2;

        /// <summary>Measures how far a chart's declared offset is from the audio.</summary>
        /// <param name="pcm16kMono">The mono samples at <see cref="SampleRate"/>.</param>
        /// <param name="noteTimesSeconds">
        /// The chart-relative time of every note, as <c>SimaiTimingPoint.Timing</c> reports it;
        /// <c>&amp;first</c> must not be added, the analyzer applies <paramref name="givenOffsetSeconds"/>.
        /// </param>
        /// <param name="givenOffsetSeconds">The offset the chart declares, in seconds.</param>
        /// <param name="options">Overrides for the calibrated defaults; null uses them.</param>
        /// <returns>The comparison.</returns>
        /// <exception cref="ArgumentException">The audio is too short or its sample rate is wrong.</exception>
        public static OffsetAnalysisResult Analyze(
            ReadOnlySpan<float> pcm16kMono,
            ReadOnlySpan<double> noteTimesSeconds,
            double givenOffsetSeconds,
            OffsetAnalysisOptions? options = null)
        {
            options ??= new OffsetAnalysisOptions();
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

            var window = options.SearchWindowMilliseconds is { } requested
                ? requested / 1000.0
                : WindowFromNotes(notes);

            var empty = new OffsetAnalysisResult
            {
                GivenOffsetSeconds = givenOffsetSeconds,
                EstimatedOffsetSeconds = double.NaN,
                DeltaMilliseconds = double.NaN,
                NoteCount = notes.Count,
                SearchWindowMilliseconds = window * 1000.0,
            };
            if (notes.Count < Math.Max(options.MinimumNotes, 8))
            {
                return empty;
            }

            var all = notes.ToArray();
            var scan = Scan(envelope, all, window);
            var delta = scan.Best - options.DetectorBiasMilliseconds / 1000.0;
            var residuals = Residuals(envelope, all, delta);

            var candidates = new List<OffsetCandidate>(scan.Peaks.Count);
            foreach (var peak in scan.Peaks)
            {
                candidates.Add(new OffsetCandidate(
                    (peak.Delta - options.DetectorBiasMilliseconds / 1000.0) * 1000.0,
                    peak.Score / Math.Max(scan.BestScore, 1e-9)));
            }

            return new OffsetAnalysisResult
            {
                GivenOffsetSeconds = givenOffsetSeconds,
                EstimatedOffsetSeconds = givenOffsetSeconds + delta,
                DeltaMilliseconds = delta * 1000.0,
                CombContrast = scan.Contrast,
                NoteScatterMilliseconds = residuals,
                DriftMilliseconds = QuarterDrift(envelope, all, delta, window),
                NoteCount = all.Length,
                SearchWindowMilliseconds = window * 1000.0,
                BeyondWindow = Math.Abs(scan.Best) > 0.9 * window,
                Candidates = candidates,
                HasCompetingCandidate = scan.Competing,
            };
        }

        /// <summary>Half the median distance between consecutive notes, clamped to a usable radius.</summary>
        private static double WindowFromNotes(List<float> notes)
        {
            var gaps = new List<double>(notes.Count);
            for (var i = 1; i < notes.Count; i++)
            {
                var gap = notes[i] - notes[i - 1];
                if (gap > 1e-4)
                {
                    gaps.Add(gap);
                }
            }

            if (gaps.Count == 0)
            {
                return MaxWindowSeconds / 2;
            }

            gaps.Sort();
            var median = gaps[gaps.Count / 2];
            return Math.Clamp(median / 2.0, MinWindowSeconds, MaxWindowSeconds);
        }

        /// <summary>Scores every offset in the radius and returns the best one plus the rivals.</summary>
        private static (double Best, double BestScore, double Contrast, bool Competing,
                        List<(double Delta, double Score)> Peaks)
            Scan(OnsetEnvelope envelope, ReadOnlySpan<float> audioTimes, double window)
        {
            const double step = 0.001;
            var steps = Math.Max(1, (int)Math.Ceiling(window / step));
            var scores = new double[steps * 2 + 1];
            var bestIndex = 0;
            for (var i = -steps; i <= steps; i++)
            {
                var score = ScoreAt(envelope, audioTimes, i * step);
                scores[i + steps] = score;
                if (score > scores[bestIndex])
                {
                    bestIndex = i + steps;
                }
            }

            var bestScore = scores[bestIndex];
            var best = (bestIndex - steps) * step;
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

            var peaks = new List<(double Delta, double Score)>();
            for (var i = 1; i < scores.Length - 1; i++)
            {
                if (scores[i] >= scores[i - 1] && scores[i] >= scores[i + 1] && scores[i] > median)
                {
                    peaks.Add(((i - steps) * step, scores[i]));
                }
            }

            peaks.Sort((a, b) => b.Score.CompareTo(a.Score));
            var competing = peaks.Count > 1 && peaks[1].Score >= 0.95 * bestScore;
            if (peaks.Count > 4)
            {
                peaks.RemoveRange(4, peaks.Count - 4);
            }

            return (best, bestScore, contrast, competing, peaks);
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
        private static double Residuals(OnsetEnvelope envelope, ReadOnlySpan<float> audioTimes, double delta)
        {
            var time = envelope.Time;
            var values = envelope.Full;
            var dt = time[1] - time[0];
            var start = time[0];
            const double window = 0.04;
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
                residuals.Add(time[index] + fraction * dt - center);
            }

            if (residuals.Count == 0)
            {
                return double.NaN;
            }

            var sorted = residuals.ToArray();
            Array.Sort(sorted);
            var median = sorted[sorted.Length / 2];
            for (var i = 0; i < sorted.Length; i++)
            {
                sorted[i] = Math.Abs(sorted[i] - median);
            }

            Array.Sort(sorted);
            return sorted[sorted.Length / 2] * 1.4826 * 1000.0;
        }

        /// <summary>
        /// Measures the offset separately over the four quarters of the chart and returns how far they
        /// disagree. A chart whose notes drift or jump against the audio shows up here.
        /// </summary>
        private static double QuarterDrift(
            OnsetEnvelope envelope,
            ReadOnlySpan<float> audioTimes,
            double delta,
            double window)
        {
            var radius = Math.Min(window, 0.05);
            var quarter = audioTimes.Length / 4;
            if (quarter < 8)
            {
                return double.NaN;
            }

            var min = double.MaxValue;
            var max = double.MinValue;
            for (var i = 0; i < 4; i++)
            {
                var slice = audioTimes.Slice(i * quarter, i == 3 ? audioTimes.Length - 3 * quarter : quarter);
                var scan = Scan(envelope, slice, radius);
                var local = scan.Best - delta;
                min = Math.Min(min, local);
                max = Math.Max(max, local);
            }

            return (max - min) * 1000.0;
        }
    }
}
