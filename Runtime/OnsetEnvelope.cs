using System;

namespace MajOffset
{
    /// <summary>
    /// Onset strength over time, split into a full band and the two bands that tell a kick
    /// from a snare or hi-hat. All arrays are indexed by frame.
    /// </summary>
    public sealed class OnsetEnvelope
    {
        /// <summary>Gets the time of each frame, in seconds from the start of the track.</summary>
        public float[] Time { get; internal set; } = Array.Empty<float>();

        /// <summary>Gets the full-band onset strength, smoothed for scoring.</summary>
        public float[] Full { get; internal set; } = Array.Empty<float>();

        /// <summary>Gets the 30–160 Hz onset strength, which mostly follows the kick.</summary>
        public float[] Low { get; internal set; } = Array.Empty<float>();

        /// <summary>Gets the 2–8 kHz onset strength, which mostly follows snares, claps and hats.</summary>
        public float[] High { get; internal set; } = Array.Empty<float>();
    }

    /// <summary>Turns PCM into onset strength with the parameters the analyzer is calibrated for.</summary>
    public static class OnsetEnvelopeBuilder
    {
        /// <summary>The window length of the STFT in samples (16 ms at 16 kHz).</summary>
        public const int WindowLength = 256;

        /// <summary>The hop between frames in samples (4 ms at 16 kHz).</summary>
        public const int HopLength = 64;

        /// <summary>The smoothing applied to every band, in seconds.</summary>
        public const float SmoothingSeconds = 0.008f;

        /// <summary>Builds the onset envelope of a whole track.</summary>
        /// <param name="pcm">The mono samples at <paramref name="sampleRate"/>.</param>
        /// <param name="sampleRate">The sample rate of <paramref name="pcm"/>; must be 16000.</param>
        /// <returns>The onset envelope.</returns>
        /// <exception cref="ArgumentException">The sample rate is not 16000 or the input is too short.</exception>
        public static OnsetEnvelope Build(ReadOnlySpan<float> pcm, int sampleRate)
        {
            if (sampleRate != OffsetAnalyzer.SampleRate)
            {
                throw new ArgumentException(
                    $"The sample rate must be {OffsetAnalyzer.SampleRate} Hz; resample the track before calling this method.",
                    nameof(sampleRate));
            }

            if (pcm.Length < WindowLength * 2)
            {
                throw new ArgumentException("The track is too short to analyze.", nameof(pcm));
            }

            var frameCount = 1 + (pcm.Length - WindowLength) / HopLength;
            var window = new float[WindowLength];
            for (var i = 0; i < WindowLength; i++)
            {
                window[i] = 0.5f * (1f - MathF.Cos(2f * MathF.PI * i / (WindowLength - 1)));
            }

            var bins = WindowLength / 2 + 1;
            var frequencies = new float[bins];
            for (var k = 0; k < bins; k++)
            {
                frequencies[k] = (float)(k * sampleRate / (double)WindowLength);
            }

            var (lowFrom, lowTo) = Band(frequencies, 30f, 160f);
            var (highFrom, highTo) = Band(frequencies, 2000f, 8000f);

            var full = new float[frameCount];
            var low = new float[frameCount];
            var high = new float[frameCount];
            var previous = new float[bins];
            var frame = new float[WindowLength];
            var fft = new RealFft(WindowLength);

            for (var f = 0; f < frameCount; f++)
            {
                var offset = f * HopLength;
                for (var i = 0; i < WindowLength; i++)
                {
                    frame[i] = pcm[offset + i] * window[i];
                }

                var magnitude = fft.Magnitude(frame);
                if (f > 0)
                {
                    var fullSum = 0f;
                    var lowSum = 0f;
                    var highSum = 0f;
                    for (var k = 0; k < bins; k++)
                    {
                        var delta = magnitude[k] - previous[k];
                        if (delta <= 0f)
                        {
                            continue;
                        }

                        fullSum += delta;
                        if (k >= lowFrom && k <= lowTo)
                        {
                            lowSum += delta;
                        }
                        else if (k >= highFrom && k <= highTo)
                        {
                            highSum += delta;
                        }
                    }

                    full[f] = fullSum;
                    low[f] = lowSum;
                    high[f] = highSum;
                }

                magnitude.CopyTo(previous);
            }

            var time = new float[frameCount];
            for (var f = 0; f < frameCount; f++)
            {
                time[f] = (f * HopLength + WindowLength / 2) / (float)sampleRate;
            }

            var dt = HopLength / (float)sampleRate;
            return new OnsetEnvelope
            {
                Time = time,
                Full = Smooth(full, SmoothingSeconds, dt),
                Low = Smooth(low, SmoothingSeconds, dt),
                High = Smooth(high, SmoothingSeconds, dt),
            };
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

        private static float[] Smooth(float[] values, float sigmaSeconds, float dt)
        {
            var radius = Math.Max(1, (int)MathF.Round(3f * sigmaSeconds / dt));
            var length = 2 * radius + 1;
            var kernel = new float[length];
            var total = 0f;
            for (var i = 0; i < length; i++)
            {
                var x = (i - radius) * dt;
                kernel[i] = MathF.Exp(-0.5f * (x / sigmaSeconds) * (x / sigmaSeconds));
                total += kernel[i];
            }

            for (var i = 0; i < length; i++)
            {
                kernel[i] /= total;
            }

            var result = new float[values.Length];
            for (var i = 0; i < values.Length; i++)
            {
                var sum = 0f;
                for (var j = -radius; j <= radius; j++)
                {
                    var index = i + j;
                    if ((uint)index < (uint)values.Length)
                    {
                        sum += values[index] * kernel[j + radius];
                    }
                }

                result[i] = sum;
            }

            return result;
        }
    }
}
