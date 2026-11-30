using NAudio.Wave;

namespace NoiseCut.Audio;

/// <summary>Averages any number of interleaved channels down to mono.</summary>
public sealed class DownmixToMono : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly int _channels;
    private float[] _buf = [];

    public DownmixToMono(ISampleProvider source)
    {
        _source = source;
        _channels = source.WaveFormat.Channels;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);
    }

    public WaveFormat WaveFormat { get; }

    public int Read(Span<float> buffer)
    {
        if (_channels == 1) return _source.Read(buffer);
        int need = buffer.Length * _channels;
        if (_buf.Length < need) _buf = new float[need];
        int read = _source.Read(_buf.AsSpan(0, need));
        int frames = read / _channels;
        float scale = 1f / _channels;
        for (int f = 0; f < frames; f++)
        {
            float sum = 0;
            int b = f * _channels;
            for (int c = 0; c < _channels; c++) sum += _buf[b + c];
            buffer[f] = sum * scale;
        }
        return frames;
    }
}

/// <summary>Copies a mono signal to every channel of an N-channel output.</summary>
public sealed class UpmixFromMono : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly int _channels;
    private float[] _buf = [];

    public UpmixFromMono(ISampleProvider monoSource, int channels)
    {
        _source = monoSource;
        _channels = channels;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(monoSource.WaveFormat.SampleRate, channels);
    }

    public WaveFormat WaveFormat { get; }

    public int Read(Span<float> buffer)
    {
        if (_channels == 1) return _source.Read(buffer);
        int frames = buffer.Length / _channels;
        if (_buf.Length < frames) _buf = new float[frames];
        int read = _source.Read(_buf.AsSpan(0, frames));
        for (int f = 0; f < read; f++)
        {
            float v = _buf[f];
            int b = f * _channels;
            for (int c = 0; c < _channels; c++) buffer[b + c] = v;
        }
        return read * _channels;
    }
}

/// <summary>
/// Wraps a BufferedWaveProvider fed by a capture device and read by a render device.
/// The two devices run on separate clocks, so the buffer slowly fills or drains. When it
/// grows past the target, the oldest audio is dropped so latency stays bounded. On underrun
/// the reader gets silence (ReadFully).
/// </summary>
public sealed class DriftCompensatedBuffer : IWaveProvider
{
    private readonly BufferedWaveProvider _inner;
    private readonly int _maxBytes;
    private readonly int _targetBytes;
    private readonly byte[] _discard;

    public DriftCompensatedBuffer(WaveFormat format, TimeSpan target, TimeSpan max)
    {
        _inner = new BufferedWaveProvider(format, TimeSpan.FromSeconds(1))
        {
            DiscardOnBufferOverflow = true,
            ReadFully = true,
        };
        _targetBytes = Align((int)(format.AverageBytesPerSecond * target.TotalSeconds), format.BlockAlign);
        _maxBytes = Align((int)(format.AverageBytesPerSecond * max.TotalSeconds), format.BlockAlign);
        _discard = new byte[_inner.BufferLength];
    }

    public WaveFormat WaveFormat => _inner.WaveFormat;

    public TimeSpan Buffered => _inner.BufferedDuration;

    public void Add(ReadOnlySpan<byte> data) => _inner.AddSamples(data);

    public void Clear() => _inner.ClearBuffer();

    public int Read(Span<byte> buffer)
    {
        int buffered = _inner.BufferedBytes;

        // Jitter buffer: after start or an underrun, output silence (without consuming) until
        // there's a target's worth of audio queued. Otherwise every read would drain the buffer
        // to zero and pad with silence, chopping the audio.
        if (!_primed)
        {
            if (buffered < _targetBytes + buffer.Length)
            {
                buffer.Clear();
                return buffer.Length;
            }
            _primed = true;
        }
        else if (buffered < buffer.Length)
        {
            _primed = false;
            Underruns++;
            buffer.Clear();
            return buffer.Length;
        }

        if (buffered > _maxBytes)
        {
            int drop = Align(buffered - _targetBytes, WaveFormat.BlockAlign);
            _inner.Read(_discard.AsSpan(0, Math.Min(drop, _discard.Length)));
            Overruns++;
        }
        return _inner.Read(buffer);
    }

    private bool _primed;

    /// <summary>Times the reader ran dry (capture slower than render).</summary>
    public int Underruns { get; private set; }

    /// <summary>Times old audio was dropped to cap latency (capture faster than render).</summary>
    public int Overruns { get; private set; }

    private static int Align(int bytes, int block) => bytes - bytes % block;
}

/// <summary>
/// Pulls 48 kHz mono audio, runs it through DeepFilterNet in 10 ms frames, and reports levels.
/// When disabled, audio passes through with the same framing so latency doesn't jump on toggle.
/// </summary>
public sealed class DenoiseSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly DeepFilterDenoiser? _denoiser;
    private readonly float[] _in = new float[DeepFilterDenoiser.FrameSize];
    private readonly float[] _out = new float[DeepFilterDenoiser.FrameSize];
    private int _outPos = DeepFilterDenoiser.FrameSize; // empty
    private float _peakIn, _peakOut;
    private double _procTicks, _audioTicks;

    public DenoiseSampleProvider(ISampleProvider source, DeepFilterDenoiser? denoiser)
    {
        if (source.WaveFormat.SampleRate != DeepFilterDenoiser.SampleRate || source.WaveFormat.Channels != 1)
            throw new ArgumentException("Denoiser input must be 48 kHz mono.");
        _source = source;
        _denoiser = denoiser;
        WaveFormat = source.WaveFormat;
    }

    public WaveFormat WaveFormat { get; }

    public volatile bool Enabled = true;

    /// <summary>Output gain applied after denoising (linear).</summary>
    public float Gain { get; set; } = 1f;

    public bool HasModel => _denoiser != null;

    /// <summary>Returns and resets peak levels since the last call.</summary>
    public (float input, float output) TakePeaks()
    {
        var r = (_peakIn, _peakOut);
        _peakIn = _peakOut = 0;
        return r;
    }

    /// <summary>Fraction of real time spent in the model (0.1 = 10% CPU of one core).</summary>
    public double TakeLoad()
    {
        double r = _audioTicks > 0 ? _procTicks / _audioTicks : 0;
        _procTicks = _audioTicks = 0;
        return r;
    }

    public int Read(Span<float> buffer)
    {
        int written = 0;
        while (written < buffer.Length)
        {
            if (_outPos >= _out.Length)
            {
                int got = ReadFrame();
                if (got == 0) break;
                _outPos = 0;
            }
            int n = Math.Min(buffer.Length - written, _out.Length - _outPos);
            _out.AsSpan(_outPos, n).CopyTo(buffer.Slice(written, n));
            _outPos += n;
            written += n;
        }
        return written;
    }

    private int ReadFrame()
    {
        int got = 0;
        while (got < _in.Length)
        {
            int r = _source.Read(_in.AsSpan(got));
            if (r == 0) break;
            got += r;
        }
        if (got == 0) return 0;
        if (got < _in.Length) Array.Clear(_in, got, _in.Length - got);

        float pin = 0;
        foreach (var s in _in) pin = Math.Max(pin, Math.Abs(s));
        _peakIn = Math.Max(_peakIn, pin);

        if (Enabled && _denoiser != null)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            try { _denoiser.Process(_in, _out); }
            catch { _in.CopyTo(_out, 0); }
            _procTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        }
        else
        {
            _in.CopyTo(_out, 0);
        }
        _audioTicks += System.Diagnostics.Stopwatch.Frequency * (double)DeepFilterDenoiser.FrameSize / DeepFilterDenoiser.SampleRate;

        float g = Gain, pout = 0;
        for (int i = 0; i < _out.Length; i++)
        {
            float v = Math.Clamp(_out[i] * g, -1f, 1f);
            _out[i] = v;
            pout = Math.Max(pout, Math.Abs(v));
        }
        _peakOut = Math.Max(_peakOut, pout);
        return _out.Length;
    }
}
