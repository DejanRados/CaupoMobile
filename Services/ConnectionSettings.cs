using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.Maui;
using Microsoft.Maui.Storage;

namespace CaupoMobile.Services;

public static class ConnectionSettings
{
    private const string IpKey = "ServerIP";
    private const string PortKey = "ServerPort";
    private const string ThemeKey = "Tema";
    private const string FingerprintKey = "ServerFingerprint";

    public static string ServerIP => Preferences.Default.Get(IpKey, string.Empty);
    public static int ServerPort => Preferences.Default.Get(PortKey, 0);
    public static string Tema => Preferences.Default.Get(ThemeKey, "Sistemska");
    public static string Fingerprint => Preferences.Default.Get(FingerprintKey, string.Empty);

    public static bool IsConfigured => IsValidIP(ServerIP) && ServerPort is >= 1 and <= 65535;

    public static AppTheme SelectedTheme => Tema switch
    {
        "Svijetla" => AppTheme.Light,
        "Tamna" => AppTheme.Dark,
        _ => AppTheme.Unspecified
    };

    public static bool IsValidIP(string? value)
    {
        string ip = value?.Trim() ?? string.Empty;

        return IPAddress.TryParse(ip, out var address) &&
               address.AddressFamily == AddressFamily.InterNetwork &&
               address.ToString() == ip;
    }

    public static bool TryParsePort(string? value, out int port)
    {
        return int.TryParse(value?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port) &&
               port is >= 1 and <= 65535;
    }

    public static bool IsValidFingerprint(string? value)
    {
        return value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    }

    public static void Save(string ip, int port, string tema, string fingerprint)
    {
        Preferences.Default.Set(IpKey, ip.Trim());
        Preferences.Default.Set(PortKey, port);

        if (IsValidFingerprint(fingerprint))
            Preferences.Default.Set(FingerprintKey, fingerprint.ToUpperInvariant());
        else
            Preferences.Default.Remove(FingerprintKey);

        if (tema is "Svijetla" or "Tamna")
            Preferences.Default.Set(ThemeKey, tema);
        else
            Preferences.Default.Remove(ThemeKey);
    }
}