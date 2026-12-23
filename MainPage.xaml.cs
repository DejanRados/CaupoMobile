using System.Diagnostics;
using System.Globalization;
using Microsoft.AspNetCore.SignalR.Client;
using CaupoMobile.Models;
using CaupoMobile.Services;
using CaupoMobile.ViewModels;

namespace CaupoMobile;

public partial class MainPage : ContentPage
{
    private readonly MainViewModel _viewModel = new();
    private readonly OrderDraftViewModel _draft = new();
    private HttpClient? _draftClient;
    private bool _editingNote, _decidingMerge, _hasMergeResult;
    private HubConnection? _mergeHub;
    private IDisposable? _mergeRequestSubscription, _mergeResultSubscription;
    private IDisposable? _transferRequestSubscription, _transferResultSubscription;
    private OrderApprovalNotice? _incomingMerge;
    private Guid? _lastMergeResult;

    private sealed record KitchenNotice(Guid NotificationId, string Message);

    private readonly List<KitchenNotice> _kitchenNotifications = new();
    private IDisposable? _kitchenSubscription, _kitchenRemovedSubscription;
    private Guid? _shownKitchenId, _acknowledgingKitchenId;
    private Android.Media.ToneGenerator? _kitchenTone;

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

        AttachMergeNotifications();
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
        DetachMergeNotifications();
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
        await OrdersOverlay.OpenAsync(_draft);
    }

    protected override bool OnBackButtonPressed()
    {
        if (MergeOverlay.IsVisible)
            return true;

        if (OrdersOverlay.IsVisible)
        {
            OrdersOverlay.Back();
            return true;
        }

        return base.OnBackButtonPressed();
    }

    // =====================================================
    // SIGNALR NOTIFIKACIJE
    // =====================================================

    private void AttachMergeNotifications()
    {
        var hub = CaupoSession.Updates;

        if (ReferenceEquals(_mergeHub, hub))
            return;

        DetachMergeNotifications();

        if (hub == null)
            return;

        _mergeHub = hub;

        _mergeRequestSubscription = hub.On<OrderApprovalNotice>("OrderMergeRequested", request =>
            MainThread.BeginInvokeOnMainThread(() =>
            {
                if (IsCurrentMergeHub(hub))
                    ShowMergeRequest(request);
            }));

        _mergeResultSubscription = hub.On<OrderApprovalResult>("OrderMergeResolved", result =>
            MainThread.BeginInvokeOnMainThread(async () =>
            {
                if (IsCurrentMergeHub(hub))
                    await ApplyMergeResultAsync(result);
            }));

        _transferRequestSubscription = hub.On<OrderApprovalNotice>("OrderTransferRequested", request =>
            MainThread.BeginInvokeOnMainThread(() =>
            {
                if (IsCurrentMergeHub(hub))
                    ShowMergeRequest(request);
            }));

        _transferResultSubscription = hub.On<OrderApprovalResult>("OrderTransferResolved", result =>
            MainThread.BeginInvokeOnMainThread(async () =>
            {
                if (IsCurrentMergeHub(hub))
                    await ApplyMergeResultAsync(result);
            }));

        _kitchenSubscription = hub.On<KitchenNotice>("KitchenNotification", notification =>
            MainThread.BeginInvokeOnMainThread(() =>
            {
                if (IsCurrentMergeHub(hub))
                    ShowKitchenNotification(notification);
            }));

        _kitchenRemovedSubscription = hub.On<Guid>("KitchenNotificationRemoved", notificationId =>
            MainThread.BeginInvokeOnMainThread(() =>
            {
                if (IsCurrentMergeHub(hub))
                    RemoveKitchenNotification(notificationId);
            }));

        hub.Closed += MergeHub_Closed;
    }

    private void DetachMergeNotifications()
    {
        if (_mergeHub != null)
            _mergeHub.Closed -= MergeHub_Closed;

        _mergeRequestSubscription?.Dispose();
        _mergeResultSubscription?.Dispose();
        _mergeRequestSubscription = _mergeResultSubscription = null;

        _transferRequestSubscription?.Dispose();
        _transferResultSubscription?.Dispose();
        _transferRequestSubscription = _transferResultSubscription = null;

        _mergeHub = null;
        _lastMergeResult = null;
        _hasMergeResult = false;

        _kitchenSubscription?.Dispose();
        _kitchenRemovedSubscription?.Dispose();
        _kitchenSubscription = _kitchenRemovedSubscription = null;
        _kitchenNotifications.Clear();
        _shownKitchenId = _acknowledgingKitchenId = null;
        KitchenStatus.IsVisible = false;

        try
        {
            _kitchenTone?.Release();
            _kitchenTone?.Dispose();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CAUPO KITCHEN SOUND] {ex.Message}");
        }
        finally
        {
            _kitchenTone = null;
        }

        HideMergeRequest();
    }

    private bool IsCurrentMergeHub(HubConnection hub) =>
        ReferenceEquals(_mergeHub, hub) && ReferenceEquals(CaupoSession.Updates, hub) && CaupoSession.IsAuthenticated;

    private Task MergeHub_Closed(Exception? exception)
    {
        var hub = _mergeHub;

        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (hub != null && IsCurrentMergeHub(hub) && hub.State != HubConnectionState.Connected)
                HideMergeRequest();
        });

        return Task.CompletedTask;
    }

    // =====================================================
    // SPAJANJE NARUDZBI I PROMJENA KONOBARA
    // =====================================================

    private void ShowMergeRequest(OrderApprovalNotice request)
    {
        if (_incomingMerge?.RequestId == request.RequestId || _lastMergeResult == request.RequestId)
            return;

        _incomingMerge = request;
        _decidingMerge = false;

        MergeRequestTitle.Text = request.IsWaiterTransfer ? "Promjena konobara" : "Spajanje narudžbi";

        MergeRequestText.Text = request.IsWaiterTransfer
            ? $"{request.SourceWaiter} želi Vam prepustiti narudžbu sa stola {request.SourceTable} ({request.SourceSala})."
            : $"{request.SourceWaiter} želi spojiti narudžbu sa stola {request.SourceTable} ({request.SourceSala}) sa Vašim stolom {request.TargetTable} ({request.TargetSala}).";

        MergeRequestAmount.Text = request.Amount.ToString("F2", CultureInfo.GetCultureInfo("bs-Latn-BA"));
        MergeStatus.IsVisible = false;
        RejectMergeButton.IsEnabled = AcceptMergeButton.IsEnabled = true;

        UpdateMergeOverlay();
    }

    private void HideMergeRequest()
    {
        _incomingMerge = null;
        _decidingMerge = false;
        MergeStatus.IsVisible = false;
        UpdateMergeOverlay();
    }

    private async void RejectMerge_Clicked(object? sender, EventArgs e) => await DecideMergeAsync(false);

    private async void AcceptMerge_Clicked(object? sender, EventArgs e) => await DecideMergeAsync(true);

    private async Task DecideMergeAsync(bool accept)
    {
        if (_decidingMerge || _incomingMerge is not OrderApprovalNotice request || _mergeHub is not HubConnection hub ||
            !IsCurrentMergeHub(hub) || hub.State != HubConnectionState.Connected)
            return;

        if (accept && !OrdersOverlay.CanAcceptMerge)
        {
            MergeStatus.Text = "Sačekajte završetak trenutne operacije.";
            MergeStatus.IsVisible = true;
            return;
        }

        _decidingMerge = true;
        RejectMergeButton.IsEnabled = AcceptMergeButton.IsEnabled = false;
        MergeStatus.Text = accept ? (request.IsWaiterTransfer ? "Preuzimam narudžbu" : "Spajam narudžbe") : "Odbijam zahtjev";
        MergeStatus.IsVisible = true;

        try
        {
            string method = request.IsWaiterTransfer ? "DecideWaiterTransfer" : "DecideOrderMerge";

            var result = await hub.InvokeAsync<OrderApprovalResult>(method, request.RequestId, accept, CaupoSession.Lifetime);

            if (IsCurrentMergeHub(hub))
                await ApplyMergeResultAsync(result);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CAUPO ORDER APPROVAL] {ex.Message}");

            if (IsCurrentMergeHub(hub) && _incomingMerge?.RequestId == request.RequestId)
            {
                HideMergeRequest();
                ShowMergeToast("Odluka nije potvrđena. Provjerite stanje stolova.");
                await OrdersOverlay.RefreshAfterMergeAsync(request.IsWaiterTransfer);
            }
        }
    }

    private async Task ApplyMergeResultAsync(OrderApprovalResult result)
    {
        if (_lastMergeResult == result.RequestId)
            return;

        _lastMergeResult = result.RequestId;
        bool receiver = _incomingMerge?.RequestId == result.RequestId;

        if (receiver)
            HideMergeRequest();

        if (!receiver)
            ShowMergeResult(result.Message, result.IsWaiterTransfer);
        else if (result.Status != "Rejected")
            ShowMergeToast(result.Message);

        if (result.Status == "Accepted")
            await OrdersOverlay.RefreshAfterMergeAsync(result.IsWaiterTransfer);
    }

    private void ShowMergeResult(string message, bool isWaiterTransfer)
    {
        MergeResultTitle.Text = isWaiterTransfer ? "Promjena konobara" : "Spajanje narudžbi";
        MergeResultText.Text = message;
        _hasMergeResult = true;
        UpdateMergeOverlay();
    }

    private void MergeResultOk_Clicked(object? sender, EventArgs e)
    {
        _hasMergeResult = false;
        UpdateMergeOverlay();
    }

    private static void ShowMergeToast(string message) =>
        Android.Widget.Toast.MakeText(Android.App.Application.Context, message, Android.Widget.ToastLength.Long)?.Show();

    // =====================================================
    // PRIKAZ NOTIFIKACIJA
    // =====================================================

    private void UpdateMergeOverlay()
    {
        var kitchen = _kitchenNotifications.FirstOrDefault();

        if (_shownKitchenId != kitchen?.NotificationId)
        {
            _shownKitchenId = kitchen?.NotificationId;
            KitchenNotificationText.Text = kitchen?.Message ?? string.Empty;
            KitchenStatus.IsVisible = false;
        }

        MergeRequestCard.IsVisible = _incomingMerge != null;
        MergeResultCard.IsVisible = _incomingMerge == null && _hasMergeResult;
        KitchenNotificationCard.IsVisible = _incomingMerge == null && !_hasMergeResult && kitchen != null;
        KitchenOkButton.IsEnabled = _acknowledgingKitchenId == null;

        MergeOverlay.IsVisible = MergeRequestCard.IsVisible || MergeResultCard.IsVisible || KitchenNotificationCard.IsVisible;
        OrdersOverlay.IsEnabled = !MergeOverlay.IsVisible;
    }

    // =====================================================
    // KUHINJSKE NOTIFIKACIJE
    // =====================================================

    private void ShowKitchenNotification(KitchenNotice notification)
    {
        if (notification.NotificationId == Guid.Empty || string.IsNullOrWhiteSpace(notification.Message) ||
            _kitchenNotifications.Any(x => x.NotificationId == notification.NotificationId))
            return;

        _kitchenNotifications.Add(notification);
        UpdateMergeOverlay();

        Debug.WriteLine($"[CAUPO KITCHEN] Primljena notifikacija: {notification.NotificationId}");

        try
        {
            _kitchenTone ??= new Android.Media.ToneGenerator(Android.Media.Stream.Notification, 75);
            _kitchenTone.StartTone(Android.Media.Tone.PropBeep2, 300);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CAUPO KITCHEN SOUND] {ex.Message}");
        }
    }

    private void RemoveKitchenNotification(Guid notificationId)
    {
        if (_kitchenNotifications.RemoveAll(x => x.NotificationId == notificationId) > 0)
            UpdateMergeOverlay();
    }

    private void ShowKitchenStatus(string message)
    {
        KitchenStatus.Text = message;
        KitchenStatus.IsVisible = true;
    }

    private async void KitchenOk_Clicked(object? sender, EventArgs e)
    {
        if (_acknowledgingKitchenId != null || _kitchenNotifications.FirstOrDefault() is not KitchenNotice notification)
            return;

        if (_mergeHub is not HubConnection hub || !IsCurrentMergeHub(hub) || hub.State != HubConnectionState.Connected)
        {
            ShowKitchenStatus("Veza sa glavnom kasom nije uspostavljena.");
            return;
        }

        var id = notification.NotificationId;
        _acknowledgingKitchenId = id;
        KitchenOkButton.IsEnabled = false;
        KitchenStatus.IsVisible = false;

        try
        {
            bool acknowledged = await hub.InvokeAsync<bool>("AcknowledgeKitchenNotification", id, CaupoSession.Lifetime);

            if (!IsCurrentMergeHub(hub))
                return;

            if (acknowledged)
            {
                RemoveKitchenNotification(id);
                Debug.WriteLine($"[CAUPO KITCHEN] Potvrđena notifikacija: {id}");
            }
            else if (_shownKitchenId == id)
                ShowKitchenStatus("Potvrda nije uspjela. Pokušajte ponovo.");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CAUPO KITCHEN] Potvrda: {ex.Message}");

            if (IsCurrentMergeHub(hub) && _shownKitchenId == id)
                ShowKitchenStatus("Potvrda nije uspjela. Pokušajte ponovo.");
        }
        finally
        {
            if (IsCurrentMergeHub(hub) && _acknowledgingKitchenId == id)
            {
                _acknowledgingKitchenId = null;
                UpdateMergeOverlay();
            }
        }
    }

    // =====================================================
    // ARTIKLI I STAVKE
    // =====================================================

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