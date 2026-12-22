namespace CaupoMobile.Models;

public sealed class Sala
{
    public string TabHeader { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public List<Sto> Buttons { get; set; } = new();

    public string PrikazNaziva => string.IsNullOrWhiteSpace(TabHeader) ? Name : TabHeader;
}

public sealed class Sto
{
    public int Id { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public string? Text { get; set; }

    public string PrikazNaziva => string.IsNullOrWhiteSpace(Text) ? Id.ToString() : Text;
}

public sealed class ZauzetiSto
{
    public int IdStola { get; set; }
    public string Sala { get; set; } = string.Empty;
    public string? KonobarId { get; set; }
    public string? Konobar { get; set; }
    public decimal Total { get; set; }
}