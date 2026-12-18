using System.Collections.Concurrent;
using System.Collections.ObjectModel;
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
using Microsoft.Win32;
using CefSharp;
using CefSharp.Wpf;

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
    private readonly DispatcherTimer _raffleStateTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly ObservableCollection<Lottery> _raffleCards = new(Catalog.Lotteries);
    private bool _raffleStateRefreshInProgress;
    private bool _loadingProfileSettings;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<string>> _spamPending = new();
    private CancellationTokenSource? _spamCts;
    private int _spamRequestId;
    private bool _browserReady;
    private TaskCompletionSource<bool>? _browserNavigation;
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private ChromiumWebBrowser? _authBrowser;
    private RequestContext? _authBrowserRequestContext;
    private LocalProxyBridge? _authBrowserProxyBridge;
    private readonly Dictionary<string, BrowserProfileSession> _browserSessions = new(StringComparer.Ordinal);
    private sealed record BrowserProfileSession(
        string ProfileId,
        ChromiumWebBrowser Browser,
        RequestContext RequestContext,
        LocalProxyBridge ProxyBridge,
        Window Window,
        Grid Host);
    private Window? _authBrowserWindow;
    private Grid? _authBrowserWindowHost;
    private bool _allowAuthBrowserWindowClose;
    private bool _authBrowserReady;
    private string? _authBrowserProfileId;
    private string? _pendingProfileId;
    private string? _pendingRegistrationJwt;
    private string? _pendingRegistrationUsername;
    private string? _replacedProfileId;
    private string? BrowserProfileId => _pendingProfileId ?? CredentialStore.GetActiveAccount()?.Id;
    private ChromiumWebBrowser SiteBrowser => _authBrowser ?? throw new InvalidOperationException("Браузер профиля ещё не открыт.");
    private string ChatTemplateSecretKey => "chat-template:" + (BrowserProfileId ?? "default");

    private readonly LicenseResult? _license;
    public bool MultiAccountEnabled => _license?.MultiAccountEnabled == true;

    public MainWindow(LicenseResult? license = null)
    {
        _license = license;
        InitializeComponent();

        _promo = new PromoActivationService(_api, _logger);
        _farmService = new FarmService(_api, _logger);
        _raffleService = new RaffleService(_api, _logger);
        _automation = new AutomationCoordinator(_farmService, _raffleService, _logger, _settings);
        _telegram = new TelegramMonitorService(_promo, _logger);

        _pages = new()
        {
            ["Dashboard"] = (DashboardPage, "Обзор", "Сводка и состояние процессов"),
            ["Promo"] = (PromoPage, "Промокоды", "Ручная активация и Telegram-мониторинг"),
            ["Farm"] = (FarmPage, "Ферма", "Ежедневный цикл получения яйца"),
            ["Raffles"] = (RafflesPage, "Розыгрыши", "Каталог и независимые расписания"),
            ["Spam"] = (SpamPage, "Чат", "Встроенный браузер и автоматизация"),
            ["Account"] = (AccountPage, "Аккаунт", "Подписка и подключение CS2A"),
            ["Accounts"] = (AccountsPage, "Профили", "Изолированные сессии, авторизация и прокси"),
            ["Settings"] = (SettingsPage, "Настройки", "Локальные параметры и запуск"),
            ["Logs"] = (LogsPage, "Журнал событий", "Диагностика фоновых модулей")
        };
        _navigation = new()
        {
            ["Dashboard"] = NavDashboard, ["Promo"] = NavPromo, ["Farm"] = NavFarm,
            ["Raffles"] = NavRaffles, ["Spam"] = NavSpam, ["Account"] = NavAccount,
            ["Accounts"] = NavAccounts, ["Settings"] = NavSettings, ["Logs"] = NavLogs
        };
        AttachSectionLogWidgets();

        MirrorBox.ItemsSource = Catalog.Mirrors;
        MirrorBox.SelectedItem = _settings.TelegramMirror;
        if (MirrorBox.SelectedIndex < 0) MirrorBox.SelectedIndex = 0;
        RafflesItems.ItemsSource = _raffleCards;
        _ = LoadRaffleImagesAsync();

        LoadPreferencesToControls();
        LoadProtectedFields();
        SubscriptionInfoText.Text = DescribeSubscription(_license);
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

        _clockTimer.Tick += (_, _) => { ClockText.Text = DateTime.Now.ToString("HH:mm:ss"); RefreshRaffleTimerLabels(); };
        _clockTimer.Start();
        _raffleStateTimer.Tick += RaffleStateTimer_Tick;
        _raffleStateTimer.Start();

        _logger.Write("desktop", "CS2A Helper Desktop · control desk запущен", "ok");
        var savedToken = CredentialStore.Load();
        RefreshAccountsList();
        LoadActiveProfileSettings(migrateLegacy: true);
        if (!string.IsNullOrWhiteSpace(savedToken))
        {
            var active = CredentialStore.GetActiveAccount();
            SetAccountStatus("Аккаунт подключён", $"Активный профиль: {active?.DisplayName ?? "CS2A"} · JWT зашифрован локально.");
            _ = LinkCurrentAccountAsync("запуск приложения");
        }

        ShowPage("Dashboard");
        UpdateAutomationVisuals(_automation.Snapshot);
        if (_settings.FarmAutoClaim) _automation.StartFarm(CredentialStore.Load, () => _settings.FarmAutoSell);
        if (_settings.RafflesAutoJoin) _automation.StartRaffles(CredentialStore.Load);
        else if (_settings.AutoRaffleIds.Count > 0) _automation.StartRaffles(CredentialStore.Load, _settings.AutoRaffleIds);
        RafflesItems.Loaded += (_, _) => RefreshRaffleAutoButtons();
        InitializeTrayIcon();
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
            await Dispatcher.InvokeAsync(() =>
            {
                _raffleCards.Clear();
                foreach (var item in items) _raffleCards.Add(item);
            });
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

    private void SaveActiveProfileSettings()
    {
        lock (_settings)
        {
        var profileId = CredentialStore.GetActiveAccount()?.Id ?? "default";
        _settings.ProfileAutomation[profileId] = new ProfileAutomationSettings
        {
            FarmAutoClaim = _settings.FarmAutoClaim,
            FarmAutoSell = _settings.FarmAutoSell,
            RafflesAutoJoin = _settings.RafflesAutoJoin,
            SpamIntervalSeconds = _settings.SpamIntervalSeconds,
            AutoRaffleIds = _settings.AutoRaffleIds.ToList()
        };
        }
    }

    private void DisableProfileAutomation(string? profileId)
    {
        lock (_settings)
        {
        var key = string.IsNullOrWhiteSpace(profileId) ? "default" : profileId;
        if (_settings.ProfileAutomation.TryGetValue(key, out var profileSettings))
        {
            profileSettings.FarmAutoClaim = false;
            profileSettings.RafflesAutoJoin = false;
            _settings.ProfileAutomation[key] = profileSettings;
        }
        _settings.FarmAutoClaim = false;
        _settings.RafflesAutoJoin = false;
        _settings.Save();
        }
    }

    private void LoadActiveProfileSettings(bool migrateLegacy = false, bool migrateDefault = false)
    {
        lock (_settings)
        {
        var profileId = CredentialStore.GetActiveAccount()?.Id ?? "default";
        if (!_settings.ProfileAutomation.TryGetValue(profileId, out var profileSettings))
        {
            if (migrateDefault && profileId != "default" &&
                _settings.ProfileAutomation.TryGetValue("default", out var defaults))
            {
                profileSettings = new ProfileAutomationSettings
                {
                    FarmAutoClaim = defaults.FarmAutoClaim,
                    FarmAutoSell = defaults.FarmAutoSell,
                    RafflesAutoJoin = defaults.RafflesAutoJoin,
                    SpamIntervalSeconds = defaults.SpamIntervalSeconds,
                    AutoRaffleIds = defaults.AutoRaffleIds?.ToList() ?? []
                };
                _settings.ProfileAutomation.Remove("default");
            }
            else if (migrateLegacy)
            {
                profileSettings = new ProfileAutomationSettings
                {
                    FarmAutoClaim = _settings.FarmAutoClaim,
                    FarmAutoSell = _settings.FarmAutoSell,
                    RafflesAutoJoin = _settings.RafflesAutoJoin,
                    SpamIntervalSeconds = _settings.SpamIntervalSeconds,
                    AutoRaffleIds = _settings.AutoRaffleIds.ToList()
                };
            }
            else
            {
                profileSettings = new ProfileAutomationSettings();
            }
            _settings.ProfileAutomation[profileId] = profileSettings;
        }

        _settings.FarmAutoClaim = profileSettings.FarmAutoClaim;
        _settings.FarmAutoSell = profileSettings.FarmAutoSell;
        _settings.RafflesAutoJoin = profileSettings.RafflesAutoJoin;
        _settings.SpamIntervalSeconds = Math.Clamp(profileSettings.SpamIntervalSeconds, 1, 86400);
        _settings.AutoRaffleIds = profileSettings.AutoRaffleIds?.ToList() ?? [];

        _loadingProfileSettings = true;
        try
        {
            FarmAutoClaimCheck.IsChecked = _settings.FarmAutoClaim;
            FarmAutoSellCheck.IsChecked = _settings.FarmAutoSell;
            RafflesAutoCheck.IsChecked = _settings.RafflesAutoJoin;
            SpamIntervalSettingsBox.Text = _settings.SpamIntervalSeconds.ToString();
            SpamIntervalBox.Text = _settings.SpamIntervalSeconds.ToString();
        }
        finally { _loadingProfileSettings = false; }

        _settings.Save();
        RefreshRaffleAutoButtons();
        }
    }

    private void LoadProtectedFields()
    {
        TelegramApiIdBox.Text = _settings.TelegramApiId > 0 ? _settings.TelegramApiId.ToString() : "";
        TelegramPhoneBox.Text = _settings.TelegramPhone;
        TelegramApiHashBox.Password = LocalSecretStore.Load("telegram-api-hash");
        TelegramScanDaysBox.Text = _settings.TelegramScanDays.ToString();
        TelegramActivationIntervalBox.Text = _settings.PromoIntervalSeconds.ToString();
        var template = LocalSecretStore.Load(ChatTemplateSecretKey);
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
        SaveActiveProfileSettings();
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
        if (!IsLoaded || _loadingProfileSettings) return;
        _settings.FarmAutoClaim = FarmAutoClaimCheck.IsChecked == true;
        _settings.FarmAutoSell = FarmAutoSellCheck.IsChecked == true;
        SaveActiveProfileSettings();
        _settings.Save();
        if (_settings.FarmAutoClaim)
            _automation.StartFarm(CredentialStore.Load, () => _settings.FarmAutoSell);
        else
            _automation.StopFarm();
    }

    private void FarmAutoSell_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _loadingProfileSettings) return;
        _settings.FarmAutoSell = FarmAutoSellCheck.IsChecked == true;
        SaveActiveProfileSettings();
        _settings.Save();
    }

    private void RafflesAuto_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _loadingProfileSettings) return;
        _settings.RafflesAutoJoin = RafflesAutoCheck.IsChecked == true;
        SaveActiveProfileSettings();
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

        if (key == "Account") { JwtTokenBox.Text = CredentialStore.Load() ?? ""; AccountProxyBox.Text = CredentialStore.GetActiveAccount()?.ProxyUrl ?? ""; }
        if (key == "Accounts") { RefreshAccountsList(_pendingProfileId); LoadActiveProfileProxy(); }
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
        if (MultiAccountEnabled) ShowPage("Accounts"); else ShowPage("Account");
    }

    private void EnsureSingleAccountDraft()
    {
        if (_pendingProfileId is not null) return;
        _replacedProfileId = CredentialStore.GetActiveAccount()?.Id;
        var draft = AccountStore.CreatePendingAccount();
        _pendingProfileId = draft.Id;
        _pendingRegistrationJwt = null;
        _pendingRegistrationUsername = null;
        AccountProxyStatusText.Text = "Черновик регистрации создан. Текущий аккаунт останется активным до сохранения нового.";
    }

    private async void AccountProxyBrowser_Click(object sender, RoutedEventArgs e)
    {
        EnsureSingleAccountDraft();
        ProfileProxyBox.Text = AccountProxyBox.Text;
        await OpenProfileBrowserAsync();
        AccountProxyStatusText.Text = ProfileProxyStatusText.Text;
    }

    private async Task<(string Proxy, bool Success, string Message, long ElapsedMs)> TestProxyCandidatesAsync(
        string profileId, string rawInput, CancellationToken token)
    {
        var candidates = ProxyEndpoint.ParseCandidates(rawInput);
        if (candidates.Count == 0)
            throw new UriFormatException("Не найдено ни одного прокси в поддерживаемом формате.");

        using var limit = new SemaphoreSlim(6, 6);
        var results = await Task.WhenAll(candidates.Select(async candidate =>
        {
            await limit.WaitAsync(token);
            try
            {
                using var candidateTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                candidateTimeout.CancelAfter(TimeSpan.FromSeconds(28));
                var result = await _api.TestProxyAsync(profileId, candidate, candidateTimeout.Token);
                return (Proxy: candidate, Success: result.Success, Message: result.Message, ElapsedMs: result.ElapsedMs);
            }
            finally { limit.Release(); }
        }));

        foreach (var result in results)
        {
            var address = ProxyEndpoint.Parse(result.Proxy)?.Address ?? "proxy";
            _logger.Write("proxy", $"{address} · {result.Message}", result.Success ? "ok" : "warning");
        }

        var best = results.Where(x => x.Success)
            .OrderBy(x => ExtractTcpPing(x.Message))
            .ThenBy(x => x.ElapsedMs)
            .FirstOrDefault();
        return best.Proxy is not null
            ? best
            : results.OrderBy(x => x.ElapsedMs).First();
    }

    private static long ExtractTcpPing(string message)
    {
        const string marker = "TCP ping ";
        var start = message.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return long.MaxValue;
        start += marker.Length;
        var end = message.IndexOf(' ', start);
        if (end < 0) end = message.Length;
        return long.TryParse(message[start..end], out var value) ? value : long.MaxValue;
    }

    private async void AccountProxyTest_Click(object sender, RoutedEventArgs e)
    {
        EnsureSingleAccountDraft();
        var rawInput = AccountProxyBox.Text.Trim();
        try
        {
            var candidates = ProxyEndpoint.ParseCandidates(rawInput);
            if (candidates.Count == 0) throw new UriFormatException("Укажи один прокси или список строк.");
            AccountProxyStatusText.Text = candidates.Count > 1
                ? $"Проверяю список: {candidates.Count} прокси…"
                : "Проверяю внешний HTTPS-маршрут через прокси…";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(candidates.Count > 1 ? 180 : 30));
            var result = await TestProxyCandidatesAsync(BrowserProfileId!, rawInput, timeout.Token);
            if (result.Success)
            {
                AccountProxyBox.Text = result.Proxy;
                ProfileProxyBox.Text = result.Proxy;
            }
            var address = ProxyEndpoint.Parse(result.Proxy)?.Address ?? "proxy";
            AccountProxyStatusText.Text = result.Success
                ? $"Выбран {address}. {result.Message}"
                : $"Рабочий прокси не найден. {result.Message}";
            _logger.Write("proxy", $"Результат проверки списка: {address} · {result.Message}", result.Success ? "ok" : "bad");
        }
        catch (Exception ex) { AccountProxyStatusText.Text = ex.Message; }
    }

    private async void ProfileAuthBrowser_Click(object sender, RoutedEventArgs e) => await OpenProfileBrowserAsync();

    private async Task OpenProfileBrowserAsync()
    {
        var profileId = BrowserProfileId;
        if (string.IsNullOrWhiteSpace(profileId)) { ProfileProxyStatusText.Text = "Сначала создай или выбери профиль."; return; }
        var proxy = ProfileProxyBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(proxy)) { ProfileProxyStatusText.Text = "Сначала введи прокси. Браузер без прокси не запускается."; return; }
        try
        {
            var parsedCandidates = ProxyEndpoint.ParseCandidates(proxy);
            if (parsedCandidates.Count == 0)
                throw new UriFormatException("Не найдено ни одного прокси в поддерживаемом формате.");
            if (parsedCandidates.Count > 1 || !proxy.Contains("://", StringComparison.Ordinal))
            {
                ProfileProxyStatusText.Text = "Определяю тип прокси и проверяю HTTP, HTTPS и SOCKS5…";
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(180));
                var detected = await TestProxyCandidatesAsync(profileId, proxy, timeout.Token);
                if (!detected.Success)
                    throw new InvalidOperationException($"Не удалось определить рабочий протокол прокси. {detected.Message}");
                proxy = detected.Proxy;
                ProfileProxyBox.Text = proxy;
            }
            else
            {
                proxy = parsedCandidates[0];
            }
            var previousProxy = AccountStore.GetProxy(profileId);
            if (!string.Equals(previousProxy ?? "", proxy, StringComparison.Ordinal))
                DisposeBrowserSession(profileId);
            if (!AccountStore.SetProxy(profileId, proxy)) throw new InvalidOperationException("Профиль не найден.");
            _api.InvalidateProfile(profileId);
            ProfileProxyStatusText.Text = "Прокси сохранён. Запускаю изолированный браузер…";
            await EnsureAuthBrowserAsync();
        }
        catch (Exception ex) { ProfileProxyStatusText.Text = $"Не удалось открыть браузер: {ex.Message}"; }
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        var token = JwtTokenBox.Text.Trim();
        if (!token.StartsWith("eyJ", StringComparison.Ordinal) || token.Length < 30)
        {
            MessageBox.Show(this, "Введи действующий JWT из сессии CS2A.", "Подключение аккаунта", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            var wasConnected = !string.IsNullOrWhiteSpace(CredentialStore.Load());
            CredentialStore.Save(token);
            JwtTokenBox.Clear();
            RefreshAccountsList();
            var active = CredentialStore.GetActiveAccount();
            SetAccountStatus("Аккаунт подключён", $"Активный профиль: {active?.DisplayName ?? "CS2A"} · токен зашифрован Windows DPAPI.");
            _logger.Write("account", "JWT сохранён локально с защитой DPAPI", "ok");
            FooterStatusText.Text = "Аккаунт подключён";
            await LinkCurrentAccountAsync("ручное подключение JWT");
            if (!wasConnected)
            {
                LoadActiveProfileSettings(migrateDefault: true);
                ApplyAutomationSettings();
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Не удалось сохранить токен", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task LinkCurrentAccountAsync(string source)
    {
        if (_license?.Valid != true) return;
        var jwt = CredentialStore.Load();
        if (string.IsNullOrWhiteSpace(jwt)) return;

        var result = await LicenseService.LinkAccountAsync(jwt);
        if (result.Linked)
        {
            _logger.Write("license", $"Аккаунт CS2A привязан к лицензии ({source}).", "ok");
            return;
        }

        _logger.Write("license", $"Не удалось привязать аккаунт CS2A ({source}): {result.Message}", result.NetworkError ? "warning" : "bad");
        if (!result.NetworkError)
        {
            ConnectionStatusText.Text = result.Message;
            FooterStatusText.Text = "Не удалось привязать аккаунт к лицензии";
        }
    }

    private void SetAccountStatus(string shortText, string detail)
    {
        TopStatusText.Text = shortText;
        SidebarAccountText.Text = shortText;
        ConnectionStatusText.Text = detail;
        AccountPulse.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#86B8E8"));
    }

    private void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        StopAccountBoundAutomation();
        var activeProfile = CredentialStore.GetActiveAccount();
        if (activeProfile is not null) _api.InvalidateProfile(activeProfile.Id);
        if (activeProfile is not null) DisposeBrowserSession(activeProfile.Id);
        else ResetBrowserForAccount();
        CredentialStore.Clear();
        if (activeProfile is not null) DeleteProfileLocalData(activeProfile.Id);
        var nextProfileId = CredentialStore.GetActiveAccount()?.Id;
        DisableProfileAutomation(nextProfileId);
        LoadActiveProfileSettings();
        LoadProtectedFields();
        JwtTokenBox.Clear();
        RefreshAccountsList();
        TopStatusText.Text = "Ожидание авторизации";
        SidebarAccountText.Text = "Не авторизован";
        ConnectionStatusText.Text = "Сохранённый токен удалён с этого устройства.";
        AccountPulse.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#788796"));
        _logger.Write("account", "Локальный JWT удалён", "info");
        FooterStatusText.Text = "Аккаунт отключён";
    }

    private void AccountsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AccountsList.SelectedItem is AccountProfile selected && selected.IsPending)
        {
            _pendingProfileId = selected.Id;
            _pendingRegistrationJwt = null;
            _pendingRegistrationUsername = null;
            _replacedProfileId = MultiAccountEnabled ? null : CredentialStore.GetActiveAccount()?.Id;
        }
        else if (AccountsList.SelectedItem is AccountProfile active && active.Id != _pendingProfileId)
        {
            _pendingProfileId = null;
            _pendingRegistrationJwt = null;
            _pendingRegistrationUsername = null;
            _replacedProfileId = null;
        }
        LoadActiveProfileProxy();
    }

    private void RefreshAccountsList(string? preferredProfileId = null)
    {
        var accounts = CredentialStore.GetAccounts();
        AccountsList.ItemsSource = accounts;
        var active = CredentialStore.GetActiveAccount();
        var selectedId = preferredProfileId ?? active?.Id;
        AccountsList.SelectedItem = accounts.FirstOrDefault(x => x.Id == selectedId);
        if (AccountsList.SelectedItem is null && accounts.Count > 0)
            AccountsList.SelectedIndex = 0;
    }

    private void LoadActiveProfileProxy()
    {
        var profile = AccountsList.SelectedItem as AccountProfile ?? CredentialStore.GetActiveAccount();
        ProfileProxyBox.Text = profile?.ProxyUrl ?? "";
        AccountProxyBox.Text = profile?.ProxyUrl ?? "";
        ProfileReferralBox.Text = profile?.ReferralUrl ?? "";
        ProfileReferralStatusText.Text = string.IsNullOrWhiteSpace(profile?.ReferralUrl)
            ? "Реферальная ссылка не задана."
            : $"Реферальная ссылка сохранена для {profile.DisplayName}.";
        ProfileProxyStatusText.Text = profile?.ProxyDecryptionFailed == true
            ? "Не удалось расшифровать сохранённый прокси. Запросы через профиль заблокированы до повторного ввода прокси."
            : string.IsNullOrWhiteSpace(profile?.ProxyUrl)
                ? "Прокси не настроен — используется прямое соединение."
                : $"Прокси сохранён для профиля {profile?.DisplayName}.";
    }

    private void ProfileProxySave_Click(object sender, RoutedEventArgs e)
    {
        var profile = AccountsList.SelectedItem as AccountProfile ?? CredentialStore.GetActiveAccount();
        if (profile is null)
        {
            ProfileProxyStatusText.Text = "Сначала создай или выбери профиль.";
            return;
        }

        var value = ProfileProxyBox.Text.Trim();
        try
        {
            _ = ProxyEndpoint.Parse(value);
        }
        catch (UriFormatException ex)
        {
            ProfileProxyStatusText.Text = ex.Message;
            return;
        }

        AccountStore.SetProxy(profile.Id, value);
        _api.InvalidateProfile(profile.Id);
        RefreshAccountsList(profile.Id);
        ProfileProxyStatusText.Text = string.IsNullOrWhiteSpace(value)
            ? $"Прокси удалён для {profile.DisplayName}. Профиль использует прямое соединение."
            : $"Прокси сохранён для {profile.DisplayName}. Chromium применит его при следующем открытии профиля.";
        _logger.Write("account", string.IsNullOrWhiteSpace(value)
            ? $"Прокси отключён для {profile.DisplayName}"
            : $"Прокси обновлён для {profile.DisplayName}", "ok");
        DisposeBrowserSession(profile.Id);
    }

    private static Uri? ParseReferralUri(string value)
    {
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !uri.Host.Equals("cs2a.run", StringComparison.OrdinalIgnoreCase) ||
            !uri.IsDefaultPort ||
            !uri.AbsolutePath.StartsWith("/ref/", StringComparison.OrdinalIgnoreCase) ||
            uri.AbsolutePath.Length <= "/ref/".Length ||
            !string.IsNullOrEmpty(uri.UserInfo))
            return null;
        return uri;
    }

    private void ProfileReferralSave_Click(object sender, RoutedEventArgs e)
    {
        var profile = AccountsList.SelectedItem as AccountProfile ?? CredentialStore.GetActiveAccount();
        if (profile is null)
        {
            ProfileReferralStatusText.Text = "Сначала создай или выбери профиль.";
            return;
        }

        var value = ProfileReferralBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(value) && ParseReferralUri(value) is null)
        {
            ProfileReferralStatusText.Text = "Нужна HTTPS-ссылка формата https://cs2a.run/ref/ваш-код.";
            return;
        }

        if (!AccountStore.SetReferralUrl(profile.Id, value))
        {
            ProfileReferralStatusText.Text = "Не удалось сохранить ссылку: профиль не найден.";
            return;
        }

        ProfileReferralBox.Text = value;
        ProfileReferralStatusText.Text = string.IsNullOrWhiteSpace(value)
            ? "Реферальная ссылка удалена из профиля."
            : $"Реферальная ссылка сохранена для {profile.DisplayName}.";
        _logger.Write("account", string.IsNullOrWhiteSpace(value)
            ? $"Реферальная ссылка очищена для {profile.DisplayName}."
            : $"Реферальная ссылка сохранена для {profile.DisplayName}.", "ok");
    }

    private void ProfileReferralOpen_Click(object sender, RoutedEventArgs e)
    {
        var value = ProfileReferralBox.Text.Trim();
        var uri = ParseReferralUri(value);
        if (uri is null)
        {
            ProfileReferralStatusText.Text = "Введи корректную HTTPS-ссылку https://cs2a.run/ref/ваш-код.";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            ProfileReferralStatusText.Text = "Реферальная ссылка открыта в браузере Windows.";
            _logger.Write("account", "Открыта реферальная ссылка профиля.", "ok");
        }
        catch (Exception ex)
        {
            ProfileReferralStatusText.Text = $"Не удалось открыть ссылку: {ex.Message}";
            _logger.Write("account", $"Не удалось открыть реферальную ссылку: {ex.Message}", "bad");
        }
    }

    private async void ProfileProxyTest_Click(object sender, RoutedEventArgs e)
    {
        var profile = AccountsList.SelectedItem as AccountProfile ?? CredentialStore.GetActiveAccount();
        if (profile is null)
        {
            ProfileProxyStatusText.Text = "Сначала создай или выбери профиль.";
            return;
        }
        var rawInput = ProfileProxyBox.Text.Trim();
        var candidates = ProxyEndpoint.ParseCandidates(rawInput);
        if (candidates.Count == 0)
        {
            ProfileProxyStatusText.Text = "Укажи один прокси или вставь список строк.";
            return;
        }

        ProfileProxyStatusText.Text = candidates.Count > 1
            ? $"Проверяю список: {candidates.Count} прокси…"
            : "Проверяю внешний HTTPS-маршрут через прокси…";
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(candidates.Count > 1 ? 180 : 30));
            var result = await TestProxyCandidatesAsync(profile.Id, rawInput, timeout.Token);
            var address = ProxyEndpoint.Parse(result.Proxy)?.Address ?? "proxy";
            if (result.Success) ProfileProxyBox.Text = result.Proxy;
            ProfileProxyStatusText.Text = result.Success
                ? $"Выбран {address}. {result.Message}"
                : $"Рабочий прокси не найден. {result.Message}";
            _logger.Write("account", ProfileProxyStatusText.Text, result.Success ? "ok" : "warning");
        }
        catch (Exception ex)
        {
            ProfileProxyStatusText.Text = $"Ошибка проверки: {ex.Message}";
            _logger.Write("account", $"Проверка прокси: {ex.Message}", "warning");
        }
    }

    private void StopAccountBoundAutomation()
    {
        StopSpamLoop("Автоматизация остановлена перед сменой аккаунта");
        _automation.StopFarm();
        _automation.StopRaffles();
        _settings.FarmAutoClaim = false;
        _settings.RafflesAutoJoin = false;
        _loadingProfileSettings = true;
        try
        {
            FarmAutoClaimCheck.IsChecked = false;
            RafflesAutoCheck.IsChecked = false;
        }
        finally { _loadingProfileSettings = false; }
        _settings.Save();
        RefreshRaffleAutoButtons();
    }

    private void ResetBrowserForAccount()
    {
        DetachAuthBrowserForAccount();
        _browserNavigation?.TrySetCanceled();
        _browserNavigation = null;
    }

    // Switching accounts detaches the active window but keeps its Chromium context,
    // cookies, cache and upstream proxy alive for the next time that profile is selected.
    private void DetachAuthBrowserForAccount()
    {
        _authBrowserReady = false;
        _browserReady = false;
        if (_authBrowserWindow is not null)
        {
            try { _authBrowserWindow.Hide(); } catch { }
        }
        _authBrowser = null;
        _authBrowserRequestContext = null;
        _authBrowserProxyBridge = null;
        _authBrowserWindow = null;
        _authBrowserWindowHost = null;
        _authBrowserProfileId = null;
    }

    private void DisposeBrowserSession(string profileId)
    {
        if (_authBrowserProfileId == profileId)
        {
            ResetAuthBrowserForAccount();
            return;
        }
        if (!_browserSessions.Remove(profileId, out var session)) return;

        _allowAuthBrowserWindowClose = true;
        try { session.Window.Close(); } catch { }
        finally { _allowAuthBrowserWindowClose = false; }
        try
        {
            session.Browser.JavascriptMessageReceived -= Browser_WebMessageReceived;
            if (session.Browser.Parent is System.Windows.Controls.Panel parent)
                parent.Children.Remove(session.Browser);
            session.Browser.Dispose();
        }
        catch (Exception ex) { _logger.Write("account", $"Не удалось закрыть Chromium профиля: {ex.Message}", "warning"); }
        try { session.RequestContext.Dispose(); } catch { }
        _ = session.ProxyBridge.DisposeAsync();
    }

    private void ResetAuthBrowserForAccount()
    {
        var profileId = _authBrowserProfileId;
        if (!string.IsNullOrWhiteSpace(profileId) && _browserSessions.Remove(profileId, out var session))
        {
            _allowAuthBrowserWindowClose = true;
            try { session.Window.Close(); } catch { }
            finally { _allowAuthBrowserWindowClose = false; }
            try
            {
                session.Browser.JavascriptMessageReceived -= Browser_WebMessageReceived;
                if (session.Browser.Parent is System.Windows.Controls.Panel parent)
                    parent.Children.Remove(session.Browser);
                session.Browser.Dispose();
            }
            catch (Exception ex) { _logger.Write("account", $"Не удалось закрыть Chromium: {ex.Message}", "warning"); }
            try { session.RequestContext.Dispose(); } catch { }
            _ = session.ProxyBridge.DisposeAsync();
        }
        else
        {
            // Covers a partially-created session that failed before it was registered.
            if (_authBrowserWindow is not null)
            {
                _allowAuthBrowserWindowClose = true;
                try { _authBrowserWindow.Close(); } catch { }
                finally { _allowAuthBrowserWindowClose = false; }
            }
            try { _authBrowser?.Dispose(); } catch { }
            try { _authBrowserRequestContext?.Dispose(); } catch { }
            if (_authBrowserProxyBridge is not null) _ = _authBrowserProxyBridge.DisposeAsync();
        }

        _authBrowserReady = false;
        _browserReady = false;
        _authBrowser = null;
        _authBrowserRequestContext = null;
        _authBrowserProxyBridge = null;
        _authBrowserWindow = null;
        _authBrowserWindowHost = null;
        _authBrowserProfileId = null;
    }

    private void DisposeAllBrowserSessions()
    {
        foreach (var profileId in _browserSessions.Keys.ToArray())
        {
            if (_authBrowserProfileId == profileId) ResetAuthBrowserForAccount();
            else if (_browserSessions.Remove(profileId, out var session))
            {
                _allowAuthBrowserWindowClose = true;
                try { session.Window.Close(); } catch { }
                finally { _allowAuthBrowserWindowClose = false; }
                try
                {
                    session.Browser.JavascriptMessageReceived -= Browser_WebMessageReceived;
                    if (session.Browser.Parent is System.Windows.Controls.Panel parent)
                        parent.Children.Remove(session.Browser);
                    session.Browser.Dispose();
                }
                catch { }
                try { session.RequestContext.Dispose(); } catch { }
                _ = session.ProxyBridge.DisposeAsync();
            }
        }
        if (_authBrowser is not null) ResetAuthBrowserForAccount();
    }

    private void ActivateBrowserSession(BrowserProfileSession session)
    {
        _authBrowser = session.Browser;
        _authBrowserRequestContext = session.RequestContext;
        _authBrowserProxyBridge = session.ProxyBridge;
        _authBrowserWindow = session.Window;
        _authBrowserWindowHost = session.Host;
        _authBrowserProfileId = session.ProfileId;
        _authBrowserReady = session.Browser.IsBrowserInitialized;
        _browserReady = _authBrowserReady;
        ShowAuthBrowserWindow();
    }

    private void AccountAdd_Click(object sender, RoutedEventArgs e)
    {
        if (!MultiAccountEnabled)
        {
            ShowPage("Account");
            return;
        }
        if (_pendingProfileId is not null) { MessageBox.Show(this, "Сначала заверши текущую регистрацию кнопкой «Запомнить регистрацию».", "Регистрация профиля", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        var draft = AccountStore.CreatePendingAccount();
        _pendingProfileId = draft.Id; _pendingRegistrationJwt = null; _pendingRegistrationUsername = null;
        DetachAuthBrowserForAccount(); RefreshAccountsList(draft.Id); LoadActiveProfileProxy();
        ProfileProxyStatusText.Text = "Черновик создан. Введи прокси, сохрани его, затем нажми «Открыть браузер с прокси».";
        SetAccountStatus("Регистрация профиля", "Текущий активный аккаунт не изменён до сохранения регистрации.");
        _logger.Write("account", "Создан черновик регистрации без переключения активного аккаунта.", "info"); ShowPage("Accounts");
    }

    private async void SaveRegistration_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_pendingProfileId) || string.IsNullOrWhiteSpace(_pendingRegistrationJwt))
        { ProfileProxyStatusText.Text = "Сначала открой браузер через заданный прокси и выполни вход/регистрацию. JWT ещё не получен."; return; }
        var profileId = _pendingProfileId;
        try
        {
            var proxy = MultiAccountEnabled ? ProfileProxyBox.Text.Trim() : AccountProxyBox.Text.Trim(); _ = ProxyEndpoint.Parse(proxy);
            if (!AccountStore.SetProxy(profileId, proxy)) throw new InvalidOperationException("Черновик профиля не найден.");
            var previousActiveId = CredentialStore.GetActiveAccount()?.Id;
            SaveActiveProfileSettings();
            DisableProfileAutomation(previousActiveId);
            StopAccountBoundAutomation();
            var saved = CredentialStore.SaveForProfile(profileId, _pendingRegistrationJwt, _pendingRegistrationUsername);
            if (saved is null || !CredentialStore.SetActive(profileId)) throw new InvalidOperationException("Не удалось сохранить регистрацию профиля.");
            _pendingProfileId = null; _pendingRegistrationJwt = null; _pendingRegistrationUsername = null;
            _api.InvalidateProfile(profileId);
            if (!MultiAccountEnabled && !string.IsNullOrWhiteSpace(_replacedProfileId) && _replacedProfileId != profileId)
            {
                var replaced = _replacedProfileId;
                DisposeBrowserSession(replaced);
                AccountStore.Remove(replaced);
                DeleteProfileLocalData(replaced);
                _api.InvalidateProfile(replaced);
            }
            _replacedProfileId = null;
            DetachAuthBrowserForAccount(); LoadActiveProfileSettings(); LoadProtectedFields(); RefreshAccountsList(profileId);
            await LinkCurrentAccountAsync("сохранение новой регистрации");
            SetAccountStatus("Профиль активирован", $"Регистрация сохранена: {saved.DisplayName}. Прокси и авторизация закреплены за профилем.");
            ProfileProxyStatusText.Text = "Регистрация сохранена. Этот профиль теперь активен; браузер открывается только вручную.";
            _logger.Write("account", $"Регистрация сохранена и активирована: {saved.DisplayName}", "ok");
        }
        catch (Exception ex) { ProfileProxyStatusText.Text = $"Не удалось сохранить регистрацию: {ex.Message}"; _logger.Write("account", $"Сохранение регистрации: {ex.Message}", "bad"); }
    }

    private async void AccountSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (AccountsList.SelectedItem is not AccountProfile selected)
        {
            MessageBox.Show(this, "Сначала выбери профиль CS2A.", "Мультиаккаунт", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (selected.IsPending)
        {
            MessageBox.Show(this, "Это незавершённая регистрация. Открой браузер с прокси и нажми «Запомнить регистрацию».", "Профиль не активирован", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var current = CredentialStore.GetActiveAccount();
        if (current?.Id == selected.Id) return;
        if (!MultiAccountEnabled)
        {
            MessageBox.Show(this, "Переключение между несколькими аккаунтами доступно только при годовой (от 365 дней) или бессрочной лицензии.",
                "Мультиаккаунт", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var previousProfileId = CredentialStore.GetActiveAccount()?.Id;
        SaveActiveProfileSettings();
        DisableProfileAutomation(previousProfileId);
        StopAccountBoundAutomation();
        if (!CredentialStore.SetActive(selected.Id))
        {
            MessageBox.Show(this, "Не удалось переключить профиль.", "Мультиаккаунт", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ResetBrowserForAccount();
        DisableProfileAutomation(selected.Id);
        LoadActiveProfileSettings();
        LoadProtectedFields();
        JwtTokenBox.Clear();
        RefreshAccountsList();
        var token = CredentialStore.Load();
        SetAccountStatus(string.IsNullOrWhiteSpace(token) ? "Ожидание авторизации" : "Аккаунт подключён",
            $"Активный профиль: {selected.DisplayName}. Автоматизации остановлены.");
        if (!string.IsNullOrWhiteSpace(token))
            await LinkCurrentAccountAsync("переключение профиля");
        _logger.Write("account", $"Активный профиль изменён: {selected.DisplayName}", "ok");
        FooterStatusText.Text = $"Профиль: {selected.DisplayName}";
        ShowPage("Accounts");
    }

    private void DeleteProfileLocalData(string profileId)
    {
        lock (_settings)
        {
            _settings.ProfileAutomation.Remove(profileId);
            foreach (var lottery in Catalog.Lotteries)
            {
                var key = profileId + ":" + lottery.Id;
                _settings.RaffleEnabledAtUtc.Remove(key);
                _settings.RaffleTerminalRounds.Remove(key);
                _settings.RafflePendingRounds.Remove(key);
            }
            _settings.Save();
        }

        LocalSecretStore.Clear("chat-template:" + profileId);
        var browserRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CS2A Helper", "Chromium");
        foreach (var path in new[]
        {
            Path.Combine(browserRoot, profileId),
            Path.Combine(browserRoot, "Auth", profileId)
        })
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
            catch (Exception ex) { _logger.Write("account", $"Не удалось удалить данные браузера профиля {profileId}: {ex.Message}", "warning"); }
        }
    }

    private void AccountRemove_Click(object sender, RoutedEventArgs e)
    {
        if (AccountsList.SelectedItem is not AccountProfile selected) return;
        var active = CredentialStore.GetActiveAccount();
        var removingActive = active?.Id == selected.Id;
        if (MessageBox.Show(this, $"Удалить профиль «{selected.DisplayName}» и его локальный токен?", "Удаление аккаунта",
            MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

        if (removingActive)
            StopAccountBoundAutomation();
        DisposeBrowserSession(selected.Id);
        AccountStore.Remove(selected.Id);
        DeleteProfileLocalData(selected.Id);
        _api.InvalidateProfile(selected.Id);
        if (removingActive)
        {
            var nextProfileId = CredentialStore.GetActiveAccount()?.Id;
            DisableProfileAutomation(nextProfileId);
            LoadActiveProfileSettings();
            LoadProtectedFields();
            JwtTokenBox.Clear();
        }
        RefreshAccountsList();
        var next = CredentialStore.GetActiveAccount();
        var token = CredentialStore.Load();
        if (removingActive)
        {
            SetAccountStatus(string.IsNullOrWhiteSpace(token) ? "Ожидание авторизации" : "Аккаунт подключён",
                next is null ? "Нет подключённых профилей." : $"Активный профиль: {next.DisplayName}.");
        }
        _logger.Write("account", $"Профиль {selected.DisplayName} удалён с устройства", "info");
        if (removingActive)
            ShowPage("Accounts");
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
            var result = await _promo.ActivateAsync(code, mirror, jwt, _settings.PromoIntervalSeconds, default, CredentialStore.GetActiveAccount()?.Id);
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
            var result = await _farmService.ClaimOpenDailyEggAsync(jwt, FarmAutoSellCheck.IsChecked == true, default, CredentialStore.GetActiveAccount()?.Id);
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
        SaveActiveProfileSettings();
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

    private async void RaffleStateTimer_Tick(object? sender, EventArgs e)
    {
        if (_raffleStateRefreshInProgress) return;
        var jwt = CredentialStore.Load();
        if (string.IsNullOrWhiteSpace(jwt)) return;
        _raffleStateRefreshInProgress = true;
        try
        {
            var profileId = CredentialStore.GetActiveAccount()?.Id;
            await _raffleService.GetRoundAsync(Catalog.Lotteries[0].Id, jwt, default, profileId);
            if (CredentialStore.GetActiveAccount()?.Id != profileId) return;
            RefreshRaffleTimerLabels(profileId);
        }
        catch (Exception ex)
        {
            _logger.Write("raffles", $"Не удалось обновить таймеры раундов: {ex.Message}", "warning");
        }
        finally { _raffleStateRefreshInProgress = false; }
    }

    private void RefreshRaffleTimerLabels(string? profileId = null)
    {
        profileId ??= CredentialStore.GetActiveAccount()?.Id;
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < _raffleCards.Count; i++)
        {
            var item = _raffleCards[i];
            var round = _raffleService.GetCachedRound(item.Id, profileId);
            var label = "ОЖИДАНИЕ ДАННЫХ";
            if (round is not null)
            {
                if (now < round.FinishAt)
                {
                    var remaining = round.FinishAt - now;
                    label = remaining.TotalDays >= 1
                        ? $"До конца: {(int)remaining.TotalDays}д {remaining:hh\\:mm\\:ss}"
                        : $"До конца: {remaining:hh\\:mm\\:ss}";
                }
                else
                {
                    // Keep the spinner state until the server reports a different round ID.
                    label = "ИДЁТ ПРОКРУТКА";
                }
            }
            if (item.RoundTimerText != label)
                _raffleCards[i] = item with { RoundTimerText = label };
        }
    }

    private void RafflesRefresh_Click(object sender, RoutedEventArgs e)
    {
        _raffleCards.Clear();
        foreach (var item in Catalog.Lotteries) _raffleCards.Add(item);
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
            var result = await _raffleService.JoinAsync(lottery, jwt, default, CredentialStore.GetActiveAccount()?.Id);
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
            TelegramCodePanel.Visibility = Visibility.Collapsed;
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
            TelegramPasswordPanel.Visibility = Visibility.Collapsed;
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
        var needsCode = message.Contains("Введите код", StringComparison.OrdinalIgnoreCase);
        var needsPassword = message.Contains("пароль двухэтапной", StringComparison.OrdinalIgnoreCase);
        TelegramCodePanel.Visibility = needsCode ? Visibility.Visible : Visibility.Collapsed;
        TelegramPasswordPanel.Visibility = needsPassword ? Visibility.Visible : Visibility.Collapsed;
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

    private static string? ExtractPublicIp(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.TryGetProperty("ip", out var ip) && ip.ValueKind == JsonValueKind.String)
                return ip.GetString();
        }
        catch (JsonException) { }

        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var value = line.Trim();
            if (value.StartsWith("ip=", StringComparison.OrdinalIgnoreCase))
                value = value[3..].Trim();
            if (System.Net.IPAddress.TryParse(value, out _)) return value;
        }
        return null;
    }

    private static async Task<string?> GetDirectPublicIpAsync()
    {
        try
        {
            using var handler = new HttpClientHandler { UseProxy = false, UseCookies = false };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
            var body = await client.GetStringAsync("https://api.ipify.org?format=json");
            return ExtractPublicIp(body);
        }
        catch { return null; }
    }

    private async Task EnsureAuthBrowserAsync()
    {
        var accountId = BrowserProfileId;
        if (string.IsNullOrWhiteSpace(accountId))
        {
            ProfileProxyStatusText.Text = "Сначала создай профиль CS2A.";
            return;
        }
        if (_authBrowserReady && _authBrowserProfileId == accountId && _authBrowser is not null)
        {
            ShowAuthBrowserWindow();
            return;
        }
        if (_browserSessions.TryGetValue(accountId, out var existingSession))
        {
            if (_authBrowser is not null) DetachAuthBrowserForAccount();
            ActivateBrowserSession(existingSession);
            ProfileProxyStatusText.Text = "Открыта сохранённая изолированная Chromium-сессия этого профиля.";
            return;
        }
        if (_authBrowser is not null) DetachAuthBrowserForAccount();

        try
        {
            var proxyUrl = AccountStore.GetProxy(accountId);
            var endpoint = ProxyEndpoint.Parse(proxyUrl)
                ?? throw new InvalidOperationException("Для профиля сначала укажи прокси.");

            ProfileProxyStatusText.Text = "Подготавливаю Chromium и проверяю прокси-маршрут…";
            _authBrowserProxyBridge = await LocalProxyBridge.StartAsync(endpoint,
                message => Dispatcher.BeginInvoke(() => _logger.Write("proxy", message, "warning")));

            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CS2A Helper", "Chromium");
            var profile = Path.Combine(root, accountId);
            Directory.CreateDirectory(profile);
            _authBrowserRequestContext = new RequestContext(new RequestContextSettings
            {
                CachePath = profile,
                PersistSessionCookies = true
            });

            var browser = new ChromiumWebBrowser();
            browser.RequestContext = _authBrowserRequestContext;
            _authBrowser = browser;
            _authBrowserProfileId = accountId;
            CreateAuthBrowserWindow(browser);
            ShowAuthBrowserWindow();

            if (!browser.IsBrowserInitialized)
            {
                var initialized = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                DependencyPropertyChangedEventHandler? initializedHandler = null;
                initializedHandler = (_, _) =>
                {
                    if (!browser.IsBrowserInitialized) return;
                    browser.IsBrowserInitializedChanged -= initializedHandler;
                    initialized.TrySetResult(true);
                };
                browser.IsBrowserInitializedChanged += initializedHandler;
                if (browser.IsBrowserInitialized) initialized.TrySetResult(true);
                await initialized.Task.WaitAsync(TimeSpan.FromSeconds(20));
            }

            var proxyPreferences = new Dictionary<string, object>
            {
                ["mode"] = "fixed_servers",
                ["server"] = _authBrowserProxyBridge.Address,
                ["bypass_list"] = "localhost;127.0.0.1"
            };
            var preferenceResult = await Cef.UIThreadTaskFactory.StartNew(() =>
            {
                var accepted = _authBrowserRequestContext.SetPreference("proxy", proxyPreferences, out var error);
                var webrtcAccepted = _authBrowserRequestContext.SetPreference(
                    "webrtc.ip_handling_policy", "disable_non_proxied_udp", out var webrtcError);
                return (Accepted: accepted, Error: error, WebRtcAccepted: webrtcAccepted, WebRtcError: webrtcError);
            });
            if (!preferenceResult.Accepted)
                throw new InvalidOperationException($"Chromium не принял настройки прокси: {preferenceResult.Error}");
            if (!preferenceResult.WebRtcAccepted)
                _logger.Write("proxy", $"Chromium не принял ограничение WebRTC UDP: {preferenceResult.WebRtcError}", "warning");

            const string bridgeScript = """
                (() => {
                  const post = value => {
                    try { CefSharp.PostMessage(String(value)); } catch (_) {}
                  };
                  window.chrome = window.chrome || {};
                  window.chrome.webview = { postMessage: post };
                  window.AndroidBridge = {
                    emit: (type, json) => post(JSON.stringify({kind:'emit', type:String(type), json:String(json || '{}')})),
                    resolve: (reqId, json) => post(JSON.stringify({kind:'resolve', reqId:Number(reqId), json:String(json || '{}')}))
                  };
                })();
                """;

            var injectionPath = Path.Combine(AppContext.BaseDirectory, "Assets", "cs2a_inject.js");
            if (!File.Exists(injectionPath))
                throw new FileNotFoundException("Не найден модуль авторизации браузера.", injectionPath);
            var injectionScript = await File.ReadAllTextAsync(injectionPath);

            browser.JavascriptMessageReceived += Browser_WebMessageReceived;
            browser.FrameLoadStart += (_, args) =>
            {
                if (!args.Frame.IsMain) return;
                _logger.Write("proxy", $"Chromium → {args.Url}", "info");
                args.Frame.ExecuteJavaScriptAsync(bridgeScript);
                args.Frame.ExecuteJavaScriptAsync(injectionScript);
            };
            var navigation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var expectedNavigationHost = "";
            browser.FrameLoadEnd += (_, args) =>
            {
                if (!args.Frame.IsMain ||
                    !Uri.TryCreate(args.Frame.Url, UriKind.Absolute, out var loadedUri) ||
                    !loadedUri.Host.Equals(expectedNavigationHost, StringComparison.OrdinalIgnoreCase)) return;
                _logger.Write("proxy", $"Chromium загрузил страницу · HTTP {args.HttpStatusCode} · {args.Frame.Url}", "ok");
                navigation.TrySetResult(args.HttpStatusCode > 0);
            };
            browser.LoadError += (_, args) =>
            {
                if (!args.Frame.IsMain ||
                    !Uri.TryCreate(args.FailedUrl, UriKind.Absolute, out var failedUri) ||
                    !failedUri.Host.Equals(expectedNavigationHost, StringComparison.OrdinalIgnoreCase)) return;
                _logger.Write("proxy", $"Ошибка Chromium при загрузке {args.FailedUrl}: {args.ErrorText}", "bad");
                navigation.TrySetResult(false);
            };
            // Verify from the real Chromium instance and compare its observed exit IP
            // with a direct baseline. Merely loading a page would also succeed if CEF
            // silently ignored the proxy preference and connected directly.
            var directIp = await GetDirectPublicIpAsync();
            var browserRouteVerified = false;
            string? browserExitIp = null;
            foreach (var probeUrl in new[]
            {
                "https://api.ipify.org?format=json",
                "https://www.cloudflare.com/cdn-cgi/trace",
                "https://ifconfig.me/ip",
                "https://cs2a.run/"
            })
            {
                navigation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                expectedNavigationHost = new Uri(probeUrl).Host;
                _logger.Write("proxy", $"Проверяю Chromium-маршрут: {expectedNavigationHost}", "info");
                browser.Load(probeUrl);
                try
                {
                    var loadedProbe = await navigation.Task.WaitAsync(TimeSpan.FromSeconds(12));
                    if (!loadedProbe) continue;
                    var bodyResult = await browser.EvaluateScriptAsync("document.body ? document.body.innerText : ''");
                    if (bodyResult.Success)
                        browserExitIp = ExtractPublicIp(bodyResult.Result?.ToString());
                    if (!string.IsNullOrWhiteSpace(browserExitIp))
                    {
                        browserRouteVerified = true;
                        break;
                    }
                    // If IP-check providers are blocked but CS2A itself responds,
                    // the bridge counter below still proves the browser used this proxy.
                    if (new Uri(probeUrl).Host.Equals("cs2a.run", StringComparison.OrdinalIgnoreCase))
                    {
                        browserRouteVerified = true;
                        break;
                    }
                }
                catch (TimeoutException) { }
            }
            if (!browserRouteVerified)
                throw new InvalidOperationException("Не удалось подтвердить внешний IP именно из Chromium через прокси. Смотри ошибки Chromium в журнале.");

            var routedConnections = _authBrowserProxyBridge?.RoutedConnections ?? 0;
            if (routedConnections == 0)
                throw new InvalidOperationException("Chromium загрузил проверочную страницу, но локальный прокси-мост не получил ни одного внешнего соединения. Прокси не подтверждён.");
            var comparison = string.IsNullOrWhiteSpace(directIp)
                ? "прямой IP для сравнения получить не удалось"
                : string.Equals(browserExitIp, directIp, StringComparison.OrdinalIgnoreCase)
                    ? "внешний IP совпал с прямым, но запрос прошёл через прокси-мост"
                    : $"прямой IP {directIp}";
            var exitIpText = string.IsNullOrWhiteSpace(browserExitIp) ? "внешний IP не удалось прочитать" : $"внешний IP {browserExitIp}";
            _logger.Write("proxy", $"Chromium подтвердил маршрут через прокси ({exitIpText}; {comparison}); мост передал {routedConnections} соединений. Открываю CS2A.", "ok");
            navigation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            expectedNavigationHost = "cs2a.run";
            browser.Load("https://cs2a.run");
            var loaded = await navigation.Task.WaitAsync(TimeSpan.FromSeconds(45));
            if (!loaded)
                throw new InvalidOperationException("Прокси работает в Chromium, но cs2a.run недоступен через этот прокси. Это ограничение маршрута/сайта, а не ошибка проверки самого прокси.");

            if (!ReferenceEquals(_authBrowser, browser) || BrowserProfileId != accountId) return;
            _authBrowserReady = true;
            _browserReady = true;
            _browserSessions[accountId] = new BrowserProfileSession(
                accountId, browser, _authBrowserRequestContext, _authBrowserProxyBridge, _authBrowserWindow!, _authBrowserWindowHost!);
            ProfileProxyStatusText.Text = "Chromium открыт через прокси. Выполни вход, затем нажми «Запомнить регистрацию».";
        }
        catch (Exception ex)
        {
            ResetAuthBrowserForAccount();
            ProfileProxyStatusText.Text = $"Браузер Chromium недоступен: {ex.Message}";
            _logger.Write("proxy", $"Ошибка Chromium/прокси: {ex.Message}", "bad");
        }
    }

    private void CreateAuthBrowserWindow(ChromiumWebBrowser browser)
    {
        var host = new Grid { Background = new SolidColorBrush(Color.FromRgb(11, 17, 25)) };
        var window = new Window
        {
            Title = "CS2A Helper · Chromium",
            Width = 1180,
            Height = 820,
            MinWidth = 760,
            MinHeight = 560,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Background = new SolidColorBrush(Color.FromRgb(8, 13, 22)),
            Content = host
        };
        window.Closing += (_, args) =>
        {
            if (_allowAuthBrowserWindowClose) return;
            args.Cancel = true;
            window.Hide();
            _logger.Write("proxy", "Окно Chromium скрыто; сессия профиля продолжает храниться.", "info");
        };
        _authBrowserWindow = window;
        _authBrowserWindowHost = host;
        host.Children.Add(browser);
        _logger.Write("proxy", "Создано отдельное окно Chromium для профиля.", "ok");
    }

    private void ShowAuthBrowserWindow()
    {
        if (_authBrowserWindow is null) return;
        if (!_authBrowserWindow.IsVisible) _authBrowserWindow.Show();
        if (_authBrowserWindow.WindowState == WindowState.Minimized)
            _authBrowserWindow.WindowState = WindowState.Normal;
        _authBrowserWindow.Activate();
    }

    private static async Task<string> ExecuteChromiumScriptAsync(ChromiumWebBrowser browser, string script)
    {
        var response = await browser.EvaluateScriptAsync(script);
        if (!response.Success)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(response.Message)
                ? "Chromium не смог выполнить JavaScript."
                : response.Message);
        return JsonSerializer.Serialize(response.Result);
    }

    private Task EnsureBrowserAsync()
    {
        _browserReady = _authBrowserReady && _authBrowser?.IsBrowserInitialized == true;
        if (!_browserReady)
            SpamStateText.Text = "Сначала открой браузер в разделе «Профили» (или «Аккаунт») — чат использует эту сессию и не запускает браузер сам.";
        return Task.CompletedTask;
    }

    private void Browser_WebMessageReceived(object? sender, JavascriptMessageReceivedEventArgs e)
    {
        // Hidden profile windows must never write credentials into the currently selected profile.
        if (sender is not ChromiumWebBrowser browser || !ReferenceEquals(browser, _authBrowser)) return;
        var raw = e.Message?.ToString() ?? "";
        Dispatcher.BeginInvoke(new Action(() => _ = HandleBrowserMessageAsync(raw)));
    }

    private async Task HandleBrowserMessageAsync(string raw)
    {
        try
        {
            if (_authBrowserProfileId is null || _authBrowserProfileId != BrowserProfileId) return;
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            var kind = root.TryGetProperty("kind", out var k) ? k.GetString() : "";
            if (kind == "resolve")
            {
                var id = root.TryGetProperty("reqId", out var idValue) ? idValue.GetInt32() : 0;
                var json = root.TryGetProperty("json", out var jsonValue) ? jsonValue.GetString() ?? "{}" : "{}";
                if (_spamPending.TryRemove(id, out var completion)) completion.TrySetResult(json);
                return;
            }
            if (kind != "emit") return;

            var type = root.TryGetProperty("type", out var typeValue) ? typeValue.GetString() : "";
            var data = root.TryGetProperty("json", out var dataValue) ? dataValue.GetString() ?? "{}" : "{}";
            using var payload = JsonDocument.Parse(data);
            switch (type)
            {
                case "jwt":
                {
                    var token = payload.RootElement.TryGetProperty("token", out var tokenValue) ? tokenValue.GetString() : "";
                    if (string.IsNullOrWhiteSpace(token) || !token.StartsWith("eyJ", StringComparison.Ordinal)) break;
                    var username = payload.RootElement.TryGetProperty("username", out var usernameValue) ? usernameValue.GetString() : "";

                    if (_pendingProfileId == _authBrowserProfileId)
                    {
                        _pendingRegistrationJwt = token;
                        _pendingRegistrationUsername = username;
                        ProfileProxyStatusText.Text = "Авторизация обнаружена. Проверь аккаунт и нажми «Запомнить регистрацию», чтобы сохранить и активировать профиль.";
                        _logger.Write("account", "Получен JWT для черновика регистрации; активный профиль не изменён.", "ok");
                        break;
                    }

                    var hadToken = !string.IsNullOrWhiteSpace(CredentialStore.Load());
                    CredentialStore.SaveForProfile(_authBrowserProfileId, token, username);
                    JwtTokenBox.Clear();
                    RefreshAccountsList();
                    var active = CredentialStore.GetActiveAccount();
                    SetAccountStatus("Аккаунт подключён", string.IsNullOrWhiteSpace(username)
                        ? $"JWT сохранён для профиля {active?.DisplayName ?? "CS2A"}."
                        : $"Подключён аккаунт {username}. JWT зашифрован локально.");
                    await LinkCurrentAccountAsync("авторизация в окне Chromium");
                    if (!hadToken)
                    {
                        LoadActiveProfileSettings(migrateDefault: true);
                        ApplyAutomationSettings();
                    }
                    ProfileProxyStatusText.Text = "Авторизация успешна. Данные профиля сохранены локально.";
                    _logger.Write("account", $"Сессия CS2A сохранена для профиля {active?.DisplayName ?? "CS2A"}", "ok");
                    break;
                }
                case "learned":
                    await SaveLearnedTemplateAsync();
                    break;
                case "stop-signal":
                    StopSpamLoop("Сайт сообщил об остановке чата");
                    break;
                case "profile":
                    var name = payload.RootElement.TryGetProperty("username", out var n) ? n.GetString() : "";
                    if (!string.IsNullOrWhiteSpace(name)) _logger.Write("account", $"Профиль CS2A: {name}", "ok");
                    break;
                case "warn":
                    _logger.Write("spam", "Сайт вернул предупреждение при отправке сообщения", "warning");
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.Write("spam", $"Ошибка обмена с Chromium: {ex.Message}", "bad");
        }
    }

    private async Task SaveLearnedTemplateAsync()
    {
        if (_authBrowser?.IsBrowserInitialized != true) return;
        try
        {
            var encoded = await ExecuteChromiumScriptAsync(SiteBrowser, "window.__cs2aExportTpl()");
            var template = JsonSerializer.Deserialize<string>(encoded) ?? "";
            if (string.IsNullOrWhiteSpace(template)) return;
            LocalSecretStore.Save(ChatTemplateSecretKey, template);
            SpamTemplateBadge.Text = "ШАБЛОН ЗАПИСАН И ЗАШИФРОВАН";
            SpamTemplateBadge.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#86B8E8"));
            SpamStateText.Text = "Формат отправки записан. Автоматизация готова.";
            _logger.Write("spam", "Формат запроса чата сохранён локально", "ok");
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
        var template = LocalSecretStore.Load(ChatTemplateSecretKey);
        if (!string.IsNullOrWhiteSpace(template))
        {
            var status = await ExecuteChromiumScriptAsync(SiteBrowser, "window.__cs2aStatus()");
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
        if (!_browserReady || _authBrowser?.IsBrowserInitialized != true) return;
        var jwt = CredentialStore.Load();
        if (string.IsNullOrWhiteSpace(jwt))
        {
            SpamStateText.Text = "Сначала войди на cs2a.run в окне Chromium.";
            return;
        }
        var template = LocalSecretStore.Load(ChatTemplateSecretKey);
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
        SaveActiveProfileSettings();
        _settings.Save();

        try
        {
            await ExecuteChromiumScriptAsync(SiteBrowser, $"window.__cs2aImportTpl({JsonSerializer.Serialize(template)});");
            await ExecuteChromiumScriptAsync(SiteBrowser, "window.__cs2aConfig(true, '');");
            var cts = new CancellationTokenSource();
            _spamCts = cts;
            SetPulse(DashboardPromoPulse, true);
            SpamStateText.Text = "Автоотправка активна · ожидание ответа";
            _logger.Write("spam", "Автоматизация чата запущена", "ok");
            _ = SpamLoopAsync(message, jwt, cts.Token);
            UpdateAutomationVisuals(_automation.Snapshot);
        }
        catch (Exception ex)
        {
            SpamStateText.Text = $"Не удалось запустить: {ex.Message}";
            _logger.Write("spam", ex.Message, "bad");
        }
    }

    private async Task SpamLoopAsync(string message, string jwt, CancellationToken token)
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
                await ExecuteChromiumScriptAsync(SiteBrowser, script);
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
        if (_authBrowser?.IsBrowserInitialized == true)
            _ = ExecuteChromiumScriptAsync(_authBrowser, "window.__cs2aConfig(false, '');");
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
        if (entry.Module.Equals("proxy", StringComparison.OrdinalIgnoreCase) ||
            entry.Module.Equals("account", StringComparison.OrdinalIgnoreCase))
        {
            var profileLog = AccountsPage.Visibility == Visibility.Visible ? ProfileProxyBrowserLog : AccountProxyBrowserLog;
            AddLogRow(profileLog, entry, false);
        }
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
        InitializeTrayIcon();
    }

    private void InitializeTrayIcon()
    {
        if (_trayIcon is not null) return;
        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Text = "CS2A Helper",
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule!.FileName!) ?? System.Drawing.SystemIcons.Application,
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
        DisposeAllBrowserSessions();
        _clockTimer.Stop();
        _raffleStateTimer.Stop();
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
            var executablePath = Environment.ProcessPath
                ?? Process.GetCurrentProcess().MainModule?.FileName
                ?? throw new InvalidOperationException("Не удалось определить путь к приложению.");
            var installDirectory = Path.GetDirectoryName(executablePath)
                ?? throw new InvalidOperationException("Не удалось определить папку приложения.");
            var updaterDirectory = Path.Combine(AppContext.BaseDirectory, "Updater");
            var updaterExecutable = Path.Combine(updaterDirectory, "CS2A.Updater.exe");
            if (!File.Exists(updaterExecutable))
                throw new FileNotFoundException("Не найден встроенный модуль обновления.", updaterExecutable);

            var updaterCopy = Path.Combine(Path.GetTempPath(), "CS2A-Updater-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(updaterCopy);
            foreach (var file in Directory.GetFiles(updaterDirectory, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(updaterDirectory, file);
                var destination = Path.Combine(updaterCopy, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, true);
            }

            var updaterProcess = new ProcessStartInfo
            {
                FileName = Path.Combine(updaterCopy, "CS2A.Updater.exe"),
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = updaterCopy
            };
            updaterProcess.ArgumentList.Add(Environment.ProcessId.ToString());
            updaterProcess.ArgumentList.Add(archivePath);
            updaterProcess.ArgumentList.Add(installDirectory);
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
