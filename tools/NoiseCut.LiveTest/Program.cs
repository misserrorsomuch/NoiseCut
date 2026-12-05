using NAudio.CoreAudioApi;
using NAudio.Wave;
using NoiseCut.Audio;

// Usage: NoiseCut.LiveTest <outDir> [seconds]
// Mic route on real devices: the app's saved mic (else the default comms mic) -> NoiseCut ->
// "CABLE Input" (else "CABLE-B Input", else "CABLE-A Input", as the app picks).
// Records the raw mic and that cable's output at the same time, then compares noise floors.
// First ~2/3 of the run has AI on, the rest is bypass (route check: levels should match).
string outDir = args.Length > 0 ? args[0] : AppContext.BaseDirectory;
double total = args.Length > 1 ? double.Parse(args[1]) : 15;
double switchAt = total * 2 / 3;
Directory.CreateDirectory(outDir);

using var cat = new DeviceCatalog();
var inputs = cat.Inputs();
var outputs = cat.Outputs();
var defMicId = cat.DefaultId(DataFlow.Capture);
string? savedMicId = null;
try
{
    var settingsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NoiseCut", "settings.json");
    using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(settingsPath));
    savedMicId = doc.RootElement.GetProperty("Mic").GetProperty("InputId").GetString();
}
catch { } // no settings yet: fall back to the default mic
var mic = inputs.FirstOrDefault(d => d.Id == savedMicId && !d.IsVirtualCable)
          ?? inputs.FirstOrDefault(d => d.Id == defMicId && !d.IsVirtualCable)
          ?? inputs.First(d => !d.IsVirtualCable);
var cable = DeviceCatalog.FindMicCable(inputs, outputs) ?? throw new Exception("No VB-Cable found (CABLE, CABLE-B or CABLE-A Input)");
var cableIn = cable.input;
var cableOut = cable.output ?? throw new Exception($"Found {cableIn.Name} but not its Output side");
Console.WriteLine($"Mic:        {mic.Name}");
Console.WriteLine($"Route to:   {cableIn.Name}");
Console.WriteLine($"Record from:{cableOut.Name}");

string rawPath = Path.Combine(outDir, "live_mic_raw.wav");
string cleanPath = Path.Combine(outDir, "live_cable_output.wav");
using (var rawRec = StartRecorder(cat.Get(mic.Id)!, rawPath, out var rawW))
using (var cabRec = StartRecorder(cat.Get(cableOut.Id)!, cleanPath, out var cabW))
using (var pipe = new AudioPipeline("Mic"))
{
    Console.WriteLine($"Mic format: {rawRec.WaveFormat}; cable capture format: {cabRec.WaveFormat}");
    string? fault = null;
    pipe.Faulted += m => fault = m;
    var model = Path.Combine(AppContext.BaseDirectory, "Models", "denoiser_model.onnx");
    pipe.Start(cat.Get(mic.Id)!, cat.Get(cableIn.Id)!, model);
    Console.WriteLine($"Pipeline running (model loaded: {pipe.HasModel}; {pipe.DeviceLatencyInfo}). AI ON for {switchAt:0}s, then bypass.");

    var sw = System.Diagnostics.Stopwatch.StartNew();
    double nextReport = 1;
    pipe.TakeLoad();
    while (sw.Elapsed.TotalSeconds < total)
    {
        Thread.Sleep(50);
        double t = sw.Elapsed.TotalSeconds;
        if (pipe.DenoiseEnabled && t >= switchAt) { pipe.DenoiseEnabled = false; Console.WriteLine($"[{t:0.0}s] AI bypassed"); }
        if (t >= nextReport)
        {
            nextReport += 2.5;
            Console.WriteLine($"[{t:0.0}s] load {pipe.TakeLoad() * 100:0}% buffer {pipe.Buffered.TotalMilliseconds:0} ms underruns {pipe.Underruns} overruns {pipe.Overruns} running {pipe.IsRunning}");
        }
        if (fault != null) { Console.WriteLine("FAULT: " + fault); break; }
    }
    pipe.Stop();
    rawRec.StopRecording(); cabRec.StopRecording();
    Thread.Sleep(200);
    rawW.Dispose(); cabW.Dispose();
}

var raw = ReadMono48(rawPath);
var cab = ReadMono48(cleanPath);
int lag = BestLag(raw, cab, 0, 48000 / 2);
Console.WriteLine($"\nRoute latency (mic -> cable output, cross-correlation): {lag / 48.0:0} ms");

Report("AI ON ", 1.5, switchAt - 0.5);
Report("BYPASS", switchAt + 1, total - 0.5);

void Report(string label, double from, double to)
{
    var r = Stats(raw, from, to, 0);
    var c = Stats(cab, from, to, lag);
    Console.WriteLine($"{label}  raw mic: floor {r.floor,6:0.0} dBFS  median {r.median,6:0.0}  peak {r.peak,6:0.0}");
    Console.WriteLine($"{label}  cleaned: floor {c.floor,6:0.0} dBFS  median {c.median,6:0.0}  peak {c.peak,6:0.0}   floor change {c.floor - r.floor:+0.0;-0.0} dB");
}

Console.WriteLine($"\nRecordings: {rawPath}\n            {cleanPath}");

static WasapiCapture StartRecorder(MMDevice dev, string path, out WaveFileWriter writer)
{
    var cap = new WasapiCapture(dev, true, 10);
    var w = new WaveFileWriter(path, cap.WaveFormat);
    cap.DataAvailable += (_, e) => { lock (w) w.Write(e.BufferSpan[..e.BytesRecorded]); };
    cap.StartRecording();
    writer = w;
    return cap;
}

static float[] ReadMono48(string path)
{
    using var r = new AudioFileReader(path);
    ISampleProvider sp = new DownmixToMono(r);
    if (sp.WaveFormat.SampleRate != 48000) sp = new NAudio.Wave.SampleProviders.WdlResamplingSampleProvider(sp, 48000);
    var all = new List<float>();
    var buf = new float[48000];
    int n;
    while ((n = sp.Read(buf)) > 0) all.AddRange(buf.AsSpan(0, n).ToArray());
    return all.ToArray();
}

static (double floor, double median, double peak) Stats(float[] x, double from, double to, int lag)
{
    int frame = 960; // 20 ms
    var rms = new List<double>();
    double peak = 0;
    for (int s = (int)(from * 48000) + lag; s + frame <= Math.Min(x.Length, (int)(to * 48000) + lag); s += frame)
    {
        double acc = 0;
        for (int i = 0; i < frame; i++) { acc += x[s + i] * x[s + i]; peak = Math.Max(peak, Math.Abs(x[s + i])); }
        rms.Add(Math.Sqrt(acc / frame));
    }
    if (rms.Count == 0) return (double.NaN, double.NaN, double.NaN);
    rms.Sort();
    static double Db(double v) => 20 * Math.Log10(Math.Max(v, 1e-9));
    return (Db(rms[rms.Count / 10]), Db(rms[rms.Count / 2]), Db(peak));
}

static int BestLag(float[] a, float[] b, int min, int max)
{
    int best = 0; double bestV = double.MinValue;
    int len = Math.Min(a.Length, b.Length - max);
    for (int lag = min; lag <= max; lag += 24)
    {
        double s = 0;
        for (int i = 0; i < len; i += 8) s += a[i] * b[i + lag];
        if (s > bestV) { bestV = s; best = lag; }
    }
    return best;
}
