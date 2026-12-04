using System.Text.Json;

namespace NoiseCut;

public sealed class RouteSettings
{
    public bool Active { get; set; }
    public bool Denoise { get; set; } = true;
    public string? InputId { get; set; }
    public string? OutputId { get; set; }
    /// <summary>Suppression strength 0..100. 100 = unlimited attenuation.</summary>
    public double Strength { get; set; } = 100;
    public double GainDb { get; set; }
    /// <summary>Run the AI model on the GPU (DirectML). Experimental; falls back to the CPU.</summary>
    public bool UseGpu { get; set; }
}

public sealed class AppSettings
{
    public RouteSettings Mic { get; set; } = new();
    /// <summary>Incoming-audio route: disabled. Kept only so existing settings.json files keep it; never read.</summary>
    public RouteSettings Incoming { get; set; } = new();
    public bool StartMinimized { get; set; }

    private static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NoiseCut");
    private static string FilePath => Path.Combine(Dir, "settings.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new();
        }
        catch { }
        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch { }
    }

    /// <summary>
    /// Strength slider -> DeepFilterNet attenuation limit. 100 % = 0 dB (no limit),
    /// lower values cap how far noise is pushed down (6..60 dB), which sounds more natural.
    /// </summary>
    public static float StrengthToAttenLimitDb(double strength) =>
        strength >= 99.5 ? 0f : (float)(6 + strength / 100.0 * 54);
}
