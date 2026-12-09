using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MediaBrush = System.Windows.Media.Brush;
using MediaColor = System.Windows.Media.Color;
using WpfTextBox = System.Windows.Controls.TextBox;
using WpfButton = System.Windows.Controls.Button;
using WpfProgressBar = System.Windows.Controls.ProgressBar;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using CS2A.Helper.Desktop.Licensing;

namespace CS2A.Helper.Desktop;

public sealed class LicenseWindow : Window
{
    private static readonly MediaBrush BackgroundBrush = Brush("#080D16");
    private static readonly MediaBrush PanelBrush = Brush("#111C2A");
    private static readonly MediaBrush AccentBrush = Brush("#83B8EA");
    private static readonly MediaBrush MutedBrush = Brush("#91A2B5");
    private readonly Grid _checkingView = new();
    private readonly Grid _activationView = new();
    private readonly WpfTextBox _key = new();
    private readonly TextBlock _checkingStatus = new();
    private readonly TextBlock _activationStatus = new();
    private readonly WpfButton _activate = new();
    private readonly WpfProgressBar _progress = new();
    private bool _opening;

    public LicenseWindow()
    {
        Title = "CS2A Helper — лицензия";
        Width = 560;
        Height = 520;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        ShowInTaskbar = true;

        var frame = new Border
        {
            Background = BackgroundBrush,
            BorderBrush = Brush("#31465D"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(1),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Colors.Black, BlurRadius = 34, ShadowDepth = 0, Opacity = .55
            }
        };

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(46) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        frame.Child = root;

        var titlebar = new Grid { Margin = new Thickness(20, 0, 12, 0), Background = System.Windows.Media.Brushes.Transparent };
        titlebar.ColumnDefinitions.Add(new ColumnDefinition());
        titlebar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titlebar.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        var brand = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        brand.Children.Add(new Border
        {
            Width = 8, Height = 8, CornerRadius = new CornerRadius(4),
            Background = AccentBrush, Margin = new Thickness(0, 0, 10, 0),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { Color = ColorFrom("#83B8EA"), BlurRadius = 12, Opacity = .8 }
        });
        brand.Children.Add(new TextBlock { Text = "CS2A HELPER", Foreground = Brush("#D8E7F6"), FontSize = 10, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center });
        brand.Children.Add(new TextBlock { Text = "  /  LICENSE CENTER", Foreground = Brush("#657A91"), FontSize = 9, VerticalAlignment = VerticalAlignment.Center });
        titlebar.Children.Add(brand);
        var close = new WpfButton
        {
            Content = "×", Width = 34, Height = 30, FontSize = 20,
            Background = System.Windows.Media.Brushes.Transparent, Foreground = Brush("#8799AC"),
            BorderThickness = new Thickness(0), Cursor = System.Windows.Input.Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center
        };
        close.Click += (_, _) => Close();
        Grid.SetColumn(close, 1);
        titlebar.Children.Add(close);
        root.Children.Add(titlebar);

        var body = new Grid { Margin = new Thickness(34, 10, 34, 28) };
        Grid.SetRow(body, 1);
        root.Children.Add(body);
        body.Children.Add(_checkingView);
        body.Children.Add(_activationView);
        BuildCheckingView();
        BuildActivationView();
        Content = frame;

        Loaded += LicenseWindow_Loaded;
        _key.KeyDown += (_, e) => { if (e.Key == Key.Enter) _ = ActivateAsync(); };
    }

    private void BuildCheckingView()
    {
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch };
        var mark = new Grid { Width = 76, Height = 76, HorizontalAlignment = System.Windows.HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 24) };
        mark.Children.Add(new Ellipse { Fill = Brush("#172B40"), Stroke = Brush("#345675"), StrokeThickness = 1.2 });
        mark.Children.Add(new TextBlock { Text = "✓", FontSize = 35, FontWeight = FontWeights.Light, Foreground = AccentBrush, HorizontalAlignment = System.Windows.HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(mark);
        panel.Children.Add(new TextBlock { Text = "ПРОВЕРКА ПОДПИСКИ", FontSize = 10, FontWeight = FontWeights.Bold, Foreground = AccentBrush, HorizontalAlignment = System.Windows.HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 10) });
        panel.Children.Add(new TextBlock { Text = "Проверяем лицензию", FontSize = 26, FontWeight = FontWeights.SemiBold, Foreground = System.Windows.Media.Brushes.White, HorizontalAlignment = System.Windows.HorizontalAlignment.Center });
        panel.Children.Add(new TextBlock { Text = "Подключаемся к серверу CS2A и проверяем доступ.", FontSize = 12, Foreground = MutedBrush, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 10, 0, 24) });
        _progress.Height = 3;
        _progress.IsIndeterminate = true;
        _progress.Foreground = AccentBrush;
        _progress.Background = Brush("#1D2A39");
        _progress.BorderThickness = new Thickness(0);
        panel.Children.Add(_progress);
        _checkingStatus.Text = "Проверка сохранённой лицензии…";
        _checkingStatus.FontSize = 11;
        _checkingStatus.Foreground = MutedBrush;
        _checkingStatus.TextAlignment = TextAlignment.Center;
        _checkingStatus.TextWrapping = TextWrapping.Wrap;
        _checkingStatus.Margin = new Thickness(0, 17, 0, 0);
        panel.Children.Add(_checkingStatus);
        _checkingView.Children.Add(panel);
        _checkingView.Visibility = Visibility.Collapsed;
    }

    private void BuildActivationView()
    {
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var top = new Border
        {
            Height = 5, Width = 48, CornerRadius = new CornerRadius(3),
            Background = AccentBrush, HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 23)
        };
        panel.Children.Add(top);
        panel.Children.Add(new TextBlock { Text = "ДОСТУП К CS2A HELPER", FontSize = 10, FontWeight = FontWeights.Bold, Foreground = AccentBrush, HorizontalAlignment = System.Windows.HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 9) });
        panel.Children.Add(new TextBlock { Text = "Активируй лицензию", FontSize = 27, FontWeight = FontWeights.SemiBold, Foreground = System.Windows.Media.Brushes.White, HorizontalAlignment = System.Windows.HorizontalAlignment.Center });
        panel.Children.Add(new TextBlock
        {
            Text = "Введи ключ подписки, чтобы открыть все возможности приложения.",
            FontSize = 12, Foreground = MutedBrush, TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(18, 10, 18, 25)
        });

        var keyCard = new Border
        {
            Background = PanelBrush, BorderBrush = Brush("#344B63"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9),
            Padding = new Thickness(14, 8, 14, 8)
        };
        var keyGrid = new Grid();
        keyGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        keyGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        keyGrid.Children.Add(new TextBlock { Text = "ЛИЦЕНЗИОННЫЙ КЛЮЧ", FontSize = 9, FontWeight = FontWeights.Bold, Foreground = Brush("#8299B0"), Margin = new Thickness(1, 0, 0, 5) });
        _key.Background = System.Windows.Media.Brushes.Transparent;
        _key.Foreground = Brush("#F2F7FC");
        _key.CaretBrush = AccentBrush;
        _key.BorderThickness = new Thickness(0);
        _key.Padding = new Thickness(0, 4, 0, 3);
        _key.FontSize = 15;
        _key.FontFamily = new System.Windows.Media.FontFamily("Consolas");
        _key.MaxLength = 64;
        _key.ToolTip = "CS2A-XXXXX-XXXXX-XXXXX-XXXXX";
        Grid.SetRow(_key, 1);
        keyGrid.Children.Add(_key);
        keyCard.Child = keyGrid;
        panel.Children.Add(keyCard);

        _activate.Content = "АКТИВИРОВАТЬ ЛИЦЕНЗИЮ";
        _activate.Height = 47;
        _activate.Margin = new Thickness(0, 14, 0, 0);
        _activate.Background = AccentBrush;
        _activate.Foreground = Brush("#07111C");
        _activate.FontSize = 11;
        _activate.FontWeight = FontWeights.Bold;
        _activate.BorderThickness = new Thickness(0);
        _activate.Cursor = System.Windows.Input.Cursors.Hand;
        _activate.Click += Activate_Click;
        panel.Children.Add(_activate);

        _activationStatus.Text = "Ключ привязывается к этому компьютеру. Один ключ — одно устройство.";
        _activationStatus.Foreground = MutedBrush;
        _activationStatus.FontSize = 10;
        _activationStatus.TextAlignment = TextAlignment.Center;
        _activationStatus.TextWrapping = TextWrapping.Wrap;
        _activationStatus.Margin = new Thickness(5, 15, 5, 0);
        panel.Children.Add(_activationStatus);

        var contact = new TextBlock
        {
            Text = "Нужна помощь?  t.me/runchikist?direct",
            Foreground = Brush("#8CBDEB"), FontSize = 10,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            Margin = new Thickness(0, 21, 0, 0)
        };
        panel.Children.Add(contact);
        _activationView.Children.Add(panel);
        _activationView.Visibility = Visibility.Visible;
    }

    private async void LicenseWindow_Loaded(object sender, RoutedEventArgs e)
    {
        var token = CS2A.Helper.Desktop.Services.LocalSecretStore.Load("license-token");
        if (string.IsNullOrWhiteSpace(token)) return;

        ShowChecking("Проверяем сохранённую лицензию…");
        var result = await LicenseService.ValidateAsync();
        if (result.Valid) { OpenMain(result); return; }
        if (result.NetworkError && LicenseService.HasOfflineGrace())
        {
            ShowChecking("Сервер временно недоступен. Используем ранее подтверждённую лицензию.");
            OpenMain(LicenseService.GetCachedEntitlements());
            return;
        }
        if (!result.NetworkError) LicenseService.ClearToken();
        ShowActivation(result.Message + " Введи ключ для активации.");
    }

    private async void Activate_Click(object sender, RoutedEventArgs e) => await ActivateAsync();

    private async Task ActivateAsync()
    {
        var key = _key.Text.Trim();
        if (key.Length < 12)
        {
            _activationStatus.Text = "Проверь ключ: он должен содержать полный код подписки.";
            _activationStatus.Foreground = Brush("#E5B56E");
            return;
        }

        ShowChecking("Активируем ключ и проверяем доступ…");
        var result = await LicenseService.ActivateAsync(key);
        if (result.Valid && !string.IsNullOrWhiteSpace(result.Token))
        {
            LicenseService.SaveToken(result.Token);
            var verified = await LicenseService.ValidateAsync();
            OpenMain(verified.Valid ? verified : result);
            return;
        }
        ShowActivation(result.Message);
    }

    private void ShowChecking(string message)
    {
        _activationView.Visibility = Visibility.Collapsed;
        _checkingView.Visibility = Visibility.Visible;
        _progress.IsIndeterminate = true;
        _checkingStatus.Text = message;
        _checkingStatus.Foreground = MutedBrush;
    }

    private void ShowActivation(string message)
    {
        _checkingView.Visibility = Visibility.Collapsed;
        _activationView.Visibility = Visibility.Visible;
        _activate.IsEnabled = true;
        _activate.Content = "АКТИВИРОВАТЬ ЛИЦЕНЗИЮ";
        _key.IsEnabled = true;
        _activationStatus.Text = message;
        _activationStatus.Foreground = Brush("#E5B56E");
        _key.Focus();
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

    private static SolidColorBrush Brush(string color) => new(ColorFrom(color));
    private static MediaColor ColorFrom(string color) => (MediaColor)System.Windows.Media.ColorConverter.ConvertFromString(color);
}
