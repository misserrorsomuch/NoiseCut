using System.Diagnostics;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NoiseCut.Audio;

// Usage: NoiseCut.Bench [outDir] [--gpu]
// Builds a synthetic "voice + noise" clip, runs it through the denoiser, and reports
// real-time factor, noise reduction in the gaps, and how much of the voiced signal survives.
// It first compares CPU and GPU (DirectML) speed and output; --gpu runs the rest of the bench on the GPU.
bool useGpu = args.Contains("--gpu");
args = args.Where(a => a != "--gpu").ToArray();
string outDir = args.Length > 0 ? args[0] : AppContext.BaseDirectory;
string model = Path.Combine(AppContext.BaseDirectory, "Models", "denoiser_model.onnx");

const int sr = DeepFilterDenoiser.SampleRate;
const int seconds = 10;
int n = sr * seconds;
var rng = new Random(1234);
var clean = new float[n];
var noisy = new float[n];
var voiced = new bool[n];

// "Voice": 0.5 s syllables with a gliding 140 Hz harmonic stack, separated by 0.5 s gaps.
double phase = 0;
for (int i = 0; i < n; i++)
{
    double t = (double)i / sr;
    bool on = (t % 1.0) < 0.5;
    voiced[i] = on && (t % 1.0) > 0.05 && (t % 1.0) < 0.45; // measure away from edges
    double f0 = 140 + 30 * Math.Sin(2 * Math.PI * 0.7 * t);
    phase += 2 * Math.PI * f0 / sr;
    double env = on ? Math.Sin(Math.PI * (t % 1.0) / 0.5) : 0;
    double v = 0;
    for (int h = 1; h <= 20; h++) v += Math.Sin(h * phase) / h * (h < 4 ? 1.0 : 0.6);
    clean[i] = (float)(0.15 * env * v);
}
// Noise: white + low hum + fan-like band noise, SNR roughly 5 dB in the voiced parts.
double lp = 0;
for (int i = 0; i < n; i++)
{
    double w = rng.NextDouble() * 2 - 1;
    lp = lp * 0.97 + w * 0.03;
    double hum = 0.02 * Math.Sin(2 * Math.PI * 60 * i / sr);
    noisy[i] = clean[i] + (float)(0.05 * w + 0.4 * lp + hum);
}

// 0) CPU vs GPU: per-frame timing (worst frames matter for real-time audio) and output match.
var cpuRun = TimeDevice(false, noisy);
var gpuRun = TimeDevice(true, noisy);
if (gpuRun.output != null && cpuRun.output != null)
{
    double maxDiff = 0;
    for (int i = 0; i < n; i++) maxDiff = Math.Max(maxDiff, Math.Abs(cpuRun.output[i] - gpuRun.output[i]));
    Console.WriteLine($"GPU vs CPU output: max sample difference {maxDiff:0.0000} ({Db(maxDiff):0.0} dBFS)");
}

using var dn = new DeepFilterDenoiser(model, useGpu);
Console.WriteLine($"Model loaded on {dn.DeviceName}{(dn.GpuError != null ? $" (GPU failed: {dn.GpuError})" : "")}. State length: {dn.StateLength}");

// 1) Raw model, frame by frame.
var outp = new float[n];
var sw = Stopwatch.StartNew();
for (int i = 0; i + DeepFilterDenoiser.FrameSize <= n; i += DeepFilterDenoiser.FrameSize)
    dn.Process(noisy.AsSpan(i, DeepFilterDenoiser.FrameSize), outp.AsSpan(i, DeepFilterDenoiser.FrameSize));
sw.Stop();
double rtf = sw.Elapsed.TotalSeconds / seconds;
Console.WriteLine($"Processed {seconds}s in {sw.Elapsed.TotalMilliseconds:0} ms -> real-time factor {rtf:0.000} on {dn.DeviceName}");

// The model has some algorithmic delay; find it by cross-correlating output with clean speech.
int delay = BestLag(clean, outp, 0, 2400);
Console.WriteLine($"Model delay: {delay} samples ({delay * 1000.0 / sr:0.0} ms)");

double gapIn = Rms(noisy, i => !IsOn(i) && Inner(i), 0);
double gapOut = Rms(outp, i => !IsOn(i) && Inner(i), delay);
double voiceIn = Rms(clean, i => voiced[i], 0);
double voiceOut = Rms(outp, i => voiced[i], delay);
Console.WriteLine($"Noise in gaps: {Db(gapIn):0.0} dBFS -> {Db(gapOut):0.0} dBFS  (reduction {Db(gapIn) - Db(gapOut):0.0} dB)");
Console.WriteLine($"Voice level:   clean {Db(voiceIn):0.0} dBFS, denoised {Db(voiceOut):0.0} dBFS (change {Db(voiceOut) - Db(voiceIn):+0.0;-0.0} dB)");

// 2) Attenuation limit check: 12 dB cap should leave noise roughly 12 dB down.
dn.Reset();
dn.AttenuationLimitDb = 12;
var limited = new float[n];
for (int i = 0; i + DeepFilterDenoiser.FrameSize <= n; i += DeepFilterDenoiser.FrameSize)
    dn.Process(noisy.AsSpan(i, DeepFilterDenoiser.FrameSize), limited.AsSpan(i, DeepFilterDenoiser.FrameSize));
double gapLim = Rms(limited, i => !IsOn(i) && Inner(i), delay);
Console.WriteLine($"With 12 dB limit: gap noise reduction {Db(gapIn) - Db(gapLim):0.0} dB");
dn.AttenuationLimitDb = 0;
dn.Reset();

// 3) Full app chain: 44.1 kHz stereo "capture" -> buffer -> mono -> 48k -> denoise -> 44.1k -> stereo.
var capFmt = WaveFormat.CreateIeeeFloatWaveFormat(44100, 2);
var buf = new DriftCompensatedBuffer(capFmt, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(80));
ISampleProvider chain = new DownmixToMono(buf.ToSampleProvider());
chain = new WdlResamplingSampleProvider(chain, 48000);
var den = new DenoiseSampleProvider(chain, dn);
chain = new UpmixFromMono(new WdlResamplingSampleProvider(den, 44100), 2);

// Feed 10 ms capture packets and pull 10 ms render packets, like the real devices.
var src44 = Resample(noisy, 48000, 44100);
var outChain = new List<float>();
int pkt = 441;
var capBytes = new byte[pkt * 2 * 4];
var render = new float[pkt * 2];
for (int i = 0; i + pkt <= src44.Length; i += pkt)
{
    var st = new float[pkt * 2];
    for (int k = 0; k < pkt; k++) st[2 * k] = st[2 * k + 1] = src44[i + k];
    Buffer.BlockCopy(st, 0, capBytes, 0, capBytes.Length);
    buf.Add(capBytes);
    int r = chain.Read(render);
    for (int k = 0; k < r; k += 2) outChain.Add(render[k]);
}
var (pi, po) = den.TakePeaks();
Console.WriteLine($"App chain: produced {outChain.Count / 44100.0:0.00}s of 44.1k stereo audio, peaks in {pi:0.00} out {po:0.00}, buffer {buf.Buffered.TotalMilliseconds:0} ms, underruns {buf.Underruns}, overruns {buf.Overruns}");
var chainArr = outChain.ToArray();
var noisy44 = src44;
int d44 = BestLag(Resample(clean, 48000, 44100), chainArr, 0, 4410);
int To48(int i) => (int)((long)i * 48000 / 44100);
double gIn44 = Rms(noisy44, i => !IsOn(To48(i)) && Inner(To48(i)), 0);
double gOut44 = Rms(chainArr, i => !IsOn(To48(i)) && Inner(To48(i)), d44);
double vOut44 = Rms(chainArr, i => voiced[Math.Min(To48(i), n - 1)], d44);
Console.WriteLine($"App chain voice level: {Db(vOut44):0.0} dBFS (raw model {Db(voiceOut):0.0} dBFS)");
Console.WriteLine($"App chain gap noise reduction: {Db(gIn44) - Db(gOut44):0.0} dB (chain latency {d44 * 1000.0 / 44100:0} ms)");

Directory.CreateDirectory(outDir);
WriteWav(Path.Combine(outDir, "bench_noisy.wav"), noisy, sr);
WriteWav(Path.Combine(outDir, "bench_denoised.wav"), outp, sr);
WriteWav(Path.Combine(outDir, "bench_appchain_44k.wav"), chainArr, 44100);
Console.WriteLine($"Wrote bench_noisy.wav and bench_denoised.wav to {outDir}");

bool IsOn(int i) => i < n && ((double)i / sr % 1.0) < 0.5;
bool Inner(int i) { double p = (double)i / sr % 1.0; return p > 0.6 && p < 0.95 && i > sr; }

(float[]? output, double rtf) TimeDevice(bool gpu, float[] input)
{
    using var d = new DeepFilterDenoiser(model, gpu);
    if (gpu && !d.OnGpu)
    {
        Console.WriteLine($"GPU (DirectML): unavailable: {d.GpuError}");
        return (null, 0);
    }
    const int fs = DeepFilterDenoiser.FrameSize;
    var o = new float[input.Length];
    for (int w = 0; w < 50; w++) d.Process(input.AsSpan(0, fs), o.AsSpan(0, fs)); // warm-up
    d.Reset();
    var frameMs = new List<double>();
    var total = Stopwatch.StartNew();
    for (int i = 0; i + fs <= input.Length; i += fs)
    {
        long t0 = Stopwatch.GetTimestamp();
        d.Process(input.AsSpan(i, fs), o.AsSpan(i, fs));
        frameMs.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
    }
    total.Stop();
    frameMs.Sort();
    double r = total.Elapsed.TotalSeconds / ((double)input.Length / DeepFilterDenoiser.SampleRate);
    double P(double q) => frameMs[Math.Min(frameMs.Count - 1, (int)(q * frameMs.Count))];
    int late = frameMs.Count(x => x > 10.0);
    Console.WriteLine($"{d.DeviceName,-15}: real-time factor {r:0.000}, per 10 ms frame median {P(0.5):0.00} ms, p99 {P(0.99):0.00} ms, max {frameMs[^1]:0.00} ms, frames over 10 ms: {late}");
    return (o, r);
}

static double Rms(float[] x, Func<int, bool> sel, int lag)
{
    double s = 0; long c = 0;
    for (int i = 0; i + lag < x.Length; i++)
        if (sel(i)) { double v = x[i + lag]; s += v * v; c++; }
    return c == 0 ? 0 : Math.Sqrt(s / c);
}
static double Db(double rms) => 20 * Math.Log10(Math.Max(rms, 1e-9));

static int BestLag(float[] a, float[] b, int min, int max)
{
    int best = 0; double bestV = double.MinValue;
    int len = Math.Min(a.Length, b.Length) - max;
    for (int lag = min; lag <= max; lag += 1)
    {
        double s = 0;
        for (int i = 0; i < len; i += 4) s += a[i] * b[i + lag];
        if (s > bestV) { bestV = s; best = lag; }
    }
    return best;
}

static float[] Resample(float[] x, int from, int to)
{
    var src = new ArraySampleProvider(x, from);
    var rs = new WdlResamplingSampleProvider(src, to);
    var res = new List<float>();
    var tmp = new float[4096];
    int r;
    while ((r = rs.Read(tmp)) > 0) res.AddRange(tmp.AsSpan(0, r).ToArray());
    return res.ToArray();
}

static void WriteWav(string path, float[] x, int rate)
{
    using var w = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(rate, 1));
    w.WriteSamples(x, 0, x.Length);
}

sealed class ArraySampleProvider(float[] data, int rate) : ISampleProvider
{
    private int _pos;
    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(rate, 1);
    public int Read(Span<float> buffer)
    {
        int n = Math.Min(buffer.Length, data.Length - _pos);
        data.AsSpan(_pos, n).CopyTo(buffer);
        _pos += n;
        return n;
    }
}
