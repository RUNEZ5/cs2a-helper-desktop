using System.IO;
using CefSharp;

namespace CS2A.Helper.Desktop;

public partial class App : System.Windows.Application
{
    private bool _cefInitialized;
    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        base.OnStartup(e);

        var chromiumRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CS2A Helper", "Chromium");
        Directory.CreateDirectory(chromiumRoot);

        var settings = new CefSharp.Wpf.CefSettings
        {
            RootCachePath = chromiumRoot,
            PersistSessionCookies = true,
            LogFile = Path.Combine(chromiumRoot, "cef.log"),
            LogSeverity = LogSeverity.Warning
        };
        settings.CefCommandLineArgs.Add("disable-quic", "1");
        settings.CefCommandLineArgs.Add("force-webrtc-ip-handling-policy", "disable_non_proxied_udp");

        if (!Cef.Initialize(settings, performDependencyCheck: true))
            throw new InvalidOperationException("Не удалось запустить встроенный Chromium.");

        var gate = new LicenseWindow();
        MainWindow = gate;
        gate.Show();
    }

    protected override void OnExit(System.Windows.ExitEventArgs e)
    {
        try { Cef.Shutdown(); } catch { }
        base.OnExit(e);
    }
}
