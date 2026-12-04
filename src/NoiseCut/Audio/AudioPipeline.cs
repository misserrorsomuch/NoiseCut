using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace NoiseCut.Audio;

// WasapiCapture/WasapiOut are marked obsolete in NAudio 3 in favour of the builder APIs,
// but they're stable and fully supported. Migrating is a later latency optimisation.
#pragma warning disable CS0618

/// <summary>
/// One capture device -> AI denoise -> one render device.
///   Mic route:      real microphone  -> NoiseCut -> "CABLE Input"   (apps record from "CABLE Output")
///   (An incoming route, "CABLE-A Output" -> NoiseCut -> speakers, used to exist and is disabled.)
/// The render device's clock drives processing; a drift-compensated buffer sits between the two.
/// </summary>
public sealed class AudioPipeline : IDisposable
{
    private WasapiCapture? _capture;
    private WasapiOut? _output;
    private DriftCompensatedBuffer? _buffer;
    private DeepFilterDenoiser? _denoiser;
    private DenoiseSampleProvider? _denoise;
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
        set { _enabled = value; if (_denoise != null) _denoise.Enabled = value; }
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
        set { _gain = value; if (_denoise != null) _denoise.Gain = value; }
    }

    public bool HasModel => _denoise?.HasModel ?? false;

    /// <summary>Run the model on the GPU (DirectML). Takes effect at the next Start.</summary>
    public bool UseGpu { get; set; }

    /// <summary>"GPU (DirectML)" or "CPU" while running with a model; null otherwise.</summary>
    public string? DeviceName => _denoiser?.DeviceName;

    /// <summary>Why the GPU was requested but the CPU is in use; null otherwise.</summary>
    public string? GpuError => _denoiser?.GpuError;

    public (float input, float output) TakePeaks() => _denoise?.TakePeaks() ?? (0, 0);
    public double TakeLoad() => _denoise?.TakeLoad() ?? 0;
    public TimeSpan Buffered => _buffer?.Buffered ?? TimeSpan.Zero;
    public int Underruns => _buffer?.Underruns ?? 0;
    public int Overruns => _buffer?.Overruns ?? 0;

    public void Start(MMDevice captureDevice, MMDevice renderDevice, string? modelPath)
    {
        Stop();
        if (captureDevice.ID == renderDevice.ID)
            throw new InvalidOperationException("Input and output can't be the same device.");

        try
        {
            if (modelPath is not null && File.Exists(modelPath))
                _denoiser = new DeepFilterDenoiser(modelPath, UseGpu) { AttenuationLimitDb = _attenLimitDb };

            // Capture: event-driven shared mode, 10 ms buffers.
            _capture = new WasapiCapture(captureDevice, true, 10);
            var capFormat = _capture.WaveFormat;
            _buffer = new DriftCompensatedBuffer(capFormat, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(80));
            _capture.DataAvailable += (_, e) => _buffer.Add(e.BufferSpan[..e.BytesRecorded]);
            _capture.RecordingStopped += (_, e) => { if (e.Exception != null) OnFault(e.Exception); };

            // Chain: capture format -> float -> mono -> 48k -> denoise -> render rate -> render channels.
            ISampleProvider chain = _buffer.ToSampleProvider();
            chain = new DownmixToMono(chain);
            if (chain.WaveFormat.SampleRate != DeepFilterDenoiser.SampleRate)
                chain = new WdlResamplingSampleProvider(chain, DeepFilterDenoiser.SampleRate);
            _denoise = new DenoiseSampleProvider(chain, _denoiser) { Enabled = _enabled, Gain = _gain };
            chain = _denoise;

            WaveFormat mix;
            using (var client = renderDevice.CreateAudioClient()) mix = client.MixFormat;
            if (mix.SampleRate != DeepFilterDenoiser.SampleRate)
                chain = new WdlResamplingSampleProvider(chain, mix.SampleRate);
            chain = new UpmixFromMono(chain, mix.Channels);

            _output = new WasapiOut(renderDevice, AudioClientShareMode.Shared, true, 20);
            _output.PlaybackStopped += (_, e) => { if (e.Exception != null) OnFault(e.Exception); };
            _output.Init(chain);

            _capture.StartRecording();
            _output.Play();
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
        _denoise = null;
        _buffer = null;
    }

    public void Dispose() => Stop();
}
