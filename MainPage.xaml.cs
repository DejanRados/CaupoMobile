using CaupoMobile.Models;
using CaupoMobile.Services;
using CaupoMobile.ViewModels;

namespace CaupoMobile;

public partial class MainPage : ContentPage
{
    private readonly MainViewModel _viewModel = new();
    private readonly OrderDraftViewModel _draft = new();
    private HttpClient? _draftClient;
    private bool _editingNote;

    public MainPage()
    {
        InitializeComponent();

        ReceiptPanel.BindingContext = _draft;
        QuantityPanel.BindingContext = _draft;
        BindingContext = _viewModel;

        ArticlesView.ArticleTapped += Article_Tapped;
        _viewModel.SessionExpired += OnSessionExpired;
        OrdersOverlay.SessionExpired += OnOrdersSessionExpired;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();

        if (!ReferenceEquals(_draftClient, CaupoSession.Client))
        {
            _draft.Clear();
            _draftClient = CaupoSession.Client;
        }

        await LoadArticlesAsync();
    }

    private async Task LoadArticlesAsync()
    {
        await _viewModel.LoadAsync();

        if (!CaupoSession.IsAuthenticated)
            OnSessionExpired();
    }

    private void OnOrdersSessionExpired()
    {
        CaupoSession.Clear();
        _viewModel.Reset();
        OnSessionExpired();
    }

    private void OnSessionExpired()
    {
        OrdersOverlay.Close();
        _draft.Clear();
        _draftClient = null;
        ShowLogin();
    }

    private static void ShowLogin()
    {
        if (Shell.Current is AppShell shell)
            shell.ShowLogin();
    }

    private async void Orders_Clicked(object? sender, EventArgs e)
    {
        await OrdersOverlay.OpenAsync();
    }

    protected override bool OnBackButtonPressed()
    {
        if (OrdersOverlay.IsVisible)
        {
            OrdersOverlay.Close();
            return true;
        }

        return base.OnBackButtonPressed();
    }

    private void Article_Tapped(object? sender, Artikl artikl)
    {
        if (!CaupoSession.IsAuthenticated || !ReferenceEquals(_draftClient, CaupoSession.Client))
            return;

        var aktuelniArtikl = _viewModel.PrikazaniArtikli.FirstOrDefault(a => a.IdArtikla == artikl.IdArtikla);
        if (aktuelniArtikl != null)
            _draft.DodajArtikl(aktuelniArtikl);
    }

    private void ReceiptItem_Tapped(object? sender, EventArgs e)
    {
        if (sender is Grid { BindingContext: StavkaNarudzbe stavka })
            _draft.SmanjiStavku(stavka);
    }

    private async void ReceiptItem_LongPressed(object? sender, EventArgs e)
    {
        if (_editingNote || sender is not Grid { BindingContext: StavkaNarudzbe stavka } || !_draft.Stavke.Contains(stavka))
            return;

        _editingNote = true;

        try
        {
            string? napomena = await DisplayPromptAsync(stavka.Naziv, "Napomena", accept: "Spremi",
                cancel: "Odustani", placeholder: "Unesite napomenu", initialValue: stavka.Napomena);

            if (napomena != null && _draft.Stavke.Contains(stavka))
                stavka.PostaviNapomenu(napomena);
        }
        finally
        {
            _editingNote = false;
        }
    }

    private void DecreaseQuantity_Clicked(object? sender, EventArgs e) => _draft.SmanjiKolicinuZaUnos();

    private void IncreaseQuantity_Clicked(object? sender, EventArgs e) => _draft.PovecajKolicinuZaUnos();

    private void ArticleType_Clicked(object? sender, EventArgs e)
    {
        if (sender is not Button button || !int.TryParse(button.CommandParameter?.ToString(), out int type))
            return;

        if (_viewModel.SelectedType == type)
            return;

        _viewModel.SelectedType = type;
    }

    private async void Retry_Clicked(object? sender, EventArgs e)
    {
        await LoadArticlesAsync();
    }
}