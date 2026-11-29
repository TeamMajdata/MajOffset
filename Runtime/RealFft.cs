using System;

namespace MajOffset
{
    /// <summary>
    /// Decodes a stream of 256 real samples into a 129-bin magnitude spectrum using one
    /// 128-point complex FFT (two real samples packed per complex bin) and a split step.
    /// </summary>
    internal sealed class RealFft
    {
        private readonly int _n;
        private readonly int _half;
        private readonly float[] _cosN;
        private readonly float[] _sinN;
        private readonly float[] _twCos;
        private readonly float[] _twSin;
        private readonly int[] _rev;
        private readonly float[] _zr;
        private readonly float[] _zi;
        private readonly float[] _mag;

        /// <summary>Gets the number of bins the magnitude spectrum has, including both ends.</summary>
        public int Bins => _half + 1;

        /// <summary>Creates a transform for windows of <paramref name="n"/> samples.</summary>
        /// <param name="n">The window length in samples; must be a power of two.</param>
        public RealFft(int n)
        {
            if (n < 4 || (n & (n - 1)) != 0)
            {
                throw new ArgumentOutOfRangeException(nameof(n), "The window length must be a power of two of at least 4.");
            }

            _n = n;
            _half = n >> 1;
            _cosN = new float[_half + 1];
            _sinN = new float[_half + 1];
            for (var k = 0; k <= _half; k++)
            {
                var angle = 2.0 * Math.PI * k / n;
                _cosN[k] = (float)Math.Cos(angle);
                _sinN[k] = (float)Math.Sin(angle);
            }

            _twCos = new float[_half / 2];
            _twSin = new float[_half / 2];
            for (var k = 0; k < _half / 2; k++)
            {
                var angle = -2.0 * Math.PI * k / _half;
                _twCos[k] = (float)Math.Cos(angle);
                _twSin[k] = (float)Math.Sin(angle);
            }

            _rev = new int[_half];
            var bits = 0;
            while ((1 << bits) < _half)
            {
                bits++;
            }

            for (var i = 0; i < _half; i++)
            {
                _rev[i] = Reverse(i, bits);
            }

            _zr = new float[_half];
            _zi = new float[_half];
            _mag = new float[_half + 1];
        }

        private static int Reverse(int value, int bits)
        {
            var result = 0;
            for (var i = 0; i < bits; i++)
            {
                result = (result << 1) | (value & 1);
                value >>= 1;
            }

            return result;
        }

        /// <summary>Computes the magnitude spectrum of one windowed frame.</summary>
        /// <param name="windowed">The windowed samples; its length must be the window length.</param>
        /// <returns>The magnitude spectrum, valid until the next call.</returns>
        public ReadOnlySpan<float> Magnitude(ReadOnlySpan<float> windowed)
        {
            if (windowed.Length < _n)
            {
                throw new ArgumentException("The frame is shorter than the window.", nameof(windowed));
            }

            var half = _half;
            unsafe
            {
                fixed (float* zr = _zr)
                fixed (float* zi = _zi)
                fixed (float* mag = _mag)
                fixed (float* cosN = _cosN)
                fixed (float* sinN = _sinN)
                fixed (int* rev = _rev)
                {
                    for (var m = 0; m < half; m++)
                    {
                        zr[m] = windowed[2 * m];
                        zi[m] = windowed[2 * m + 1];
                    }

                    Fft(zr, zi, rev);

                    for (var k = 0; k <= half; k++)
                    {
                        var kk = (half - k) & (half - 1);
                        var ar = zr[k & (half - 1)];
                        var ai = zi[k & (half - 1)];
                        var br = zr[kk];
                        var bi = -zi[kk];
                        var sr = (ar + br) * 0.5f;
                        var si = (ai + bi) * 0.5f;
                        var dr = (ai - bi) * 0.5f;
                        var di = -(ar - br) * 0.5f;
                        var c = cosN[k];
                        var s = sinN[k];
                        var xr = sr + dr * c + di * s;
                        var xi = si - dr * s + di * c;
                        mag[k] = MathF.Sqrt(xr * xr + xi * xi);
                    }
                }
            }

            return _mag;
        }

        private unsafe void Fft(float* zr, float* zi, int* rev)
        {
            var nn = _half;
            for (var i = 0; i < nn; i++)
            {
                var j = rev[i];
                if (j <= i)
                {
                    continue;
                }

                var tr = zr[i];
                zr[i] = zr[j];
                zr[j] = tr;
                var ti = zi[i];
                zi[i] = zi[j];
                zi[j] = ti;
            }

            fixed (float* twc = _twCos)
            fixed (float* tws = _twSin)
            {
                for (var len = 2; len <= nn; len <<= 1)
                {
                    var h = len >> 1;
                    var step = nn / len;
                    for (var i = 0; i < nn; i += len)
                    {
                        for (var j = 0; j < h; j++)
                        {
                            var wr = twc[j * step];
                            var wi = tws[j * step];
                            var a = i + j;
                            var b = a + h;
                            var xr = zr[b] * wr - zi[b] * wi;
                            var xi = zr[b] * wi + zi[b] * wr;
                            var ar = zr[a];
                            var ai = zi[a];
                            zr[b] = ar - xr;
                            zi[b] = ai - xi;
                            zr[a] = ar + xr;
                            zi[a] = ai + xi;
                        }
                    }
                }
            }
        }
    }
}
