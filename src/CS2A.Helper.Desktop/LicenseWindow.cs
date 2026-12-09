using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CS2A.Helper.Desktop.Licensing;
using WpfTextBox = System.Windows.Controls.TextBox;
using WpfButton = System.Windows.Controls.Button;
using MediaColor = System.Windows.Media.Color;
using MediaBrushes = System.Windows.Media.Brushes;

namespace CS2A.Helper.Desktop;

public sealed class LicenseWindow : Window
{
    private readonly WpfTextBox _key = new();
    private readonly TextBlock _status = new();
    private readonly WpfButton _activate = new();
    private bool _opening;

    public LicenseWindow()
    {
        Title = "CS2A Helper — активация";
        Width = 520; Height = 410; MinWidth = 480; MinHeight = 380;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(MediaColor.FromRgb(8, 13, 22));
        Foreground = MediaBrushes.White;
        ResizeMode = ResizeMode.NoResize;

        var root = new StackPanel { Margin = new Thickness(38), VerticalAlignment = VerticalAlignment.Center };
        root.Children.Add(new TextBlock { Text = "CS2A HELPER", FontSize = 12, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(MediaColor.FromRgb(134,184,232)), HorizontalAlignment = System.Windows.HorizontalAlignment.Center });
        root.Children.Add(new TextBlock { Text = "АКТИВАЦИЯ ЛИЦЕНЗИИ", FontSize = 23, FontWeight = FontWeights.Bold, Margin = new Thickness(0,14,0,8), HorizontalAlignment = System.Windows.HorizontalAlignment.Center });
        root.Children.Add(new TextBlock { Text = "Введите лицензионный ключ, полученный после оформления подписки.", FontSize = 12, Foreground = new SolidColorBrush(MediaColor.FromRgb(145,164,184)), TextAlignment = TextAlignment.Center, Margin = new Thickness(0,0,0,24) });
        _key.Height = 44; _key.Padding = new Thickness(12,8,12,8); _key.FontSize = 14;
        _key.Background = new SolidColorBrush(MediaColor.FromRgb(17,27,41)); _key.Foreground = MediaBrushes.White;
        _key.BorderBrush = new SolidColorBrush(MediaColor.FromRgb(55,76,99));
        _key.ToolTip = "CS2A-XXXXX-XXXXX-XXXXX-XXXXX";
        root.Children.Add(_key);
        _activate.Content = "АКТИВИРОВАТЬ"; _activate.Height = 44; _activate.Margin = new Thickness(0,14,0,0);
        _activate.Background = new SolidColorBrush(MediaColor.FromRgb(74,133,190)); _activate.Foreground = MediaBrushes.White;
        _activate.FontWeight = FontWeights.Bold; _activate.BorderThickness = new Thickness(0);
        _activate.Click += Activate_Click;
        root.Children.Add(_activate);
        _status.Text = "Ключ привязывается к этому компьютеру и не может быть активирован повторно на другом устройстве.";
        _status.Foreground = new SolidColorBrush(MediaColor.FromRgb(145,164,184)); _status.FontSize = 11;
        _status.TextAlignment = TextAlignment.Center; _status.Margin = new Thickness(0,18,0,0);
        root.Children.Add(_status);
        var contact = new TextBlock { Text = "Свяжитесь с администратором: t.me/runchikist?direct", Foreground = new SolidColorBrush(MediaColor.FromRgb(134,184,232)), FontSize = 11, HorizontalAlignment = System.Windows.HorizontalAlignment.Center, Margin = new Thickness(0,16,0,0) };
        root.Children.Add(contact);
        Content = root;
        Loaded += LicenseWindow_Loaded;
        _key.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) _ = ActivateAsync(); };
    }

    private async void LicenseWindow_Loaded(object sender, RoutedEventArgs e)
    {
        var token = CS2A.Helper.Desktop.Services.LocalSecretStore.Load("license-token");
        if (string.IsNullOrWhiteSpace(token)) return;
        SetBusy(true, "Проверяю сохранённую лицензию…");
        var result = await LicenseService.ValidateAsync();
        if (result.Valid) { OpenMain(result); return; }
        if (result.NetworkError && LicenseService.HasOfflineGrace())
        {
            _status.Text = "Сервер временно недоступен. Используется ранее подтверждённая лицензия (офлайн-доступ до 72 часов).";
            OpenMain(LicenseService.GetCachedEntitlements());
            return;
        }
        if (!result.NetworkError) LicenseService.ClearToken();
        SetBusy(false, result.Message + " Введите ключ для активации.");
    }

    private async void Activate_Click(object sender, RoutedEventArgs e) => await ActivateAsync();

    private async Task ActivateAsync()
    {
        var key = _key.Text.Trim();
        if (key.Length < 12) { _status.Text = "Введите корректный лицензионный ключ."; return; }
        SetBusy(true, "Активирую ключ…");
        var result = await LicenseService.ActivateAsync(key);
        if (result.Valid && !string.IsNullOrWhiteSpace(result.Token))
        {
            LicenseService.SaveToken(result.Token);
            var verified = await LicenseService.ValidateAsync();
            OpenMain(verified.Valid ? verified : result);
            return;
        }
        SetBusy(false, result.Message);
    }

    private void SetBusy(bool busy, string message)
    {
        _activate.IsEnabled = !busy; _key.IsEnabled = !busy;
        _activate.Content = busy ? "ПОДОЖДИТЕ…" : "АКТИВИРОВАТЬ";
        _status.Text = message;
    }

    private void OpenMain(LicenseResult license)
    {
        if (_opening) return;
        _opening = true;
        var main = new MainWindow(license.MultiAccountEnabled);
        System.Windows.Application.Current.MainWindow = main;
        main.Show();
        Close();
    }
}
