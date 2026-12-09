using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Input;
using System.Windows.Threading;
using Button = System.Windows.Controls.Button;
using TextBox = System.Windows.Controls.TextBox;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using PasswordBox = System.Windows.Controls.PasswordBox;
using MessageBox = System.Windows.MessageBox;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;
using FontFamily = System.Windows.Media.FontFamily;
using CS2A.Helper.Desktop.Models;
using CS2A.Helper.Desktop.Services;
using CS2A.Helper.Desktop.Licensing;
using WebView2CompositionControl = Microsoft.Web.WebView2.Wpf.WebView2CompositionControl;
using Microsoft.Win32;

namespace CS2A.Helper.Desktop;

public partial class MainWindow : Window
{
    private static readonly HttpClient RaffleImageClient = new();
    private bool _updateCheckInProgress;
    private readonly LocalSettings _settings = LocalSettings.Load();
    private readonly AppLogger _logger = new();
    private readonly Cs2aApiClient _api = new();
    private readonly PromoActivationService _promo;
    private readonly FarmService _farmService;
    private readonly RaffleService _raffleService;
    private readonly AutomationCoordinator _automation;
    private readonly TelegramMonitorService _telegram;
    private readonly Dictionary<string, (StackPanel Page, string Title, string Subtitle)> _pages;
    private readonly Dictionary<string, Button> _navigation;
    private readonly Dictionary<string, StackPanel> _sectionLogPanels = new();
    private readonly DispatcherTimer _clockTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly ConcurrentDictionary<int, TaskCompletionSource<string>> _spamPending = new();
    private CancellationTokenSource? _spamCts;
    private int _spamRequestId;
    private bool _browserReady;
    private readonly Dictionary<string, WebView2CompositionControl> _browserProfiles = new();
    private readonly HashSet<string> _browserReadyProfiles = new();
    private readonly HashSet<string> _browserInitializedProfiles = new();
    private WebView2CompositionControl? _activeBrowser;
    private WebView2CompositionControl SiteBrowser => _activeBrowser ?? throw new InvalidOperationException("Встроенный браузер ещё не создан.");
    private bool _updatingProfiles;
    private TaskCompletionSource<bool>? _browserNavigation;
    private System.Windows.Forms.NotifyIcon? _trayIcon;

    private readonly LicenseResult? _license;
    public bool MultiAccountEnabled => _license?.MultiAccountEnabled == true;

    public MainWindow(LicenseResult? license = null)
    {
        _license = license;
        InitializeComponent();

        _promo = new PromoActivationService(_api, _logger);
        _farmService = new FarmService(_api, _logger);
        _raffleService = new RaffleService(_api, _logger);
        _automation = new AutomationCoordinator(_farmService, _raffleService, _logger);
        _telegram = new TelegramMonitorService(_promo, _logger);

        _pages = new()
        {
            ["Dashboard"] = (DashboardPage, "Обзор", "Сводка и состояние процессов"),
            ["Promo"] = (PromoPage, "Промокоды", "Ручная активация и Telegram-мониторинг"),
            ["Farm"] = (FarmPage, "Ферма", "Ежедневный цикл получения яйца"),
            ["Raffles"] = (RafflesPage, "Розыгрыши", "Каталог и независимые расписания"),
            ["Spam"] = (SpamPage, "Чат", "Встроенный браузер и автоматизация"),
            ["Account"] = (AccountPage, "Аккаунт", "Локальная сессия CS2A"),
            ["Settings"] = (SettingsPage, "Настройки", "Локальные параметры и запуск"),
            ["Logs"] = (LogsPage, "Журнал событий", "Диагностика фоновых модулей")
        };
        _navigation = new()
        {
            ["Dashboard"] = NavDashboard, ["Promo"] = NavPromo, ["Farm"] = NavFarm,
            ["Raffles"] = NavRaffles, ["Spam"] = NavSpam, ["Account"] = NavAccount,
            ["Settings"] = NavSettings, ["Logs"] = NavLogs
        };
        AttachSectionLogWidgets();

        MirrorBox.ItemsSource = Catalog.Mirrors;
        MirrorBox.SelectedItem = _settings.TelegramMirror;
        if (MirrorBox.SelectedIndex < 0) MirrorBox.SelectedIndex = 0;
        RafflesItems.ItemsSource = Catalog.Lotteries;
        _ = LoadRaffleImagesAsync();

        LoadPreferencesToControls();
        LoadProtectedFields();
        SubscriptionInfoText.Text = DescribeSubscription(_license);
        MultiAccountPanel.Visibility = MultiAccountEnabled ? Visibility.Visible : Visibility.Collapsed;
        if (MultiAccountEnabled) RefreshAccountProfiles();
        _logger.EntryAdded += Logger_EntryAdded;
        _automation.StateChanged += Automation_StateChanged;
        _telegram.StatusChanged += Telegram_StatusChanged;
        _telegram.CodeFound += Telegram_CodeFound;

        FarmAutoClaimCheck.Checked += FarmAutoClaim_Changed;
        FarmAutoClaimCheck.Unchecked += FarmAutoClaim_Changed;
        FarmAutoSellCheck.Checked += FarmAutoSell_Changed;
        FarmAutoSellCheck.Unchecked += FarmAutoSell_Changed;
        RafflesAutoCheck.Checked += RafflesAuto_Changed;
        RafflesAutoCheck.Unchecked += RafflesAuto_Changed;

        _clockTimer.Tick += (_, _) => ClockText.Text = DateTime.Now.ToString("HH:mm:ss");
        _clockTimer.Start();

        _logger.Write("desktop", "CS2A Helper Desktop · control desk запущен", "ok");
        if (!string.IsNullOrWhiteSpace(CredentialStore.Load()))
            SetAccountStatus("Аккаунт подключён", "JWT зашифрован и сохранён локально.");

        ShowPage("Dashboard");
        UpdateAutomationVisuals(_automation.Snapshot);
        if (_settings.FarmAutoClaim) _automation.StartFarm(CredentialStore.Load, () => _settings.FarmAutoSell);
        if (_settings.RafflesAutoJoin) _automation.StartRaffles(CredentialStore.Load);
        else if (_settings.AutoRaffleIds.Count > 0) _automation.StartRaffles(CredentialStore.Load, _settings.AutoRaffleIds);
        RafflesItems.Loaded += (_, _) => RefreshRaffleAutoButtons();
        if (_settings.MinimizeToTray) InitializeTrayIcon();
    }

    private async Task LoadRaffleImagesAsync()
    {
        try
        {
            var images = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var endpoint in new[]
            {
                "https://raw.githubusercontent.com/ByMykel/CSGO-API/main/public/api/en/skins.json",
                "https://raw.githubusercontent.com/ByMykel/CSGO-API/main/public/api/en/keychains.json"
            })
            {
                using var response = await RaffleImageClient.GetAsync(endpoint);
                response.EnsureSuccessStatusCode();
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                if (document.RootElement.ValueKind != JsonValueKind.Array) continue;
                foreach (var item in document.RootElement.EnumerateArray())
                {
                    if (!item.TryGetProperty("name", out var nameValue) || !item.TryGetProperty("image", out var imageValue)) continue;
                    var name = nameValue.GetString();
                    var image = imageValue.GetString();
                    if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(image))
                        images[NormalizeRaffleSkinName(name)] = image;
                }
            }
            var items = Catalog.Lotteries.Select(lottery =>
            {
                images.TryGetValue(NormalizeRaffleSkinName(lottery.Name), out var image);
                return lottery with { ImageUrl = image ?? "" };
            }).ToArray();
            await Dispatcher.InvokeAsync(() => RafflesItems.ItemsSource = items);
            var loaded = items.Count(item => !string.IsNullOrWhiteSpace(item.ImageUrl));
            _logger.Write("raffles", $"Загружены изображения предметов: {loaded}/{items.Length}", loaded == items.Length ? "ok" : "warning");
        }
        catch (Exception ex) { _logger.Write("raffles", $"Не удалось загрузить изображения скинов: {ex.Message}", "warning"); }
    }

    private static string NormalizeRaffleSkinName(string name)
    {
        var normalized = name.Trim();
        if (normalized.StartsWith("★", StringComparison.Ordinal)) normalized = normalized[1..].TrimStart();
        var wearStart = normalized.LastIndexOf(" (", StringComparison.Ordinal);
        if (wearStart >= 0 && normalized.EndsWith(')')) normalized = normalized[..wearStart];
        return string.Join(' ', normalized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static string DescribeSubscription(LicenseResult? license)
    {
        if (license is null || !license.Valid) return "Подписка не подтверждена";
        if (license.IsTrial)
        {
            var days = license.DurationDays ?? 2;
            return days == 2 ? "Тестовый период на 2 дня" : $"Тестовый период на {days} дней";
        }
        if (license.ExpiresAt is null && license.DurationDays is null) return "Бессрочно";
        var expiry = license.ExpiresAt is long timestamp
            ? DateTimeOffset.FromUnixTimeSeconds(timestamp).ToLocalTime().ToString("dd.MM.yyyy")
            : "дата окончания неизвестна";
        if (license.DurationDays >= 365) return $"Премиум · до {expiry}";
        return $"Подписка до {expiry}";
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
        SpamIntervalSettingsBox.Text = _settings.SpamIntervalSeconds.ToString();
        SpamIntervalBox.Text = _settings.SpamIntervalSeconds.ToString();
    }

    private void LoadProtectedFields()
    {
        TelegramApiIdBox.Text = _settings.TelegramApiId > 0 ? _settings.TelegramApiId.ToString() : "";
        TelegramPhoneBox.Text = _settings.TelegramPhone;
        TelegramApiHashBox.Password = LocalSecretStore.Load("telegram-api-hash");
        TelegramScanDaysBox.Text = _settings.TelegramScanDays.ToString();
        TelegramActivationIntervalBox.Text = _settings.PromoIntervalSeconds.ToString();
        RefreshChatTemplateStatus();
    }

    private void RefreshChatTemplateStatus()
    {
        var profileId = CredentialStore.GetActiveProfile().Id;
        var template = ProfileSecretStore.Load(profileId, "chat-template");
        if (string.IsNullOrWhiteSpace(template))
        {
            var legacyTemplate = LocalSecretStore.Load("chat-template");
            if (!string.IsNullOrWhiteSpace(legacyTemplate))
            {
                ProfileSecretStore.Save(profileId, "chat-template", legacyTemplate);
                LocalSecretStore.Clear("chat-template");
                template = legacyTemplate;
                _logger.Write("account", "Перенесён сохранённый шаблон чата в профиль аккаунта", "ok");
            }
        }

        SpamTemplateBadge.Text = string.IsNullOrWhiteSpace(template) ? "ШАБЛОН НЕ ЗАПИСАН" : "ШАБЛОН СОХРАНЁН ЛОКАЛЬНО";
        SpamTemplateBadge.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
            string.IsNullOrWhiteSpace(template) ? "#E3B76E" : "#86B8E8"));
    }

    private void SavePreferences_Click(object sender, RoutedEventArgs e)
    {
        _settings.FarmAutoClaim = FarmAutoClaimCheck.IsChecked == true;
        _settings.FarmAutoSell = FarmAutoSellCheck.IsChecked == true;
        _settings.RafflesAutoJoin = RafflesAutoCheck.IsChecked == true;
        _settings.StartWithWindows = StartWithWindowsCheck.IsChecked == true;
        _settings.MinimizeToTray = MinimizeToTrayCheck.IsChecked == true;
        _settings.NotificationsEnabled = NotificationsCheck.IsChecked == true;
        _settings.PromoIntervalSeconds = ParseBounded(PromoIntervalSettingsBox.Text, 1, 86400, 1);
        _settings.SpamIntervalSeconds = ParseBounded(SpamIntervalSettingsBox.Text, 1, 86400, 5);
        _settings.TelegramApiId = int.TryParse(TelegramApiIdBox.Text, out var apiId) ? Math.Max(0, apiId) : 0;
        _settings.TelegramPhone = TelegramPhoneBox.Text.Trim();
        _settings.TelegramMirror = MirrorBox.SelectedItem?.ToString() ?? Catalog.Mirrors[0];
        _settings.Save();

        ApplyStartupSetting();
        ApplyTraySetting();
        ApplyAutomationSettings();

        FooterStatusText.Text = "Настройки сохранены";
        _logger.Write("settings", "Локальные настройки обновлены", "ok");
    }

    private static int ParseBounded(string value, int min, int max, int fallback) =>
        int.TryParse(value, out var parsed) ? Math.Clamp(parsed, min, max) : fallback;

    private void FarmAutoClaim_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _settings.FarmAutoClaim = FarmAutoClaimCheck.IsChecked == true;
        _settings.FarmAutoSell = FarmAutoSellCheck.IsChecked == true;
        _settings.Save();
        if (_settings.FarmAutoClaim)
            _automation.StartFarm(CredentialStore.Load, () => _settings.FarmAutoSell);
        else
            _automation.StopFarm();
    }

    private void FarmAutoSell_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _settings.FarmAutoSell = FarmAutoSellCheck.IsChecked == true;
        _settings.Save();
    }

    private void RafflesAuto_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _settings.RafflesAutoJoin = RafflesAutoCheck.IsChecked == true;
        _settings.Save();
        if (_settings.RafflesAutoJoin)
            _automation.StartRaffles(CredentialStore.Load);
        else if (_settings.AutoRaffleIds.Count > 0)
            _automation.StartRaffles(CredentialStore.Load, _settings.AutoRaffleIds);
        else
            _automation.StopRaffles();
        RefreshRaffleAutoButtons();
    }

    private void ApplyAutomationSettings()
    {
        if (_settings.FarmAutoClaim) _automation.StartFarm(CredentialStore.Load, () => _settings.FarmAutoSell);
        else _automation.StopFarm();
        if (_settings.RafflesAutoJoin) _automation.StartRaffles(CredentialStore.Load);
        else if (_settings.AutoRaffleIds.Count > 0) _automation.StartRaffles(CredentialStore.Load, _settings.AutoRaffleIds);
        else _automation.StopRaffles();
        RefreshRaffleAutoButtons();
    }

    private void Automation_StateChanged(AutomationSnapshot snapshot)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => UpdateAutomationVisuals(snapshot));
            return;
        }
        UpdateAutomationVisuals(snapshot);
    }

    private void UpdateAutomationVisuals(AutomationSnapshot snapshot)
    {
        FarmAutomationStateText.Text = snapshot.FarmActive ? "Автоматизация активна" : "Автоматизация выключена";
        FarmNextRunText.Text = AutomationCoordinator.Describe(snapshot.FarmNextUtc);
        RafflesAutomationStateText.Text = snapshot.RafflesActive
            ? $"Работает · {snapshot.RaffleSchedules} расписаний"
            : "Выключено";
        RafflesNextRunText.Text = snapshot.RafflesActive
            ? AutomationCoordinator.Describe(snapshot.RafflesNextUtc)
            : "25 розыгрышей · расписание по периодам";

        DashboardFarmState.Text = snapshot.FarmActive ? "Активна" : "Отключена";
        DashboardRaffleState.Text = snapshot.RafflesActive ? "Активны" : "Отключены";
        SetPulse(FarmPulse, snapshot.FarmActive);
        SetPulse(RafflesPulse, snapshot.RafflesActive);
        SetPulse(DashboardFarmPulse, snapshot.FarmActive);
        SetPulse(DashboardRafflePulse, snapshot.RafflesActive);
        FarmActivityBar.Visibility = snapshot.FarmActive ? Visibility.Visible : Visibility.Collapsed;
        FarmActivityBar.IsIndeterminate = snapshot.FarmActive;
        RafflesActivityBar.Visibility = snapshot.RafflesActive ? Visibility.Visible : Visibility.Collapsed;
        RafflesActivityBar.IsIndeterminate = snapshot.RafflesActive;

        var active = (snapshot.FarmActive ? 1 : 0) + (snapshot.RafflesActive ? 1 : 0) + (_telegram.IsMonitoring ? 1 : 0) + (_spamCts is { IsCancellationRequested: false } ? 1 : 0);
        DashboardActiveCount.Text = active.ToString("00");
        if (snapshot.FarmNextUtc is not null && (snapshot.RafflesNextUtc is null || snapshot.FarmNextUtc < snapshot.RafflesNextUtc))
        {
            DashboardNextTask.Text = "Ежедневное яйцо";
            DashboardNextTime.Text = AutomationCoordinator.Describe(snapshot.FarmNextUtc);
        }
        else if (snapshot.RafflesNextUtc is not null)
        {
            DashboardNextTask.Text = "Автоучастие в розыгрыше";
            DashboardNextTime.Text = AutomationCoordinator.Describe(snapshot.RafflesNextUtc);
        }
        else
        {
            DashboardNextTask.Text = "Нет запланированных запусков";
            DashboardNextTime.Text = "Включи автоматизацию в нужном разделе.";
        }
    }

    private void SetPulse(System.Windows.Shapes.Ellipse indicator, bool active)
    {
        indicator.BeginAnimation(UIElement.OpacityProperty, null);
        indicator.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(active ? "#86B8E8" : "#788796"));
        indicator.Opacity = 1;
        if (!active) return;

        var pulse = new DoubleAnimation(.25, 1, TimeSpan.FromSeconds(1.05))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        indicator.BeginAnimation(UIElement.OpacityProperty, pulse);
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) { WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized; return; }
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void WindowMinimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void WindowMaximize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        WindowMaximizeButton.Content = WindowState == WindowState.Maximized ? "❐" : "□";
    }

    private void WindowClose_Click(object sender, RoutedEventArgs e) => Close();

    private void MenuButton_Click(object sender, RoutedEventArgs e)
    {
        var drawerTransform = (TranslateTransform)NavigationDrawer.RenderTransform;
        var open = drawerTransform.X < -138;
        drawerTransform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(
            drawerTransform.X, open ? 0 : -276, TimeSpan.FromMilliseconds(320))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
        _logger.Write("navigation", open ? "Открыто меню разделов" : "Закрыто меню разделов", "info");
    }

    private void Navigate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string key })
        {
            ShowPage(key);
            var drawerTransform = (TranslateTransform)NavigationDrawer.RenderTransform;
            drawerTransform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(
                drawerTransform.X, -276, TimeSpan.FromMilliseconds(260))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
            });
        }
    }

    private void ShowPage(string key)
    {
        if (!_pages.TryGetValue(key, out var selected)) return;
        foreach (var item in _pages.Values) item.Page.Visibility = Visibility.Collapsed;

        selected.Page.Visibility = Visibility.Visible;
        selected.Page.Opacity = 0;
        var slide = new TranslateTransform(0, 26);
        var scale = new ScaleTransform(.975, .975);
        var transform = new TransformGroup();
        transform.Children.Add(scale);
        transform.Children.Add(slide);
        selected.Page.RenderTransformOrigin = new System.Windows.Point(.5, .08);
        selected.Page.RenderTransform = transform;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        selected.Page.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(430)) { EasingFunction = ease });
        slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(26, 0, TimeSpan.FromMilliseconds(520)) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(.975, 1, TimeSpan.FromMilliseconds(520)) { EasingFunction = ease });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(.975, 1, TimeSpan.FromMilliseconds(520)) { EasingFunction = ease });

        PageHeading.Text = selected.Title;
        PageSubheading.Text = selected.Subtitle;
        FooterStatusText.Text = $"Раздел / {selected.Title}";
        foreach (var (name, button) in _navigation)
        {
            var isSelected = name == key;
            button.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(isSelected ? "#26394D" : "#00000000"));
            button.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(isSelected ? "#A8CCF2" : "#A7B2C0"));
        }
        MainScroll.ScrollToTop();

        if (key == "Spam") _ = EnsureBrowserAsync();
        if (key == "Promo" && _settings.TelegramAutoMonitor && !_telegram.IsReady)
            TelegramStatusText.Text = "Автоматический мониторинг включён в настройках, ожидается подключение.";
    }

    private void GoAccount_Click(object sender, RoutedEventArgs e) => ShowPage("Account");
    private void GoLogs_Click(object sender, RoutedEventArgs e) => ShowPage("Logs");

    private void OpenSite_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("https://cs2a.run") { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Не удалось открыть сайт", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void OpenBrowserLogin_Click(object sender, RoutedEventArgs e)
    {
        ShowPage("Spam");
    }

    private void Connect_Click(object sender, RoutedEventArgs e)
    {
        var token = JwtTokenBox.Text.Trim();
        if (!token.StartsWith("eyJ", StringComparison.Ordinal) || token.Length < 30)
        {
            MessageBox.Show(this, "Введи действующий JWT из сессии CS2A.", "Подключение аккаунта", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            CredentialStore.Save(token, null, null);
            JwtTokenBox.Clear();
            SetAccountStatus("Аккаунт подключён", "Токен зашифрован Windows DPAPI для текущего пользователя.");
            _logger.Write("account", "JWT сохранён локально с защитой DPAPI", "ok");
            FooterStatusText.Text = "Аккаунт подключён";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Не удалось сохранить токен", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SetAccountStatus(string shortText, string detail)
    {
        TopStatusText.Text = shortText;
        SidebarAccountText.Text = shortText;
        ConnectionStatusText.Text = detail;
        AccountPulse.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#86B8E8"));
    }

    private void RefreshAccountProfiles()
    {
        if (!MultiAccountEnabled) return;
        var active = CredentialStore.GetActiveProfile();
        _updatingProfiles = true;
        try
        {
            AccountProfilesBox.ItemsSource = null;
            AccountProfilesBox.ItemsSource = CredentialStore.GetProfiles();
            AccountProfilesBox.SelectedValue = active.Id;
        }
        finally { _updatingProfiles = false; }
    }

    private void PauseAccountBoundAutomation()
    {
        _automation.StopFarm();
        _automation.StopRaffles();
        StopSpamLoop("Автоматизация чата приостановлена при переключении аккаунта");
        if (_telegram.IsMonitoring) _ = _telegram.StopAsync();
        UpdateAutomationVisuals(_automation.Snapshot);
    }

    private void AddAccountProfile_Click(object sender, RoutedEventArgs e)
    {
        if (!MultiAccountEnabled)
        {
            MessageBox.Show(this, "Добавление аккаунтов доступно с подпиской от одного года.", "Мультиаккаунты", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        PauseAccountBoundAutomation();
        var profile = CredentialStore.CreateProfile();
        CredentialStore.SetActiveProfile(profile.Id);
        RefreshAccountProfiles();
        RefreshChatTemplateStatus();
        TopStatusText.Text = "Ожидание авторизации";
        SidebarAccountText.Text = profile.Username;
        ConnectionStatusText.Text = "Новый профиль создан. Войди в нужный аккаунт CS2A во встроенном браузере.";
        AccountPulse.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#788796"));
        MultiAccountStatusText.Text = $"Активен профиль «{profile.Username}». Его cookies и JWT хранятся отдельно.";
        _logger.Write("account", $"Создан отдельный профиль: {profile.Username}", "ok");
        ShowPage("Spam");
    }

    private void AccountProfilesBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingProfiles || !MultiAccountEnabled) return;
        var profileId = AccountProfilesBox.SelectedValue?.ToString();
        if (string.IsNullOrWhiteSpace(profileId) || profileId == CredentialStore.GetActiveProfile().Id) return;
        PauseAccountBoundAutomation();
        if (!CredentialStore.SetActiveProfile(profileId)) return;
        var profile = CredentialStore.GetActiveProfile();
        var token = CredentialStore.Load();
        TopStatusText.Text = string.IsNullOrWhiteSpace(token) ? "Ожидание авторизации" : "Аккаунт подключён";
        SidebarAccountText.Text = string.IsNullOrWhiteSpace(profile.Username) ? "Новый аккаунт" : profile.Username;
        ConnectionStatusText.Text = string.IsNullOrWhiteSpace(token)
            ? "Войди в CS2A во встроенном браузере этого профиля."
            : $"Подключён аккаунт {profile.Username}. Сессия загружена из отдельного профиля.";
        AccountPulse.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
            string.IsNullOrWhiteSpace(token) ? "#788796" : "#86B8E8"));
        MultiAccountStatusText.Text = $"Активен профиль «{profile.Username}».";
        _browserReady = false;
        RefreshAccountProfiles();
        RefreshChatTemplateStatus();
        _logger.Write("account", $"Переключение на профиль: {profile.Username}", "ok");
        ShowPage("Spam");
    }

    private void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        CredentialStore.Clear();
        TopStatusText.Text = "Ожидание авторизации";
        SidebarAccountText.Text = "Не авторизован";
        ConnectionStatusText.Text = "Сохранённый токен удалён с этого устройства.";
        AccountPulse.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#788796"));
        _logger.Write("account", "Локальный JWT удалён", "info");
        FooterStatusText.Text = "Аккаунт отключён";
    }

    private async void PromoActivate_Click(object sender, RoutedEventArgs e)
    {
        var code = PromoCodeParser.Normalize(PromoCodeBox.Text);
        if (code is null)
        {
            PromoResultText.Text = "Код не распознан. Допустимы буквы и цифры, от 3 до 40 символов.";
            return;
        }
        var jwt = CredentialStore.Load();
        if (string.IsNullOrWhiteSpace(jwt))
        {
            PromoResultText.Text = "Сначала подключи аккаунт CS2A.";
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
            FooterStatusText.Text = result.Success ? "Ферма / действие завершено" : "Ферма / проверь результат";
        }
        catch (Exception ex)
        {
            FarmStatusText.Text = $"Ошибка: {ex.Message}";
            _logger.Write("farm", ex.Message, "bad");
        }
    }


    private void ToggleRaffleAuto_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || !int.TryParse(button.Tag?.ToString(), out var id)) return;
        var selected = _settings.AutoRaffleIds.ToHashSet();
        var wasGlobal = _settings.RafflesAutoJoin;
        if (wasGlobal)
        {
            selected = Catalog.Lotteries.Select(x => x.Id).Where(x => x != id).ToHashSet();
            _settings.RafflesAutoJoin = false;
            RafflesAutoCheck.IsChecked = false;
        }
        else if (!selected.Add(id))
        {
            selected.Remove(id);
        }

        _settings.AutoRaffleIds = selected.Order().ToList();
        _settings.Save();
        if (_settings.RafflesAutoJoin)
            _automation.StartRaffles(CredentialStore.Load);
        else if (_settings.AutoRaffleIds.Count > 0)
            _automation.StartRaffles(CredentialStore.Load, _settings.AutoRaffleIds);
        else
            _automation.StopRaffles();

        RefreshRaffleAutoButton(button);
        RafflesAutomationStateText.Text = _automation.Snapshot.RafflesActive
            ? $"Работает · {_automation.Snapshot.RaffleSchedules} расписаний"
            : "Выключено";
    }

    private void RaffleAutoButton_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Button button) RefreshRaffleAutoButton(button);
    }

    private void RefreshRaffleAutoButtons()
    {
        foreach (var button in FindButtons(RafflesItems))
            if (button.Content?.ToString()?.StartsWith("АВТО", StringComparison.Ordinal) == true)
                RefreshRaffleAutoButton(button);
    }

    private static IEnumerable<Button> FindButtons(DependencyObject root)
    {
        if (root is not Visual) yield break;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button button) yield return button;
            foreach (var nested in FindButtons(child)) yield return nested;
        }
    }

    private void RefreshRaffleAutoButton(Button button)
    {
        if (!int.TryParse(button.Tag?.ToString(), out var id)) return;
        var enabled = _settings.RafflesAutoJoin || _settings.AutoRaffleIds.Contains(id);
        button.Content = enabled ? "АВТО · ВКЛ" : "АВТО · ВЫКЛ";
        button.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(enabled ? "#86B8E8" : "#D8E0E9"));
    }

    private void RafflesRefresh_Click(object sender, RoutedEventArgs e)
    {
        RafflesItems.ItemsSource = null;
        RafflesItems.ItemsSource = Catalog.Lotteries;
        RafflesStatusText.Text = $"Каталог обновлён · {Catalog.Lotteries.Length} позиций.";
        FooterStatusText.Text = $"Каталог / {Catalog.Lotteries.Length} розыгрышей";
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
            FooterStatusText.Text = result.Success ? "Заявка отправлена" : "Участие отклонено";
        }
        catch (Exception ex)
        {
            RafflesStatusText.Text = $"Ошибка: {ex.Message}";
            _logger.Write("raffles", ex.Message, "bad");
        }
        finally { button.IsEnabled = true; }
    }

    private async void TelegramConnect_Click(object sender, RoutedEventArgs e)
    {
        var apiId = int.TryParse(TelegramApiIdBox.Text.Trim(), out var parsed) ? parsed : 0;
        var apiHash = TelegramApiHashBox.Password.Trim();
        var phone = TelegramPhoneBox.Text.Trim();
        if (apiId <= 0 || string.IsNullOrWhiteSpace(apiHash) || string.IsNullOrWhiteSpace(phone))
        {
            TelegramStatusText.Text = "Заполни API ID, API Hash и номер телефона.";
            return;
        }

        try
        {
            LocalSecretStore.Save("telegram-api-hash", apiHash);
            LocalSecretStore.Save("telegram-phone", phone);
            _settings.TelegramApiId = apiId;
            _settings.TelegramPhone = phone;
            _settings.TelegramMirror = MirrorBox.SelectedItem?.ToString() ?? Catalog.Mirrors[0];
            _settings.TelegramScanDays = ParseBounded(TelegramScanDaysBox.Text, 1, 36500, 7);
            _settings.PromoIntervalSeconds = ParseBounded(TelegramActivationIntervalBox.Text, 1, 86400, 1);
            _settings.Save();
            PromoIntervalSettingsBox.Text = _settings.PromoIntervalSeconds.ToString();

            TelegramStatusText.Text = "Запускаю TDLib и соединяюсь с Telegram…";
            await _telegram.StartAsync(apiId, apiHash, phone, _settings.TelegramMirror,
                _settings.PromoIntervalSeconds, _settings.TelegramScanDays, false);
            SetPulse(PromoTelegramPulse, true);
        }
        catch (Exception ex)
        {
            TelegramStatusText.Text = $"Не удалось подключиться: {ex.Message}";
            _logger.Write("promo", $"TDLib: {ex.Message}", "bad");
        }
    }

    private async void TelegramSubmitCode_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _telegram.SubmitCodeAsync(TelegramCodeBox.Text.Trim());
            TelegramCodeBox.Clear();
            TelegramStatusText.Text = "Код отправлен в Telegram.";
        }
        catch (Exception ex) { TelegramStatusText.Text = ex.Message; }
    }

    private async void TelegramSubmitPassword_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _telegram.SubmitPasswordAsync(TelegramPasswordBox.Password);
            TelegramPasswordBox.Clear();
            TelegramStatusText.Text = "Пароль 2FA отправлен.";
        }
        catch (Exception ex) { TelegramStatusText.Text = ex.Message; }
    }

    private void TelegramMonitorStart_Click(object sender, RoutedEventArgs e)
    {
        if (!_telegram.IsReady)
        {
            TelegramStatusText.Text = "Сначала подключи Telegram и подтверди авторизацию.";
            return;
        }
        _settings.TelegramAutoMonitor = true;
        _settings.Save();
        _telegram.SetMonitoring(true);
        DashboardPromoState.Text = "Мониторинг активен";
        SetPulse(DashboardPromoPulse, true);
        SetPulse(PromoTelegramPulse, true);
    }

    private void TelegramMonitorPause_Click(object sender, RoutedEventArgs e)
    {
        _settings.TelegramAutoMonitor = false;
        _settings.Save();
        _telegram.SetMonitoring(false);
        DashboardPromoState.Text = "Пауза";
        SetPulse(PromoTelegramPulse, false);
    }

    private async void TelegramScan_Click(object sender, RoutedEventArgs e)
    {
        await _telegram.ScanHistoryAsync();
    }

    private async void TelegramStop_Click(object sender, RoutedEventArgs e)
    {
        _settings.TelegramAutoMonitor = false;
        _settings.Save();
        await _telegram.StopAsync();
        DashboardPromoState.Text = "Отключён";
        SetPulse(DashboardPromoPulse, false);
        SetPulse(PromoTelegramPulse, false);
    }

    private void Telegram_StatusChanged(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => Telegram_StatusChanged(message));
            return;
        }
        TelegramStatusText.Text = message;
        TopStatusText.Text = message.Contains("авторизован", StringComparison.OrdinalIgnoreCase)
            ? "Telegram подключён"
            : TopStatusText.Text;
        if (message.Contains("ошиб", StringComparison.OrdinalIgnoreCase) || message.Contains("не удалось", StringComparison.OrdinalIgnoreCase))
            SetPulse(PromoTelegramPulse, false);
        if (message.Contains("актив", StringComparison.OrdinalIgnoreCase) || message.Contains("подключён", StringComparison.OrdinalIgnoreCase))
        {
            DashboardPromoState.Text = "Telegram активен";
            SetPulse(DashboardPromoPulse, true);
        }
    }

    private void Telegram_CodeFound(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => Telegram_CodeFound(message));
            return;
        }
        TelegramCodesText.Text = $"{DateTime.Now:HH:mm:ss}  ·  {message}";
    }

    private async Task EnsureBrowserAsync()
    {
        try
        {
            var accountProfile = CredentialStore.GetActiveProfile();
            var profileId = accountProfile.Id;
            if (!_browserProfiles.TryGetValue(profileId, out var browser))
            {
                browser = new WebView2CompositionControl
                {
                    DefaultBackgroundColor = System.Drawing.Color.FromArgb(11, 17, 25),
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch
                };
                BrowserHost.Children.Add(browser);
                _browserProfiles[profileId] = browser;
            }

            foreach (var pair in _browserProfiles)
                pair.Value.Visibility = pair.Key == profileId ? Visibility.Visible : Visibility.Collapsed;
            _activeBrowser = browser;

            if (_browserReadyProfiles.Contains(profileId))
            {
                _browserReady = true;
                return;
            }
            _browserReady = false;

            var userDataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CS2A Helper", "WebView2", profileId);
            MigrateLegacyBrowserData(userDataFolder);
            Directory.CreateDirectory(userDataFolder);
            if (!_browserInitializedProfiles.Contains(profileId))
            {
                var environment = await Microsoft.Web.WebView2.Core.CoreWebView2Environment.CreateAsync(null, userDataFolder);
                await browser.EnsureCoreWebView2Async(environment);
                browser.CoreWebView2.WebMessageReceived += Browser_WebMessageReceived;
                browser.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
                browser.CoreWebView2.Settings.IsStatusBarEnabled = false;

                const string bridge = """
                (() => {
                  if (window.AndroidBridge) return;
                  window.AndroidBridge = {
                    emit: (type, json) => window.chrome.webview.postMessage(JSON.stringify({kind:'emit', type:String(type), json:String(json || '{}')})),
                    resolve: (reqId, json) => window.chrome.webview.postMessage(JSON.stringify({kind:'resolve', reqId:Number(reqId), json:String(json || '{}')}))
                  };
                })();
                """;
                await browser.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(bridge);
                var injectionPath = Path.Combine(AppContext.BaseDirectory, "Assets", "cs2a_inject.js");
                if (!File.Exists(injectionPath))
                    throw new FileNotFoundException("Не найден модуль инъекции чата.", injectionPath);
                var injection = await File.ReadAllTextAsync(injectionPath);
                await browser.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(injection);
                _browserInitializedProfiles.Add(profileId);
            }

            var template = ProfileSecretStore.Load(profileId, "chat-template");
            if (!string.IsNullOrWhiteSpace(template))
                await browser.CoreWebView2.ExecuteScriptAsync($"window.__cs2aImportTpl({JsonSerializer.Serialize(template)});");

            _browserNavigation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<Microsoft.Web.WebView2.Core.CoreWebView2NavigationCompletedEventArgs>? navigationHandler = null;
            navigationHandler = (_, args) =>
            {
                browser.CoreWebView2.NavigationCompleted -= navigationHandler;
                _browserNavigation?.TrySetResult(args.IsSuccess);
            };
            browser.CoreWebView2.NavigationCompleted += navigationHandler;
            browser.Source = new Uri("https://cs2a.run");
            var loaded = await _browserNavigation.Task.WaitAsync(TimeSpan.FromSeconds(45));
            if (!loaded) throw new InvalidOperationException("Сайт не завершил загрузку во встроенном браузере.");
            _browserReadyProfiles.Add(profileId);
            _browserReady = true;
            SpamStateText.Text = $"Браузер профиля «{accountProfile.Username}» готов. Войди в аккаунт и открой чат.";
        }
        catch (Exception ex)
        {
            _browserReady = false;
            SpamStateText.Text = $"WebView2 недоступен: {ex.Message}";
            _logger.Write("spam", $"WebView2: {ex.Message}", "bad");
        }
    }

    private void MigrateLegacyBrowserData(string targetFolder)
    {
        var legacyFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CS2A Helper", "WebView2");
        if (!Directory.Exists(legacyFolder) || Directory.Exists(targetFolder)) return;

        try
        {
            var containsProfileFolders = Directory.EnumerateDirectories(legacyFolder)
                .Any(path => Guid.TryParseExact(Path.GetFileName(path), "N", out _));
            if (containsProfileFolders) return;

            var legacyEntries = Directory.EnumerateFileSystemEntries(legacyFolder).ToArray();
            if (legacyEntries.Length == 0) return;
            Directory.CreateDirectory(targetFolder);
            foreach (var entry in legacyEntries)
            {
                var destination = Path.Combine(targetFolder, Path.GetFileName(entry));
                if (Directory.Exists(entry)) Directory.Move(entry, destination);
                else File.Move(entry, destination);
            }
            _logger.Write("account", "Старая браузерная сессия перенесена в основной профиль", "ok");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.Write("account", $"Не удалось перенести старую браузерную сессию: {ex.Message}", "warning");
        }
    }

    private async void Browser_WebMessageReceived(object? sender, Microsoft.Web.WebView2.Core.CoreWebView2WebMessageReceivedEventArgs e)
    {
        var browserEntry = _browserProfiles.FirstOrDefault(x => ReferenceEquals(x.Value.CoreWebView2, sender));
        if (browserEntry.Value is null) return;
        var profileId = browserEntry.Key;
        var browser = browserEntry.Value;
        var isActiveProfile = profileId == CredentialStore.GetActiveProfile().Id;

        try
        {
            var raw = e.TryGetWebMessageAsString();
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            var kind = root.TryGetProperty("kind", out var k) ? k.GetString() : "";
            if (kind == "resolve")
            {
                var id = root.TryGetProperty("reqId", out var idValue) ? idValue.GetInt32() : 0;
                var json = root.TryGetProperty("json", out var jsonValue) ? jsonValue.GetString() ?? "{}" : "{}";
                if (isActiveProfile && _spamPending.TryRemove(id, out var completion)) completion.TrySetResult(json);
                return;
            }
            if (kind != "emit") return;

            var type = root.TryGetProperty("type", out var typeValue) ? typeValue.GetString() : "";
            var data = root.TryGetProperty("json", out var dataValue) ? dataValue.GetString() ?? "{}" : "{}";
            using var payload = JsonDocument.Parse(data);
            switch (type)
            {
                case "jwt":
                    var token = payload.RootElement.TryGetProperty("token", out var tokenValue) ? tokenValue.GetString() : "";
                    if (!string.IsNullOrWhiteSpace(token) && token.StartsWith("eyJ", StringComparison.Ordinal))
                    {
                        var username = payload.RootElement.TryGetProperty("username", out var usernameValue) ? usernameValue.GetString() : "";
                        var userId = payload.RootElement.TryGetProperty("userId", out var userIdValue) ? userIdValue.GetString() : "";
                        CredentialStore.Save(profileId, token, userId, username);
                        if (isActiveProfile)
                        {
                            RefreshAccountProfiles();
                            SetAccountStatus("Аккаунт подключён", string.IsNullOrWhiteSpace(username)
                                ? "JWT найден во встроенном браузере и зашифрован локально."
                                : $"Подключён аккаунт {username}. JWT зашифрован локально.");
                        }
                        _logger.Write("account", $"Сайт CS2A передал токен профилю {profileId[..8]}", "ok");
                    }
                    break;
                case "learned":
                    await SaveLearnedTemplateAsync(profileId, browser);
                    break;
                case "stop-signal":
                    if (isActiveProfile) StopSpamLoop("Сайт сообщил об остановке чата");
                    break;
                case "profile":
                    var name = payload.RootElement.TryGetProperty("username", out var n) ? n.GetString() : "";
                    var profileUserId = payload.RootElement.TryGetProperty("userId", out var id) ? id.GetString() : "";
                    CredentialStore.UpdateProfile(profileId, profileUserId, name);
                    if (isActiveProfile) RefreshAccountProfiles();
                    if (!string.IsNullOrWhiteSpace(name)) _logger.Write("account", $"Профиль CS2A: {name}", "ok");
                    break;
                case "warn":
                    if (isActiveProfile) _logger.Write("spam", "Сайт вернул предупреждение при отправке сообщения", "warning");
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.Write("spam", $"Ошибка обмена с браузером: {ex.Message}", "bad");
        }
    }

    private async Task SaveLearnedTemplateAsync(string profileId, WebView2CompositionControl browser)
    {
        if (browser.CoreWebView2 is null) return;
        try
        {
            var encoded = await browser.CoreWebView2.ExecuteScriptAsync("window.__cs2aExportTpl()");
            var template = JsonSerializer.Deserialize<string>(encoded) ?? "";
            if (string.IsNullOrWhiteSpace(template)) return;
            ProfileSecretStore.Save(profileId, "chat-template", template);
            if (profileId == CredentialStore.GetActiveProfile().Id)
            {
                SpamTemplateBadge.Text = "ШАБЛОН ЗАПИСАН И ЗАШИФРОВАН";
                SpamTemplateBadge.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#86B8E8"));
                SpamStateText.Text = "Формат отправки записан. Автоматизация готова.";
            }
            _logger.Write("spam", $"Формат запроса чата сохранён для профиля {profileId[..8]}", "ok");
        }
        catch (Exception ex) { _logger.Write("spam", $"Не удалось сохранить шаблон: {ex.Message}", "bad"); }
    }

    private async void BrowserReload_Click(object sender, RoutedEventArgs e)
    {
        await EnsureBrowserAsync();
        if (_browserReady) SiteBrowser.Reload();
    }

    private async void SpamTraining_Click(object sender, RoutedEventArgs e)
    {
        await EnsureBrowserAsync();
        if (!_browserReady) return;
        var template = ProfileSecretStore.Load(CredentialStore.GetActiveProfile().Id, "chat-template");
        if (!string.IsNullOrWhiteSpace(template))
        {
            var status = await SiteBrowser.CoreWebView2.ExecuteScriptAsync("window.__cs2aStatus()");
            SpamStateText.Text = "Шаблон сохранён. Для обновления формата отправь вручную сообщение в чате.";
            _logger.Write("spam", $"Состояние шаблона браузера: {status}", "info");
        }
        else
        {
            SpamStateText.Text = "Отправь одно обычное сообщение в чат сайта — формат будет записан автоматически.";
            FooterStatusText.Text = "Ожидается ручной пример чата";
        }
    }

    private async void SpamStart_Click(object sender, RoutedEventArgs e)
    {
        await EnsureBrowserAsync();
        if (!_browserReady || SiteBrowser.CoreWebView2 is null) return;
        var jwt = CredentialStore.Load();
        if (string.IsNullOrWhiteSpace(jwt))
        {
            SpamStateText.Text = "Сначала войди на cs2a.run во встроенном браузере.";
            return;
        }
        var template = ProfileSecretStore.Load(CredentialStore.GetActiveProfile().Id, "chat-template");
        if (string.IsNullOrWhiteSpace(template))
        {
            SpamStateText.Text = "Сначала обучи формат: отправь одно сообщение вручную в чате.";
            return;
        }
        var message = SpamMessageBox.Text.Trim();
        if (message.Length < 1)
        {
            SpamStateText.Text = "Введи текст сообщения.";
            return;
        }

        StopSpamLoop("Перезапуск цикла отправки");
        _settings.SpamIntervalSeconds = ParseBounded(SpamIntervalBox.Text, 1, 86400, 5);
        _settings.Save();

        try
        {
            await SiteBrowser.CoreWebView2.ExecuteScriptAsync($"window.__cs2aImportTpl({JsonSerializer.Serialize(template)});");
            await SiteBrowser.CoreWebView2.ExecuteScriptAsync("window.__cs2aConfig(true, '');");
            var cts = new CancellationTokenSource();
            _spamCts = cts;
            SetPulse(DashboardPromoPulse, true);
            SpamStateText.Text = "Автоотправка активна · ожидание ответа";
            _logger.Write("spam", "Автоматизация чата запущена", "ok");
            _ = SpamLoopAsync(message, jwt, SiteBrowser, cts.Token);
            UpdateAutomationVisuals(_automation.Snapshot);
        }
        catch (Exception ex)
        {
            SpamStateText.Text = $"Не удалось запустить: {ex.Message}";
            _logger.Write("spam", ex.Message, "bad");
        }
    }

    private async Task SpamLoopAsync(string message, string jwt, WebView2CompositionControl browser, CancellationToken token)
    {
        var sent = 0;
        var failures = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var requestId = Interlocked.Increment(ref _spamRequestId);
                var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                _spamPending[requestId] = completion;
                var script = $"window.__cs2aSend({JsonSerializer.Serialize(message)}, {JsonSerializer.Serialize(jwt)}, {requestId});";
                await browser.CoreWebView2.ExecuteScriptAsync(script);
                var raw = await completion.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
                using var result = JsonDocument.Parse(raw);
                var ok = result.RootElement.TryGetProperty("ok", out var okValue) && okValue.ValueKind == JsonValueKind.True;
                if (ok)
                {
                    failures = 0;
                    sent++;
                    SpamStateText.Text = $"Работает · отправлено: {sent}";
                    if (sent == 1 || sent % 10 == 0) _logger.Write("spam", $"Отправлено сообщений: {sent}", "ok");
                }
                else
                {
                    failures++;
                    var error = result.RootElement.TryGetProperty("error", out var errorValue)
                        ? errorValue.GetString() : "сервер отклонил запрос";
                    SpamStateText.Text = $"Ошибка отправки ({failures}/5): {error}";
                    _logger.Write("spam", SpamStateText.Text, "bad");
                    if (failures >= 5)
                    {
                        StopSpamLoop("Остановлено после пяти ошибок подряд");
                        return;
                    }
                }

                await Task.Delay(TimeSpan.FromSeconds(_settings.SpamIntervalSeconds), token);
            }
        }
        catch (OperationCanceledException) { }
        catch (TimeoutException)
        {
            _logger.Write("spam", "Нет ответа браузерного модуля за 30 секунд", "bad");
            StopSpamLoop("Нет ответа браузера");
        }
        catch (Exception ex)
        {
            _logger.Write("spam", $"Цикл отправки остановлен: {ex.Message}", "bad");
            StopSpamLoop($"Ошибка: {ex.Message}");
        }
        finally
        {
            foreach (var entry in _spamPending)
                if (_spamPending.TryRemove(entry.Key, out var pending)) pending.TrySetCanceled();
            if (_spamCts?.Token == token) _spamCts = null;
        }
    }

    private void SpamStop_Click(object sender, RoutedEventArgs e) => StopSpamLoop("Остановлено пользователем");

    private void StopSpamLoop(string reason)
    {
        var cts = _spamCts;
        _spamCts = null;
        cts?.Cancel();
        cts?.Dispose();
        if (_activeBrowser?.CoreWebView2 is not null)
            _ = _activeBrowser.CoreWebView2.ExecuteScriptAsync("window.__cs2aConfig(false, '');");
        SpamStateText.Text = reason;
        if (cts is not null) _logger.Write("spam", reason, "info");
        UpdateAutomationVisuals(_automation.Snapshot);
    }

    private void ExportLogs_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Сохранить диагностические логи",
            Filter = "Текстовый файл (*.txt)|*.txt",
            FileName = $"cs2a-helper-logs-{DateTime.Now:yyyyMMdd-HHmmss}.txt"
        };
        if (dialog.ShowDialog(this) != true) return;
        File.WriteAllText(dialog.FileName, _logger.ReadAll());
        FooterStatusText.Text = "Логи экспортированы";
        MessageBox.Show(this, "Диагностические логи сохранены.", "Экспорт логов", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ClearLogs_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Очистить локальный журнал событий?", "Журнал событий",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _logger.Clear();
        LogEntries.Children.Clear();
        DashboardActivity.Children.Clear();
        FooterStatusText.Text = "Журнал очищен";
    }


    private void AttachSectionLogWidgets()
    {
        AddSectionLogWidget("Promo", PromoPage);
        AddSectionLogWidget("Farm", FarmPage);
        AddSectionLogWidget("Raffles", RafflesPage);
        AddSectionLogWidget("Spam", SpamPage);
        AddSectionLogWidget("Account", AccountPage);
        AddSectionLogWidget("Settings", SettingsPage);
    }

    private void AddSectionLogWidget(string key, StackPanel page)
    {
        var entries = new StackPanel();
        _sectionLogPanels[key] = entries;
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = "ПОСЛЕДНИЕ СОБЫТИЯ", Foreground = new SolidColorBrush(Color.FromRgb(132, 169, 214)), FontSize = 10, FontWeight = FontWeights.Bold });
        panel.Children.Add(entries);
        entries.Children.Add(new TextBlock { Text = "События этого раздела появятся здесь.", Foreground = new SolidColorBrush(Color.FromRgb(130, 136, 146)), FontSize = 11, Margin = new Thickness(0, 9, 0, 0) });
        page.Children.Add(new Border { Background = new SolidColorBrush(Color.FromRgb(22, 22, 25)), BorderBrush = new SolidColorBrush(Color.FromRgb(49, 49, 55)), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(18), Margin = new Thickness(0, 16, 0, 0), Child = panel });
    }

    private static string? SectionForModule(string module)
    {
        return module.ToLowerInvariant() switch
        {
            "promo" or "telegram" => "Promo",
            "farm" => "Farm",
            "raffle" or "raffles" => "Raffles",
            "spam" or "chat" => "Spam",
            "account" => "Account",
            "settings" or "updater" or "desktop" => "Settings",
            _ => null
        };
    }

    private void Logger_EntryAdded(object? sender, LogEntry entry)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => Logger_EntryAdded(sender, entry));
            return;
        }
        AddLogRow(LogEntries, entry, false);
        AddLogRow(DashboardActivity, entry, true);
        var section = SectionForModule(entry.Module);
        if (section is not null && _sectionLogPanels.TryGetValue(section, out var panel)) AddLogRow(panel, entry, true);
    }

    private static void AddLogRow(StackPanel destination, LogEntry entry, bool compact)
    {
        if (destination.Children.Count == 1 && destination.Children[0] is TextBlock placeholder)
            destination.Children.Clear();

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(compact ? 70 : 80) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(compact ? 85 : 100) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var time = new TextBlock
        {
            Text = entry.Timestamp.ToString("HH:mm:ss"),
            Foreground = new SolidColorBrush(Color.FromRgb(117, 132, 148)),
            FontSize = compact ? 10 : 11,
            VerticalAlignment = VerticalAlignment.Center,
            FontFamily = new FontFamily("Consolas")
        };
        var module = new TextBlock
        {
            Text = entry.Module.ToUpperInvariant(),
            Foreground = new SolidColorBrush(Color.FromRgb(132, 169, 214)),
            FontSize = 9,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center
        };
        var message = new TextBlock
        {
            Text = entry.Message,
            Foreground = new SolidColorBrush(Color.FromRgb(205, 215, 225)),
            FontSize = compact ? 10 : 11,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = compact ? 28 : 40
        };
        Grid.SetColumn(module, 1);
        Grid.SetColumn(message, 2);
        grid.Children.Add(time);
        grid.Children.Add(module);
        grid.Children.Add(message);
        var row = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(36, 133, 154, 174)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = compact ? new Thickness(2, 7, 2, 7) : new Thickness(3, 10, 3, 10),
            Child = grid,
            Opacity = 0
        };
        destination.Children.Insert(0, row);
        row.RenderTransform = new TranslateTransform(0, 7);
        var rowEase = new CubicEase { EasingMode = EasingMode.EaseOut };
        row.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(340)) { EasingFunction = rowEase });
        ((TranslateTransform)row.RenderTransform).BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(7, 0, TimeSpan.FromMilliseconds(420)) { EasingFunction = rowEase });
        while (destination.Children.Count > (compact ? 6 : 101))
            destination.Children.RemoveAt(destination.Children.Count - 1);
    }

    private void ApplyStartupSetting()
    {
        const string runKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(runKey);
            if (key is null) return;
            if (_settings.StartWithWindows && !string.IsNullOrWhiteSpace(Environment.ProcessPath))
                key.SetValue("CS2A Helper", $"\"{Environment.ProcessPath}\"");
            else
                key.DeleteValue("CS2A Helper", false);
        }
        catch (Exception ex) { _logger.Write("settings", $"Автозапуск Windows: {ex.Message}", "warning"); }
    }

    private void ApplyTraySetting()
    {
        if (_settings.MinimizeToTray) InitializeTrayIcon();
        else
        {
            _trayIcon?.Dispose();
            _trayIcon = null;
        }
    }

    private void InitializeTrayIcon()
    {
        if (_trayIcon is not null) return;
        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Text = "CS2A Helper",
            Icon = System.Drawing.SystemIcons.Application,
            Visible = true
        };
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Открыть CS2A Helper", null, (_, _) => RestoreFromTray());
        menu.Items.Add("Выход", null, (_, _) => Dispatcher.Invoke(Close));
        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && _settings.MinimizeToTray && _trayIcon is not null)
            Hide();
    }

    private async void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        StopSpamLoop("Приложение закрывается");
        _clockTimer.Stop();
        _automation.Dispose();
        await _telegram.StopAsync();
        _api.Dispose();
        _trayIcon?.Dispose();
        _trayIcon = null;
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e) =>
        await CheckForUpdatesAsync(manual: true);

    private async Task PlayIntroAnimationAsync()
    {
        StartupOverlay.Visibility = Visibility.Visible;
        StartupOverlay.Opacity = 1;
        StartupText.Opacity = 0;
        StartupText.RenderTransform = new TranslateTransform(0, 24);
        StartupAccent.Opacity = 0;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        StartupText.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(850)) { EasingFunction = ease });
        ((TranslateTransform)StartupText.RenderTransform).BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(24, 0, TimeSpan.FromMilliseconds(1050)) { EasingFunction = ease });
        StartupAccent.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(700)) { EasingFunction = ease });
        StartupAccent.BeginAnimation(FrameworkElement.WidthProperty, new DoubleAnimation(18, 76, TimeSpan.FromMilliseconds(900)) { EasingFunction = ease });
        await Task.Delay(2050);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(620)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut } };
        fade.Completed += (_, _) => finished.TrySetResult();
        StartupOverlay.BeginAnimation(UIElement.OpacityProperty, fade);
        await finished.Task;
        StartupOverlay.Visibility = Visibility.Collapsed;
    }

    private async Task CheckForUpdatesAsync(bool manual = false)
    {
        if (_updateCheckInProgress) return;
        _updateCheckInProgress = true;
        CheckUpdatesButton.IsEnabled = false;
        var previousText = CheckUpdatesButton.Content;
        CheckUpdatesButton.Content = "ПРОВЕРЯЮ...";
        try
        {
            var updater = new GithubUpdater();
            var latest = await updater.CheckAsync();
            var rawVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);
            var current = new Version(rawVersion.Major, rawVersion.Minor, Math.Max(0, rawVersion.Build));
            if (latest.Version is null)
            {
                if (manual) MessageBox.Show(this, "Не удалось определить версию последнего релиза.", "Проверка обновлений", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (latest.Version <= current)
            {
                _logger.Write("updater", $"Установлена актуальная версия {current}", "ok");
                if (manual) MessageBox.Show(this, $"У вас установлена последняя версия CS2A Helper ({current}).", "Обновления не найдены", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (string.IsNullOrWhiteSpace(latest.Url))
            {
                _logger.Write("updater", $"Релиз {latest.Version} найден, но установщик отсутствует", "warning");
                MessageBox.Show(this, $"Найдена версия {latest.Version}, но установщик ещё не опубликован. Попробуйте позже.", "Обновление пока недоступно", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var answer = MessageBox.Show(this, $"Доступна новая версия CS2A Helper: {latest.Version}.\nТекущая версия: {current}.\n\nСкачать и установить обновление сейчас?", "Доступно обновление", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (answer != MessageBoxResult.Yes) return;
            FooterStatusText.Text = "Загрузка обновления в фоне...";
            _logger.Write("updater", $"Загрузка пакета версии {latest.Version}", "info");
            var archivePath = await updater.DownloadAsync(latest.Url);
            var updaterScript = Path.Combine(AppContext.BaseDirectory, "update-in-place.ps1");
            var executablePath = Environment.ProcessPath
                ?? Process.GetCurrentProcess().MainModule?.FileName
                ?? throw new InvalidOperationException("Не удалось определить путь к приложению.");
            var installDirectory = Path.GetDirectoryName(executablePath)
                ?? throw new InvalidOperationException("Не удалось определить папку приложения.");

            if (!File.Exists(updaterScript))
                throw new FileNotFoundException("Не найден встроенный модуль установки обновления.", updaterScript);

            var updaterProcess = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            updaterProcess.ArgumentList.Add("-NoProfile");
            updaterProcess.ArgumentList.Add("-ExecutionPolicy");
            updaterProcess.ArgumentList.Add("Bypass");
            updaterProcess.ArgumentList.Add("-File");
            updaterProcess.ArgumentList.Add(updaterScript);
            updaterProcess.ArgumentList.Add("-TargetPid");
            updaterProcess.ArgumentList.Add(Environment.ProcessId.ToString());
            updaterProcess.ArgumentList.Add("-ArchivePath");
            updaterProcess.ArgumentList.Add(archivePath);
            updaterProcess.ArgumentList.Add("-InstallDirectory");
            updaterProcess.ArgumentList.Add(installDirectory);
            updaterProcess.ArgumentList.Add("-ExecutablePath");
            updaterProcess.ArgumentList.Add(executablePath);

            if (Process.Start(updaterProcess) is null)
                throw new InvalidOperationException("Не удалось запустить модуль обновления.");

            _logger.Write("updater", "Пакет загружен. Приложение закроется и автоматически запустится после замены файлов.", "ok");
            FooterStatusText.Text = "Установка обновления...";
            await Task.Delay(350);
            System.Windows.Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            _logger.Write("updater", "Проверка обновлений: " + ex.Message, "warning");
            if (manual) MessageBox.Show(this, $"Не удалось проверить обновления.\n{ex.Message}", "Ошибка обновления", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _updateCheckInProgress = false;
            CheckUpdatesButton.Content = previousText;
            CheckUpdatesButton.IsEnabled = true;
        }
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        StateChanged += Window_StateChanged;
        await PlayIntroAnimationAsync();
        await CheckForUpdatesAsync();
        if (_settings.TelegramAutoMonitor && _settings.TelegramApiId > 0 &&
            !string.IsNullOrWhiteSpace(LocalSecretStore.Load("telegram-api-hash")) &&
            !string.IsNullOrWhiteSpace(LocalSecretStore.Load("telegram-phone")))
        {
            try
            {
                await _telegram.StartAsync(_settings.TelegramApiId,
                    LocalSecretStore.Load("telegram-api-hash"),
                    LocalSecretStore.Load("telegram-phone"),
                    _settings.TelegramMirror,
                    _settings.PromoIntervalSeconds,
                    _settings.TelegramScanDays,
                    true);
                SetPulse(PromoTelegramPulse, true);
            }
            catch (Exception ex) { TelegramStatusText.Text = $"Автоподключение Telegram: {ex.Message}"; }
        }
    }
}
