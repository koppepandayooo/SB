using NAudio.Dsp;
using NAudio.Wave;
using SB.Utils;
using System;

namespace SB.SoundPlayer
{
    /// <summary>
    /// Applies one of the <see cref="SoundEffect"/>s to a float stream. Cathedral keeps playing a tail after the
    /// sound itself has ended. Reverse is done by <see cref="ReverseSampleProvider"/> instead.
    /// </summary>
    public class EffectSampleProvider : ISampleProvider
    {
        // Schroeder reverb: parallel combs, then allpasses
        private static readonly float[] ReverbCombSeconds = { 0.0297f, 0.0371f, 0.0411f, 0.0437f };
        private const float ReverbCombFeedback = 0.86f;
        private static readonly float[] ReverbAllpassSeconds = { 0.005f, 0.0017f };
        private const float ReverbAllpassGain = 0.7f;
        private const float ReverbTailSeconds = 4f;

        private readonly ISampleProvider _source;
        private readonly SoundEffect _effect;
        private readonly int _channels;
        private readonly int _sampleRate;

        private readonly BiQuadFilter[][] _filters;

        // Short delay line read at a moving position, for the wobbly effects (per channel)
        private readonly float[][] _wobble;
        private int _wobblePos;

        private readonly float[][][] _combs;
        private readonly int[][] _combPos;
        private readonly float[][][] _allpasses;
        private readonly int[][] _allpassPos;

        // Retro 8-bit: the held sample of each channel
        private readonly float[] _held;

        private long _frame;
        private bool _sourceEnded;
        private long _tailLeft;

        public WaveFormat WaveFormat { get { return _source.WaveFormat; } }

        public EffectSampleProvider(ISampleProvider source, SoundEffect effect)
        {
            _source = source;
            _effect = effect;
            _channels = source.WaveFormat.Channels;
            _sampleRate = source.WaveFormat.SampleRate;

            _filters = new BiQuadFilter[_channels][];
            for (int ch = 0; ch < _channels; ch++)
                _filters[ch] = CreateFilters(effect, _sampleRate);

            _wobble = new float[_channels][];
            for (int ch = 0; ch < _channels; ch++)
                _wobble[ch] = new float[(int)(0.05f * _sampleRate)];

            if (effect == SoundEffect.Cathedral)
            {
                _combs = new float[_channels][][];
                _combPos = new int[_channels][];
                _allpasses = new float[_channels][][];
                _allpassPos = new int[_channels][];
                for (int ch = 0; ch < _channels; ch++)
                {
                    // A slightly different length per channel makes the reverb wide
                    int spread = ch * 23;
                    _combs[ch] = Array.ConvertAll(ReverbCombSeconds, s => new float[(int)(s * _sampleRate) + spread]);
                    _combPos[ch] = new int[ReverbCombSeconds.Length];
                    _allpasses[ch] = Array.ConvertAll(ReverbAllpassSeconds, s => new float[(int)(s * _sampleRate) + spread]);
                    _allpassPos[ch] = new int[ReverbAllpassSeconds.Length];
                }
                _tailLeft = (long)(ReverbTailSeconds * _sampleRate) * _channels;
            }

            _held = new float[_channels];
        }

        private static BiQuadFilter[] CreateFilters(SoundEffect effect, int sampleRate)
        {
            switch (effect)
            {
                case SoundEffect.Radio:
                    return new[] { BiQuadFilter.HighPassFilter(sampleRate, 400, 0.7f), BiQuadFilter.LowPassFilter(sampleRate, 3000, 0.7f) };
                case SoundEffect.Underwater:
                    return new[] { BiQuadFilter.LowPassFilter(sampleRate, 450, 0.9f), BiQuadFilter.LowPassFilter(sampleRate, 450, 0.9f) };
                case SoundEffect.Retro8bit:
                    return new[] { BiQuadFilter.HighPassFilter(sampleRate, 150, 0.7f) };
                default:
                    return new BiQuadFilter[0];
            }
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int read = 0;
            if (!_sourceEnded)
            {
                read = _source.Read(buffer, offset, count);
                if (read < count) _sourceEnded = true;
            }

            // After the end, the reverb still has something to say: feed silence through it for a while
            if (_sourceEnded && _tailLeft > 0 && read < count)
            {
                int extra = (int)Math.Min(count - read, _tailLeft);
                extra -= extra % _channels;
                Array.Clear(buffer, offset + read, extra);
                _tailLeft -= extra;
                read += extra;
            }

            for (int i = 0; i < read; i += _channels)
            {
                for (int ch = 0; ch < _channels; ch++)
                {
                    int n = offset + i + ch;
                    buffer[n] = Process(buffer[n], ch);
                }
                _wobblePos = (_wobblePos + 1) % _wobble[0].Length;
                _frame++;
            }
            return read;
        }

        private float Process(float x, int ch)
        {
            foreach (BiQuadFilter filter in _filters[ch])
                x = filter.Transform(x);

            double t = (double)_frame / _sampleRate;

            switch (_effect)
            {
                case SoundEffect.Radio:
                    return SoftClip(x * 3f) * 0.7f;
                case SoundEffect.Alien:
                {
                    // Fast vibrato plus a high ring modulation mixed in
                    float wob = Wobble(x, ch, 0.004, 0.0015, 7.0, t);
                    float ring = wob * (float)Math.Sin(2 * Math.PI * 380 * t);
                    return SoftClip(0.55f * wob + 0.8f * ring);
                }
                case SoundEffect.Underwater:
                    // Slow, deep pitch wobble behind the low-pass filter
                    return SoftClip(Wobble(x, ch, 0.012, 0.006, 1.3, t) * 1.4f);
                case SoundEffect.Cathedral:
                    return SoftClip(0.7f * x + 0.5f * Reverb(x, ch));
                case SoundEffect.Retro8bit:
                {
                    // Fewer samples per second and only a few loudness steps, like an old game console
                    if (_frame % 6 == 0) _held[ch] = (float)Math.Round(x * 7) / 7f;
                    return _held[ch] * 0.9f;
                }
                default:
                    return x;
            }
        }

        /// <summary>Reads the input back with a delay that moves around; a moving delay is a moving pitch.</summary>
        private float Wobble(float x, int ch, double baseSeconds, double depthSeconds, double rateHz, double t)
        {
            float[] line = _wobble[ch];
            line[_wobblePos] = x;
            double delay = (baseSeconds + depthSeconds * Math.Sin(2 * Math.PI * rateHz * t)) * _sampleRate;
            double pos = _wobblePos - delay;
            while (pos < 0) pos += line.Length;
            int i0 = (int)pos;
            int i1 = (i0 + 1) % line.Length;
            float frac = (float)(pos - i0);
            return line[i0] * (1 - frac) + line[i1] * frac;
        }

        private float Reverb(float x, int ch)
        {
            float sum = 0;
            for (int c = 0; c < _combs[ch].Length; c++)
            {
                float[] line = _combs[ch][c];
                int p = _combPos[ch][c];
                float y = line[p];
                line[p] = x + y * ReverbCombFeedback;
                _combPos[ch][c] = (p + 1) % line.Length;
                sum += y;
            }
            float output = sum / _combs[ch].Length;
            for (int a = 0; a < _allpasses[ch].Length; a++)
            {
                float[] line = _allpasses[ch][a];
                int p = _allpassPos[ch][a];
                float stored = line[p];
                float y = -ReverbAllpassGain * output + stored;
                line[p] = output + ReverbAllpassGain * y;
                _allpassPos[ch][a] = (p + 1) % line.Length;
                output = y;
            }
            return output;
        }

        // Keeps loud parts below full scale without the harsh sound of hard clipping
        private static float SoftClip(float x)
        {
            return (float)Math.Tanh(x);
        }
    }

    /// <summary>
    /// Raises the level by some dB and cuts off everything above full scale, the way an over-amplified recording
    /// clips (the "ear rape" sound).
    /// </summary>
    public class BoostSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly float _gain;

        public WaveFormat WaveFormat { get { return _source.WaveFormat; } }

        public BoostSampleProvider(ISampleProvider source, float boostDb)
        {
            _source = source;
            _gain = (float)Math.Pow(10, boostDb / 20.0);
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int read = _source.Read(buffer, offset, count);
            for (int i = offset; i < offset + read; i++)
            {
                float x = buffer[i] * _gain;
                buffer[i] = x > 1f ? 1f : x < -1f ? -1f : x;
            }
            return read;
        }
    }

    /// <summary>Plays a sound backwards. The sound is read to the end first (at most a minute of it).</summary>
    public class ReverseSampleProvider : ISampleProvider
    {
        private const int MaxSeconds = 60;

        private readonly float[] _samples;
        private int _position;

        public WaveFormat WaveFormat { get; private set; }

        public ReverseSampleProvider(ISampleProvider source)
        {
            WaveFormat = source.WaveFormat;
            int channels = WaveFormat.Channels;
            int max = MaxSeconds * WaveFormat.SampleRate * channels;

            float[] all = new float[Math.Min(max, WaveFormat.SampleRate * channels * 4)];
            int count = 0;
            int read;
            float[] buffer = new float[16384 - 16384 % channels];
            while (count < max && (read = source.Read(buffer, 0, Math.Min(buffer.Length, max - count))) > 0)
            {
                if (count + read > all.Length) Array.Resize(ref all, Math.Min(max, Math.Max(all.Length * 2, count + read)));
                Array.Copy(buffer, 0, all, count, read);
                count += read;
            }
            count -= count % channels;

            // Reverse whole frames, so left stays left
            _samples = new float[count];
            int frames = count / channels;
            for (int f = 0; f < frames; f++)
                Array.Copy(all, f * channels, _samples, (frames - 1 - f) * channels, channels);
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int n = Math.Min(count, _samples.Length - _position);
            Array.Copy(_samples, _position, buffer, offset, n);
            _position += n;
            return n;
        }
    }
}
