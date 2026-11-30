using System.Windows;

namespace NoiseCut;

public partial class App : Application
{
    private Mutex? _single;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _single = new Mutex(true, "NoiseCut.SingleInstance", out bool first);
        if (!first)
        {
            MessageBox.Show("NoiseCut is already running. Look for it in the system tray.", "NoiseCut");
            Shutdown();
            return;
        }

        bool minimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        var window = new MainWindow();
        if (minimized) window.StartHidden();
        else window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _single?.Dispose();
        base.OnExit(e);
    }
}
