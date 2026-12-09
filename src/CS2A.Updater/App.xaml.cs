using System.Windows;
namespace CS2A.Updater;
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Length < 4) { Shutdown(2); return; }
        var window = new UpdateWindow(e.Args);
        MainWindow = window;
        window.Show();
    }
}