using System;
using System.Collections.Generic;

namespace MajOffset
{
    /// <summary>
    /// One candidate phase of the beat grid, expressed as the deviation from the offset the
    /// chart declares so it can be compared directly with the chart.
    /// </summary>
    public readonly struct OffsetCandidate
    {
        /// <summary>Creates a candidate.</summary>
        /// <param name="deltaMilliseconds">The deviation from the given offset, in milliseconds.</param>
        /// <param name="relativeHeight">The height of the profile peak relative to the tallest one, from 0 to 1.</param>
        public OffsetCandidate(double deltaMilliseconds, double relativeHeight)
        {
            DeltaMilliseconds = deltaMilliseconds;
            RelativeHeight = relativeHeight;
        }

        /// <summary>Gets the deviation from the given offset, in milliseconds, folded into ±P/2.</summary>
        public double DeltaMilliseconds { get; }

        /// <summary>Gets the height of the profile peak relative to the tallest one, from 0 to 1.</summary>
        public double RelativeHeight { get; }
    }

    /// <summary>Folds the envelope into one period and estimates the phase of a fixed beat grid.</summary>
    internal static class PhaseEstimator
    {
        /// <summary>The width of one phase bin of the folded profile, in milliseconds.</summary>
        public const double BinMilliseconds = 2.0;

        /// <summary>Wraps a value into the half-open interval centered on zero.</summary>
        /// <param name="value">The value to wrap.</param>
        /// <param name="period">The period to wrap by.</param>
        /// <returns>The value in [-period/2, period/2).</returns>
        public static double Wrap(double value, double period)
        {
            var wrapped = (value + period / 2) % period;
            if (wrapped < 0)
            {
                wrapped += period;
            }

            return wrapped - period / 2;
        }

        /// <summary>Folds an envelope into one beat and averages, giving a score for every phase.</summary>
        /// <param name="time">The time of each frame in seconds.</param>
        /// <param name="values">The onset strength of each frame.</param>
        /// <param name="period">The beat period in seconds.</param>
        /// <returns>The profile and its bin count.</returns>
        public static (float[] Profile, int Bins) Fold(ReadOnlySpan<float> time, ReadOnlySpan<float> values, double period)
        {
            var bins = (int)Math.Round(period / (BinMilliseconds / 1000.0));
            var sums = new double[bins];
            var counts = new int[bins];
            for (var i = 0; i < time.Length; i++)
            {
                var phase = time[i] % period / period;
                var bin = Math.Min((int)(phase * bins), bins - 1);
                var value = values[i] > 0f ? values[i] : 0f;
                sums[bin] += value;
                counts[bin]++;
            }

            var profile = new float[bins];
            for (var bin = 0; bin < bins; bin++)
            {
                profile[bin] = (float)(sums[bin] / Math.Max(counts[bin], 1));
            }

            var kernel = new float[7];
            var kernelSum = 0f;
            for (var i = 0; i < 7; i++)
            {
                var x = i - 3;
                kernel[i] = MathF.Exp(-0.5f * x * x);
                kernelSum += kernel[i];
            }

            for (var i = 0; i < 7; i++)
            {
                kernel[i] /= kernelSum;
            }

            var smoothed = new float[bins];
            for (var bin = 0; bin < bins; bin++)
            {
                var sum = 0f;
                for (var j = 0; j < 7; j++)
                {
                    sum += profile[(bin + j - 3 + bins * 2) % bins] * kernel[j];
                }

                smoothed[bin] = sum;
            }

            return (smoothed, bins);
        }

        /// <summary>Finds the phase of the tallest profile peak, interpolated between bins.</summary>
        /// <param name="profile">The folded profile.</param>
        /// <param name="period">The beat period in seconds.</param>
        /// <returns>The phase in seconds, from zero to one period.</returns>
        public static double ProfilePeak(float[] profile, double period)
        {
            var bins = profile.Length;
            var peak = 0;
            for (var i = 1; i < bins; i++)
            {
                if (profile[i] > profile[peak])
                {
                    peak = i;
                }
            }

            var y0 = profile[(peak - 1 + bins) % bins];
            var y1 = profile[peak];
            var y2 = profile[(peak + 1) % bins];
            var denominator = y0 - 2f * y1 + y2;
            var fraction = Math.Abs(denominator) > 1e-12f ? 0.5 * (y0 - y2) / denominator : 0.0;
            fraction = Math.Clamp(fraction, -0.5, 0.5);
            return (peak + fraction) % bins * period / bins;
        }

        /// <summary>Lists the tallest distinct profile peaks, sorted by height.</summary>
        /// <param name="profile">The folded profile.</param>
        /// <param name="period">The beat period in seconds.</param>
        /// <param name="top">The maximum number of peaks to return.</param>
        /// <param name="separation">The minimum distance between peaks, as a fraction of the period.</param>
        /// <returns>The peaks, with heights relative to the tallest one.</returns>
        public static List<(double Phase, double Relative)> Candidates(
            float[] profile,
            double period,
            int top = 3,
            double separation = 0.18)
        {
            var bins = profile.Length;
            var order = new int[bins];
            for (var i = 0; i < bins; i++)
            {
                order[i] = i;
            }

            Array.Sort(order, (a, b) => profile[b].CompareTo(profile[a]));
            var tallest = profile[order[0]];
            var picked = new List<(double Phase, double Relative)>(top);
            foreach (var bin in order)
            {
                var phase = bin * period / bins;
                var tooClose = false;
                foreach (var candidate in picked)
                {
                    var distance = Math.Abs(phase - candidate.Phase);
                    if (Math.Min(distance, period - distance) <= separation * period)
                    {
                        tooClose = true;
                        break;
                    }
                }

                if (tooClose)
                {
                    continue;
                }

                picked.Add((phase, profile[bin] / tallest));
                if (picked.Count >= top)
                {
                    break;
                }
            }

            return picked;
        }

        /// <summary>
        /// Refines the phase by locating the strongest envelope peak near every beat and taking the
        /// weighted circular mean of the deviations.
        /// </summary>
        /// <param name="time">The time of each frame in seconds.</param>
        /// <param name="values">The onset strength of each frame.</param>
        /// <param name="period">The beat period in seconds.</param>
        /// <param name="phase">The phase to start from, in seconds.</param>
        /// <param name="windowFraction">The search half width around every beat, as a fraction of the period.</param>
        /// <param name="iterations">The number of refine passes.</param>
        /// <returns>The refined phase and coherence, or null when no beat qualified.</returns>
        public static (double Phase, double Coherence, int Beats)? Refine(
            ReadOnlySpan<float> time,
            ReadOnlySpan<float> values,
            double period,
            double phase,
            double windowFraction = 0.10,
            int iterations = 2)
        {
            var dt = time[1] - time[0];
            var start = (double)time[0];
            var end = (double)time[^1];
            var gate = 0.10f * Percentile(values, 99);
            var current = phase;
            double[]? residuals = null;
            float[]? weights = null;

            for (var iteration = 0; iteration < iterations; iteration++)
            {
                var firstBeat = (int)Math.Ceiling((start + windowFraction * period - current) / period);
                var lastBeat = (int)Math.Floor((end - windowFraction * period - current) / period);
                var localResiduals = new List<double>(Math.Max(lastBeat - firstBeat + 2, 0));
                var localWeights = new List<float>(localResiduals.Capacity);

                for (var beat = firstBeat; beat <= lastBeat; beat++)
                {
                    var beatTime = current + beat * period;
                    var from = (int)((beatTime - windowFraction * period - start) / dt);
                    var to = (int)((beatTime + windowFraction * period - start) / dt);
                    if (from < 1 || to >= values.Length - 1)
                    {
                        continue;
                    }

                    var index = from;
                    var magnitude = values[from];
                    for (var i = from + 1; i < to; i++)
                    {
                        if (values[i] > magnitude)
                        {
                            magnitude = values[i];
                            index = i;
                        }
                    }

                    if (magnitude <= gate)
                    {
                        continue;
                    }

                    var y0 = values[index - 1];
                    var y1 = values[index];
                    var y2 = values[index + 1];
                    var denominator = y0 - 2f * y1 + y2;
                    var fraction = Math.Abs(denominator) > 1e-12f ? 0.5 * (y0 - y2) / denominator : 0.0;
                    fraction = Math.Clamp(fraction, -0.5, 0.5);
                    localResiduals.Add(Wrap(time[index] + fraction * dt - beatTime, period));
                    localWeights.Add(magnitude);
                }

                if (localResiduals.Count == 0)
                {
                    return null;
                }

                var threshold = 0.15f * Percentile(localWeights.ToArray(), 95);
                var sin = 0.0;
                var cos = 0.0;
                var keptResiduals = new List<double>(localResiduals.Count);
                var keptWeights = new List<float>(localResiduals.Count);
                for (var i = 0; i < localResiduals.Count; i++)
                {
                    if (localWeights[i] < threshold)
                    {
                        continue;
                    }

                    var angle = 2 * Math.PI * localResiduals[i] / period;
                    sin += localWeights[i] * Math.Sin(angle);
                    cos += localWeights[i] * Math.Cos(angle);
                    keptResiduals.Add(localResiduals[i]);
                    keptWeights.Add(localWeights[i]);
                }

                if (keptResiduals.Count == 0)
                {
                    return null;
                }

                current += Math.Atan2(sin, cos) / (2 * Math.PI) * period;
                residuals = keptResiduals.ToArray();
                weights = keptWeights.ToArray();
            }

            if (residuals is null || weights is null || residuals.Length == 0)
            {
                return null;
            }

            var x = 0.0;
            var y = 0.0;
            var total = 0.0;
            for (var i = 0; i < residuals.Length; i++)
            {
                var angle = 2 * Math.PI * residuals[i] / period;
                x += weights[i] * Math.Cos(angle);
                y += weights[i] * Math.Sin(angle);
                total += weights[i];
            }

            var coherence = Math.Sqrt(x * x + y * y) / total;
            return (current, coherence, residuals.Length);
        }

        /// <summary>Computes a percentile with linear interpolation between the two nearest values.</summary>
        /// <param name="values">The values; they are copied, not reordered in place.</param>
        /// <param name="percentile">The percentile to compute, from 0 to 100.</param>
        /// <returns>The percentile value, or zero when there are no values.</returns>
        public static float Percentile(ReadOnlySpan<float> values, double percentile)
        {
            if (values.Length == 0)
            {
                return 0f;
            }

            var sorted = values.ToArray();
            Array.Sort(sorted);
            var position = percentile / 100.0 * (sorted.Length - 1);
            var index = (int)Math.Floor(position);
            var fraction = position - index;
            if (index + 1 < sorted.Length)
            {
                return (float)(sorted[index] * (1 - fraction) + sorted[index + 1] * fraction);
            }

            return sorted[index];
        }
    }
}
