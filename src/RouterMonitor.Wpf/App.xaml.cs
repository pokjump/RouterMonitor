using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using RouterMonitor.Core;
using RouterMonitor.Core.Providers.AdbVV5822;
using RouterMonitor.Wpf.Data;
using RouterMonitor.Wpf.Services;
using RouterMonitor.Wpf.ViewModels;
using RouterMonitor.Wpf.Views;

namespace RouterMonitor.Wpf;

public partial class App : System.Windows.Application
{
    private ILoggerFactory? _loggerFactory;
    private HistoryDatabase? _db;
    private IRouterProvider? _provider;
    private PollingService? _polling;
    private TrafficUsageService? _usage;
    private MainViewModel? _viewModel;
    private TrayIconService? _tray;
    private WebServer? _webServer;
    private MainWindow? _mainWindow;
    private readonly SemaphoreSlim _reloadLock = new(1, 1);

    /// <summary>The settings the running services were built from.</summary>
    public AppSettings Settings { get; private set; } = new();

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
#if !DEBUG
        // Debug builds run from bin/Debug during development and get rebuilt/cleaned constantly -
        // registering that ephemeral path for Windows sign-in would silently hijack the autostart
        // entry away from the real installed build and break it the next time bin/Debug changes.
        StartupRegistration.EnsureRegistered();
#endif

        Settings = AppSettings.LoadOrCreateDefault();
        var logDirectory = Path.Combine(Path.GetDirectoryName(AppSettings.DatabasePath)!, "logs");

        _loggerFactory = LoggerFactory.Create(builder => builder
            .AddDebug()
            .AddProvider(new FileLoggerProvider(logDirectory))
            .SetMinimumLevel(LogLevel.Information));

        _db = new HistoryDatabase(AppSettings.DatabasePath, _loggerFactory.CreateLogger<HistoryDatabase>());
        await _db.InitializeAsync();

        _mainWindow = new MainWindow();
        _tray = new TrayIconService(_mainWindow);
        _tray.ExitRequested += OnTrayExitRequested;

        // Start hidden in the tray - the window opens only when the user asks for it (tray menu/double-click, or --show).
        await _reloadLock.WaitAsync();
        try
        {
            await StartServicesAsync(Settings);
        }
        finally
        {
            _reloadLock.Release();
        }

        if (e.Args.Contains("--show", StringComparer.OrdinalIgnoreCase))
            _tray.ShowWindow();
    }

    /// <summary>
    /// Saves new settings and applies them live: the router connection, polling, priority rules and
    /// the phone web view are torn down and started again from the new values (history, the window
    /// and the tray icon stay). Throws if settings.json cannot be written - then nothing is changed.
    /// </summary>
    public async Task ApplySettingsAsync(AppSettings settings)
    {
        settings.Save();
        await _reloadLock.WaitAsync();
        try
        {
            _loggerFactory!.CreateLogger<App>().LogInformation("Ustawienia zmienione - przeładowanie usług.");
            await StopServicesAsync();
            Settings = settings;
            await StartServicesAsync(settings);
        }
        finally
        {
            _reloadLock.Release();
        }
    }

    private async Task StartServicesAsync(AppSettings settings)
    {
        var loggerFactory = _loggerFactory!;
        var options = new AdbVV5822Options
        {
            BaseAddress = Uri.TryCreate(settings.BaseAddress, UriKind.Absolute, out var baseUri) ? baseUri : new Uri("http://192.168.1.1"),
            Username = settings.Username,
            Password = settings.Password,
            RawDumpDirectory = settings.RawDumpDirectory,
        };
        _provider = new AdbVV5822Provider(options, loggerFactory.CreateLogger<AdbVV5822Provider>());

        _polling = new PollingService(
            _provider, _db!, loggerFactory.CreateLogger<PollingService>(),
            TimeSpan.FromSeconds(Math.Max(5, settings.PollIntervalSeconds)));

        var rateLimits = new RateLimitService(_provider, _polling, loggerFactory.CreateLogger<RateLimitService>(), settings.AutoPriority);
        _usage = new TrafficUsageService(_provider, loggerFactory.CreateLogger<TrafficUsageService>());
        _viewModel = new MainViewModel(_provider, _polling, _tray!, rateLimits, _usage, settings.IsExcludedFromInactive, loggerFactory.CreateLogger<MainViewModel>());
        _mainWindow!.DataContext = _viewModel;

        _polling.PollFailed += ex => loggerFactory.CreateLogger<App>().LogError(ex, "Odpytywanie nieudane.");
        _polling.Start();

        await StartWebServerAsync(settings, _viewModel, rateLimits);
    }

    private async Task StopServicesAsync()
    {
        if (_webServer is not null)
        {
            await _webServer.DisposeAsync();
            _webServer = null;
        }

        _viewModel?.Dispose();
        _viewModel = null;

        if (_usage is not null)
        {
            await _usage.DisposeAsync();
            _usage = null;
        }

        if (_polling is not null)
        {
            await _polling.DisposeAsync();
            _polling = null;
        }

        if (_provider is not null)
        {
            try
            {
                await _provider.LogoutAsync();
            }
            catch
            {
                // Best-effort logout; nothing useful to do if it fails.
            }

            (_provider as IDisposable)?.Dispose();
            _provider = null;
        }
    }

    private async Task StartWebServerAsync(AppSettings settings, MainViewModel viewModel, RateLimitService rateLimits)
    {
        if (!settings.WebServerEnabled)
        {
            viewModel.SetWebAccess(null, null, "Wyłączony w ustawieniach (Dostęp z telefonu).");
            return;
        }

        var pin = settings.WebPin!;
        _webServer = new WebServer(_provider!, _polling!, rateLimits, _usage!, settings.WebServerPort, pin, settings.IsExcludedFromInactive, _loggerFactory!.CreateLogger<WebServer>());
        try
        {
            await _webServer.StartAsync();
            var urls = _webServer.Urls;
            viewModel.SetWebAccess(
                urls.Count > 0 ? string.Join("   ", urls) : $"http://<adres tego komputera>:{settings.WebServerPort}",
                pin,
                "Działa - otwórz adres w przeglądarce telefonu podłączonego do tej samej sieci.");
        }
        catch (Exception ex)
        {
            _loggerFactory!.CreateLogger<App>().LogError(ex, "Nie udało się uruchomić serwera WWW na porcie {Port}.", settings.WebServerPort);
            await _webServer.DisposeAsync();
            _webServer = null;
            viewModel.SetWebAccess(null, null,
                $"Nie udało się uruchomić na porcie {settings.WebServerPort} (port zajęty?). Zmień port w Ustawieniach. Błąd: {ex.Message}");
        }
    }

    private void OnTrayExitRequested()
    {
        if (_mainWindow is not null)
            _mainWindow.AllowClose = true;
        Shutdown();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _loggerFactory?.CreateLogger<App>().LogError(e.Exception, "Nieobsłużony wyjątek w wątku UI.");
        _tray?.ShowError($"Wystąpił nieoczekiwany błąd: {e.Exception.Message}");
        e.Handled = true;
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        await StopServicesAsync();

        _tray?.Dispose();
        _loggerFactory?.Dispose();

        base.OnExit(e);
    }
}
