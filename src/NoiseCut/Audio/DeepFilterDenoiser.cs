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
    private readonly float[][] _states;
    private readonly float[] _atten = new float[1];
    private readonly RunOptions _runOptions = new();
    private readonly List<OrtValue> _owned = [];
    private readonly string[] _inputNames, _outputNames;
    private readonly OrtValue[][] _inputs, _outputs; // [ping/pong][tensor]
    private readonly float[] _outFrameBuf = [];
    private readonly float[]? _lsnrBuf;
    private int _cur;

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
        _states = [new float[stateLen], new float[stateLen]];
        long[] attenShape = inputs[_inAtten].Dimensions.Length == 0 ? [] : [1];

        int frameLen = inputs[_inFrame].Dimensions.Aggregate(1, (a, d) => a * Math.Max(d, 1));
        if (frameLen != FrameSize)
            throw new InvalidOperationException($"Model expects {frameLen}-sample frames, NoiseCut uses {FrameSize}.");

        // Preallocate every tensor once; per-frame Run then allocates nothing on the managed heap.
        var frameT = OrtValue.CreateTensorValueFromMemory(_frame, [FrameSize]);
        var attenT = OrtValue.CreateTensorValueFromMemory(_atten, attenShape);
        var stateT = new[]
        {
            OrtValue.CreateTensorValueFromMemory(_states[0], [stateLen]),
            OrtValue.CreateTensorValueFromMemory(_states[1], [stateLen]),
        };
        _owned.AddRange([frameT, attenT, stateT[0], stateT[1]]);
        _inputNames = [_inFrame, _inStates, _inAtten];
        _inputs = [[frameT, stateT[0], attenT], [frameT, stateT[1], attenT]];

        _outputNames = [.. _session.OutputNames];
        _outputs = [new OrtValue[_outputNames.Length], new OrtValue[_outputNames.Length]];
        for (int i = 0; i < _outputNames.Length; i++)
        {
            var name = _outputNames[i];
            if (name == _outStates)
            {
                _outputs[0][i] = stateT[1];
                _outputs[1][i] = stateT[0];
                continue;
            }
            var meta = outputs[name];
            long[] shape = [.. meta.Dimensions.Select(d => (long)Math.Max(d, 1))];
            var buf = new float[Math.Max(1, shape.Aggregate(1L, (a, d) => a * d))];
            var t = OrtValue.CreateTensorValueFromMemory(buf, shape);
            _owned.Add(t);
            _outputs[0][i] = _outputs[1][i] = t;
            if (name == _outFrame) _outFrameBuf = buf;
            else _lsnrBuf ??= buf;
        }
        if (_outFrameBuf.Length < FrameSize)
            throw new InvalidOperationException("Model's output frame is shorter than its input frame.");

        // The first few runs are much slower (lazy allocations, kernel selection). Do them now so
        // they don't land on live audio and cause underruns right after a route starts.
        var silence = new float[FrameSize];
        for (int i = 0; i < 3; i++) Process(silence, silence);
        Reset();
    }

    public int StateLength => _states[0].Length;

    public void Reset() { Array.Clear(_states[0]); Array.Clear(_states[1]); }

    /// <summary>Denoise one 480-sample frame. input and output may alias.</summary>
    public void Process(ReadOnlySpan<float> input, Span<float> output)
    {
        input[..FrameSize].CopyTo(_frame);
        _atten[0] = AttenuationLimitDb;

        // States ping-pong between two preallocated buffers: read one, write the other.
        int cur = _cur;
        _session.Run(_runOptions, _inputNames, _inputs[cur], _outputNames, _outputs[cur]);
        _cur = 1 - cur;

        _outFrameBuf.AsSpan(0, FrameSize).CopyTo(output);
        if (_lsnrBuf is { Length: > 0 }) LastLsnr = _lsnrBuf[0];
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
        foreach (var v in _owned) v.Dispose();
        _runOptions.Dispose();
        _session.Dispose();
    }
}
