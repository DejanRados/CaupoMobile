using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CaupoMobile.Models;
using Microsoft.AspNetCore.SignalR.Client;

namespace CaupoMobile.ViewModels;

public sealed class OrdersViewModel
{
    private Dictionary<(string Sala, int IdStola), ZauzetiSto> _zauzetiStolovi = new();

    public IReadOnlyList<Sala> Sale { get; private set; } = Array.Empty<Sala>();
    public Sala? OdabranaSala { get; private set; }
    public Sto? OdabraniSto { get; private set; }

    public const string UnconfirmedOrderMessage = "Spremanje narudžbe nije potvrđeno. Status će biti provjeren kada se uspostavi veza sa glavnom kasom.";
    public const string UnconfirmedMoveMessage = "Prenos narudžbe nije potvrđen. Provjerite stanje stolova prije ponovnog prenosa.";
    public const string UnconfirmedMergeMessage = "Spajanje narudžbi nije potvrđeno. Provjerite stanje stolova.";

    public async Task LoadAsync(HttpClient client, CancellationToken cancellationToken)
    {
        var saleTask = client.GetFromJsonAsync<List<Sala>>("api/v1/sale", cancellationToken);
        var stoloviTask = client.GetFromJsonAsync<List<ZauzetiSto>>("api/v1/stolovi", cancellationToken);

        await Task.WhenAll(saleTask, stoloviTask);
        cancellationToken.ThrowIfCancellationRequested();

        var sale = await saleTask ?? throw new InvalidDataException("Server nije vratio sale.");
        var zauzeti = await stoloviTask ?? throw new InvalidDataException("Server nije vratio stolove.");

        string? prethodnaSala = OdabranaSala?.Name;

        _zauzetiStolovi = zauzeti.ToDictionary(x => (x.Sala, x.IdStola));
        Sale = sale;
        OdabranaSala = Sale.FirstOrDefault(s => s.Name == prethodnaSala) ?? Sale.FirstOrDefault();
        OdabraniSto = null;
    }

    public enum OrderSaveStatus { Saved, Rejected, NotReceived, Unconfirmed, Unknown }

    public sealed record OrderSaveResult(OrderSaveStatus Status, string Message);
    public sealed record OrderItem(int IdArtikla, decimal Quantity, string? Note);
    public sealed record OrderSubmission(Guid RequestId, string Sala, int IdStola, OrderItem[] Stavke);

    public static OrderSubmission CreateOrder(Sala sala, Sto sto, IEnumerable<StavkaNarudzbe> stavke) =>
        new(Guid.NewGuid(), sala.Name, sto.Id,
            stavke.Select(s => new OrderItem(s.IdArtikla, s.Kolicina, s.ImaNapomenu ? s.Napomena : null)).ToArray());

    public async Task<OrderSaveResult> SaveOrderAsync(HttpClient client, OrderSubmission request,
        CancellationToken cancellationToken, bool statusOnly = false)
    {
        using var response = statusOnly
            ? await client.GetAsync($"api/v1/narudzbe/status/{request.RequestId:D}", cancellationToken)
            : await client.PostAsJsonAsync("api/v1/narudzbe/dodaj", request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
            response.EnsureSuccessStatusCode();

        OrderReply? reply = null;

        try
        {
            reply = await response.Content.ReadFromJsonAsync<OrderReply>(cancellationToken: cancellationToken);
        }
        catch (JsonException)
        {
        }
        catch (NotSupportedException)
        {
        }

        if (response.IsSuccessStatusCode && reply?.Saved == true)
            return new(OrderSaveStatus.Saved, reply.Warning ?? string.Empty);

        if (reply?.Unknown == true)
            return new(OrderSaveStatus.Unknown, reply.Message ?? "Provjerite stanje stola na glavnoj kasi.");

        if (statusOnly && response.StatusCode == HttpStatusCode.NotFound && reply?.NotReceived == true)
            return new(OrderSaveStatus.NotReceived, string.Empty);

        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Forbidden or HttpStatusCode.Conflict)
            return new(OrderSaveStatus.Rejected, reply?.Message ?? "Narudžba nije spremljena.");

        return new(OrderSaveStatus.Unconfirmed, UnconfirmedOrderMessage);
    }

    public Task<(bool Moved, string Message)> MoveOrderAsync(HttpClient client, Sala sourceSala, Sto sourceSto,
        Sala targetSala, Sto targetSto, CancellationToken cancellationToken) =>
        SendChangeAsync(client, "api/v1/narudzbe/prebaci", new
        {
            sourceSala = sourceSala.Name,
            sourceIdStola = sourceSto.Id,
            targetSala = targetSala.Name,
            targetIdStola = targetSto.Id
        }, UnconfirmedMoveMessage, cancellationToken);

    public Task<(bool Moved, string Message)> MergeOwnOrdersAsync(HttpClient client, Sala sourceSala, Sto sourceSto,
        Sala targetSala, Sto targetSto, int waiterId, CancellationToken cancellationToken) =>
        SendChangeAsync(client, "api/v1/narudzbe/spoji", new
        {
            sourceSala = sourceSala.Name,
            sourceIdStola = sourceSto.Id,
            targetSala = targetSala.Name,
            targetIdStola = targetSto.Id,
            targetWaiterId = waiterId
        }, UnconfirmedMergeMessage, cancellationToken);

    private static async Task<(bool Moved, string Message)> SendChangeAsync<T>(HttpClient client, string endpoint,
        T request, string unconfirmedMessage, CancellationToken cancellationToken)
    {
        using var response = await client.PostAsJsonAsync(endpoint, request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
            response.EnsureSuccessStatusCode();

        MoveReply? reply = null;

        try
        {
            reply = await response.Content.ReadFromJsonAsync<MoveReply>(cancellationToken: cancellationToken);
        }
        catch (JsonException)
        {
        }
        catch (NotSupportedException)
        {
        }

        if (response.IsSuccessStatusCode && reply?.Success == true)
            return (true, string.Empty);

        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Forbidden or HttpStatusCode.Conflict)
            return (false, reply?.Message ?? "Operacija nije izvršena.");

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            return (false, "Previše zahtjeva. Pokušajte ponovo kasnije.");

        return (false, unconfirmedMessage);
    }

    public Task<OrderApprovalReply> RequestMergeAsync(HubConnection hub, Sala sourceSala, Sto sourceSto,
        Sala targetSala, Sto targetSto, int targetWaiterId, CancellationToken cancellationToken) =>
        hub.InvokeAsync<OrderApprovalReply>("RequestOrderMerge", sourceSala.Name, sourceSto.Id,
            targetSala.Name, targetSto.Id, targetWaiterId, cancellationToken);

    public static async Task<List<OrderWaiter>> LoadWaitersAsync(HttpClient client, CancellationToken cancellationToken)
    {
        var waiters = await client.GetFromJsonAsync<List<OrderWaiter>>("api/v1/konobari", cancellationToken)
            ?? throw new InvalidDataException("Server nije vratio konobare.");

        return waiters.Where(x => x.IdRadnika > 0 && !string.IsNullOrWhiteSpace(x.Radnik)).ToList();
    }

    public Task<OrderApprovalReply> RequestWaiterTransferAsync(HubConnection hub, Sala sala, Sto sto,
        int targetWaiterId, CancellationToken cancellationToken) =>
        hub.InvokeAsync<OrderApprovalReply>("RequestWaiterTransfer", sala.Name, sto.Id,
            targetWaiterId, cancellationToken);

    public async Task RefreshOccupiedAsync(HttpClient client, CancellationToken cancellationToken)
    {
        var zauzeti = await client.GetFromJsonAsync<List<ZauzetiSto>>("api/v1/stolovi", cancellationToken)
            ?? throw new InvalidDataException("Server nije vratio stolove.");

        cancellationToken.ThrowIfCancellationRequested();
        _zauzetiStolovi = zauzeti.ToDictionary(x => (x.Sala, x.IdStola));
    }

    private sealed record MoveReply(bool Success, string? Message);
    private sealed record OrderReply(bool Saved, bool Unknown, bool NotReceived, string? Message, string? Warning);

    public void OdaberiSalu(Sala sala)
    {
        OdabranaSala = sala;
        OdabraniSto = null;
    }

    public void OdaberiSto(Sto sto) => OdabraniSto = sto;

    public ZauzetiSto? GetZauzetiSto(Sto sto)
    {
        if (OdabranaSala == null)
            return null;

        return GetZauzetiSto(OdabranaSala, sto);
    }

    public ZauzetiSto? GetZauzetiSto(Sala sala, Sto sto) =>
        _zauzetiStolovi.GetValueOrDefault((sala.Name, sto.Id));
}