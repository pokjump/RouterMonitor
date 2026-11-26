using System.Text.RegularExpressions;
using RouterMonitor.Core.Models;

namespace RouterMonitor.Wpf.Services;

/// <summary>
/// Guesses what kind of device a router entry is, so the device list can show a fitting icon.
/// The router only knows the hostname, MAC and connection, so this works in three passes:
/// 1) an explicit device type in the name ("Watch", "TV", "Pad", "Buds", ...) wins,
/// 2) then brand/model names ("Redmi-Note-9-Pro", "Galaxy-A53", "SamsungTV", "HPE88055"),
///    where brands that make several kinds of devices (Samsung, Xiaomi, Huawei, Apple) are split
///    by sub-brand and model code, and a bare brand falls back on the connection
///    (a wired "Samsung" is a TV, a Wi-Fi one a phone),
/// 3) otherwise just the connection: cable or Wi-Fi.
/// </summary>
public static partial class DeviceIcons
{
    // Segoe Fluent Icons / Segoe MDL2 Assets glyphs
    public const string Phone = "";
    public const string Tablet = "";
    public const string Laptop = "";
    public const string Desktop = "";
    public const string Tv = "";
    public const string MediaBox = "";
    public const string Console = "";
    public const string Watch = "";
    public const string Headphones = "";
    public const string Speaker = "";
    public const string Printer = "";
    public const string Camera = "";
    public const string Bulb = "";
    public const string SmartHome = "";
    public const string Ethernet = "";
    public const string Wifi = "";

    public static string GlyphFor(NetworkDevice device) => GlyphFor(device.Name, device.MacAddress, device.ConnectionType);

    public static string GlyphFor(string? name, string? mac, string? connectionType)
    {
        var wired = IsWired(connectionType);
        var n = Normalize(name);
        var tokens = Tokens(name);

        return ByDeviceType(n, tokens)
               ?? ByBrand(n, tokens, wired)
               ?? ByMac(mac)
               ?? (wired ? Ethernet : Wifi);
    }

    private static bool IsWired(string? connectionType)
    {
        var c = (connectionType ?? "").ToLowerInvariant();
        return c.Contains("eth") || c.Contains("lan") || c.Contains("kab") || c.Contains("wired");
    }

    /// <summary>Pass 1: the name says what the device is, whatever the brand.</summary>
    private static string? ByDeviceType(string n, HashSet<string> t)
    {
        if (Has(n, "watch", "zegarek", "miband", "mi-band", "smartband", "amazfit", "fitbit", "garmin", "fenix", "forerunner", "gear-s", "gt2", "gt3", "gt4")
            || t.Contains("band"))
            return Watch;
        if (Has(n, "airpods", "buds", "headphone", "headset", "sluchawki", "słuchawki", "wh-1000", "wf-1000", "beats"))
            return Headphones;
        if (Has(n, "ipad", "matepad", "mediapad", "galaxy-tab", "galaxytab", "redmipad", "redmi-pad", "xiaomipad", "xiaomi-pad", "mi-pad", "mipad", "lenovo-tab", "tablet", "kindle", "fire-hd")
            || t.Contains("tab") || t.Contains("pad"))
            return Tablet;
        if (Has(n, "xbox", "playstation", "nintendo", "switch-", "steamdeck", "steam-deck") || n.StartsWith("ps4") || n.StartsWith("ps5") || t.Contains("ps4") || t.Contains("ps5"))
            return Console;
        if (Has(n, "dekoder", "decoder", "settop", "set-top", "chromecast", "firetv", "fire-tv", "appletv", "apple-tv", "mibox", "mi-box", "shield", "roku", "androidtv", "android-tv", "tvbox", "tv-box", "nc+", "ncplus", "canal", "polsat", "netia-player")
            || t.Contains("box") || t.Contains("stb"))
            return MediaBox;
        if (Has(n, "television", "telewizor", "bravia", "webos", "lgwebos", "tizen", "philips-tv", "hisense", "tcl", "vidaa", "qled", "oled")
            || t.Contains("tv") || n.EndsWith("tv"))
            return Tv;
        if (Has(n, "printer", "drukarka", "deskjet", "laserjet", "officejet", "epson", "canon", "brother", "kyocera", "xerox") || HpPrinterName().IsMatch(n))
            return Printer;
        if (Has(n, "homepod", "echo", "alexa", "sonos", "nest-audio", "nest-mini", "google-home", "googlehome", "speaker", "glosnik", "głośnik", "jbl", "bose", "marshall"))
            return Speaker;
        if (Has(n, "camera", "kamera", "ipcam", "ip-cam", "cam-", "ezviz", "hikvision", "dahua", "reolink", "tapo-c", "imou", "doorbell", "dzwonek", "blink", "arlo", "wyze") || t.Contains("cam"))
            return Camera;
        if (Has(n, "bulb", "lamp", "light", "zarowka", "żarówka", "yeelight", "lifx", "nanoleaf", "govee")
            || t.Contains("hue") || t.Contains("wiz") || t.Contains("led"))
            return Bulb;
        if (Has(n, "shelly", "sonoff", "tuya", "smartlife", "esp-", "esp32", "esp8266", "espressif", "tasmota", "tapo", "meross", "broadlink", "roborock", "roomba", "dreame", "deebot", "vacuum", "odkurzacz", "xiaomi-vacuum", "rockrobo", "plug", "gniazdko", "thermostat", "netatmo", "homey", "home-assistant", "homeassistant", "zigbee", "bridge"))
            return SmartHome;
        if (Has(n, "macbook", "laptop", "notebook", "thinkpad", "ideapad", "zenbook", "vivobook", "matebook", "galaxy-book", "galaxybook", "surface", "chromebook", "xps", "elitebook", "probook", "inspiron", "latitude", "pavilion", "aspire", "legion", "rog-", "tuf-", "yoga")
            || t.Contains("omen"))
            return Laptop;
        if (Has(n, "imac", "mac-mini", "macmini", "mac-studio", "macstudio", "mac-pro", "desktop", "komputer", "computer", "workstation", "-pc", "pc-", "server", "serwer", "synology", "qnap", "raspberry", "ubuntu", "debian", "kali", "linux", "fedora")
            || t.Contains("pc") || t.Contains("nas") || t.Contains("arch"))
            return Desktop;
        if (t.Contains("mac") || n == "mac")
            return Laptop; // macOS names itself just "Mac" when the hostname is hidden; most of those are MacBooks
        if (Has(n, "iphone", "android", "smartphone", "telefon", "phone"))
            return Phone;
        return null;
    }

    /// <summary>Pass 2: brand or model line. Brands that only make phones map straight to a phone.</summary>
    private static string? ByBrand(string n, HashSet<string> t, bool wired)
    {
        // Samsung model codes: SM-T/SM-X/SM-P tablets, SM-R watches/buds, SM-A/S/G/N/M/F/E phones.
        var sm = SamsungModel().Match(n);
        if (sm.Success)
        {
            return sm.Groups[1].Value switch
            {
                "t" or "x" or "p" => Tablet,
                "r" => Watch,
                _ => Phone,
            };
        }

        // Samsung TV model codes (UE55..., QE65..., GQ55...)
        if (SamsungTvModel().IsMatch(n))
            return Tv;

        if (Has(n, "galaxy"))
            return Phone;
        if (Has(n, "samsung"))
            return wired ? Tv : Phone; // a bare "Samsung": phones are on Wi-Fi, TVs are usually wired

        if (Has(n, "redmi", "xiaomi", "poco", "blackshark") || t.Contains("mi") || t.Any(w => MiModel().IsMatch(w)))
            return wired ? Ethernet : Phone;
        if (Has(n, "huawei", "honor") || t.Contains("nova") || t.Any(w => w.StartsWith("mate", StringComparison.Ordinal) || HuaweiP().IsMatch(w)))
            return wired ? Ethernet : Phone;

        if (Has(n, "pixel", "oneplus", "oppo", "realme", "vivo", "iqoo", "motorola", "moto-", "moto_", "nokia", "hmd", "xperia", "sony-", "asus-zenfone", "zenfone", "rog-phone", "nothing", "cmf", "fairphone", "zte", "nubia", "tecno", "infinix", "ulefone", "doogee", "oukitel", "blackview", "cat-s", "lg-", "htc", "meizu", "alcatel", "tcl-", "myphone", "hammer", "kruger", "maxcom", "iphone"))
            return Phone;

        if (n.StartsWith("apple") || Has(n, "-iphone"))
            return wired ? Ethernet : Phone;

        return null;
    }

    /// <summary>Pass 3: a handful of unambiguous MAC prefixes (only for factory MACs; randomized Wi-Fi MACs fall through).</summary>
    private static string? ByMac(string? mac)
    {
        if (string.IsNullOrEmpty(mac))
            return null;
        var oui = mac.Replace("-", ":").ToLowerInvariant();
        if (oui.Length < 8)
            return null;
        oui = oui[..8];

        return oui switch
        {
            "00:15:5d" => Desktop, // Hyper-V virtual machine
            "08:00:27" => Desktop, // VirtualBox
            "00:0c:29" or "00:50:56" => Desktop, // VMware
            "b8:27:eb" or "dc:a6:32" or "e4:5f:01" or "d8:3a:dd" or "2c:cf:67" => Desktop, // Raspberry Pi
            _ => null,
        };
    }

    private static bool Has(string n, params string[] needles)
    {
        foreach (var needle in needles)
        {
            if (n.Contains(needle, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static string Normalize(string? name) => (name ?? "").Trim().ToLowerInvariant().Replace('_', '-').Replace(' ', '-');

    /// <summary>Splits "SamsungTV", "Galaxy-Tab-S8" or "LAPTOP-PD7ATCM0" into lower-case words.</summary>
    private static HashSet<string> Tokens(string? name)
    {
        var spaced = CamelBoundary().Replace(name ?? "", " ");
        return Separators().Split(spaced.ToLowerInvariant()).Where(s => s.Length > 0).ToHashSet();
    }

    [GeneratedRegex(@"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])")]
    private static partial Regex CamelBoundary();

    [GeneratedRegex(@"[^a-z0-9+]+")]
    private static partial Regex Separators();

    [GeneratedRegex(@"^mi\d{1,2}[a-z]*$")]
    private static partial Regex MiModel();

    [GeneratedRegex(@"^p[1-7]0[a-z]*$")]
    private static partial Regex HuaweiP();

    [GeneratedRegex(@"(?:^|[^a-z])sm-?([a-z])\d{3}")]
    private static partial Regex SamsungModel();

    [GeneratedRegex(@"(?:^|[^a-z])(?:ue|qe|gq|gu)\d{2}[a-z]")]
    private static partial Regex SamsungTvModel();

    /// <summary>HP printers announce themselves as "HP" + the last 6 hex digits of the MAC, e.g. "HPE88055".</summary>
    [GeneratedRegex(@"^hp[0-9a-f]{6}$|^hp-?(?:deskjet|laserjet|officejet|envy|smart-tank|ink-tank)")]
    private static partial Regex HpPrinterName();
}
