using System.Text.Json.Serialization;

namespace CaupoMobile.Models;

public sealed class Artikl : BindableObject
{
    private ImageSource? _image;

    public int IdArtikla { get; set; }
    public string? Sifra { get; set; }
    public string? InternaSifra { get; set; }

    [JsonPropertyName("artikl")]
    public string? Naziv { get; set; }

    public string? ArtiklNormativ { get; set; }
    public decimal Cijena { get; set; }
    public int? VrstaArtikla { get; set; }
    public int? Kategorija { get; set; }
    public int? Pozicija { get; set; }
    public string? Slika { get; set; }
    public string? SlikaVerzija { get; set; }

    [JsonIgnore]
    public string PrikazNaziva => VrstaArtikla == 0
        ? ArtiklNormativ ?? Naziv ?? string.Empty
        : Naziv ?? ArtiklNormativ ?? string.Empty;

    [JsonIgnore]
    public ImageSource? Image
    {
        get => _image;
        set
        {
            if (_image == value) return;

            _image = value;
            OnPropertyChanged();
        }
    }
}