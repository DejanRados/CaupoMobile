using System.Globalization;

namespace CaupoMobile.Models;

public sealed class StavkaNarudzbe : BindableObject
{
    private static readonly CultureInfo BrojFormat = CultureInfo.GetCultureInfo("bs-Latn-BA");

    public int IdArtikla { get; }
    public string Naziv { get; private set; }
    public decimal Cijena { get; private set; }
    public int Kolicina { get; private set; }
    public string Napomena { get; private set; } = string.Empty;

    public bool ImaNapomenu => Napomena.Length > 0;
    public decimal Iznos => CalculateTotalAmount(Kolicina, Cijena);
    public string PrikazIznosa => Iznos.ToString("F2", BrojFormat);

    public static decimal CalculateTotalAmount(decimal quantity, decimal unitPrice) =>
        Math.Round(quantity * unitPrice, 2, MidpointRounding.AwayFromZero);

    public StavkaNarudzbe(Artikl artikl, int kolicina)
    {
        IdArtikla = artikl.IdArtikla;
        Naziv = artikl.PrikazNaziva;
        Cijena = artikl.Cijena;
        Kolicina = kolicina;
    }

    internal void PostaviNapomenu(string napomena)
    {
        napomena = napomena.Trim();

        if (Napomena == napomena) return;

        Napomena = napomena;
        OnPropertyChanged(nameof(Napomena));
        OnPropertyChanged(nameof(ImaNapomenu));
    }

    internal void OsvjeziArtikl(Artikl artikl)
    {
        if (Naziv != artikl.PrikazNaziva)
        {
            Naziv = artikl.PrikazNaziva;
            OnPropertyChanged(nameof(Naziv));
        }

        if (Cijena != artikl.Cijena)
        {
            Cijena = artikl.Cijena;
            OnPropertyChanged(nameof(Cijena));
            OsvjeziIznos();
        }
    }

    internal void Dodaj(int kolicina)
    {
        Kolicina += kolicina;
        OnPropertyChanged(nameof(Kolicina));
        OsvjeziIznos();
    }

    internal void Smanji()
    {
        Kolicina--;
        OnPropertyChanged(nameof(Kolicina));
        OsvjeziIznos();
    }

    private void OsvjeziIznos()
    {
        OnPropertyChanged(nameof(Iznos));
        OnPropertyChanged(nameof(PrikazIznosa));
    }
}