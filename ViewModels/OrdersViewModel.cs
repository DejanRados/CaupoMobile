using System.Net.Http.Json;
using CaupoMobile.Models;

namespace CaupoMobile.ViewModels;

public sealed class OrdersViewModel
{
    private Dictionary<(string Sala, int IdStola), ZauzetiSto> _zauzetiStolovi = new();

    public IReadOnlyList<Sala> Sale { get; private set; } = Array.Empty<Sala>();
    public Sala? OdabranaSala { get; private set; }
    public Sto? OdabraniSto { get; private set; }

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

        return _zauzetiStolovi.GetValueOrDefault((OdabranaSala.Name, sto.Id));
    }
}