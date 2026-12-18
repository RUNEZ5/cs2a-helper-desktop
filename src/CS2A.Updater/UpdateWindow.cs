using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace CS2A.Updater;

public sealed class UpdateWindow : Window
{
    private readonly string[] _args;
    private readonly TextBlock _status;
    private readonly TextBlock _detail;
    private readonly ProgressBar _progress;
    private readonly Button _close;
    private bool _finished;

    public UpdateWindow(string[] args)
    {
        _args = args;
        Title = "CS2A Helper · Обновление";
        Width = 520; Height = 290;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
        Background = new SolidColorBrush(Color.FromRgb(8, 13, 22));
        Foreground = Brushes.White;
        ShowInTaskbar = true;
        var root = new Border { Background = new SolidColorBrush(Color.FromRgb(16, 27, 41)), BorderBrush = new SolidColorBrush(Color.FromRgb(56, 83, 111)), BorderThickness = new Thickness(1), Padding = new Thickness(32) };
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = "CS2A HELPER  /  UPDATE", Foreground = new SolidColorBrush(Color.FromRgb(134, 184, 232)), FontSize = 11, FontWeight = FontWeights.Bold, Margin = new Thickness(0,0,0,18) });
        stack.Children.Add(new TextBlock { Text = "Устанавливаем обновление", FontSize = 23, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0,0,0,8) });
        _status = new TextBlock { Text = "Подготовка…", Foreground = new SolidColorBrush(Color.FromRgb(195, 207, 220)), FontSize = 13, Margin = new Thickness(0,0,0,5) };
        stack.Children.Add(_status);
        _detail = new TextBlock { Text = "Не закрывайте это окно.", Foreground = new SolidColorBrush(Color.FromRgb(126, 145, 165)), FontSize = 11, Margin = new Thickness(0,0,0,20) };
        stack.Children.Add(_detail);
        _progress = new ProgressBar { Height = 7, IsIndeterminate = true, Foreground = new SolidColorBrush(Color.FromRgb(134,184,232)), Background = new SolidColorBrush(Color.FromRgb(39,52,68)), Margin = new Thickness(0,0,0,22) };
        stack.Children.Add(_progress);
        _close = new Button { Content = "ЗАКРЫТЬ", IsEnabled = false, HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(22,9,22,9), Background = new SolidColorBrush(Color.FromRgb(32,42,56)), Foreground = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(53,67,85)), BorderThickness = new Thickness(1) };
        _close.Click += (_,_) => Close();
        stack.Children.Add(_close);
        root.Child = stack; Content = root;
        Loaded += async (_,_) => await ApplyAsync();
    }

    private async Task ApplyAsync()
    {
        string archive = _args[1], installDir = _args[2], exe = _args[3];
        try
        {
            if (int.TryParse(_args[0], out var pid))
            {
                _status.Text = "Ожидаем закрытия приложения…";
                try { using var process = Process.GetProcessById(pid); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2)); }
                catch (ArgumentException) { }
            }
            _status.Text = "Распаковываем файлы…";
            string stage = Path.Combine(Path.GetTempPath(), "CS2A-stage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            await Task.Run(() => ZipFile.ExtractToDirectory(archive, stage, true));
            var files = Directory.GetFiles(stage, "*", SearchOption.AllDirectories);
            _progress.IsIndeterminate = false; _progress.Minimum = 0; _progress.Maximum = Math.Max(1,files.Length);
            _status.Text = "Заменяем файлы приложения…";
            int done = 0;
            foreach (var source in files)
            {
                var relative = Path.GetRelativePath(stage, source);
                var target = Path.Combine(installDir, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await Task.Run(() => File.Copy(source, target, true));
                _progress.Value = ++done;
                _detail.Text = $"{done} / {files.Length}";
            }
            Directory.Delete(stage, true);

            // The updater archive carries Microsoft's official Evergreen bootstrapper.
            // Running it on every update is safe/idempotent: it installs the runtime if
            // missing and repairs/updates it when required.
            var webViewBootstrapper = Path.Combine(installDir, "WebView2Bootstrapper.exe");
            if (File.Exists(webViewBootstrapper))
            {
                _status.Text = "Проверяем браузерный компонент WebView2…";
                _detail.Text = "Если WebView2 Runtime отсутствует, сейчас установим его.";
                using var runtimeInstaller = Process.Start(new ProcessStartInfo
                {
                    FileName = webViewBootstrapper,
                    Arguments = "/silent /install",
                    UseShellExecute = true
                }) ?? throw new InvalidOperationException("Не удалось запустить установщик WebView2 Runtime.");
                await runtimeInstaller.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(4));
                if (runtimeInstaller.ExitCode != 0 && runtimeInstaller.ExitCode != 3010)
                    throw new InvalidOperationException($"Установка WebView2 Runtime завершилась с кодом {runtimeInstaller.ExitCode}.");
            }

            try { File.Delete(archive); } catch { }
            _status.Text = "Обновление установлено";
            _detail.Text = "Запускаем новую версию CS2A Helper…";
            await Task.Delay(650);
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{exe}\"", WorkingDirectory = installDir, UseShellExecute = true });
            _finished = true;
            Close();
        }
        catch (Exception ex)
        {
            _progress.IsIndeterminate = false;
            _status.Text = "Не удалось установить обновление";
            _detail.Text = ex.Message;
            _close.IsEnabled = true;
        }
    }
}