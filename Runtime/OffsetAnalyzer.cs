using System;
using System.Buffers;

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
        public OffsetCandidate[] Candidates { get; internal set; } = Array.Empty<OffsetCandidate>();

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
    /// An instance owns its working buffers, so analysing many charts in a row does not allocate after
    /// the first call. <see cref="Analyze"/> uses one instance per thread for callers that do not keep one.
    /// </remarks>
    public sealed class OffsetAnalyzer : IDisposable
    {
        /// <summary>The sample rate the analyzer expects, in hertz.</summary>
        public const int SampleRate = 16000;

        /// <summary>The STFT window length in samples, 16 ms at 16 kHz.</summary>
        private const int WindowLength = 256;

        /// <summary>The hop between frames in samples, 4 ms at 16 kHz.</summary>
        private const int HopLength = 64;

        /// <summary>The smoothing applied to every band, in seconds.</summary>
        private const double SmoothingSeconds = 0.008;

        /// <summary>The width of one folded phase bin, in milliseconds.</summary>
        private const double BinMilliseconds = 2.0;

        /// <summary>The smallest search radius, in seconds, used when the notes are very dense.</summary>
        private const double MinWindowSeconds = 0.10;

        /// <summary>The largest search radius, in seconds.</summary>
        private const double MaxWindowSeconds = 0.20;

        /// <summary>The half width of the window a note is measured in, in seconds.</summary>
        private const double ResidualWindowSeconds = 0.04;

        private const int MaxPeaks = 4;

        private static readonly float[] s_window = CreateWindow();
        private static readonly int s_bins = WindowLength / 2 + 1;
        private static readonly int s_lowFrom;
        private static readonly int s_lowTo;
        private static readonly int s_highFrom;
        private static readonly int s_highTo;

        [ThreadStatic]
        private static OffsetAnalyzer? t_shared;

        static OffsetAnalyzer()
        {
            var frequencies = new float[s_bins];
            for (var k = 0; k < s_bins; k++)
            {
                frequencies[k] = (float)(k * SampleRate / (double)WindowLength);
            }

            (s_lowFrom, s_lowTo) = Band(frequencies, 30f, 160f);
            (s_highFrom, s_highTo) = Band(frequencies, 2000f, 8000f);
        }

        private static float[] CreateWindow()
        {
            var window = new float[WindowLength];
            for (var i = 0; i < WindowLength; i++)
            {
                window[i] = 0.5f * (1f - MathF.Cos(2f * MathF.PI * i / (WindowLength - 1)));
            }

            return window;
        }

        private static (int From, int To) Band(float[] frequencies, float from, float to)
        {
            var start = 0;
            while (start < frequencies.Length && frequencies[start] < from)
            {
                start++;
            }

            var end = frequencies.Length - 1;
            while (end >= 0 && frequencies[end] > to)
            {
                end--;
            }

            return (Math.Max(start, 0), Math.Max(end, start));
        }

        private readonly RealFft _fft = new(WindowLength);
        private readonly float[] _frame = new float[WindowLength];
        private readonly float[] _previousMagnitude = new float[s_bins];
        private readonly double[] _peakDelta = new double[MaxPeaks];
        private readonly double[] _peakScore = new double[MaxPeaks];

        private float[] _time = Array.Empty<float>();
        private float[] _full = Array.Empty<float>();
        private float[] _low = Array.Empty<float>();
        private float[] _high = Array.Empty<float>();
        private int _frameCount;
        private float[] _notes = Array.Empty<float>();
        private double[] _scores = Array.Empty<double>();
        private double[] _sorted = Array.Empty<double>();
        private double[] _residuals = Array.Empty<double>();
        private double[] _residualSorted = Array.Empty<double>();
        private float[] _smoothScratch = Array.Empty<float>();
        private int _peakCount;
        private bool _disposed;

        /// <summary>Creates an analyzer with its own reusable working buffers.</summary>
        public OffsetAnalyzer()
        {
        }

        /// <summary>
        /// Measures with a shared analyzer of the calling thread. Callers that measure repeatedly
        /// should keep an <see cref="OffsetAnalyzer"/> of their own and call <see cref="Analyze"/> on it.
        /// </summary>
        /// <param name="pcm16kMono">The mono samples at <see cref="SampleRate"/>.</param>
        /// <param name="noteTimesSeconds">The chart-relative note times.</param>
        /// <param name="givenOffsetSeconds">The offset the chart declares, in seconds.</param>
        /// <param name="options">Overrides for the calibrated defaults; null uses them.</param>
        /// <returns>The comparison.</returns>
        public static OffsetAnalysisResult Analyze(
            ReadOnlySpan<float> pcm16kMono,
            ReadOnlySpan<double> noteTimesSeconds,
            double givenOffsetSeconds,
            OffsetAnalysisOptions? options = null)
        {
            var analyzer = t_shared ??= new OffsetAnalyzer();
            return analyzer.Measure(pcm16kMono, noteTimesSeconds, givenOffsetSeconds, options);
        }

        /// <summary>Measures how far a chart's declared offset is from the audio.</summary>
        /// <param name="pcm16kMono">The mono samples at <see cref="SampleRate"/>.</param>
        /// <param name="noteTimesSeconds">
        /// The chart-relative time of every note, as <c>SimaiTimingPoint.Timing</c> reports it;
        /// <c>&amp;first</c> must not be added, the analyzer applies <paramref name="givenOffsetSeconds"/>.
        /// </param>
        /// <param name="givenOffsetSeconds">The offset the chart declares, in seconds.</param>
        /// <param name="options">Overrides for the calibrated defaults; null uses them.</param>
        /// <returns>The comparison.</returns>
        /// <exception cref="ArgumentException">The audio is too short.</exception>
        /// <exception cref="ObjectDisposedException">This analyzer has been disposed.</exception>
        public OffsetAnalysisResult Measure(
            ReadOnlySpan<float> pcm16kMono,
            ReadOnlySpan<double> noteTimesSeconds,
            double givenOffsetSeconds,
            OffsetAnalysisOptions? options = null)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(OffsetAnalyzer));
            }

            options ??= new OffsetAnalysisOptions();
            BuildEnvelope(pcm16kMono);
            var end = _time[_frameCount - 1];

            var noteCount = 0;
            EnsureNotes(noteTimesSeconds.Length);
            foreach (var chartTime in noteTimesSeconds)
            {
                var audioTime = givenOffsetSeconds + chartTime;
                if (audioTime >= 0 && audioTime <= end)
                {
                    _notes[noteCount++] = (float)audioTime;
                }
            }

            var window = options.SearchWindowMilliseconds is { } requested
                ? requested / 1000.0
                : WindowFromNotes(_notes, noteCount);

            var result = new OffsetAnalysisResult
            {
                GivenOffsetSeconds = givenOffsetSeconds,
                EstimatedOffsetSeconds = double.NaN,
                DeltaMilliseconds = double.NaN,
                NoteCount = noteCount,
                SearchWindowMilliseconds = window * 1000.0,
            };
            if (noteCount < Math.Max(options.MinimumNotes, 8))
            {
                return result;
            }

            var notes = new ReadOnlySpan<float>(_notes, 0, noteCount);
            Scan(notes, window, 0.0, out var best, out var bestScore, out var contrast, out var competing);
            var delta = best;

            var candidates = new OffsetCandidate[_peakCount];
            for (var i = 0; i < _peakCount; i++)
            {
                candidates[i] = new OffsetCandidate(
                    (_peakDelta[i] - options.DetectorBiasMilliseconds / 1000.0) * 1000.0,
                    _peakScore[i] / Math.Max(bestScore, 1e-9));
            }

            var scatter = Residuals(notes, delta);
            var drift = QuarterDrift(notes, delta, window);

            result.EstimatedOffsetSeconds = givenOffsetSeconds + delta;
            result.DeltaMilliseconds = delta * 1000.0;
            result.CombContrast = contrast;
            result.NoteScatterMilliseconds = scatter;
            result.DriftMilliseconds = drift;
            result.BeyondWindow = Math.Abs(best) > 0.9 * window;
            result.Candidates = candidates;
            result.HasCompetingCandidate = competing;
            return result;
        }

        /// <summary>Releases the working buffers; the instance cannot be used afterwards.</summary>
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _time = _full = _low = _high = Array.Empty<float>();
            _notes = Array.Empty<float>();
            _scores = _sorted = Array.Empty<double>();
            _residuals = _residualSorted = Array.Empty<double>();
            _smoothScratch = Array.Empty<float>();
        }

        private void EnsureNotes(int count)
        {
            if (_notes.Length < count)
            {
                _notes = new float[Math.Max(count, _notes.Length * 2)];
            }
        }

        private static double WindowFromNotes(ReadOnlySpan<float> notes, int count)
        {
            if (count < 2)
            {
                return MaxWindowSeconds / 2;
            }

            // The median gap is estimated from a fixed-size sample of the gaps, so no buffer grows with the chart.
            const int MaxSamples = 512;
            var stride = Math.Max(1, count / MaxSamples);
            Span<float> gaps = stackalloc float[MaxSamples];
            var gapCount = 0;
            for (var i = stride; i < count && gapCount < MaxSamples; i += stride)
            {
                var gap = notes[i] - notes[i - stride];
                if (gap > 1e-6f)
                {
                    gaps[gapCount++] = gap / stride;
                }
            }

            if (gapCount == 0)
            {
                return MaxWindowSeconds / 2;
            }

            // Insertion sort: at most 512 gaps, and no allocation.
            for (var i = 1; i < gapCount; i++)
            {
                var value = gaps[i];
                var j = i - 1;
                while (j >= 0 && gaps[j] > value)
                {
                    gaps[j + 1] = gaps[j];
                    j--;
                }

                gaps[j + 1] = value;
            }

            return Math.Clamp(gaps[gapCount / 2] / 2.0, MinWindowSeconds, MaxWindowSeconds);
        }

        private void BuildEnvelope(ReadOnlySpan<float> pcm)
        {
            if (pcm.Length < WindowLength * 2)
            {
                throw new ArgumentException("The track is too short to analyze.", nameof(pcm));
            }

            var frameCount = 1 + (pcm.Length - WindowLength) / HopLength;
            if (_time.Length < frameCount)
            {
                var capacity = Math.Max(frameCount, _time.Length * 2);
                _time = new float[capacity];
                _full = new float[capacity];
                _low = new float[capacity];
                _high = new float[capacity];
            }

            _frameCount = frameCount;
            Array.Clear(_previousMagnitude, 0, _previousMagnitude.Length);

            for (var f = 0; f < frameCount; f++)
            {
                var offset = f * HopLength;
                for (var i = 0; i < WindowLength; i++)
                {
                    _frame[i] = pcm[offset + i] * s_window[i];
                }

                var magnitude = _fft.Magnitude(_frame);
                if (f > 0)
                {
                    var full = 0f;
                    var low = 0f;
                    var high = 0f;
                    for (var k = 0; k < s_bins; k++)
                    {
                        var change = magnitude[k] - _previousMagnitude[k];
                        if (change <= 0f)
                        {
                            continue;
                        }

                        full += change;
                        if (k >= s_lowFrom && k <= s_lowTo)
                        {
                            low += change;
                        }
                        else if (k >= s_highFrom && k <= s_highTo)
                        {
                            high += change;
                        }
                    }

                    _full[f] = full;
                    _low[f] = low;
                    _high[f] = high;
                }

                magnitude.CopyTo(_previousMagnitude);
                _time[f] = (f * HopLength + WindowLength / 2) / (float)SampleRate;
            }

            Smooth(_full, frameCount);
            Smooth(_low, frameCount);
            Smooth(_high, frameCount);
        }

        /// <summary>Gaussian smoothing in place over the first <paramref name="count"/> frames.</summary>
        private void Smooth(float[] values, int count)
        {
            var dt = HopLength / (float)SampleRate;
            var radius = Math.Max(1, (int)MathF.Round(3f * (float)SmoothingSeconds / dt));
            var inverse = 1f / (float)(SmoothingSeconds * SmoothingSeconds);
            var weightSum = 0f;
            Span<float> weights = stackalloc float[2 * radius + 1];
            for (var i = -radius; i <= radius; i++)
            {
                var x = i * dt;
                var w = MathF.Exp(-0.5f * x * x * inverse);
                weights[i + radius] = w;
                weightSum += w;
            }

            if (_smoothScratch.Length < count)
            {
                _smoothScratch = new float[Math.Max(count, _smoothScratch.Length * 2)];
            }

            var source = _smoothScratch;
            Array.Copy(values, source, count);
            for (var i = 0; i < count; i++)
            {
                var sum = 0f;
                for (var j = -radius; j <= radius; j++)
                {
                    var index = i + j;
                    if ((uint)index < (uint)count)
                    {
                        sum += source[index] * weights[j + radius];
                    }
                }

                values[i] = sum / weightSum;
            }
        }

        /// <summary>
        /// Scores every offset in the radius around <paramref name="center"/> and keeps the best one
        /// plus the rivals. Results go to <see cref="_peakDelta"/> and <see cref="_peakScore"/>.
        /// </summary>
        private void Scan(
            ReadOnlySpan<float> notes,
            double radius,
            double center,
            out double best,
            out double bestScore,
            out double contrast,
            out bool competing)
        {
            const double step = 0.001;
            var steps = Math.Max(1, (int)Math.Ceiling(radius / step));
            var length = steps * 2 + 1;
            if (_scores.Length < length)
            {
                _scores = new double[length];
                _sorted = new double[length];
            }

            var scores = _scores;
            var bestIndex = 0;
            for (var i = -steps; i <= steps; i++)
            {
                var score = ScoreAt(notes, center + i * step);
                scores[i + steps] = score;
                if (score > scores[bestIndex])
                {
                    bestIndex = i + steps;
                }
            }

            bestScore = scores[bestIndex];
            best = center + (bestIndex - steps) * step;
            if (bestIndex > 0 && bestIndex < length - 1)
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

            Array.Copy(scores, _sorted, length);
            Array.Sort(_sorted, 0, length);
            var median = _sorted[length / 2];
            contrast = bestScore / Math.Max(median, 1e-9);

            _peakCount = 0;
            for (var i = 1; i < length - 1 && _peakCount < MaxPeaks; i++)
            {
                if (scores[i] < scores[i - 1] || scores[i] < scores[i + 1] || scores[i] <= median)
                {
                    continue;
                }

                InsertPeak(center + (i - steps) * step, scores[i]);
            }

            competing = _peakCount > 1 && _peakScore[1] >= 0.95 * bestScore;
        }

        private void InsertPeak(double delta, double score)
        {
            var position = _peakCount;
            while (position > 0 && _peakScore[position - 1] < score)
            {
                position--;
            }

            if (position >= MaxPeaks)
            {
                return;
            }

            var last = Math.Min(_peakCount, MaxPeaks - 1);
            for (var i = last; i > position; i--)
            {
                _peakScore[i] = _peakScore[i - 1];
                _peakDelta[i] = _peakDelta[i - 1];
            }

            _peakScore[position] = score;
            _peakDelta[position] = delta;
            if (_peakCount < MaxPeaks)
            {
                _peakCount++;
            }
        }

        private double ScoreAt(ReadOnlySpan<float> notes, double delta)
        {
            var dt = HopLength / (float)SampleRate;
            var start = _time[0];
            var values = _full;
            var total = 0.0;
            var counted = 0;
            foreach (var note in notes)
            {
                var x = (note + delta - start) / dt;
                var index = (int)x;
                if (index < 0 || index + 1 >= _frameCount)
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
        private double Residuals(ReadOnlySpan<float> notes, double delta)
        {
            var dt = HopLength / (float)SampleRate;
            var start = _time[0];
            var values = _full;
            if (_residuals.Length < notes.Length)
            {
                _residuals = new double[notes.Length];
                _residualSorted = new double[notes.Length];
            }

            var count = 0;
            foreach (var note in notes)
            {
                var center = note + delta;
                var from = (int)((center - ResidualWindowSeconds - start) / dt);
                var to = (int)((center + ResidualWindowSeconds - start) / dt);
                if (from < 1 || to >= _frameCount - 1)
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
                _residuals[count++] = _time[index] + fraction * dt - center;
            }

            if (count == 0)
            {
                return double.NaN;
            }

            Array.Copy(_residuals, _residualSorted, count);
            Array.Sort(_residualSorted, 0, count);
            var median = _residualSorted[count / 2];
            for (var i = 0; i < count; i++)
            {
                _residualSorted[i] = Math.Abs(_residuals[i] - median);
            }

            Array.Sort(_residualSorted, 0, count);
            return _residualSorted[count / 2] * 1.4826 * 1000.0;
        }

        /// <summary>
        /// Measures the offset separately over the four quarters of the chart and returns how far they
        /// disagree. A chart whose notes drift or jump against the audio shows up here.
        /// </summary>
        private double QuarterDrift(ReadOnlySpan<float> notes, double delta, double window)
        {
            var radius = Math.Min(window, 0.05);
            var quarter = notes.Length / 4;
            if (quarter < 8)
            {
                return double.NaN;
            }

            var min = double.MaxValue;
            var max = double.MinValue;
            for (var i = 0; i < 4; i++)
            {
                var start = i * quarter;
                var length = i == 3 ? notes.Length - 3 * quarter : quarter;
                Scan(notes.Slice(start, length), radius, 0.0, out var local, out _, out _, out _);
                min = Math.Min(min, local - delta);
                max = Math.Max(max, local - delta);
            }

            return (max - min) * 1000.0;
        }
    }
}
