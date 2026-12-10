using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Maui.ApplicationModel;

namespace CaupoMobile.Services;

public static class CaupoApiClient
{
    public sealed class LocalNetworkPermission : Permissions.BasePlatformPermission
    {
        public override (string androidPermission, bool isRuntime)[] RequiredPermissions =>
            [("android.permission.ACCESS_LOCAL_NETWORK", true)];
    }

    public static async Task<bool> EnsureNetworkPermissionAsync()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(37))
            return true;

        var status = await Permissions.CheckStatusAsync<LocalNetworkPermission>();

        if (status != PermissionStatus.Granted)
            status = await Permissions.RequestAsync<LocalNetworkPermission>();

        return status == PermissionStatus.Granted;
    }

    public static HttpClient CreateClient(string ip, int port, string fingerprint)
    {
        if (!ConnectionSettings.IsValidFingerprint(fingerprint))
            throw new ArgumentException("Nedostaje sigurnosni otisak servera.");

        return CreateClientCore(ip, port, fingerprint);
    }

    private static HttpClient CreateClientCore(string ip, int port, string fingerprint, Action<string>? certificateAccepted = null)
    {
        if (!ConnectionSettings.IsValidIP(ip) || port is < 1 or > 65535)
            throw new ArgumentException("Neispravna adresa servera.");

        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(5)
        };

        handler.SslOptions.RemoteCertificateValidationCallback = CreateCertificateValidator(fingerprint, certificateAccepted);

        return new HttpClient(handler)
        {
            BaseAddress = new Uri($"https://{ip.Trim()}:{port}/"),
            Timeout = TimeSpan.FromSeconds(10)
        };
    }

    // =====================================================
    // SIGURNOSNA PROVJERA CERTIFIKATA
    // =====================================================

    private static RemoteCertificateValidationCallback CreateCertificateValidator(string fingerprint, Action<string>? certificateAccepted = null)
    {
        byte[]? trustedFingerprint = string.IsNullOrEmpty(fingerprint) ? null : Convert.FromHexString(fingerprint);

        return (_, certificate, _, _) =>
        {
            if (certificate is not X509Certificate2 cert)
                return false;

            DateTime now = DateTime.UtcNow;

            if (now < cert.NotBefore.ToUniversalTime() || now > cert.NotAfter.ToUniversalTime())
                return false;

            byte[] actualFingerprint = cert.GetCertHash(HashAlgorithmName.SHA256);
            byte[] expectedFingerprint = Interlocked.CompareExchange(ref trustedFingerprint, actualFingerprint, null) ?? actualFingerprint;

            if (!CryptographicOperations.FixedTimeEquals(actualFingerprint, expectedFingerprint))
                return false;

            certificateAccepted?.Invoke(Convert.ToHexString(actualFingerprint));
            return true;
        };
    }

    // =====================================================
    // SIGNALR KONEKCIJA
    // =====================================================

    public static HubConnection CreateUpdatesConnection(Uri baseAddress, string token, string fingerprint)
    {
        if (baseAddress.Scheme != Uri.UriSchemeHttps || !ConnectionSettings.IsValidFingerprint(fingerprint))
            throw new ArgumentException("Neispravni sigurnosni podaci servera.");

        if (token.Length != 64 || !token.All(char.IsAsciiHexDigit))
            throw new ArgumentException("Neispravan token sesije.");

        var validator = CreateCertificateValidator(fingerprint);

        return new HubConnectionBuilder()
            .WithUrl(new Uri(baseAddress, "hub"), options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.SkipNegotiation = true;
                options.AccessTokenProvider = () => Task.FromResult<string?>(token);

                options.WebSocketConfiguration = socket =>
                {
                    socket.Proxy = new WebProxy();
                    socket.RemoteCertificateValidationCallback = validator;
                };
            })
            .Build();
    }

    // =====================================================
    // TESTIRANJE VEZE
    // =====================================================

    public static async Task<(bool Success, string Message, string Fingerprint)> TestConnectionAsync(string ip, int port, string fingerprint)
    {
        try
        {
            if (!await EnsureNetworkPermissionAsync())
                return (false, "Dozvolite pristup lokalnoj mreži.", string.Empty);

            if (!string.IsNullOrEmpty(fingerprint) && !ConnectionSettings.IsValidFingerprint(fingerprint))
                return (false, "Podaci servera nisu ispravni.", string.Empty);

            string acceptedFingerprint = string.Empty;

            using var client = CreateClientCore(ip, port, fingerprint, value => acceptedFingerprint = value);
            using var response = await client.GetAsync("api/v1/health");

            if (!response.IsSuccessStatusCode)
                return (false, "Caupo server nije dostupan.", string.Empty);

            using var stream = await response.Content.ReadAsStreamAsync();
            using var document = await JsonDocument.ParseAsync(stream);

            var root = document.RootElement;

            bool valid = root.ValueKind == JsonValueKind.Object &&
                         root.TryGetProperty("status", out var status) &&
                         status.ValueKind == JsonValueKind.String &&
                         status.GetString() == "OK" &&
                         root.TryGetProperty("service", out var service) &&
                         service.ValueKind == JsonValueKind.String &&
                         service.GetString() == "Caupo" &&
                         root.TryGetProperty("apiVersion", out var version) &&
                         version.ValueKind == JsonValueKind.Number &&
                         version.TryGetInt32(out int apiVersion) && apiVersion == 1;

            if (!valid || !ConnectionSettings.IsValidFingerprint(acceptedFingerprint))
                return (false, "Server nije kompatibilan sa aplikacijom Caupo.", string.Empty);

            return (true, "Veza sa Caupo serverom je uspješna.", acceptedFingerprint);
        }
        catch (OperationCanceledException)
        {
            return (false, "Server ne odgovara. Provjerite mrežu.", string.Empty);
        }
        catch (HttpRequestException ex)
        {
            Debug.WriteLine($"[CAUPO API] {ex}");

            return ex.HttpRequestError == HttpRequestError.SecureConnectionError
                ? (false, "Sigurnosna provjera nije uspjela. Skenirajte QR kod ponovo.", string.Empty)
                : (false, "Nije moguće uspostaviti vezu. Provjerite IP adresu, port i mrežu.", string.Empty);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CAUPO API] {ex}");
            return (false, "Test veze nije uspio.", string.Empty);
        }
    }

    public static async Task<(HttpClient? Client, string Message)> CreateSavedClientAsync()
    {
        if (!ConnectionSettings.IsConfigured)
            return (null, "Podesite vezu sa Caupo serverom.");

        string ip = ConnectionSettings.ServerIP;
        int port = ConnectionSettings.ServerPort;
        string fingerprint = ConnectionSettings.Fingerprint;

        if (!ConnectionSettings.IsValidFingerprint(fingerprint))
        {
            var result = await TestConnectionAsync(ip, port, fingerprint);

            if (!result.Success)
                return (null, result.Message);

            if (ConnectionSettings.ServerIP != ip || ConnectionSettings.ServerPort != port ||
                ConnectionSettings.Fingerprint != fingerprint)
                return (null, "Podaci servera su promijenjeni. Pokušajte ponovo.");

            fingerprint = result.Fingerprint;
            ConnectionSettings.Save(ip, port, ConnectionSettings.Tema, fingerprint);
        }
        else if (!await EnsureNetworkPermissionAsync())
        {
            return (null, "Dozvolite pristup lokalnoj mreži.");
        }

        return (CreateClient(ip, port, fingerprint), string.Empty);
    }
}