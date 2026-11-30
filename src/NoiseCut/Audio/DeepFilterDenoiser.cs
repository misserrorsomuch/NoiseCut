using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace NoiseCut.Audio;

/// <summary>
/// Streaming DeepFilterNet3 (torchDF export). Processes 480-sample (10 ms) mono frames at 48 kHz.
/// The model carries its own STFT and recurrent state, passed in and out as a flat float tensor.
/// Not thread-safe: use one instance per audio stream.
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
    private readonly int[] _attenShape;

    /// <summary>Maximum attenuation in dB. 0 = unlimited (full denoising).</summary>
    public float AttenuationLimitDb { get; set; }

    /// <summary>Last frame's local SNR estimate from the model (dB).</summary>
    public float LastLsnr { get; private set; }

    public DeepFilterDenoiser(string modelPath)
    {
        var opts = new SessionOptions
        {
            // One thread per stream keeps latency steady and leaves cores for the other stream.
            IntraOpNumThreads = 1,
            InterOpNumThreads = 1,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        };
        _session = new InferenceSession(modelPath, opts);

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

        int frameLen = inputs[_inFrame].Dimensions.Aggregate(1, (a, d) => a * Math.Max(d, 1));
        if (frameLen != FrameSize)
            throw new InvalidOperationException($"Model expects {frameLen}-sample frames, NoiseCut uses {FrameSize}.");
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
        using var attenT = OrtValue.CreateTensorValueFromMemory(_atten, _attenShape.Select(x => (long)x).ToArray());

        var inputNames = new[] { _inFrame, _inStates, _inAtten };
        var inputValues = new[] { frameT, statesT, attenT };
        using var results = _session.Run(new RunOptions(), inputNames, inputValues, _session.OutputNames);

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

    public void Dispose() => _session.Dispose();
}
