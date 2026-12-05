using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace NoiseCut.Audio;

/// <summary>
/// One capture device -> AI denoise -> one render device.
///   Mic route:      real microphone  -> NoiseCut -> "CABLE Input"   (apps record from "CABLE Output")
///   Incoming route: "CABLE-A Output" -> NoiseCut -> real speakers   (apps play to "CABLE-A Input")
/// Audio is denoised on the capture thread as it arrives; an adaptive jitter buffer hands it to
/// the render device, which runs on its own clock.
/// Both ends ask for IAudioClient3 low-latency shared mode (falling back to standard shared mode
/// when a device doesn't offer it) and run on "Pro Audio" MMCSS threads.
/// </summary>
public sealed class AudioPipeline : IDisposable
{
    // Standard-mode buffer sizes, used only when the low-latency path isn't available.
    private const int FallbackCaptureMs = 10;
    private const int FallbackRenderMs = 20;

    private WasapiRecorder? _capture;
    private WasapiPlayer? _output;
    private DeepFilterDenoiser? _denoiser;
    private MicChain? _chain;
    private bool _enabled = true;
    private float _attenLimitDb;
    private float _gain = 1f;

    public string Name { get; }
    public bool IsRunning { get; private set; }
    public event Action<string>? Faulted;

    public AudioPipeline(string name) => Name = name;

    public bool DenoiseEnabled
    {
        get => _enabled;
        set { _enabled = value; if (_chain != null) _chain.Enabled = value; }
    }

    /// <summary>0 = unlimited suppression; e.g. 12 keeps at most 12 dB of reduction (more natural).</summary>
    public float AttenuationLimitDb
    {
        get => _attenLimitDb;
        set { _attenLimitDb = value; if (_denoiser != null) _denoiser.AttenuationLimitDb = value; }
    }

    public float Gain
    {
        get => _gain;
        set { _gain = value; if (_chain != null) _chain.Gain = value; }
    }

    public bool HasModel => _chain?.HasModel ?? false;

    public (float input, float output) TakePeaks() => _chain?.TakePeaks() ?? (0, 0);
    public double TakeLoad() => _chain?.TakeLoad() ?? 0;
    public TimeSpan Buffered => _chain?.Buffer.Buffered ?? TimeSpan.Zero;
    public int Underruns => _chain?.Buffer.Underruns ?? 0;
    public int Overruns => _chain?.Buffer.Overruns ?? 0;

    /// <summary>Device buffer sizes actually granted, and whether low-latency mode engaged on each end.</summary>
    public string DeviceLatencyInfo { get; private set; } = "";

    public void Start(MMDevice captureDevice, MMDevice renderDevice, string? modelPath)
    {
        Stop();
        if (captureDevice.ID == renderDevice.ID)
            throw new InvalidOperationException("Input and output can't be the same device.");

        try
        {
            if (modelPath is not null && File.Exists(modelPath))
                _denoiser = new DeepFilterDenoiser(modelPath) { AttenuationLimitDb = _attenLimitDb };

            // Capture: event-driven shared mode at the device mix format (required for low latency).
            _capture = new WasapiRecorderBuilder()
                .WithDevice(captureDevice)
                .WithSharedMode()
                .WithEventSync()
                .WithBufferLength(FallbackCaptureMs)
                .WithLowLatency()
                .WithMmcssThreadPriority("Pro Audio")
                .Build();

            WaveFormat mix;
            using (var client = renderDevice.CreateAudioClient()) mix = client.MixFormat;

            // Denoising happens on the capture thread as packets arrive; the render callback only
            // drains the jitter buffer, resamples and upmixes.
            var chain = _chain = new MicChain(_capture.WaveFormat, mix.SampleRate, mix.Channels, _denoiser,
                TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(40))
            { Enabled = _enabled, Gain = _gain };
            _capture.DataAvailable += (data, flags, _, _) =>
                chain.Push(data, (flags & AudioClientBufferFlags.Silent) != 0);
            _capture.RecordingStopped += (_, e) => { if (e.Exception != null) OnFault(e.Exception); };

            // Render at the mix rate and channel count so the low-latency path can engage.
            _output = new WasapiPlayerBuilder()
                .WithDevice(renderDevice)
                .WithSharedMode()
                .WithEventSync()
                .WithLatency(FallbackRenderMs)
                .WithLowLatency()
                .WithMmcssThreadPriority("Pro Audio")
                .Build();
            _output.PlaybackStopped += (_, e) => { if (e.Exception != null) OnFault(e.Exception); };
            _output.Init(chain.Output.ToWaveProvider());

            _capture.StartRecording();
            _output.Play();
            DeviceLatencyInfo =
                $"capture {_capture.LatencyMilliseconds} ms{(_capture.LowLatencyActive ? " (low-latency)" : "")}, " +
                $"render {_output.LatencyMilliseconds} ms{(_output.LowLatencyActive ? " (low-latency)" : "")}";
            IsRunning = true;
        }
        catch
        {
            Stop();
            throw;
        }
    }

    private void OnFault(Exception ex)
    {
        IsRunning = false;
        Faulted?.Invoke($"{Name}: {ex.Message}");
    }

    public void Stop()
    {
        IsRunning = false;
        try { _capture?.StopRecording(); } catch { }
        try { _output?.Stop(); } catch { }
        _capture?.Dispose(); _capture = null;
        _output?.Dispose(); _output = null;
        _denoiser?.Dispose(); _denoiser = null;
        _chain = null;
        DeviceLatencyInfo = "";
    }

    public void Dispose() => Stop();
}
