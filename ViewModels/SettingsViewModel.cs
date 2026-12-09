using System.Globalization;
using CaupoMobile.Services;

namespace CaupoMobile.ViewModels;

public class SettingsViewModel : BindableObject
{
    private string _ipAddress = string.Empty;
    private string _port = string.Empty;
    private string _tema = "Sistemska";
    private string _statusMessage = string.Empty;

    private string _fingerprint = string.Empty;
    private string _fingerprintIp = string.Empty;
    private int _fingerprintPort;

    public string[] Themes { get; } = ["Sistemska", "Svijetla", "Tamna"];

    public string IpAddress
    {
        get => _ipAddress;
        set
        {
            if (_ipAddress == value) return;
            _ipAddress = value;
            StatusMessage = string.Empty;
            OnPropertyChanged();
        }
    }

    public string Port
    {
        get => _port;
        set
        {
            if (_port == value) return;
            _port = value;
            StatusMessage = string.Empty;
            OnPropertyChanged();
        }
    }

    public string Tema
    {
        get => _tema;
        set
        {
            if (_tema == value) return;
            _tema = value;
            OnPropertyChanged();
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set
        {
            if (_statusMessage == value) return;
            _statusMessage = value;
            OnPropertyChanged();
        }
    }

    public string Fingerprint
    {
        get
        {
            if (!ConnectionSettings.TryParsePort(Port, out int port))
                return string.Empty;

            return IpAddress.Trim() == _fingerprintIp && port == _fingerprintPort
                ? _fingerprint : string.Empty;
        }
    }

    public void Load()
    {
        IpAddress = ConnectionSettings.ServerIP;
        Port = ConnectionSettings.ServerPort > 0
            ? ConnectionSettings.ServerPort.ToString(CultureInfo.InvariantCulture)
            : string.Empty;

        Tema = Themes.Contains(ConnectionSettings.Tema) ? ConnectionSettings.Tema : "Sistemska";

        _fingerprint = ConnectionSettings.Fingerprint;
        _fingerprintIp = ConnectionSettings.ServerIP;
        _fingerprintPort = ConnectionSettings.ServerPort;

        StatusMessage = string.Empty;
    }

    public bool Validate(out int port)
    {
        port = 0;
        StatusMessage = string.Empty;

        if (!ConnectionSettings.IsValidIP(IpAddress))
        {
            StatusMessage = "Unesite ispravnu IP adresu.";
            return false;
        }

        if (!ConnectionSettings.TryParsePort(Port, out port))
        {
            StatusMessage = "Unesite ispravan port (1–65535).";
            return false;
        }

        return true;
    }

    public bool SetFingerprint(string? fingerprint)
    {
        fingerprint = fingerprint?.Trim().Replace(":", "").Replace(" ", "");

        if (!ConnectionSettings.IsValidFingerprint(fingerprint))
        {
            StatusMessage = "Podaci servera nisu ispravni.";
            return false;
        }

        if (!Validate(out int port))
            return false;

        _fingerprint = fingerprint!.ToUpperInvariant();
        _fingerprintIp = IpAddress.Trim();
        _fingerprintPort = port;

        return true;
    }

    public bool ApplyQrCode(string? value)
    {
        string[] parts = (value ?? string.Empty).Trim().Split('|');

        if (parts.Length != 3 ||
            parts[0] != "CAUPO" ||
            !Uri.TryCreate(parts[1], UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            uri.AbsolutePath != "/" ||
            !ConnectionSettings.IsValidIP(uri.Host) ||
            uri.Port is < 1 or > 65535 ||
            !ConnectionSettings.IsValidFingerprint(parts[2]))
        {
            StatusMessage = "Ovo nije ispravan Caupo QR kod.";
            return false;
        }

        IpAddress = uri.Host;
        Port = uri.Port.ToString(CultureInfo.InvariantCulture);

        if (!SetFingerprint(parts[2]))
            return false;

        StatusMessage = "Podaci servera su učitani.";
        return true;
    }

    public async Task TestAsync()
    {
        if (!Validate(out int port))
            return;

        StatusMessage = "Provjera veze...";

        var result = await CaupoApiClient.TestConnectionAsync(IpAddress.Trim(), port, Fingerprint);

        if (result.Success && !SetFingerprint(result.Fingerprint))
            return;

        StatusMessage = result.Message;
    }

    public bool Save()
    {
        if (!Validate(out int port))
            return false;

        ConnectionSettings.Save(IpAddress, port, Tema, Fingerprint);
        return true;
    }
}