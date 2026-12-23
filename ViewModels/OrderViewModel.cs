using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;

namespace CaupoMobile.ViewModels;

public sealed record OrderRow(int IdStavke, string Naziv, decimal Kolicina, decimal Cijena, int? Tura, bool Gost)
{
    private static readonly CultureInfo Format = CultureInfo.GetCultureInfo("bs-Latn-BA");

    public decimal Iznos => Kolicina * Cijena;
    public string PrikazKolicine => Kolicina.ToString("0.###", Format);
    public string PrikazCijene => Cijena.ToString("F2", Format);
    public string PrikazIznosa => Iznos.ToString("F2", Format);
}

public sealed record OrderBuyer(int IdKupca, string Kupac);
public sealed record OrderTableKey(string Sala, int IdStola);
public sealed record OrderChanges(bool All, OrderTableKey[] Tables);

public sealed class OrderViewModel
{
    private sealed record DbLine(int IdStavke, string? Name, string? Sifra, string? Naziv, string? Label,
        decimal? UnitPrice, decimal? Quantity, int? Tura, int? Proizvod, bool Koktel, int? JedinicaMjere);

    private sealed record OrderReply(List<DbLine>? Stavke);
    private sealed record ReceiptItem(int IdStavke, decimal Quantity, decimal ExpectedQuantity, decimal ExpectedUnitPrice);
    private sealed record ApiReply(bool Success, string? Message, string? Warning, string? FiscalizationStatus, bool? OrderFinalized);

    private sealed class Group(DbLine[] lines)
    {
        public DbLine[] Lines { get; } = lines;
        public decimal Quantity { get; } = lines.Sum(x => x.Quantity!.Value);
        public decimal GuestQuantity { get; set; }
    }

    private readonly List<Group> _groups = new();

    public ObservableCollection<OrderRow> Stavke { get; } = new();
    public ObservableCollection<OrderRow> GostStavke { get; } = new();

    public decimal Ukupno => Stavke.Sum(s => s.Iznos);
    public decimal GostUkupno => GostStavke.Sum(s => s.Iznos);
    public bool ImaStavki => _groups.Count > 0;
    public bool ImaPodjelu => GostStavke.Count > 0;

    public Task LoadAsync(HttpClient client, string sala, int idStola, CancellationToken token) =>
        LoadCoreAsync(client, sala, idStola, false, token);

    public Task<bool> RefreshAsync(HttpClient client, string sala, int idStola, CancellationToken token) =>
        LoadCoreAsync(client, sala, idStola, true, token);

    private async Task<bool> LoadCoreAsync(HttpClient client, string sala, int idStola, bool preserveSplit, CancellationToken token)
    {
        using var response = await client.GetAsync($"api/v1/narudzbe/{Uri.EscapeDataString(sala)}/{idStola}", token);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
            response.EnsureSuccessStatusCode();

        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadFromJsonAsync<ApiReply>(cancellationToken: token);
            string message = error?.Message ?? "Narudžbu nije moguće učitati.";

            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
                throw new HttpRequestException(message, null, response.StatusCode);

            throw new InvalidOperationException(message);
        }

        var reply = await response.Content.ReadFromJsonAsync<OrderReply>(cancellationToken: token);
        var lines = reply?.Stavke ?? throw new InvalidDataException("Server nije vratio stavke narudžbe.");

        if (lines.Any(x => x.IdStavke <= 0 || x.Quantity is null or <= 0m || x.UnitPrice is null or < 0m) ||
            lines.Select(x => x.IdStavke).Distinct().Count() != lines.Count)
            throw new InvalidDataException("Narudžba sadrži neispravne stavke.");

        var groups = lines.GroupBy(x => new { x.Tura, x.Sifra, x.Naziv, x.Name, x.UnitPrice, x.Label, x.Proizvod, x.Koktel, x.JedinicaMjere })
            .Select(g => new Group(g.OrderBy(x => x.IdStavke).ToArray()))
            .OrderBy(g => g.Lines[0].Tura).ThenBy(g => g.Lines[0].IdStavke).ToArray();

        token.ThrowIfCancellationRequested();

        bool splitChanged = false;

        if (preserveSplit)
        {
            if (_groups.Count == groups.Length && _groups.Zip(groups).All(x => x.First.Lines.SequenceEqual(x.Second.Lines)))
                return false;

            foreach (var old in _groups.Where(g => g.GuestQuantity > 0m))
            {
                var current = groups.FirstOrDefault(g => g.Lines.Any(x => x.IdStavke == old.Lines[0].IdStavke));

                if (current != null && current.GuestQuantity == 0m && current.Quantity >= old.GuestQuantity &&
                    Allocate(old, old.GuestQuantity).SequenceEqual(Allocate(current, old.GuestQuantity)))
                    current.GuestQuantity = old.GuestQuantity;
                else
                    splitChanged = true;
            }
        }

        Clear();
        _groups.AddRange(groups);

        foreach (var group in _groups)
            UpdateGroup(group);

        return splitChanged;
    }

    public static async Task<List<OrderBuyer>> LoadBuyersAsync(HttpClient client, CancellationToken token) =>
        await client.GetFromJsonAsync<List<OrderBuyer>>("api/v1/kupci", token)
        ?? throw new InvalidDataException("Server nije vratio kupce.");

    public void Clear()
    {
        _groups.Clear();
        Stavke.Clear();
        GostStavke.Clear();
    }

    public void Transfer(OrderRow row, decimal quantity)
    {
        var group = _groups.FirstOrDefault(g => g.Lines[0].IdStavke == row.IdStavke);

        if (group == null || quantity <= 0m)
            return;

        if (row.Gost)
            group.GuestQuantity -= Math.Min(quantity, group.GuestQuantity);
        else
            group.GuestQuantity += Math.Min(quantity, group.Quantity - group.GuestQuantity);

        UpdateGroup(group);
    }

    private void UpdateGroup(Group group)
    {
        UpdateRow(Stavke, group, group.Quantity - group.GuestQuantity, false);
        UpdateRow(GostStavke, group, group.GuestQuantity, true);
    }

    private void UpdateRow(ObservableCollection<OrderRow> rows, Group group, decimal quantity, bool gost)
    {
        var line = group.Lines[0];
        int index = 0;

        while (index < rows.Count && (Nullable.Compare(rows[index].Tura, line.Tura) < 0 ||
            rows[index].Tura == line.Tura && rows[index].IdStavke < line.IdStavke))
            index++;

        bool exists = index < rows.Count && rows[index].IdStavke == line.IdStavke;

        if (quantity <= 0m)
        {
            if (exists)
                rows.RemoveAt(index);

            return;
        }

        var row = new OrderRow(line.IdStavke, line.Name ?? line.Naziv ?? string.Empty, quantity,
            line.UnitPrice!.Value, line.Tura, gost);

        if (exists)
            rows[index] = row;
        else
            rows.Insert(index, row);
    }

    private static IEnumerable<(DbLine Line, decimal Quantity)> Allocate(Group group, decimal quantity)
    {
        foreach (var line in group.Lines)
        {
            if (quantity <= 0m)
                yield break;

            decimal allocated = Math.Min(quantity, line.Quantity!.Value);
            yield return (line, allocated);
            quantity -= allocated;
        }
    }

    private List<ReceiptItem> BuildItems(bool fullReceipt)
    {
        var items = new List<ReceiptItem>();

        foreach (var group in _groups)
            foreach (var (line, quantity) in Allocate(group, fullReceipt ? group.Quantity : group.GuestQuantity))
                items.Add(new ReceiptItem(line.IdStavke, quantity, line.Quantity!.Value, line.UnitPrice!.Value));

        return items;
    }

    public async Task<(bool Finalized, bool NeedsReview, string Message)> IssueAsync(HttpClient client,
        string sala, int idStola, int? idKupca, int nacinPlacanja, CancellationToken token)
    {
        bool fullReceipt = !ImaPodjelu;

        var request = new { sala, idStola, idKupca, nacinPlacanja, fullReceipt, stavke = BuildItems(fullReceipt) };

        using var response = await client.PostAsJsonAsync("api/v1/narudzbe/racun", request, token);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
            response.EnsureSuccessStatusCode();

        var reply = await response.Content.ReadFromJsonAsync<ApiReply>(cancellationToken: token);

        if (response.StatusCode == HttpStatusCode.BadRequest)
            return (false, false, reply?.Message ?? "Račun nije izdan.");

        if (!response.IsSuccessStatusCode || reply == null || string.IsNullOrWhiteSpace(reply.FiscalizationStatus))
            return (false, true, ReviewMessage);

        string message = string.Join(Environment.NewLine, new[] { reply.Message, reply.Warning }
            .Where(x => !string.IsNullOrWhiteSpace(x)));

        if (reply.FiscalizationStatus == "Unknown" || (reply.Success && reply.OrderFinalized != true))
            return (false, true, string.IsNullOrWhiteSpace(message) ? ReviewMessage : message + Environment.NewLine + ReviewMessage);

        if (!reply.Success)
            return (false, false, string.IsNullOrWhiteSpace(message) ? "Račun nije izdan." : message);

        return (true, false, reply.Warning ?? string.Empty);
    }

    public static async Task<string> ReprintAsync(HttpClient client, string sala, int idStola, int proizvod, CancellationToken token)
    {
        using var response = await client.PostAsJsonAsync("api/v1/blokovi/ponovi", new { sala, idStola, proizvod }, token);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
            response.EnsureSuccessStatusCode();

        var reply = await response.Content.ReadFromJsonAsync<ApiReply>(cancellationToken: token);

        return reply?.Message ?? "Ispis bloka nije potvrđen.";
    }

    public const string ReviewMessage = "Provjerite stanje računa na glavnoj kasi prije ponovnog izdavanja.";
}