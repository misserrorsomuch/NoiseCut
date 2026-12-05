using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using NoiseCut.Audio;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace NoiseCut;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly DeviceCatalog _catalog = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private Forms.NotifyIcon? _tray;
    private Forms.ToolStripMenuItem? _trayMic;
    private bool _quitting;

    public static string? ModelPath
    {
        get
        {
            var p = Path.Combine(AppContext.BaseDirectory, "Models", "denoiser_model.onnx");
            return File.Exists(p) ? p : null;
        }
    }

    public MainWindow()
    {
        InitializeComponent();

        MicCard.Initialize("Microphone", MicSubtitle(), _settings.Mic, _catalog, ModelPath, MicDefaults);

        // The incoming-audio route is disabled. Its saved settings (_settings.Incoming) are
        // kept in settings.json but never read, so it can't start.

        MicCard.SettingsChanged += ScheduleSave;
        MicCard.ActiveChanged += _ => UpdateTray();

        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); _settings.Save(); };
        _timer.Tick += (_, _) => MicCard.Tick();
        _timer.Start();

        UpdateSetupBanner();
        CreateTray();
    }

    // Mic: real microphone -> "CABLE Input" (VB-Cable), falling back to "CABLE-B Input", then "CABLE-A Input".
    private (string?, string?) MicDefaults(IReadOnlyList<AudioDeviceInfo> inputs, IReadOnlyList<AudioDeviceInfo> outputs)
    {
        var defMic = _catalog.DefaultId(DataFlow.Capture);
        string? input = inputs.FirstOrDefault(d => d.Id == defMic && !d.IsVirtualCable)?.Id
                        ?? inputs.FirstOrDefault(d => !d.IsVirtualCable)?.Id;
        string? output = DeviceCatalog.FindMicCable(inputs, outputs)?.input.Id;
        return (input, output);
    }

    // Names the cable's recording side that apps should pick, e.g. "CABLE-B Output".
    private string MicSubtitle()
    {
        var cable = DeviceCatalog.FindMicCable(_catalog.Inputs(), _catalog.Outputs());
        string source = cable?.output?.Name is { } name ? name.Split(" (")[0] : "CABLE Output";
        return $"Cleans your mic, then sends it to a virtual cable. In Discord, Zoom or Teams, pick \"{source}\" as your microphone.";
    }

    private void UpdateSetupBanner()
    {
        bool hasCable = DeviceCatalog.FindMicCable(_catalog.Inputs(), _catalog.Outputs()) != null;
        var notes = new List<string>();
        if (ModelPath == null)
            notes.Add("The AI model (Models\\denoiser_model.onnx) is missing, so audio passes through unprocessed.");
        if (!hasCable)
        {
            notes.Add("No virtual mic cable found. Install VB-Audio Virtual Cable (vb-audio.com/Cable) for the microphone route.");
            notes.Add("Then click Refresh devices.");
        }
        SetupBanner.Visibility = notes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SetupText.Text = string.Join("\n", notes);
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        MicCard.RefreshDevices(MicDefaults);
        MicCard.Subtitle = MicSubtitle();
        UpdateSetupBanner();
    }

    private void ScheduleSave()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    // ---------- Tray ----------

    private void CreateTray()
    {
        _trayMic = new Forms.ToolStripMenuItem("Clean microphone", null, (_, _) => MicCard.SetPower(!MicCard.IsActive));
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open NoiseCut", null, (_, _) => ShowFromTray());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_trayMic);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => Quit());

        _tray = new Forms.NotifyIcon
        {
            Icon = MakeIcon(),
            Text = "NoiseCut",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) ShowFromTray(); };
        UpdateTray();
    }

    private void UpdateTray()
    {
        if (_tray == null) return;
        _trayMic!.Checked = MicCard.IsActive;
        _tray.Text = MicCard.IsActive ? "NoiseCut: cleaning mic" : "NoiseCut: off";
    }

    private static Drawing.Icon MakeIcon()
    {
        using var bmp = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);
            using var bg = new Drawing.SolidBrush(Drawing.Color.FromArgb(0x4F, 0xD1, 0xA5));
            g.FillEllipse(bg, 1, 1, 30, 30);
            using var pen = new Drawing.Pen(Drawing.Color.FromArgb(0x0B, 0x1F, 0x18), 3) { StartCap = Drawing.Drawing2D.LineCap.Round, EndCap = Drawing.Drawing2D.LineCap.Round };
            int[] heights = [6, 14, 20, 14, 6];
            for (int i = 0; i < heights.Length; i++)
            {
                int x = 8 + i * 4;
                g.DrawLine(pen, x, 16 - heights[i] / 2, x, 16 + heights[i] / 2);
            }
        }
        return Drawing.Icon.FromHandle(bmp.GetHicon());
    }

    public void StartHidden()
    {
        // Create the window handle without showing it so the tray and timers work.
        new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle();
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_quitting)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    private void Quit()
    {
        _quitting = true;
        _settings.Save();
        MicCard.Shutdown();
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
        _catalog.Dispose();
        Close();
        Application.Current.Shutdown();
    }
}
