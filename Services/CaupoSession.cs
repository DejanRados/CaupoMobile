using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;

namespace CaupoMobile.Services;

public static class CaupoSession
{
    private static CancellationTokenSource? _lifetime;

    public static HttpClient? Client { get; private set; }
    public static HubConnection? Updates { get; private set; }
    public static CancellationToken Lifetime => _lifetime?.Token ?? new CancellationToken(true);

    public static string Token { get; private set; } = string.Empty;
    public static int IdRadnika { get; private set; }
    public static string Radnik { get; private set; } = string.Empty;
    public static string? Dozvole { get; private set; }

    public static bool IsAuthenticated => Client != null && Token.Length == 64 && IdRadnika > 0;

    public static async Task<(bool Success, string Message)> LoginAsync(string password)
    {
        if (string.IsNullOrWhiteSpace(password))
            return (false, "Unesite lozinku.");

        if (IsAuthenticated)
            return (true, string.Empty);

        HttpClient? client = null;

        try
        {
            var connection = await CaupoApiClient.CreateSavedClientAsync();

            client = connection.Client;

            if (client == null)
                return (false, connection.Message);

            using var buffer = new MemoryStream();

            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("pin", password);
                writer.WriteEndObject();
            }

            using var content = new ByteArrayContent(buffer.ToArray());
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

            using var response = await client.PostAsync("api/v1/login", content);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
                return (false, "Pogrešna lozinka.");

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                return (false, "Previše pokušaja. Pokušajte ponovo za jednu minutu.");

            if (response.StatusCode == HttpStatusCode.BadRequest)
                return (false, "Provjerite unesenu lozinku.");

            if (!response.IsSuccessStatusCode)
                return (false, "Prijava nije uspjela. Provjerite glavnu kasu.");

            using var stream = await response.Content.ReadAsStreamAsync();
            using var document = await JsonDocument.ParseAsync(stream);

            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("token", out var tokenProperty) ||
                tokenProperty.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("idRadnika", out var idProperty) ||
                idProperty.ValueKind != JsonValueKind.Number ||
                !idProperty.TryGetInt32(out int idRadnika) ||
                !root.TryGetProperty("radnik", out var radnikProperty) ||
                radnikProperty.ValueKind != JsonValueKind.String)
            {
                return (false, "Server je vratio neispravne podatke.");
            }

            string? token = tokenProperty.GetString();
            string? radnik = radnikProperty.GetString();

            if (token is not { Length: 64 } || !token.All(char.IsAsciiHexDigit) ||
                idRadnika <= 0 || string.IsNullOrWhiteSpace(radnik))
            {
                return (false, "Server je vratio neispravne podatke.");
            }

            string? dozvole = root.TryGetProperty("dozvole", out var dozvoleProperty) &&
                              dozvoleProperty.ValueKind == JsonValueKind.String
                ? dozvoleProperty.GetString() : null;

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            var updates = CaupoApiClient.CreateUpdatesConnection(client.BaseAddress!, token, ConnectionSettings.Fingerprint);

            _lifetime = new CancellationTokenSource();

            Token = token;
            IdRadnika = idRadnika;
            Radnik = radnik;
            Dozvole = dozvole;

            Updates = updates;
            Client = client;
            client = null;

            return (true, string.Empty);
        }
        catch (OperationCanceledException)
        {
            return (false, "Glavna kasa ne odgovara.");
        }
        catch (HttpRequestException ex)
        {
            Debug.WriteLine($"[CAUPO LOGIN] {ex}");

            return ex.HttpRequestError == HttpRequestError.SecureConnectionError
                ? (false, "Ponovo podesite vezu sa glavnom kasom.")
                : (false, "Nije moguće povezivanje sa glavnom kasom.");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CAUPO LOGIN] {ex}");
            return (false, "Prijava nije uspjela.");
        }
        finally
        {
            client?.Dispose();
        }
    }

    public static void Clear()
    {
        var client = Client;
        var updates = Updates;
        var lifetime = _lifetime;

        Client = null;
        Updates = null;
        _lifetime = null;

        Token = string.Empty;
        IdRadnika = 0;
        Radnik = string.Empty;
        Dozvole = null;

        lifetime?.Cancel();
        client?.Dispose();

        _ = DisposeUpdatesAsync(updates, lifetime);
    }

    private static async Task DisposeUpdatesAsync(HubConnection? updates, CancellationTokenSource? lifetime)
    {
        try
        {
            if (updates != null)
                await updates.DisposeAsync();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CAUPO SIGNALR] Zatvaranje veze: {ex}");
        }
        finally
        {
            lifetime?.Dispose();
        }
    }
}