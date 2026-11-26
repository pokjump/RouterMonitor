using CommunityToolkit.Mvvm.ComponentModel;
using RouterMonitor.Core.Models;

namespace RouterMonitor.Wpf.ViewModels;

/// <summary>One Wi-Fi network (2.4 / 5 GHz) in the "Zarządzanie" tab, with its on/off switch.</summary>
public partial class WifiRadioRow(WifiRadio radio) : ObservableObject
{
    public int Id { get; } = radio.Id;
    public string Band { get; } = radio.Band;
    public string Ssid { get; } = radio.Ssid ?? "–";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText), nameof(ToggleText))]
    private bool enabled = radio.Enabled;

    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private string message = "";

    public string StateText => Enabled ? "Włączona" : "Wyłączona";
    public string ToggleText => Enabled ? "Wyłącz" : "Włącz";
}
