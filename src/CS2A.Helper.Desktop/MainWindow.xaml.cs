using System.IO;
using CS2A.Helper.Desktop.Models;
using CS2A.Helper.Desktop.Services;
using Microsoft.Win32;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CS2A.Helper.Desktop;

public partial class MainWindow : Window
{
    private readonly LocalSettings _settings = LocalSettings.Load();
    private readonly AppLogger _logger = new();
    private readonly Cs2aApiClient _api = new();
    private PromoActivationService _promo = null!;
    private FarmService _farmService = null!;
    private RaffleService _raffleService = null!;
    private readonly Dictionary<string, (StackPanel Page, string Title, string Subtitle)> _pages;

    public MainWindow()
    {
        InitializeComponent();
        _promo = new PromoActivationService(_api, _logger);
        _farmService = new FarmService(_api, _logger);
        _raffleService = new RaffleService(_api, _logger);
        _pages = new()
        {
            ["Dashboard"] = (DashboardPage, "Обзор", "Всё управление CS2A Helper — в одном окне"),
            ["Promo"] = (PromoPage, "Промокоды", "Ручная активация и мониторинг кодов"),
            ["Farm"] = (FarmPage, "Ферма", "Ежедневное яйцо и управление предметами"),
            ["Raffles"] = (RafflesPage, "Розыгрыши", "Каталог и автоматическое участие по расписанию"),
            ["Spam"] = (SpamPage, "Чат", "Настройка отправки сообщений"),
            ["Account"] = (AccountPage, "Аккаунт", "Локальное подключение к CS2A"),
            ["Settings"] = (SettingsPage, "Настройки", "Параметры приложения и безопасность данных"),
            ["Logs"] = (LogsPage, "Журнал событий", "Локальная диагностика модулей")
        };
        MirrorBox.ItemsSource = Catalog.Mirrors;
        MirrorBox.SelectedIndex = 0;
        RafflesItems.ItemsSource = Catalog.Lotteries;
        LoadPreferencesToControls();
        _logger.EntryAdded += Logger_EntryAdded;
        _logger.Write("desktop", "Приложение CS2A Helper Desktop запущено", "ok");
        if (!string.IsNullOrWhiteSpace(CredentialStore.Load()))
        {
            TopStatusText.Text = "Токен сохранён локально";
            ConnectionStatusText.Text = "Защищённый токен найден на этом устройстве.";
        }
    }

    private void LoadPreferencesToControls()
    {
        FarmAutoClaimCheck.IsChecked = _settings.FarmAutoClaim;
        FarmAutoSellCheck.IsChecked = _settings.FarmAutoSell;
        RafflesAutoCheck.IsChecked = _settings.RafflesAutoJoin;
        StartWithWindowsCheck.IsChecked = _settings.StartWithWindows;
        MinimizeToTrayCheck.IsChecked = _settings.MinimizeToTray;
        NotificationsCheck.IsChecked = _settings.NotificationsEnabled;
        PromoIntervalSettingsBox.Text = _settings.PromoIntervalSeconds.ToString();
    }

    private void SavePreferences_Click(object sender, RoutedEventArgs e)
    {
        _settings.FarmAutoClaim = FarmAutoClaimCheck.IsChecked == true;
        _settings.FarmAutoSell = FarmAutoSellCheck.IsChecked == true;
        _settings.RafflesAutoJoin = RafflesAutoCheck.IsChecked == true;
        _settings.StartWithWindows = StartWithWindowsCheck.IsChecked == true;
        _settings.MinimizeToTray = MinimizeToTrayCheck.IsChecked == true;
        _settings.NotificationsEnabled = NotificationsCheck.IsChecked == true;
        _settings.PromoIntervalSeconds = int.TryParse(PromoIntervalSettingsBox.Text, out var seconds) ? Math.Clamp(seconds, 1, 86400) : 1;
        _settings.Save();
        _logger.Write("settings", "Локальные настройки сохранены", "ok");
        FooterStatusText.Text = "Настройки сохранены локально";
    }

    private void Navigate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string key }) ShowPage(key);
    }
    private void ShowPage(string key)
    {
        if (!_pages.TryGetValue(key, out var selected)) return;
        foreach (var item in _pages.Values) item.Page.Visibility = Visibility.Collapsed;
        selected.Page.Visibility = Visibility.Visible;
        PageHeading.Text = selected.Title;
        PageSubheading.Text = selected.Subtitle;
        FooterStatusText.Text = $"Раздел: {selected.Title}";
    }
    private void GoAccount_Click(object sender, RoutedEventArgs e) => ShowPage("Account");

    private void OpenSite_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("https://cs2a.run") { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Не удалось открыть сайт", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void Connect_Click(object sender, RoutedEventArgs e)
    {
        var token = JwtTokenBox.Text.Trim();
        if (token.Length < 30 || !token.StartsWith("eyJ", StringComparison.Ordinal))
        {
            MessageBox.Show(this, "Введи JWT-токен из своей сессии CS2A.", "Подключение аккаунта", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try
        {
            CredentialStore.Save(token);
            JwtTokenBox.Clear();
            TopStatusText.Text = "Токен сохранён локально";
            ConnectionStatusText.Text = "Токен зашифрован Windows DPAPI для текущего пользователя.";
            _logger.Write("account", "JWT сохранён локально с защитой DPAPI", "ok");
            FooterStatusText.Text = "Аккаунт подключён";
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Не удалось сохранить токен", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        CredentialStore.Clear();
        TopStatusText.Text = "Аккаунт не подключён";
        ConnectionStatusText.Text = "Сохранённый токен удалён с этого устройства.";
        _logger.Write("account", "Локальный JWT удалён", "info");
        FooterStatusText.Text = "Аккаунт отключён";
    }

    private async void PromoActivate_Click(object sender, RoutedEventArgs e)
    {
        var code = PromoCodeParser.Normalize(PromoCodeBox.Text);
        if (code is null)
        {
            PromoResultText.Text = "Код не распознан. Проверь ввод.";
            MessageBox.Show(this, "Допустимы буквы и цифры, от 3 до 40 символов.", "Промокоды", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var jwt = CredentialStore.Load();
        if (string.IsNullOrWhiteSpace(jwt))
        {
            PromoResultText.Text = "Сначала подключи аккаунт в разделе «Аккаунт».";
            MessageBox.Show(this, "Сначала сохрани токен CS2A в разделе «Аккаунт».", "Нет авторизации", MessageBoxButton.OK, MessageBoxImage.Information);
            ShowPage("Account");
            return;
        }
        var mirror = MirrorBox.SelectedItem?.ToString() ?? Catalog.Mirrors[0];
        PromoActivateButton.IsEnabled = false;
        PromoResultText.Text = $"Отправка {code}…";
        try
        {
            var result = await _promo.ActivateAsync(code, mirror, jwt, _settings.PromoIntervalSeconds);
            PromoResultText.Text = $"{result.Code}: {result.Message}";
            FooterStatusText.Text = result.Activated ? "Промокод активирован" : $"Ответ сервера: {result.StatusCode}";
        }
        catch (Exception ex)
        {
            PromoResultText.Text = $"Ошибка: {ex.Message}";
            _logger.Write("promo", ex.Message, "bad");
        }
        finally { PromoActivateButton.IsEnabled = true; }
    }

    private async void FarmCheck_Click(object sender, RoutedEventArgs e)
    {
        var jwt = CredentialStore.Load();
        if (string.IsNullOrWhiteSpace(jwt))
        {
            FarmStatusText.Text = "Сначала подключи аккаунт CS2A.";
            ShowPage("Account");
            return;
        }

        FarmStatusText.Text = "Проверяю состояние фермы и ежедневное яйцо…";
        try
        {
            var result = await _farmService.ClaimOpenDailyEggAsync(jwt, FarmAutoSellCheck.IsChecked == true);
            FarmStatusText.Text = result.Message;
            FooterStatusText.Text = result.Success ? "Ферма: действие завершено" : "Ферма: проверь результат";
        }
        catch (Exception ex)
        {
            FarmStatusText.Text = $"Ошибка: {ex.Message}";
            _logger.Write("farm", ex.Message, "bad");
        }
    }
    private void RafflesRefresh_Click(object sender, RoutedEventArgs e)
    {
        RafflesItems.ItemsSource = null;
        RafflesItems.ItemsSource = Catalog.Lotteries;
        RafflesStatusText.Text = $"Показан локальный каталог: {Catalog.Lotteries.Length} розыгрышей. Автоматическое расписание ещё переносится.";
        FooterStatusText.Text = $"Локальный каталог: {Catalog.Lotteries.Length} розыгрышей";
    }

    private async void JoinRaffle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || !int.TryParse(button.Tag?.ToString(), out var id)) return;
        var jwt = CredentialStore.Load();
        if (string.IsNullOrWhiteSpace(jwt))
        {
            RafflesStatusText.Text = "Сначала подключи аккаунт CS2A.";
            ShowPage("Account");
            return;
        }

        var lottery = Catalog.Lotteries.FirstOrDefault(x => x.Id == id);
        if (lottery is null) return;

        button.IsEnabled = false;
        RafflesStatusText.Text = $"Отправляю заявку: {lottery.Name}…";
        try
        {
            var result = await _raffleService.JoinAsync(lottery, jwt);
            RafflesStatusText.Text = $"{lottery.Name}: {result.Message}";
            FooterStatusText.Text = result.Success ? "Заявка на розыгрыш отправлена" : "Не удалось участвовать";
        }
        catch (Exception ex)
        {
            RafflesStatusText.Text = $"Ошибка: {ex.Message}";
            _logger.Write("raffles", ex.Message, "bad");
        }
        finally { button.IsEnabled = true; }
    }
    private void TelegramNotice_Click(object sender, RoutedEventArgs e) =>
        MessageBox.Show(this, "Telegram-мониторинг будет перенесён отдельным модулем. Сейчас приложение не создаёт Telegram-сессию и не запрашивает API ID/Hash.", "Telegram", MessageBoxButton.OK, MessageBoxImage.Information);
    private void SpamTraining_Click(object sender, RoutedEventArgs e) =>
        MessageBox.Show(this, "Браузерный модуль чата и обучение формата ещё переносятся.", "Чат", MessageBoxButton.OK, MessageBoxImage.Information);
    private void SpamStart_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(SpamMessageBox.Text))
        {
            MessageBox.Show(this, "Сначала введи текст сообщения.", "Чат", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        SpamStateText.Text = "Не запущено · интеграция ещё в разработке";
        MessageBox.Show(this, "Автоотправка пока не запускается: требуется перенос браузерного модуля сайта.", "Чат", MessageBoxButton.OK, MessageBoxImage.Information);
    }
    private void SpamStop_Click(object sender, RoutedEventArgs e)
    {
        SpamStateText.Text = "Остановлено";
        _logger.Write("spam", "Запрошена остановка отправки", "info");
        FooterStatusText.Text = "Отправка остановлена";
    }

    private void ExportLogs_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Title = "Сохранить диагностические логи", Filter = "Текстовый файл (*.txt)|*.txt", FileName = $"cs2a-helper-logs-{DateTime.Now:yyyyMMdd-HHmmss}.txt" };
        if (dialog.ShowDialog(this) != true) return;
        File.WriteAllText(dialog.FileName, _logger.ReadAll());
        FooterStatusText.Text = "Логи экспортированы";
        MessageBox.Show(this, "Диагностические логи сохранены.", "Экспорт логов", MessageBoxButton.OK, MessageBoxImage.Information);
    }
    private void ClearLogs_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Очистить локальный журнал событий?", "Журнал событий", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _logger.Clear();
        LogEntries.Children.Clear();
        LogEntries.Children.Add(new TextBlock { Text = "Журнал очищен. Новые события появятся здесь.", Foreground = new SolidColorBrush(Color.FromRgb(135, 152, 184)), FontSize = 12 });
        FooterStatusText.Text = "Журнал очищен";
    }
    private void Logger_EntryAdded(object? sender, LogEntry entry)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(() => Logger_EntryAdded(sender, entry)); return; }
        if (LogEntries.Children.Count == 1 && LogEntries.Children[0] is TextBlock placeholder && placeholder.Text.StartsWith("Пока нет событий", StringComparison.Ordinal))
            LogEntries.Children.Clear();
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var time = new TextBlock { Text = entry.Timestamp.ToString("HH:mm:ss"), Foreground = new SolidColorBrush(Color.FromRgb(119, 143, 177)), FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        var module = new TextBlock { Text = entry.Module.ToUpperInvariant(), Foreground = new SolidColorBrush(Color.FromRgb(150, 190, 235)), FontSize = 10, VerticalAlignment = VerticalAlignment.Center };
        var message = new TextBlock { Text = entry.Message, Foreground = new SolidColorBrush(Color.FromRgb(206, 218, 237)), FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(module, 1); Grid.SetColumn(message, 2);
        grid.Children.Add(time); grid.Children.Add(module); grid.Children.Add(message);
        LogEntries.Children.Insert(0, new Border { BorderBrush = new SolidColorBrush(Color.FromArgb(35, 145, 174, 215)), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(3, 10, 3, 10), Child = grid });
        while (LogEntries.Children.Count > 101) LogEntries.Children.RemoveAt(LogEntries.Children.Count - 1);
    }
}
