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
    private Forms.ToolStripMenuItem? _trayMic, _trayIncoming;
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

        MicCard.Initialize(
            "Microphone",
            "Cleans your mic, then sends it to a virtual cable. In Discord, Zoom or Teams, pick \"CABLE Output\" as your microphone.",
            _settings.Mic, _catalog, ModelPath, MicDefaults);

        IncomingCard.Initialize(
            "Incoming audio",
            "Cleans what other people send you. Set your call app's speaker to \"CABLE-A Input\", and NoiseCut plays the cleaned audio on your real speakers.",
            _settings.Incoming, _catalog, ModelPath, IncomingDefaults);

        MicCard.SettingsChanged += ScheduleSave;
        IncomingCard.SettingsChanged += ScheduleSave;
        MicCard.ActiveChanged += _ => UpdateTray();
        IncomingCard.ActiveChanged += _ => UpdateTray();

        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); _settings.Save(); };
        _timer.Tick += (_, _) => { MicCard.Tick(); IncomingCard.Tick(); };
        _timer.Start();

        UpdateSetupBanner();
        CreateTray();
    }

    // Mic: real microphone -> "CABLE Input" (VB-Cable), falling back to "CABLE-B Input".
    private (string?, string?) MicDefaults(IReadOnlyList<AudioDeviceInfo> inputs, IReadOnlyList<AudioDeviceInfo> outputs)
    {
        var defMic = _catalog.DefaultId(DataFlow.Capture);
        string? input = inputs.FirstOrDefault(d => d.Id == defMic && !d.IsVirtualCable)?.Id
                        ?? inputs.FirstOrDefault(d => !d.IsVirtualCable)?.Id;
        string? output = (DeviceCatalog.FindCable(outputs, "", "Input") ?? DeviceCatalog.FindCable(outputs, "-B", "Input"))?.Id;
        return (input, output);
    }

    // Incoming: "CABLE-A Output" (what apps play into CABLE-A Input) -> real speakers.
    private (string?, string?) IncomingDefaults(IReadOnlyList<AudioDeviceInfo> inputs, IReadOnlyList<AudioDeviceInfo> outputs)
    {
        string? input = DeviceCatalog.FindCable(inputs, "-A", "Output")?.Id;
        var defSpk = _catalog.DefaultId(DataFlow.Render);
        string? output = outputs.FirstOrDefault(d => d.Id == defSpk && !d.IsVirtualCable)?.Id
                         ?? outputs.FirstOrDefault(d => !d.IsVirtualCable)?.Id;
        return (input, output);
    }

    private void UpdateSetupBanner()
    {
        var outputs = _catalog.Outputs();
        bool hasCable = DeviceCatalog.FindCable(outputs, "", "Input") != null || DeviceCatalog.FindCable(outputs, "-B", "Input") != null;
        bool hasCableA = DeviceCatalog.FindCable(outputs, "-A", "Input") != null;
        var notes = new List<string>();
        if (ModelPath == null)
            notes.Add("The AI model (Models\\denoiser_model.onnx) is missing, so audio passes through unprocessed.");
        if (!hasCable)
            notes.Add("No virtual mic cable found. Install VB-Audio Virtual Cable (vb-audio.com/Cable) for the microphone route.");
        if (!hasCableA)
            notes.Add("For incoming audio you need a second cable. Install VB-Cable A+B from the same page, or pick any spare virtual cable as the source.");
        if (notes.Count > 0) notes.Add("Then click Refresh devices.");
        SetupBanner.Visibility = notes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SetupText.Text = string.Join("\n", notes);
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        MicCard.RefreshDevices(MicDefaults);
        IncomingCard.RefreshDevices(IncomingDefaults);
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
        _trayIncoming = new Forms.ToolStripMenuItem("Clean incoming audio", null, (_, _) => IncomingCard.SetPower(!IncomingCard.IsActive));
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open NoiseCut", null, (_, _) => ShowFromTray());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_trayMic);
        menu.Items.Add(_trayIncoming);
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
        _trayIncoming!.Checked = IncomingCard.IsActive;
        var on = new List<string>();
        if (MicCard.IsActive) on.Add("mic");
        if (IncomingCard.IsActive) on.Add("incoming");
        _tray.Text = on.Count == 0 ? "NoiseCut: off" : $"NoiseCut: cleaning {string.Join(" + ", on)}";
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
        IncomingCard.Shutdown();
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
        _catalog.Dispose();
        Close();
        Application.Current.Shutdown();
    }
}
