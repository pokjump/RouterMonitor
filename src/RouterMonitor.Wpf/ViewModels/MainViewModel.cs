using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using RouterMonitor.Core;
using RouterMonitor.Core.Models;
using RouterMonitor.Wpf.Services;

namespace RouterMonitor.Wpf.ViewModels;

public partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly IRouterProvider _provider;
    private readonly PollingService _polling;
    private readonly TrayIconService _tray;
    private readonly RateLimitService _rateLimits;
    private readonly TrafficUsageService _usage;
    private readonly ILogger<MainViewModel> _logger;
    private readonly Func<NetworkDevice, bool> _isExcludedFromInactive;

    [ObservableProperty] private string model = "–";
    [ObservableProperty] private string firmware = "–";
    [ObservableProperty] private string uptime = "–";
    [ObservableProperty] private string wanIp = "–";
    [ObservableProperty] private string gateway = "–";
    [ObservableProperty] private string dns = "–";
    [ObservableProperty] private string downstreamText = "–";
    [ObservableProperty] private string upstreamText = "–";
    [ObservableProperty] private string statusMessage = "Łączenie z routerem...";
    [ObservableProperty] private string lastUpdatedText = "–";
    [ObservableProperty] private bool isOnline;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RetryNowCommand))]
    private bool isRetrying;
    [ObservableProperty] private bool isConnecting = true;
    [ObservableProperty] private int connectionProgress;
    [ObservableProperty] private string connectionStageText = "Łączenie z routerem...";

    public ObservableCollection<DeviceRow> Devices { get; } = [];

    /// <summary>Caption above the per-device speeds, e.g. "Pomiar co 10 s · 17:42:05".</summary>
    [ObservableProperty] private string usageStatus = "Pomiar prędkości: oczekiwanie na pierwszy odczyt...";
    public ObservableCollection<WifiBand> WifiBands { get; } = [];
    public ObservableCollection<ManagedDeviceRow> InactiveDevices { get; } = [];

    [ObservableProperty] private string manageStatusMessage = "";
    public ObservableCollection<RateLimitRow> RateLimits { get; } = [];
    [ObservableProperty] private string rateLimitStatus = "Wczytywanie limitów z routera...";
    /// <summary>Devices with a limit plus the priority device; shown as the "Limity" sidebar badge.</summary>
    [ObservableProperty] private int activeLimitCount;

    [ObservableProperty] private string webAccessUrl = "–";
    [ObservableProperty] private string webAccessPin = "–";
    [ObservableProperty] private string webAccessStatus = "Uruchamianie...";

    public MainViewModel(IRouterProvider provider, PollingService polling, TrayIconService tray, RateLimitService rateLimits, TrafficUsageService usage, Func<NetworkDevice, bool> isExcludedFromInactive, ILogger<MainViewModel> logger)
    {
        _isExcludedFromInactive = isExcludedFromInactive;
        _usage = usage;
        _usage.Updated += OnUsageUpdated;
        _provider = provider;
        _polling = polling;
        _tray = tray;
        _rateLimits = rateLimits;
        _rateLimits.Changed += OnRateLimitsChanged;
        _logger = logger;

        _polling.DataUpdated += OnDataUpdated;
        _polling.PollFailed += OnPollFailed;
        _polling.DevicesConnected += OnDevicesConnected;
        _polling.DevicesDisconnected += OnDevicesDisconnected;
        _polling.ConnectionProgressChanged += OnConnectionProgressChanged;

        _ = LoadInactiveDevicesAsync();
        _ = LoadWifiRadiosAsync();
    }

    private void OnDataUpdated(RouterOverview overview, IReadOnlyList<NetworkDevice> devices)
    {
        System.Windows.Application.Current!.Dispatcher.Invoke(() =>
        {
            Model = overview.Model ?? "–";
            Firmware = overview.Firmware ?? "–";
            Uptime = overview.Uptime ?? "–";
            WanIp = overview.WanIp ?? "–";
            Gateway = overview.Gateway ?? "–";
            Dns = overview.Dns ?? "–";
            DownstreamText = overview.Find("transfer pobiera", "downstream", "download") ?? "–";
            UpstreamText = overview.Find("transfer wysył", "upstream", "upload") ?? "–";
            StatusMessage = "Połączono";
            IsOnline = true;
            LastUpdatedText = DateTime.Now.ToString("HH:mm:ss");

            var usage = _usage.UpdatedAt is null ? null : _usage.Current;
            Devices.Clear();
            foreach (var device in devices.OrderBy(d => d.Name))
            {
                var row = new DeviceRow(device);
                row.ApplyUsage(usage);
                Devices.Add(row);
            }

            WifiBands.Clear();
            foreach (var section in overview.Sections.Where(s => s.Title.Contains("wifi", StringComparison.OrdinalIgnoreCase)))
                WifiBands.Add(WifiBand.FromSection(section));

        });
    }

    public void SetWindowVisible(bool visible) => _usage.WindowVisible = visible;

    private void OnUsageUpdated(IReadOnlyDictionary<string, DeviceUsage> usage)
    {
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            foreach (var row in Devices)
                row.ApplyUsage(usage);
            UsageStatus = $"Bieżące zużycie internetu na urządzenie · ostatni odczyt {DateTime.Now:HH:mm:ss}";
        });
    }

    private void OnPollFailed(Exception ex)
    {
        System.Windows.Application.Current!.Dispatcher.Invoke(() =>
        {
            IsOnline = false;
            StatusMessage = $"Błąd połączenia: {ex.Message}";
            IsConnecting = false;
            ConnectionProgress = 0;
        });
    }

    /// <summary>
    /// Reflects the real steps of a poll (login/overview/devices/persist), not a fake animation.
    /// Only surfaced while there's an actual connection attempt in flight - the initial connect,
    /// or an explicit user-triggered retry - so it doesn't flash on every steady-state background poll.
    /// </summary>
    private void OnConnectionProgressChanged(int percent, string message)
    {
        System.Windows.Application.Current!.Dispatcher.Invoke(() =>
        {
            if (IsOnline && !IsRetrying)
                return;

            ConnectionProgress = percent;
            ConnectionStageText = message;
            IsConnecting = percent < 100;
        });
    }

    private void OnDevicesConnected(IReadOnlyList<DeviceStatusChange> changes)
    {
        System.Windows.Application.Current!.Dispatcher.Invoke(() =>
        {
            foreach (var (device, isNew) in changes)
            {
                var message = $"{device.Name} dołączył do sieci.";
                _tray.ShowDeviceAlert(isNew ? "Nowe urządzenie w sieci" : "Urządzenie połączone", message);
                _logger.LogWarning(
                    "Urządzenie połączone{New}: {Name} MAC={Mac} IP={Ip} Połączenie={Connection}",
                    isNew ? " (nowe)" : "", device.Name, device.MacAddress, device.IpAddress, device.ConnectionType);
            }
        });
    }

    private void OnDevicesDisconnected(IReadOnlyList<NetworkDevice> devices)
    {
        System.Windows.Application.Current!.Dispatcher.Invoke(() =>
        {
            foreach (var device in devices)
            {
                var message = $"{device.Name} rozłączył się z siecią.";
                _tray.ShowDeviceAlert("Urządzenie rozłączone", message);
                _logger.LogWarning(
                    "Urządzenie rozłączone: {Name} MAC={Mac} Połączenie={Connection}",
                    device.Name, device.MacAddress, device.ConnectionType);
            }
        });
    }

    [RelayCommand(CanExecute = nameof(CanRetryNow))]
    private async Task RetryNowAsync()
    {
        IsRetrying = true;
        IsConnecting = true;
        ConnectionProgress = 0;
        StatusMessage = "Ponawianie połączenia...";
        try
        {
            await _polling.PollNowAsync();
        }
        finally
        {
            IsRetrying = false;
        }
    }

    private bool CanRetryNow() => !IsRetrying;

    [RelayCommand]
    private async Task RebootRouterAsync()
    {
        var confirmed = System.Windows.MessageBox.Show(
            "Na pewno zrestartować router? Internet i WiFi w domu będą chwilowo niedostępne.",
            "Uruchom ponownie router",
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Warning,
            System.Windows.MessageBoxResult.No) == System.Windows.MessageBoxResult.Yes;

        if (!confirmed)
            return;

        try
        {
            StatusMessage = "Wysyłanie żądania ponownego uruchomienia...";
            await _provider.RebootAsync();
            StatusMessage = "Router uruchamia się ponownie - połączenie wróci za chwilę.";
            _logger.LogWarning("Router został zrestartowany na żądanie użytkownika.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Nie udało się zrestartować routera.");
            System.Windows.MessageBox.Show($"Nie udało się zrestartować routera: {ex.Message}", "Router Monitor", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private async Task LoadInactiveDevicesAsync()
    {
        try
        {
            var all = await _provider.GetAllKnownDevicesAsync();
            var inactive = all.Where(d => d.IsConnected == false && !_isExcludedFromInactive(d)).ToList();

            InactiveDevices.Clear();
            foreach (var device in inactive.OrderBy(d => d.Name))
                InactiveDevices.Add(new ManagedDeviceRow(device, isSelected: true));

            ManageStatusMessage = inactive.Count == 0
                ? "Brak nieaktywnych urządzeń."
                : $"Znaleziono {inactive.Count} nieaktywnych urządzeń.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Nie udało się wczytać listy nieaktywnych urządzeń.");
            ManageStatusMessage = $"Błąd wczytywania: {ex.Message}";
        }
    }

    [RelayCommand]
    private void SelectAllInactive()
    {
        foreach (var row in InactiveDevices)
            row.IsSelected = true;
    }

    [RelayCommand]
    private void DeselectAllInactive()
    {
        foreach (var row in InactiveDevices)
            row.IsSelected = false;
    }

    [RelayCommand]
    private async Task DeleteSelectedInactiveAsync()
    {
        var selected = InactiveDevices.Where(r => r.IsSelected && r.Device.HostId is not null).ToList();
        if (selected.Count == 0)
        {
            ManageStatusMessage = "Nie zaznaczono żadnego urządzenia do usunięcia.";
            return;
        }

        var confirmed = System.Windows.MessageBox.Show(
            $"Usunąć {selected.Count} zaznaczonych nieaktywnych urządzeń z listy znanych urządzeń routera?",
            "Usuń urządzenia",
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Warning,
            System.Windows.MessageBoxResult.No) == System.Windows.MessageBoxResult.Yes;

        if (!confirmed)
            return;

        // Each delete makes the router re-render its slow device list (several seconds apiece),
        // so a bulk delete takes minutes - show live progress so the window doesn't look hung.
        var failures = 0;
        for (var i = 0; i < selected.Count; i++)
        {
            var row = selected[i];
            ManageStatusMessage = failures == 0
                ? $"Usuwanie {i + 1}/{selected.Count}: {row.Name}... (router odpowiada wolno, to może potrwać kilka minut)"
                : $"Usuwanie {i + 1}/{selected.Count}: {row.Name}... ({failures} nieudanych, patrz log)";
            try
            {
                await _provider.DeleteDeviceAsync(row.Device.HostId!.Value);
            }
            catch (Exception ex)
            {
                failures++;
                _logger.LogError(ex, "Nie udało się usunąć urządzenia {Name} (hostid={HostId}).", row.Name, row.Device.HostId);
            }
        }

        var summary = failures == 0
            ? $"Usunięto {selected.Count} urządzeń."
            : $"Usunięto {selected.Count - failures} z {selected.Count} - {failures} nie powiodło się (patrz log).";

        ManageStatusMessage = $"{summary} Odświeżanie listy...";
        await LoadInactiveDevicesAsync();

        // LoadInactiveDevicesAsync overwrites the status line with its own count - keep the
        // delete result visible unless the refresh itself failed (its error message wins then).
        if (!ManageStatusMessage.StartsWith("Błąd", StringComparison.Ordinal))
            ManageStatusMessage = $"{summary} {ManageStatusMessage}";
    }

    private void OnRateLimitsChanged()
    {
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(SyncRateLimitRows);
    }

    /// <summary>Updates rows in place (by MAC) so typed-in values and per-row busy states survive background refreshes.</summary>
    private void SyncRateLimitRows()
    {
        var entries = _rateLimits.GetEntries();
        var byMac = RateLimits.ToDictionary(r => r.Mac, StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (byMac.Remove(entry.Mac, out var row))
            {
                row.Update(entry);
                var current = RateLimits.IndexOf(row);
                if (current != i)
                    RateLimits.Move(current, i);
            }
            else
            {
                RateLimits.Insert(i, new RateLimitRow(entry));
            }
        }

        foreach (var stale in byMac.Values.Where(r => !r.IsBusy))
            RateLimits.Remove(stale);

        SyncPriority();
        ActiveLimitCount = RateLimits.Count(r => r.HasLimit || r.IsBlocked) + (HasPriority ? 1 : 0);

        if (_rateLimits.IsLoaded && !RateLimitStatus.StartsWith("Błąd", StringComparison.Ordinal))
        {
            var count = RateLimits.Count(r => r.HasLimit);
            RateLimitStatus = count == 0 ? "Żadne urządzenie nie ma limitu." : $"Limity ustawione dla {count} urządzeń.";
        }
    }

    [RelayCommand]
    private async Task RefreshRateLimitsAsync()
    {
        RateLimitStatus = "Wczytywanie limitów z routera...";
        try
        {
            await _rateLimits.RefreshAsync();
            RateLimitStatus = "";
            SyncRateLimitRows();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Nie udało się wczytać limitów prędkości.");
            RateLimitStatus = $"Błąd wczytywania limitów: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task SaveRateLimitAsync(RateLimitRow? row)
    {
        if (row is null || row.IsBusy)
            return;

        if (!RateLimitRow.TryParseMbps(row.DownloadText, out var down, out var error)
            || !RateLimitRow.TryParseMbps(row.UploadText, out var up, out error))
        {
            row.Message = error!;
            return;
        }

        await ChangeRateLimitAsync(row, down, up, down is null && up is null ? "Usuwanie limitu..." : "Zapisywanie w routerze...");
    }

    [RelayCommand]
    private async Task RemoveRateLimitAsync(RateLimitRow? row)
    {
        if (row is null || row.IsBusy)
            return;
        await ChangeRateLimitAsync(row, null, null, "Usuwanie limitu...");
    }

    private async Task ChangeRateLimitAsync(RateLimitRow row, int? down, int? up, string busyText)
    {
        row.IsBusy = true;
        row.Message = busyText + " (router odpowiada wolno, to trwa 1–2 minuty)";
        try
        {
            await _rateLimits.SetAsync(row.Mac, down, up);
            row.ResetEdits();
            row.Message = down is null && up is null ? "Limit usunięty." : "Zapisano.";
            _logger.LogWarning("Limit prędkości dla {Name} ({Mac}): pobieranie {Down} kbps, wysyłanie {Up} kbps.",
                row.Name, row.Mac, down?.ToString() ?? "brak", up?.ToString() ?? "brak");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Nie udało się zmienić limitu prędkości dla {Name} ({Mac}).", row.Name, row.Mac);
            row.Message = $"Błąd: {ex.Message}";
        }
        finally
        {
            row.IsBusy = false;
            SyncRateLimitRows();
        }
    }

    /// <summary>Blocks or unblocks the row's device after asking - blocking cuts its internet off right away.</summary>
    [RelayCommand]
    private async Task ToggleBlockAsync(RateLimitRow? row)
    {
        if (row is null || row.IsBusy)
            return;

        var block = !row.IsBlocked;
        var question = block
            ? $"Zablokować internet dla urządzenia „{row.Name}”?\n\nUrządzenie zostanie w sieci domowej, ale straci dostęp do internetu, dopóki go nie odblokujesz. Blokada działa w routerze, także przy wyłączonym komputerze."
            : $"Odblokować internet dla urządzenia „{row.Name}”?";
        var confirmed = System.Windows.MessageBox.Show(question, block ? "Zablokuj internet" : "Odblokuj internet",
            MessageBoxButton.YesNo, block ? MessageBoxImage.Warning : MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
        if (!confirmed)
            return;

        row.IsBusy = true;
        row.Message = (block ? "Blokowanie..." : "Odblokowywanie...") + " (router odpowiada wolno, to może potrwać kilka minut)";
        try
        {
            await _rateLimits.SetBlockedAsync(row.Mac, block);
            row.Message = block ? "Internet zablokowany." : "Internet odblokowany.";
            _logger.LogWarning("{Action} internet dla {Name} ({Mac}).", block ? "Zablokowano" : "Odblokowano", row.Name, row.Mac);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Nie udało się zmienić blokady dla {Name} ({Mac}).", row.Name, row.Mac);
            row.Message = $"Błąd: {ex.Message}";
        }
        finally
        {
            row.IsBusy = false;
            SyncRateLimitRows();
        }
    }

    // ---- Wi-Fi on/off (Zarządzanie) ----

    public ObservableCollection<WifiRadioRow> WifiRadios { get; } = [];
    [ObservableProperty] private string wifiStatusMessage = "Wczytywanie stanu Wi-Fi...";

    [RelayCommand]
    private async Task LoadWifiRadiosAsync()
    {
        try
        {
            var radios = await _provider.GetWifiRadiosAsync();
            WifiRadios.Clear();
            foreach (var radio in radios)
                WifiRadios.Add(new WifiRadioRow(radio));
            WifiStatusMessage = radios.Count == 0 ? "Router nie pokazał żadnej sieci Wi-Fi." : "";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Nie udało się wczytać stanu Wi-Fi.");
            WifiStatusMessage = $"Błąd wczytywania: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ToggleWifiAsync(WifiRadioRow? row)
    {
        if (row is null || row.IsBusy)
            return;

        var enable = !row.Enabled;
        var question = enable
            ? $"Włączyć sieć Wi-Fi {row.Band} ({row.Ssid})?"
            : $"Wyłączyć sieć Wi-Fi {row.Band} ({row.Ssid})?\n\nWszystkie urządzenia połączone z tą siecią stracą połączenie. Jeśli ten komputer albo telefon jest na tej sieci, włączysz ją z powrotem tylko z urządzenia podłączonego inaczej (kabel albo druga sieć Wi-Fi).";
        var confirmed = System.Windows.MessageBox.Show(question, enable ? "Włącz Wi-Fi" : "Wyłącz Wi-Fi",
            MessageBoxButton.YesNo, enable ? MessageBoxImage.Question : MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        if (!confirmed)
            return;

        row.IsBusy = true;
        row.Message = enable ? "Włączanie..." : "Wyłączanie...";
        try
        {
            await _provider.SetWifiRadioEnabledAsync(row.Id, enable);
            _logger.LogWarning("{Action} Wi-Fi {Band} na żądanie użytkownika.", enable ? "Włączono" : "Wyłączono", row.Band);
            row.Enabled = enable;
            row.Message = enable ? "Wi-Fi włączone." : "Wi-Fi wyłączone.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Nie udało się zmienić stanu Wi-Fi {Band}.", row.Band);
            row.Message = $"Błąd: {ex.Message}";
        }
        finally
        {
            row.IsBusy = false;
        }
    }

    // ---- Priority device ("gra w chmurze") ----

    /// <summary>Starting values for "all other devices together": leave ~23 of 38 Mb/s and ~3 of 6 Mb/s for the console.</summary>
    public const string DefaultPriorityDownMbps = "15";
    public const string DefaultPriorityUpMbps = "3";

    [ObservableProperty] private bool hasPriority;
    [ObservableProperty] private string priorityTitle = "Brak – żadne urządzenie nie ma priorytetu.";
    [ObservableProperty] private string priorityDownText = DefaultPriorityDownMbps;
    [ObservableProperty] private string priorityUpText = DefaultPriorityUpMbps;
    [ObservableProperty] private bool isPriorityBusy;
    [ObservableProperty] private string priorityMessage = "";
    private bool _priorityEdited;
    private bool _priorityUpdating;

    partial void OnPriorityDownTextChanged(string value) { if (!_priorityUpdating) _priorityEdited = true; }
    partial void OnPriorityUpTextChanged(string value) { if (!_priorityUpdating) _priorityEdited = true; }

    private void SyncPriority()
    {
        var priority = _rateLimits.GetPriority();
        HasPriority = priority is not null;
        PriorityTitle = priority is null
            ? "Brak – żadne urządzenie nie ma priorytetu."
            : $"★ {priority.Name}{(priority.IsOnline ? "" : " (poza siecią)")} – pozostałe urządzenia razem max ↓ {RateLimitRow.FormatMbps(priority.OthersDownloadKbps) ?? "?"} · ↑ {RateLimitRow.FormatMbps(priority.OthersUploadKbps) ?? "?"}";

        if (priority is null || _priorityEdited)
            return;
        _priorityUpdating = true;
        PriorityDownText = RateLimitRow.FormatMbps(priority.OthersDownloadKbps, withUnit: false) ?? DefaultPriorityDownMbps;
        PriorityUpText = RateLimitRow.FormatMbps(priority.OthersUploadKbps, withUnit: false) ?? DefaultPriorityUpMbps;
        _priorityUpdating = false;
    }

    /// <summary>Gives the row's device priority (or, with no row, re-saves the current priority device with the typed rates).</summary>
    [RelayCommand]
    private async Task GivePriorityAsync(RateLimitRow? row)
    {
        if (IsPriorityBusy)
            return;

        var mac = row?.Mac ?? _rateLimits.GetPriority()?.Mac;
        if (mac is null)
            return;

        if (!RateLimitRow.TryParseMbps(PriorityDownText, out var down, out var error)
            || !RateLimitRow.TryParseMbps(PriorityUpText, out var up, out error))
        {
            PriorityMessage = error!;
            return;
        }
        if (down is null || up is null)
        {
            PriorityMessage = "Podaj obie prędkości dla pozostałych urządzeń (np. 15 i 3 Mb/s).";
            return;
        }

        await ChangePriorityAsync(() => _rateLimits.SetPriorityAsync(mac, down.Value, up.Value), "Zapisywanie priorytetu w routerze...", "Priorytet zapisany.");
    }

    [RelayCommand]
    private async Task RemovePriorityAsync()
    {
        if (IsPriorityBusy || !HasPriority)
            return;
        await ChangePriorityAsync(() => _rateLimits.RemovePriorityAsync(),"Wyłączanie priorytetu...", "Priorytet wyłączony.");
    }

    private async Task ChangePriorityAsync(Func<Task> change, string busyText, string doneText)
    {
        IsPriorityBusy = true;
        PriorityMessage = busyText + " (router odpowiada wolno, to trwa 2–3 minuty)";
        try
        {
            await change();
            _priorityEdited = false;
            PriorityMessage = doneText;
            _logger.LogWarning("{Text} Pozostałe urządzenia: ↓ {Down} Mb/s, ↑ {Up} Mb/s.", doneText, PriorityDownText, PriorityUpText);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Nie udało się zmienić priorytetu urządzenia.");
            PriorityMessage = $"Błąd: {ex.Message}";
        }
        finally
        {
            IsPriorityBusy = false;
            SyncRateLimitRows();
        }
    }

    public void SetWebAccess(string? url, string? pin, string status)
    {
        WebAccessUrl = url ?? "–";
        WebAccessPin = pin ?? "–";
        WebAccessStatus = status;
    }

    public void Dispose()
    {
        _polling.DataUpdated -= OnDataUpdated;
        _polling.PollFailed -= OnPollFailed;
        _polling.DevicesConnected -= OnDevicesConnected;
        _polling.DevicesDisconnected -= OnDevicesDisconnected;
        _polling.ConnectionProgressChanged -= OnConnectionProgressChanged;
        _rateLimits.Changed -= OnRateLimitsChanged;
        _usage.Updated -= OnUsageUpdated;
    }
}
