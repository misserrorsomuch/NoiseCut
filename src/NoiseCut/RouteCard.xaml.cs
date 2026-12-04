using System.Windows;
using System.Windows.Controls;
using NoiseCut.Audio;

namespace NoiseCut;

public partial class RouteCard : UserControl
{
    private AudioPipeline _pipeline = null!;
    private RouteSettings _settings = null!;
    private DeviceCatalog _catalog = null!;
    private string? _modelPath;
    private bool _loading = true;
    private int _loadTicks;

    public event Action? SettingsChanged;
    public event Action<bool>? ActiveChanged;

    public RouteCard() => InitializeComponent();

    public bool IsActive => _pipeline?.IsRunning ?? false;

    public void Initialize(string title, string subtitle, RouteSettings settings, DeviceCatalog catalog,
                           string? modelPath, Func<IReadOnlyList<AudioDeviceInfo>, IReadOnlyList<AudioDeviceInfo>, (string? input, string? output)> defaults)
    {
        TitleText.Text = title;
        SubtitleText.Text = subtitle;
        _settings = settings;
        _catalog = catalog;
        _modelPath = modelPath;
        _pipeline = new AudioPipeline(title);
        _pipeline.Faulted += msg => Dispatcher.BeginInvoke(() =>
        {
            _pipeline.Stop();
            SetPower(false);
            StatusText.Text = msg;
        });

        _loading = true;
        RefreshDevices(defaults);
        DenoiseBox.IsChecked = settings.Denoise;
        GpuBox.IsChecked = settings.UseGpu;
        _pipeline.UseGpu = settings.UseGpu;
        StrengthSlider.Value = settings.Strength;
        GainSlider.Value = settings.GainDb;
        ApplyParams();
        _loading = false;

        if (settings.Active) SetPower(true);
        else UpdateStatus();
    }

    public void RefreshDevices(Func<IReadOnlyList<AudioDeviceInfo>, IReadOnlyList<AudioDeviceInfo>, (string? input, string? output)>? defaults = null)
    {
        bool wasLoading = _loading;
        _loading = true;
        var inputs = _catalog.Inputs();
        var outputs = _catalog.Outputs();
        InputBox.ItemsSource = inputs;
        OutputBox.ItemsSource = outputs;

        var (defIn, defOut) = defaults?.Invoke(inputs, outputs) ?? (null, null);
        InputBox.SelectedItem = inputs.FirstOrDefault(d => d.Id == _settings.InputId) ?? inputs.FirstOrDefault(d => d.Id == defIn);
        OutputBox.SelectedItem = outputs.FirstOrDefault(d => d.Id == _settings.OutputId) ?? outputs.FirstOrDefault(d => d.Id == defOut);
        _settings.InputId = (InputBox.SelectedItem as AudioDeviceInfo)?.Id;
        _settings.OutputId = (OutputBox.SelectedItem as AudioDeviceInfo)?.Id;
        _loading = wasLoading;
    }

    public void SetPower(bool on)
    {
        if (Power.IsChecked != on) Power.IsChecked = on; // raises Power_Changed
        else Power_Changed(this, new RoutedEventArgs());
    }

    private void Power_Changed(object sender, RoutedEventArgs e)
    {
        if (_pipeline == null) return;
        bool on = Power.IsChecked == true;
        if (on) StartPipeline();
        else _pipeline.Stop();
        _settings.Active = Power.IsChecked == true;
        UpdateStatus();
        SettingsChanged?.Invoke();
        ActiveChanged?.Invoke(_pipeline.IsRunning);
    }

    private void StartPipeline()
    {
        var inDev = _catalog.Get((InputBox.SelectedItem as AudioDeviceInfo)?.Id);
        var outDev = _catalog.Get((OutputBox.SelectedItem as AudioDeviceInfo)?.Id);
        if (inDev == null || outDev == null)
        {
            Power.IsChecked = false;
            StatusText.Text = "Pick an input and an output device first.";
            return;
        }
        try
        {
            _pipeline.Start(inDev, outDev, _modelPath);
            ApplyParams();
        }
        catch (Exception ex)
        {
            Power.IsChecked = false;
            StatusText.Text = $"Couldn't start: {ex.Message}";
        }
    }

    private void Device_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        _settings.InputId = (InputBox.SelectedItem as AudioDeviceInfo)?.Id;
        _settings.OutputId = (OutputBox.SelectedItem as AudioDeviceInfo)?.Id;
        if (_pipeline.IsRunning) StartPipeline(); // restart on new devices
        UpdateStatus();
        SettingsChanged?.Invoke();
    }

    private void Denoise_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _settings.Denoise = DenoiseBox.IsChecked == true;
        ApplyParams();
        SettingsChanged?.Invoke();
    }

    private void Gpu_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _settings.UseGpu = GpuBox.IsChecked == true;
        _pipeline.UseGpu = _settings.UseGpu;
        if (_pipeline.IsRunning) StartPipeline(); // the model session is created at start
        SettingsChanged?.Invoke();
    }

    private void Strength_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        StrengthText.Text = $"{StrengthSlider.Value:0}%";
        if (_loading) return;
        _settings.Strength = StrengthSlider.Value;
        ApplyParams();
        SettingsChanged?.Invoke();
    }

    private void Gain_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        GainText.Text = $"{GainSlider.Value:+0;-0;0} dB";
        if (_loading) return;
        _settings.GainDb = Math.Round(GainSlider.Value, 1);
        ApplyParams();
        SettingsChanged?.Invoke();
    }

    private void ApplyParams()
    {
        if (_pipeline == null) return;
        _pipeline.DenoiseEnabled = DenoiseBox.IsChecked == true;
        _pipeline.AttenuationLimitDb = AppSettings.StrengthToAttenLimitDb(StrengthSlider.Value);
        _pipeline.Gain = (float)Math.Pow(10, GainSlider.Value / 20.0);
        StrengthSlider.IsEnabled = DenoiseBox.IsChecked == true;
    }

    public void SetDenoise(bool on) => DenoiseBox.IsChecked = on;
    public bool DenoiseOn => DenoiseBox.IsChecked == true;

    /// <summary>Called ~20x/s from the main window timer.</summary>
    public void Tick()
    {
        if (!_pipeline.IsRunning)
        {
            InMeter.Value = OutMeter.Value = 0;
            return;
        }
        var (pin, pout) = _pipeline.TakePeaks();
        InMeter.Value = Smooth(InMeter.Value, ToMeter(pin));
        OutMeter.Value = Smooth(OutMeter.Value, ToMeter(pout));
        if (++_loadTicks >= 20)
        {
            _loadTicks = 0;
            double load = _pipeline.TakeLoad();
            string model = !_pipeline.HasModel ? "No AI model found, passing audio through"
                : _pipeline.GpuError != null ? $"GPU unavailable, using CPU ({_pipeline.GpuError}) · AI time {load * 100:0}% of real time"
                : $"AI on {_pipeline.DeviceName} · AI time {load * 100:0}% of real time";
            StatusText.Text = $"Running · {model} · buffer {_pipeline.Buffered.TotalMilliseconds:0} ms";
        }
    }

    private void UpdateStatus()
    {
        if (_pipeline.IsRunning) { StatusText.Text = "Starting…"; return; }
        if (StatusText.Text.StartsWith("Couldn't") || StatusText.Text.StartsWith("Pick")) return;
        StatusText.Text = "Stopped";
    }

    private static double ToMeter(float peak) =>
        peak <= 1e-5f ? 0 : Math.Clamp((20 * Math.Log10(peak) + 60) / 60, 0, 1);

    private static double Smooth(double current, double target) =>
        target > current ? target : current * 0.8 + target * 0.2;

    public void Shutdown() => _pipeline?.Dispose();
}
