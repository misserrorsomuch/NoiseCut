using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace NoiseCut.Audio;

/// <summary>
/// Streaming DeepFilterNet3 (torchDF export). Processes 480-sample (10 ms) mono frames at 48 kHz.
/// The model carries its own STFT and recurrent state, passed in and out as a flat float tensor.
/// Not thread-safe: use one instance per audio stream.
/// With <c>useGpu</c> the model runs on the GPU through DirectML (any DirectX 12 GPU). If DirectML can't start,
/// it falls back to the CPU and <see cref="GpuError"/> says why.
/// </summary>
public sealed class DeepFilterDenoiser : IDisposable
{
    public const int SampleRate = 48000;
    public const int FrameSize = 480;

    private readonly InferenceSession _session;
    private readonly string _inFrame, _inStates, _inAtten;
    private readonly string _outFrame, _outStates;
    private readonly float[] _frame = new float[FrameSize];
    private float[] _states;
    private readonly float[] _atten = new float[1];
    private readonly long[] _attenShape;
    private readonly string[] _inputNames;
    private readonly RunOptions _runOptions = new();

    /// <summary>Maximum attenuation in dB. 0 = unlimited (full denoising).</summary>
    public float AttenuationLimitDb { get; set; }

    /// <summary>Last frame's local SNR estimate from the model (dB).</summary>
    public float LastLsnr { get; private set; }

    /// <summary>True when the session runs on the GPU (DirectML).</summary>
    public bool OnGpu { get; }

    /// <summary>Why the GPU was requested but not used; null otherwise.</summary>
    public string? GpuError { get; }

    public string DeviceName => OnGpu ? "GPU (DirectML)" : "CPU";

    public DeepFilterDenoiser(string modelPath, bool useGpu = false, int gpuDeviceId = 0)
    {
        InferenceSession? session = null;
        if (useGpu)
        {
            try
            {
                session = new InferenceSession(modelPath, CreateOptions(gpu: true, gpuDeviceId));
                OnGpu = true;
            }
            catch (Exception ex)
            {
                GpuError = ex.Message;
            }
        }
        _session = session ?? new InferenceSession(modelPath, CreateOptions(gpu: false, 0));

        // Resolve tensor names by role rather than hard-coding, in case an export renamed them.
        var inputs = _session.InputMetadata;
        _inFrame = Pick(inputs.Keys, "input_frame", "frame", "audio");
        _inStates = Pick(inputs.Keys, "states", "state");
        _inAtten = Pick(inputs.Keys, "atten_lim_db", "atten");
        var outputs = _session.OutputMetadata;
        _outFrame = Pick(outputs.Keys, "enhanced_audio_frame", "enhanced", "audio");
        _outStates = Pick(outputs.Keys, "out_states", "new_states", "states");

        int stateLen = inputs[_inStates].Dimensions.Aggregate(1, (a, d) => a * Math.Max(d, 1));
        _states = new float[stateLen];
        _attenShape = inputs[_inAtten].Dimensions.Length == 0 ? [] : [1];
        _inputNames = [_inFrame, _inStates, _inAtten];

        int frameLen = inputs[_inFrame].Dimensions.Aggregate(1, (a, d) => a * Math.Max(d, 1));
        if (frameLen != FrameSize)
            throw new InvalidOperationException($"Model expects {frameLen}-sample frames, NoiseCut uses {FrameSize}.");
    }

    private static SessionOptions CreateOptions(bool gpu, int deviceId)
    {
        var opts = new SessionOptions
        {
            // One thread per stream keeps latency steady and leaves cores for the other stream.
            // DirectML also requires sequential execution.
            IntraOpNumThreads = 1,
            InterOpNumThreads = 1,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        };
        if (gpu)
        {
            // DirectML doesn't support ORT's memory-pattern optimisation.
            opts.EnableMemoryPattern = false;
            opts.AppendExecutionProvider_DML(deviceId);
        }
        return opts;
    }

    public int StateLength => _states.Length;

    public void Reset() => Array.Clear(_states);

    /// <summary>Denoise one 480-sample frame. input and output may alias.</summary>
    public void Process(ReadOnlySpan<float> input, Span<float> output)
    {
        input[..FrameSize].CopyTo(_frame);
        _atten[0] = AttenuationLimitDb;

        using var frameT = OrtValue.CreateTensorValueFromMemory(_frame, [FrameSize]);
        using var statesT = OrtValue.CreateTensorValueFromMemory(_states, [_states.Length]);
        using var attenT = OrtValue.CreateTensorValueFromMemory(_atten, _attenShape);

        var inputValues = new[] { frameT, statesT, attenT };
        using var results = _session.Run(_runOptions, _inputNames, inputValues, _session.OutputNames);

        for (int i = 0; i < _session.OutputNames.Count; i++)
        {
            var name = _session.OutputNames[i];
            var span = results[i].GetTensorDataAsSpan<float>();
            if (name == _outFrame) span[..FrameSize].CopyTo(output);
            else if (name == _outStates) span.CopyTo(_states);
            else if (span.Length > 0) LastLsnr = span[0];
        }
    }

    private static string Pick(IEnumerable<string> names, params string[] candidates)
    {
        var list = names.ToList();
        foreach (var c in candidates)
        {
            var exact = list.FirstOrDefault(n => n.Equals(c, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;
        }
        foreach (var c in candidates)
        {
            var partial = list.FirstOrDefault(n => n.Contains(c, StringComparison.OrdinalIgnoreCase));
            if (partial != null) return partial;
        }
        throw new InvalidOperationException($"Model has no tensor matching '{candidates[0]}'. Found: {string.Join(", ", list)}");
    }

    public void Dispose()
    {
        _session.Dispose();
        _runOptions.Dispose();
    }
}
