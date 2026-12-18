namespace CS2A.Helper.Desktop;

public partial class App : System.Windows.Application
{
    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        base.OnStartup(e);
        var gate = new LicenseWindow();
        MainWindow = gate;
        gate.Show();
    }
}
