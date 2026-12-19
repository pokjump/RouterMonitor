using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using RouterMonitor.Wpf.Services;
using RouterMonitor.Wpf.ViewModels;
using Button = System.Windows.Controls.Button;
using Control = System.Windows.Controls.Control;
using MessageBox = System.Windows.MessageBox;

namespace RouterMonitor.Wpf.Views;

/// <summary>
/// Edits settings.json inside the app. Saving writes the file and asks the app to apply it live
/// (see <see cref="App.ApplySettingsAsync"/>). Fields this window does not show are kept as they are.
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly AppSettings _original;
    private readonly ObservableCollection<ExclusionRow> _exclusions = [];
    private bool _passwordVisible;

    public SettingsWindow(AppSettings settings, IEnumerable<DeviceRow> currentDevices)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => MainWindow.ApplyDarkTitleBar(this);
        _original = settings;

        BaseAddressBox.Text = settings.BaseAddress;
        PollIntervalBox.Text = settings.PollIntervalSeconds.ToString(CultureInfo.InvariantCulture);
        UsernameBox.Text = settings.Username;
        PasswordBox.Password = settings.Password;

        WebEnabledBox.IsChecked = settings.WebServerEnabled;
        WebPortBox.Text = settings.WebServerPort.ToString(CultureInfo.InvariantCulture);
        WebPinBox.Text = settings.WebPin ?? "";

        var auto = settings.AutoPriority ?? new AutoPriorityRule { Enabled = false };
        AutoEnabledBox.IsChecked = settings.AutoPriority is not null && auto.Enabled;
        AutoNameBox.Text = auto.DeviceName;
        AutoIpBox.Text = auto.IpAddress;
        AutoDownBox.Text = FormatMbps(auto.OthersDownloadKbps);
        AutoUpBox.Text = FormatMbps(auto.OthersUploadKbps);
        AutoGraceBox.Text = auto.OfflineGraceSeconds.ToString(CultureInfo.InvariantCulture);

        foreach (var e in settings.InactiveExclusions.Where(e => e is not null))
            _exclusions.Add(ExclusionRow.From(e));
        ExclusionsList.ItemsSource = _exclusions;
        _exclusions.CollectionChanged += (_, _) => UpdateExclusionsEmpty();
        UpdateExclusionsEmpty();

        var devices = currentDevices
            .Where(d => !string.IsNullOrWhiteSpace(d.IpAddress))
            .OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        DevicePickerList.ItemsSource = devices;
        DevicePickerEmpty.Visibility = devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateExclusionsEmpty() =>
        ExclusionsEmpty.Visibility = _exclusions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    // ---- Field helpers ----

    private static string FormatMbps(int kbps) =>
        (kbps / 1000.0).ToString("0.###", CultureInfo.CurrentCulture);

    private static bool TryParseMbps(string text, out int kbps)
    {
        kbps = 0;
        var normalized = text.Trim().Replace(',', '.');
        if (!double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out var mbps) || mbps <= 0 || mbps > 10_000)
            return false;
        kbps = (int)Math.Round(mbps * 1000);
        return kbps > 0;
    }

    private string CurrentPassword => _passwordVisible ? PasswordPlainBox.Text : PasswordBox.Password;

    private void OnTogglePassword(object sender, RoutedEventArgs e)
    {
        if (_passwordVisible)
            PasswordBox.Password = PasswordPlainBox.Text;
        else
            PasswordPlainBox.Text = PasswordBox.Password;

        _passwordVisible = !_passwordVisible;
        PasswordPlainBox.Visibility = _passwordVisible ? Visibility.Visible : Visibility.Collapsed;
        PasswordBox.Visibility = _passwordVisible ? Visibility.Collapsed : Visibility.Visible;
        if (ShowPasswordButton.Content is TextBlock glyph)
            glyph.Text = _passwordVisible ? "\uED1A" : "\uE7B3";
    }

    private void OnNewPin(object sender, RoutedEventArgs e) => WebPinBox.Text = AppSettings.GeneratePin();

    private void OnPickDevice(object sender, RoutedEventArgs e) => DevicePicker.IsOpen = true;

    private void OnDevicePicked(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not DeviceRow device)
            return;
        AutoNameBox.Text = device.Name;
        AutoIpBox.Text = device.IpAddress ?? "";
        AutoEnabledBox.IsChecked = true;
        DevicePicker.IsOpen = false;
    }

    private void OnAddExclusion(object sender, RoutedEventArgs e) => _exclusions.Add(new ExclusionRow());

    private void OnRemoveExclusion(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is ExclusionRow row)
            _exclusions.Remove(row);
    }

    private void OnOpenJson(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(AppSettings.SettingsPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Nie udało się otworzyć pliku: {ex.Message}", "Ustawienia", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();

    // ---- Save ----

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        var settings = BuildSettings(out var error, out var focus);
        if (settings is null)
        {
            ShowStatus(error!, isError: true);
            focus?.Focus();
            return;
        }

        SaveButton.IsEnabled = false;
        ShowStatus("Zapisywanie i ponowne łączenie z routerem...", isError: false);
        try
        {
            await ((App)System.Windows.Application.Current).ApplySettingsAsync(settings);
            Close();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowStatus($"Nie udało się zapisać pliku ustawień: {ex.Message}", isError: true);
            SaveButton.IsEnabled = true;
        }
    }

    private void ShowStatus(string text, bool isError)
    {
        StatusText.Text = text;
        StatusText.Foreground = (System.Windows.Media.Brush)FindResource(isError ? "Brush.Danger" : "Brush.TextSecondary");
    }

    /// <summary>Reads and validates the form; null (with a Polish message and the field to focus) if something is wrong.</summary>
    private AppSettings? BuildSettings(out string? error, out Control? focus)
    {
        error = null;
        focus = null;

        var address = BaseAddressBox.Text.Trim();
        if (!address.Contains("://"))
            address = "http://" + address;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || string.IsNullOrEmpty(uri.Host))
            return Fail("Adres routera jest nieprawidłowy, np. http://192.168.1.1", BaseAddressBox, out error, out focus);
        address = address.TrimEnd('/');

        if (!int.TryParse(PollIntervalBox.Text.Trim(), out var poll) || poll < 5 || poll > 3600)
            return Fail("Odświeżanie: podaj liczbę sekund od 5 do 3600.", PollIntervalBox, out error, out focus);

        var username = UsernameBox.Text.Trim();
        if (username.Length == 0)
            return Fail("Podaj nazwę użytkownika routera.", UsernameBox, out error, out focus);

        var webEnabled = WebEnabledBox.IsChecked == true;
        if (!int.TryParse(WebPortBox.Text.Trim(), out var port) || port < 1 || port > 65535)
            return Fail("Port musi być liczbą od 1 do 65535.", WebPortBox, out error, out focus);
        var pin = WebPinBox.Text.Trim();
        if (pin.Length is < 4 or > 10 || !pin.All(char.IsAsciiDigit))
            return Fail("PIN musi mieć od 4 do 10 cyfr.", WebPinBox, out error, out focus);

        AutoPriorityRule? auto = _original.AutoPriority;
        var autoEnabled = AutoEnabledBox.IsChecked == true;
        var autoName = AutoNameBox.Text.Trim();
        var autoIp = AutoIpBox.Text.Trim();
        var anyAutoField = autoEnabled || autoName.Length > 0 || autoIp.Length > 0;
        if (anyAutoField)
        {
            if (autoEnabled && autoName.Length == 0)
                return Fail("Automatyczny priorytet: podaj nazwę urządzenia (albo wybierz je z sieci).", AutoNameBox, out error, out focus);
            if (autoEnabled && !IsIPv4(autoIp))
                return Fail("Automatyczny priorytet: podaj poprawny adres IP, np. 192.168.1.20.", AutoIpBox, out error, out focus);
            if (!TryParseMbps(AutoDownBox.Text, out var down))
                return Fail("Automatyczny priorytet: limit pobierania musi być liczbą Mb/s większą od 0.", AutoDownBox, out error, out focus);
            if (!TryParseMbps(AutoUpBox.Text, out var up))
                return Fail("Automatyczny priorytet: limit wysyłania musi być liczbą Mb/s większą od 0.", AutoUpBox, out error, out focus);
            if (!int.TryParse(AutoGraceBox.Text.Trim(), out var grace) || grace < 0 || grace > 3600)
                return Fail("Automatyczny priorytet: czas po rozłączeniu to od 0 do 3600 sekund.", AutoGraceBox, out error, out focus);

            auto = (auto ?? new AutoPriorityRule()) with
            {
                Enabled = autoEnabled,
                DeviceName = autoName,
                IpAddress = autoIp,
                OthersDownloadKbps = down,
                OthersUploadKbps = up,
                OfflineGraceSeconds = grace,
            };
        }
        else if (auto is not null)
        {
            auto = auto with { Enabled = false };
        }

        var exclusions = _exclusions
            .Select(r => r.ToExclusion())
            .Where(x => x is not null)
            .Select(x => x!)
            .ToList();

        return _original with
        {
            BaseAddress = address,
            PollIntervalSeconds = poll,
            Username = username,
            Password = CurrentPassword,
            WebServerEnabled = webEnabled,
            WebServerPort = port,
            WebPin = pin,
            AutoPriority = auto,
            InactiveExclusions = exclusions,
        };
    }

    private static AppSettings? Fail(string message, Control field, out string? error, out Control? focus)
    {
        error = message;
        focus = field;
        return null;
    }

    private static bool IsIPv4(string text) =>
        IPAddress.TryParse(text, out var ip)
        && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
        && text.Count(c => c == '.') == 3;

    /// <summary>Editable copy of one <see cref="InactiveExclusion"/>.</summary>
    public sealed partial class ExclusionRow : ObservableObject
    {
        [ObservableProperty] private string note = "";
        [ObservableProperty] private string name = "";
        [ObservableProperty] private string macAddress = "";
        [ObservableProperty] private string ipAddress = "";
        [ObservableProperty] private string connection = "";

        public static ExclusionRow From(InactiveExclusion e) => new()
        {
            Note = e.Note ?? "",
            Name = e.Name ?? "",
            MacAddress = e.MacAddress ?? "",
            IpAddress = e.IpAddress ?? "",
            Connection = e.Connection ?? "",
        };

        /// <summary>Null when nothing that matches is filled in (such an entry would match nothing anyway).</summary>
        public InactiveExclusion? ToExclusion()
        {
            static string? Clean(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
            var result = new InactiveExclusion
            {
                Note = Clean(Note),
                Name = Clean(Name),
                MacAddress = Clean(MacAddress),
                IpAddress = Clean(IpAddress),
                Connection = Clean(Connection),
            };
            return result.Name is null && result.MacAddress is null && result.IpAddress is null && result.Connection is null
                ? null
                : result;
        }
    }
}
