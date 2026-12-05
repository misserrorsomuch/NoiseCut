using NAudio.CoreAudioApi;

namespace NoiseCut.Audio;

public sealed record AudioDeviceInfo(string Id, string Name, bool IsVirtualCable)
{
    public override string ToString() => Name;
}

/// <summary>Lists WASAPI endpoints and picks sensible defaults around VB-Audio cables.</summary>
public sealed class DeviceCatalog : IDisposable
{
    private readonly MMDeviceEnumerator _enum = new();

    public IReadOnlyList<AudioDeviceInfo> Inputs() => List(DataFlow.Capture);
    public IReadOnlyList<AudioDeviceInfo> Outputs() => List(DataFlow.Render);

    public MMDevice? Get(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        try { return _enum.GetDevice(id); } catch { return null; }
    }

    private IReadOnlyList<AudioDeviceInfo> List(DataFlow flow)
    {
        var list = new List<AudioDeviceInfo>();
        foreach (var d in _enum.EnumerateAudioEndPoints(flow, DeviceState.Active))
        {
            string name;
            try { name = d.FriendlyName; } catch { continue; }
            list.Add(new AudioDeviceInfo(d.ID, name, IsCable(name)));
        }
        return list.OrderBy(d => d.IsVirtualCable).ThenBy(d => d.Name).ToList();
    }

    public string? DefaultId(DataFlow flow)
    {
        try { return _enum.GetDefaultAudioEndpoint(flow, Role.Communications).ID; } catch { return null; }
    }

    public static bool IsCable(string name) =>
        name.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("CABLE", StringComparison.OrdinalIgnoreCase);

    // VB-Cable naming: render endpoint "CABLE Input", capture endpoint "CABLE Output";
    // the A+B pack adds "CABLE-A Input/Output" and "CABLE-B Input/Output".
    public static AudioDeviceInfo? FindCable(IEnumerable<AudioDeviceInfo> devices, string suffix, string side) =>
        devices.FirstOrDefault(d => d.Name.Contains($"CABLE{suffix} {side}", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The cable for the mic route: NoiseCut plays into <c>input</c> (a render endpoint) and other
    /// apps record from <c>output</c> (its capture side, null if missing). Tries the plain cable,
    /// then B, then A.
    /// </summary>
    public static (AudioDeviceInfo input, AudioDeviceInfo? output)? FindMicCable(
        IEnumerable<AudioDeviceInfo> inputs, IEnumerable<AudioDeviceInfo> outputs)
    {
        foreach (var suffix in new[] { "", "-B", "-A" })
        {
            var input = FindCable(outputs, suffix, "Input");
            if (input != null) return (input, FindCable(inputs, suffix, "Output"));
        }
        return null;
    }

    /// <summary>
    /// The cable for the incoming route: other apps play into <c>input</c> (a render endpoint) and
    /// NoiseCut records from <c>output</c> (its capture side). Tries A, then B, then the plain
    /// cable, skipping the cable whose render side is <paramref name="excludeInputId"/> (the one the
    /// mic route plays into), so the two routes never share a cable. Needs both sides present.
    /// </summary>
    public static (AudioDeviceInfo input, AudioDeviceInfo output)? FindIncomingCable(
        IEnumerable<AudioDeviceInfo> inputs, IEnumerable<AudioDeviceInfo> outputs, string? excludeInputId)
    {
        foreach (var suffix in new[] { "-A", "-B", "" })
        {
            var input = FindCable(outputs, suffix, "Input");
            if (input == null || input.Id == excludeInputId) continue;
            var output = FindCable(inputs, suffix, "Output");
            if (output != null) return (input, output);
        }
        return null;
    }

    public void Dispose() => _enum.Dispose();
}
