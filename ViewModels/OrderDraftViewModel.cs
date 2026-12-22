using System.Collections.ObjectModel;
using System.Globalization;
using CaupoMobile.Models;

namespace CaupoMobile.ViewModels;

public sealed class OrderDraftViewModel : BindableObject
{
    private static readonly CultureInfo BrojFormat = CultureInfo.GetCultureInfo("bs-Latn-BA");
    private int _kolicinaZaUnos = 1;

    public ObservableCollection<StavkaNarudzbe> Stavke { get; } = new();

    public decimal Ukupno => Stavke.Sum(s => s.Iznos);
    public string PrikazUkupno => Ukupno.ToString("F2", BrojFormat);

    public int KolicinaZaUnos
    {
        get => _kolicinaZaUnos;
        private set
        {
            if (_kolicinaZaUnos == value) return;

            _kolicinaZaUnos = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MozeSmanjitiKolicinu));
        }
    }

    public bool MozeSmanjitiKolicinu => KolicinaZaUnos > 1;

    public void PovecajKolicinuZaUnos() => KolicinaZaUnos++;

    public void SmanjiKolicinuZaUnos()
    {
        if (MozeSmanjitiKolicinu)
            KolicinaZaUnos--;
    }

    public void DodajArtikl(Artikl artikl)
    {
        StavkaNarudzbe? stavka = null;

        foreach (var postojeca in Stavke)
        {
            if (postojeca.IdArtikla != artikl.IdArtikla)
                continue;

            postojeca.OsvjeziArtikl(artikl);

            if (!postojeca.ImaNapomenu)
                stavka = postojeca;
        }

        if (stavka == null)
            Stavke.Add(new StavkaNarudzbe(artikl, KolicinaZaUnos));
        else
            stavka.Dodaj(KolicinaZaUnos);

        KolicinaZaUnos = 1;
        OsvjeziUkupno();
    }

    public void SmanjiStavku(StavkaNarudzbe stavka)
    {
        if (!Stavke.Contains(stavka))
            return;

        if (stavka.Kolicina == 1)
            Stavke.Remove(stavka);
        else
            stavka.Smanji();

        OsvjeziUkupno();
    }

    public void Clear()
    {
        Stavke.Clear();
        KolicinaZaUnos = 1;
        OsvjeziUkupno();
    }

    private void OsvjeziUkupno()
    {
        OnPropertyChanged(nameof(Ukupno));
        OnPropertyChanged(nameof(PrikazUkupno));
    }
}