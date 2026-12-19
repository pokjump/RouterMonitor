using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Threading;
using Button = System.Windows.Controls.Button;
using Clipboard = System.Windows.Clipboard;
using MessageBox = System.Windows.MessageBox;
using RouterMonitor.Core.Models;
using RouterMonitor.Wpf.Services;
using RouterMonitor.Wpf.ViewModels;

namespace RouterMonitor.Wpf.Views;

public partial class MainWindow : Window
{
    /// <summary>Set right before Application.Current.Shutdown() so the close handler lets it through instead of hiding to tray.</summary>
    public bool AllowClose { get; set; }

    private MainViewModel? _vm;
    private ListCollectionView? _devicesView;
    private UniformGrid? _wifiPanel;

    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        SourceInitialized += (_, _) => ApplyDarkTitleBar(this);
        DetailArea.SizeChanged += (_, _) => UpdateAdaptiveColumns();
        // Per-device speeds are only measured while someone looks at them.
        IsVisibleChanged += (_, _) => UpdateUsageDemand();
        StateChanged += (_, _) => UpdateUsageDemand();
    }

    private void UpdateUsageDemand() => _vm?.SetWindowVisible(IsVisible && WindowState != WindowState.Minimized);

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (AllowClose)
            return;

        e.Cancel = true;
        Hide();
    }

    // ---- Device list with live filter ----

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm is not null)
            _vm.Devices.CollectionChanged -= OnDevicesChanged;

        _vm = DataContext as MainViewModel;
        if (_vm is null)
        {
            DevicesList.ItemsSource = null;
            _devicesView = null;
            return;
        }

        _devicesView = new ListCollectionView(_vm.Devices) { Filter = MatchesSearch };
        DevicesList.ItemsSource = _devicesView;
        _vm.Devices.CollectionChanged += OnDevicesChanged;
        UpdateDevicesEmptyState();
        UpdateUsageDemand();
    }

    private void OnDevicesChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateDevicesEmptyState();

    private bool MatchesSearch(object item)
    {
        var q = DeviceSearchBox.Text.Trim();
        if (q.Length == 0 || item is not DeviceRow d)
            return true;

        return Contains(d.Name) || Contains(d.IpAddress) || Contains(d.MacAddress) || Contains(d.ConnectionType);

        bool Contains(string? value) => value?.Contains(q, StringComparison.OrdinalIgnoreCase) == true;
    }

    private void OnDeviceSearchChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = DeviceSearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _devicesView?.Refresh();
        UpdateDevicesEmptyState();
    }

    private void UpdateDevicesEmptyState()
    {
        // CollectionChanged fires before the view has seen the change, so evaluate after it settles.
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            var noData = _vm is null || _vm.Devices.Count == 0;
            var empty = noData || _devicesView?.IsEmpty != false;
            DevicesEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            DevicesEmptyIcon.Text = noData ? "" : "";
            DevicesEmptyTitle.Text = noData ? "Brak danych" : "Brak wyników";
            DevicesEmptyText.Text = noData ? "Oczekiwanie na pierwszą odpowiedź routera." : "Żadne urządzenie nie pasuje do filtra.";
        });
    }

    // ---- Adaptive card grids (like SwiftUI's adaptive LazyVGrid) ----

    private void OnWifiPanelLoaded(object sender, RoutedEventArgs e)
    {
        _wifiPanel = (UniformGrid)sender;
        UpdateAdaptiveColumns();
    }

    private void UpdateAdaptiveColumns()
    {
        var width = DetailArea.ActualWidth - 48;
        if (width <= 0)
            return;
        MetricsGrid.Columns = Math.Clamp((int)(width / 210), 1, 4);
        if (_wifiPanel is not null)
            _wifiPanel.Columns = Math.Clamp((int)(width / 250), 1, Math.Max(1, _vm?.WifiBands.Count ?? 2));
    }

    // ---- Toolbar / management actions ----

    private void OnOpenSettings(object sender, RoutedEventArgs e)
    {
        var settings = ((App)System.Windows.Application.Current).Settings;
        var window = new SettingsWindow(settings, _vm?.Devices.ToList() ?? []) { Owner = this };
        window.ShowDialog();
    }

    private void OnOpenDataFolder(object sender, RoutedEventArgs e) => OpenShell(AppSettings.AppDataDirectory);

    private void OnOpenLogs(object sender, RoutedEventArgs e)
    {
        var logs = Path.Combine(AppSettings.AppDataDirectory, "logs");
        OpenShell(Directory.Exists(logs) ? logs : AppSettings.AppDataDirectory);
    }

    private void OnOpenWebAccess(object sender, RoutedEventArgs e)
    {
        var url = FirstWebUrl();
        if (url is not null)
            OpenShell(url);
    }

    private void OnCopyUrl(object sender, RoutedEventArgs e)
    {
        if (FirstWebUrl() is { } url)
            CopyWithFeedback(url, CopyUrlButton);
    }

    private void OnCopyPin(object sender, RoutedEventArgs e)
    {
        if (_vm is { WebAccessPin: not "–" } vm)
            CopyWithFeedback(vm.WebAccessPin, CopyPinButton);
    }

    /// <summary>The address field can list several LAN addresses separated by spaces; the first real http URL is the one to open/copy.</summary>
    private string? FirstWebUrl()
    {
        var text = _vm?.WebAccessUrl;
        if (string.IsNullOrWhiteSpace(text) || text == "–")
            return null;
        return text.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(u => Uri.TryCreate(u, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && !u.Contains('<'));
    }

    private static void CopyWithFeedback(string value, Button button)
    {
        try
        {
            Clipboard.SetText(value);
        }
        catch (ExternalException)
        {
            return; // clipboard busy - ignore, the user can click again
        }

        if (button.Content is not TextBlock glyph)
            return;
        glyph.Text = "";
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        timer.Tick += (_, _) =>
        {
            glyph.Text = "";
            timer.Stop();
        };
        timer.Start();
    }

    private static void OpenShell(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Nie udało się otworzyć „{target}”: {ex.Message}", "Router Monitor", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ---- Window chrome: dark title bar that blends with the sidebar (Windows 11) ----

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaCaptionColor = 35;

    internal static void ApplyDarkTitleBar(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        var on = 1;
        DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref on, sizeof(int));
        var caption = 0x00231D1C; // COLORREF (0x00BBGGRR) of the sidebar color #1C1D23
        DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref caption, sizeof(int));
    }
}
