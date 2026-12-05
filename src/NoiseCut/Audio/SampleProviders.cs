using NAudio.Wave;
using NAudio.Wave.SampleProviders;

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
/// Jitter buffer between the capture side (which pushes processed audio) and the render device
/// (which pulls it); the two run on separate clocks. Keeps latency at the lowest level that
/// doesn't underrun:
///  - It tracks the lowest fill level seen right after each read over a short window. Anything
///    above <see cref="Margin"/> at that low point is pure latency, so it's trimmed (with a short
///    crossfade, so there's no click).
///  - Each underrun raises the margin a step; a long underrun-free stretch lowers it again. If
///    lowering it causes an underrun, the wait before the next attempt doubles, so the margin
///    settles instead of cycling through a dropout every so often.
/// On underrun the reader gets silence while the buffer re-primes.
/// </summary>
public sealed class DriftCompensatedBuffer : ISampleProvider
{
    private const double WindowSeconds = 0.5;       // min-fill measurement window
    private const double HysteresisSeconds = 0.002; // ignore slack smaller than this
    private const double MaxTrimSeconds = 0.010;    // largest single trim
    private const double FadeSeconds = 0.002;       // crossfade length for trims
    private const double StepSeconds = 0.003;       // margin change per underrun / relax
    private const double MinMarginSeconds = 0.004;  // floor the margin can relax down to
    private const double RelaxAfterSeconds = 20;    // underrun-free time before lowering margin
    private const double MaxRelaxAfterSeconds = 600;
    private const double HardMaxSeconds = 0.150;    // never hold more than this
    private const double StartupGraceSeconds = 0.25; // devices deliver unevenly right after starting

    private readonly object _lock = new();
    private readonly int _ch, _rate;
    private readonly float[] _ring;
    private int _readPos, _count; // in samples (interleaved)

    private readonly int _minMargin, _maxMargin, _step, _hyst, _maxTrim, _fade, _window, _maxRelaxAfter, _hardMax, _grace; // frames
    private int _margin, _relaxAfter;
    private bool _relaxed; // margin was lowered and hasn't been proven safe yet
    private int _framesOut; // frames handed out since start, up to _grace
    private bool _primed;
    private int _minFill = int.MaxValue, _windowFrames, _sinceUnderrun, _pendingTrim;

    /// <param name="margin">Starting safety margin kept after each read. It adapts from there.</param>
    /// <param name="maxMargin">Upper bound the margin can grow to after repeated underruns.</param>
    public DriftCompensatedBuffer(int sampleRate, int channels, TimeSpan margin, TimeSpan maxMargin)
    {
        _ch = channels;
        _rate = sampleRate;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(_rate, _ch);
        _ring = new float[_rate * _ch]; // 1 s

        int F(double s) => Math.Max(1, (int)(s * _rate));
        _margin = F(margin.TotalSeconds);
        _minMargin = Math.Min(_margin, F(MinMarginSeconds));
        _maxMargin = Math.Max(_margin, F(maxMargin.TotalSeconds));
        _step = F(StepSeconds);
        _hyst = F(HysteresisSeconds);
        _maxTrim = F(MaxTrimSeconds);
        _fade = F(FadeSeconds);
        _window = F(WindowSeconds);
        _relaxAfter = F(RelaxAfterSeconds);
        _maxRelaxAfter = F(MaxRelaxAfterSeconds);
        _hardMax = F(HardMaxSeconds);
        _grace = F(StartupGraceSeconds);
    }

    public WaveFormat WaveFormat { get; }

    public TimeSpan Buffered { get { lock (_lock) return TimeSpan.FromSeconds((double)_count / _ch / _rate); } }

    /// <summary>Current safety margin the buffer aims to keep after each read.</summary>
    public TimeSpan Margin => TimeSpan.FromSeconds((double)_margin / _rate);

    /// <summary>Times the reader ran dry (capture slower than render, or too little margin).</summary>
    public int Underruns { get; private set; }

    /// <summary>Times excess audio was dropped to cut latency (capture faster than render, or slack).</summary>
    public int Overruns { get; private set; }

    public void Add(ReadOnlySpan<float> samples)
    {
        lock (_lock)
        {
            if (samples.Length > _ring.Length) samples = samples[^_ring.Length..];
            int overflow = _count + samples.Length - _ring.Length;
            if (overflow > 0)
            {
                overflow += (_ch - overflow % _ch) % _ch;
                Consume(overflow);
                Overruns++;
            }
            int w = (_readPos + _count) % _ring.Length;
            int first = Math.Min(samples.Length, _ring.Length - w);
            samples[..first].CopyTo(_ring.AsSpan(w));
            samples[first..].CopyTo(_ring);
            _count += samples.Length;
        }
    }

    public void Clear() { lock (_lock) { _count = 0; _primed = false; _framesOut = 0; } }

    public int Read(Span<float> buffer)
    {
        int frames = buffer.Length / _ch;
        int need = frames * _ch;
        lock (_lock)
        {
            int have = _count / _ch;

            // Prime (after start or an underrun): output silence until a margin's worth plus
            // this read is queued, so the reader doesn't immediately run dry again.
            if (!_primed)
            {
                if (have < _margin + frames) { buffer[..need].Clear(); return need; }
                _primed = true;
                _minFill = int.MaxValue;
                _windowFrames = 0;
            }
            else if (have < frames && _framesOut < _grace)
            {
                // Startup hiccup: re-prime, but don't treat it as a sign the margin is too small.
                _primed = false;
                buffer[..need].Clear();
                return need;
            }
            else if (have < frames)
            {
                _primed = false;
                Underruns++;
                _sinceUnderrun = 0;
                _margin = Math.Min(_margin + _step, _maxMargin);
                if (_relaxed) _relaxAfter = Math.Min(_relaxAfter * 2, _maxRelaxAfter);
                _relaxed = false;
                _pendingTrim = 0;
                buffer[..need].Clear();
                return need;
            }

            // Safety net: never let latency run away even inside a window.
            if (have - frames > _hardMax) _pendingTrim = Math.Max(_pendingTrim, have - frames - _margin);

            int trim = _pendingTrim > 0 ? Math.Max(0, Math.Min(_pendingTrim, have - frames - _fade)) : 0;
            if (trim > 0)
            {
                // Skip `trim` frames, crossfading from the audio being skipped into what follows.
                int fade = Math.Min(_fade, frames);
                for (int f = 0; f < frames; f++)
                {
                    for (int c = 0; c < _ch; c++)
                    {
                        float b = Peek((trim + f) * _ch + c);
                        if (f < fade)
                        {
                            float wIn = (f + 0.5f) / fade;
                            b = Peek(f * _ch + c) * (1 - wIn) + b * wIn;
                        }
                        buffer[f * _ch + c] = b;
                    }
                }
                Consume((frames + trim) * _ch);
                _pendingTrim -= trim;
                Overruns++;
            }
            else
            {
                int first = Math.Min(need, _ring.Length - _readPos);
                _ring.AsSpan(_readPos, first).CopyTo(buffer);
                _ring.AsSpan(0, need - first).CopyTo(buffer[first..]);
                Consume(need);
            }

            // Measure the slack left right after the read, then decide on trims/relaxing.
            _minFill = Math.Min(_minFill, _count / _ch);
            _windowFrames += frames;
            _sinceUnderrun += frames;
            if (_framesOut < _grace) _framesOut += frames;
            if (_windowFrames >= _window)
            {
                if (_sinceUnderrun >= _relaxAfter)
                {
                    _relaxed = _margin > _minMargin;
                    _margin = Math.Max(_minMargin, _margin - _step);
                    _sinceUnderrun = 0;
                }
                int excess = _minFill - _margin;
                if (excess > _hyst && _pendingTrim == 0) _pendingTrim = Math.Min(excess, _maxTrim);
                _minFill = int.MaxValue;
                _windowFrames = 0;
            }
        }
        return need;
    }

    private float Peek(int offset) => _ring[(_readPos + offset) % _ring.Length];

    private void Consume(int samples)
    {
        _readPos = (_readPos + samples) % _ring.Length;
        _count -= samples;
    }
}

/// <summary>Turns raw WASAPI capture bytes (float32 or 16/24/32-bit PCM) into float samples.</summary>
public sealed class SampleDecoder
{
    private static readonly Guid IeeeFloatSubtype = new("00000003-0000-0010-8000-00aa00389b71");
    private readonly int _bytes;
    private readonly bool _float;

    public SampleDecoder(WaveFormat f)
    {
        _bytes = f.BitsPerSample / 8;
        _float = f.Encoding == WaveFormatEncoding.IeeeFloat
            || (f is WaveFormatExtensible ext && ext.SubFormat == IeeeFloatSubtype);
        if (!(_float ? _bytes == 4 : _bytes is 2 or 3 or 4))
            throw new NotSupportedException($"Unsupported capture format: {f}");
    }

    public int SampleCount(int byteCount) => byteCount / _bytes;

    public void Decode(ReadOnlySpan<byte> d, Span<float> dest)
    {
        int n = Math.Min(dest.Length, d.Length / _bytes);
        if (_float) { System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(d[..(n * 4)]).CopyTo(dest); return; }
        for (int i = 0; i < n; i++)
            dest[i] = _bytes switch
            {
                2 => BitConverter.ToInt16(d.Slice(i * 2, 2)) / 32768f,
                3 => ((d[i * 3] << 8 | d[i * 3 + 1] << 16 | d[i * 3 + 2] << 24) >> 8) / 8388608f,
                _ => BitConverter.ToInt32(d.Slice(i * 4, 4)) / 2147483648f,
            };
    }
}

/// <summary>
/// The mic route's processing, split by thread so the render callback stays cheap:
///   capture thread: <see cref="Push"/> -> mono -> 48 kHz -> DeepFilterNet (10 ms frames) -> jitter buffer
///   render thread:  <see cref="Output"/> = jitter buffer -> render rate -> render channels
/// The model runs as soon as each frame's worth of audio arrives, so audio never waits for a
/// render callback to come around, and a short render period can't be starved by model compute.
/// When the AI is disabled, audio passes through with the same framing so latency doesn't jump.
/// </summary>
public sealed class MicChain
{
    private const int Frame = DeepFilterDenoiser.FrameSize;

    private readonly SampleDecoder _decoder;
    private readonly int _capChannels, _capRate;
    private readonly NAudio.Dsp.WdlResampler? _resampler;
    private readonly DeepFilterDenoiser? _denoiser;
    private readonly DriftCompensatedBuffer _buffer;
    private float[] _raw = [], _mono = [], _resampled = [];
    private readonly float[] _pending = new float[Frame * 4];
    private int _pendingCount;
    private readonly float[] _frame = new float[Frame];
    private float _peakIn, _peakOut;
    private double _procTicks, _audioTicks;

    public MicChain(WaveFormat captureFormat, int renderRate, int renderChannels, DeepFilterDenoiser? denoiser,
                    TimeSpan margin, TimeSpan maxMargin)
    {
        _decoder = new SampleDecoder(captureFormat);
        _capChannels = captureFormat.Channels;
        _capRate = captureFormat.SampleRate;
        _denoiser = denoiser;
        if (captureFormat.SampleRate != DeepFilterDenoiser.SampleRate)
        {
            // Input-driven ("feed mode"): every captured sample goes in, whatever comes out is used.
            _resampler = new NAudio.Dsp.WdlResampler();
            _resampler.SetMode(true, 2, false, 64, 32);
            _resampler.SetFilterParms(0.693f, 0.707f);
            _resampler.SetFeedMode(true);
            _resampler.SetRates(captureFormat.SampleRate, DeepFilterDenoiser.SampleRate);
        }
        _buffer = new DriftCompensatedBuffer(DeepFilterDenoiser.SampleRate, 1, margin, maxMargin);

        ISampleProvider output = _buffer;
        if (renderRate != DeepFilterDenoiser.SampleRate)
            output = new WdlResamplingSampleProvider(output, renderRate);
        Output = new UpmixFromMono(output, renderChannels);
    }

    /// <summary>Render-side audio at the render device's rate and channel count.</summary>
    public ISampleProvider Output { get; }

    public DriftCompensatedBuffer Buffer => _buffer;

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

    /// <summary>Capture thread: feed one WASAPI packet.</summary>
    public void Push(ReadOnlySpan<byte> data, bool silent)
    {
        int samples = _decoder.SampleCount(data.Length);
        int frames = samples / _capChannels;
        if (frames == 0) return;
        Grow(ref _raw, samples);
        Grow(ref _mono, frames);
        if (silent) _mono.AsSpan(0, frames).Clear();
        else
        {
            _decoder.Decode(data, _raw);
            if (_capChannels == 1) _raw.AsSpan(0, frames).CopyTo(_mono);
            else
            {
                float scale = 1f / _capChannels;
                for (int f = 0; f < frames; f++)
                {
                    float sum = 0;
                    for (int c = 0, b = f * _capChannels; c < _capChannels; c++) sum += _raw[b + c];
                    _mono[f] = sum * scale;
                }
            }
        }

        ReadOnlySpan<float> at48 = _mono.AsSpan(0, frames);
        if (_resampler != null)
        {
            int inNeeded = _resampler.ResamplePrepare(frames, 1, out Span<float> inBuf);
            _mono.AsSpan(0, Math.Min(frames, inNeeded)).CopyTo(inBuf);
            int maxOut = (int)((long)frames * DeepFilterDenoiser.SampleRate / _capRate) + 64;
            Grow(ref _resampled, maxOut);
            int got = _resampler.ResampleOut(_resampled, inNeeded, maxOut, 1);
            at48 = _resampled.AsSpan(0, got);
        }

        // Cut into 10 ms frames; process each as soon as it's complete.
        while (at48.Length > 0)
        {
            int n = Math.Min(at48.Length, Frame - _pendingCount);
            at48[..n].CopyTo(_pending.AsSpan(_pendingCount));
            _pendingCount += n;
            at48 = at48[n..];
            if (_pendingCount == Frame)
            {
                ProcessFrame();
                _pendingCount = 0;
            }
        }
    }


    private void ProcessFrame()
    {
        var input = _pending.AsSpan(0, Frame);
        float pin = 0;
        foreach (var s in input) pin = Math.Max(pin, Math.Abs(s));
        _peakIn = Math.Max(_peakIn, pin);

        if (Enabled && _denoiser != null)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            try { _denoiser.Process(input, _frame); }
            catch { input.CopyTo(_frame); }
            _procTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        }
        else input.CopyTo(_frame);
        _audioTicks += System.Diagnostics.Stopwatch.Frequency * (double)Frame / DeepFilterDenoiser.SampleRate;

        float g = Gain, pout = 0;
        for (int i = 0; i < Frame; i++)
        {
            float v = Math.Clamp(_frame[i] * g, -1f, 1f);
            _frame[i] = v;
            pout = Math.Max(pout, Math.Abs(v));
        }
        _peakOut = Math.Max(_peakOut, pout);
        _buffer.Add(_frame);
    }

    private static void Grow(ref float[] a, int n) { if (a.Length < n) a = new float[n]; }
}
