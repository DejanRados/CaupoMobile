using System.Diagnostics;
using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Maui.Platform;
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
    private IDisposable? _transferRequestSubscription, _transferResultSubscription, _turnoverSubscription, _receiptReconnectSubscription;
    private OrderApprovalNotice? _incomingMerge;
    private Guid? _lastMergeResult;

    private const int MinimumReceiptTapMilliseconds = 200;
    private long _receiptPressedAt;
    private bool _issuingReceipt, _receiptNeedsReview;
    private ReceiptSubmission? _pendingReceipt;
    private bool ReceiptLocked => _receiptNeedsReview || _pendingReceipt != null;
    private Task<List<OrderBuyer>>? _buyersTask;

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

        PaymentPicker.ItemsSource = new[] { "Gotovina", "Kartica", "Ček", "Virman" };
        PaymentPicker.SelectedIndex = 0;

        _draft.Stavke.CollectionChanged += (_, _) =>
        {
            if (_draft.Stavke.Count == 0)
                ResetReceiptOptions();

            UpdateReceiptControls();
        };

        ArticlesView.ArticleTapped += Article_Tapped;
        _viewModel.SessionExpired += OnSessionExpired;
        OrdersOverlay.SessionExpired += OnOrdersSessionExpired;

        UpdateReceiptControls();
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();

        if (!ReferenceEquals(_draftClient, CaupoSession.Client))
        {
            _draftClient = CaupoSession.Client;
            CloseArticleSearch();
            ResetReceiptSession();
            _draft.Clear();
        }

        AttachMergeNotifications();
        await LoadArticlesAsync();

        if (CaupoSession.Client is not HttpClient client || !CaupoSession.IsAuthenticated)
            return;

        var token = CaupoSession.Lifetime;

        try
        {
            await LoadDirectBuyersAsync(client, token);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            if (IsCurrentReceiptSession(client, token))
                OnOrdersSessionExpired();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CAUPO BUYERS] {ex.Message}");
        }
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

        _draftClient = null;
        CloseArticleSearch();
        ResetReceiptSession();
        _draft.Clear();

        ShowLogin();
    }

    private static void ShowLogin()
    {
        if (Shell.Current is AppShell shell)
            shell.ShowLogin();
    }

    private async void Orders_Clicked(object? sender, EventArgs e)
    {
        if (_issuingReceipt || ReceiptLocked || _editingNote)
            return;

        await HideArticleSearchKeyboardAsync();
        await OrdersOverlay.OpenAsync(_draft);
    }

    protected override bool OnBackButtonPressed()
    {
        if (MergeOverlay.IsVisible || _issuingReceipt || ReceiptLocked)
            return true;

        if (OrdersOverlay.IsVisible)
        {
            OrdersOverlay.Back();
            return true;
        }

        if (ArticleSearchPanel.IsVisible)
        {
            CloseArticleSearch();
            return true;
        }

        return base.OnBackButtonPressed();
    }

    // =====================================================
    // DIREKTNO IZDAVANJE RAČUNA
    // =====================================================

    private void Input_HandlerChanged(object? sender, EventArgs e)
    {
        if (sender is not VisualElement element || element.Handler?.PlatformView is not Android.Widget.EditText native)
            return;

        native.BackgroundTintList = Android.Content.Res.ColorStateList.ValueOf(Android.Graphics.Color.Transparent);

        int right = element is Picker ? (int)Math.Ceiling(22 * (native.Resources?.DisplayMetrics?.Density ?? 1f)) : 0;

        native.SetPadding(0, 0, right, 0);

        if (ReferenceEquals(element, ArticleSearchEntry))
            native.InputType = Android.Text.InputTypes.ClassText | Android.Text.InputTypes.TextVariationVisiblePassword;
    }

    private bool IsCurrentReceiptSession(HttpClient client, CancellationToken token) =>
        !token.IsCancellationRequested && CaupoSession.IsAuthenticated &&
        ReferenceEquals(_draftClient, client) && ReferenceEquals(CaupoSession.Client, client);

    private async Task LoadDirectBuyersAsync(HttpClient client, CancellationToken token)
    {
        if (BuyerPicker.ItemsSource != null)
            return;

        var task = _buyersTask ??= OrderViewModel.LoadBuyersAsync(client, token);

        try
        {
            var buyers = await task;

            if (!IsCurrentReceiptSession(client, token) || BuyerPicker.ItemsSource != null)
                return;

            BuyerPicker.ItemsSource = buyers;
            SelectDefaultBuyer();
        }
        catch
        {
            if (ReferenceEquals(_buyersTask, task))
                _buyersTask = null;

            throw;
        }
    }

    private void SelectDefaultBuyer()
    {
        BuyerPicker.SelectedItem = (BuyerPicker.ItemsSource as IEnumerable<OrderBuyer>)?
            .FirstOrDefault(x => string.Equals(x.Kupac?.Trim(), "Gradjani", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(x.Kupac?.Trim(), "Građani", StringComparison.OrdinalIgnoreCase));
    }

    private void ResetReceiptOptions()
    {
        PaymentPicker.SelectedIndex = 0;
        SelectDefaultBuyer();
    }

    private void ResetReceiptSession()
    {
        _buyersTask = null;
        _issuingReceipt = false;
        _receiptNeedsReview = false;
        _pendingReceipt = null;
        _receiptPressedAt = 0;

        BuyerPicker.ItemsSource = null;

        ResetReceiptOptions();
        SetReceiptProgress(false);
        UpdateReceiptControls();
    }

    private void UpdateReceiptControls()
    {
        SaleContent.IsEnabled = !_issuingReceipt;

        ReceiptPanel.IsEnabled = !ReceiptLocked;
        ArticlesView.IsEnabled = !ReceiptLocked;
        OrdersButton.IsEnabled = !ReceiptLocked;
        PaymentPanel.IsEnabled = !ReceiptLocked;
    }

    private void SetReceiptProgress(bool visible)
    {
        ReceiptBusyOverlay.IsVisible = visible;
        ReceiptBusyIndicator.IsRunning = visible;
    }

    private void Receipt_Pressed(object? sender, EventArgs e)
    {
        _receiptPressedAt = Stopwatch.GetTimestamp();
    }

    private async void Receipt_Clicked(object? sender, EventArgs e)
    {
        long pressedAt = _receiptPressedAt;
        _receiptPressedAt = 0;

        if (pressedAt == 0 || Stopwatch.GetElapsedTime(pressedAt).TotalMilliseconds < MinimumReceiptTapMilliseconds)
            return;

        await HideArticleSearchKeyboardAsync();
        await ProcessReceiptAsync();
    }

    private async Task ProcessReceiptAsync(bool statusOnly = false)
    {
        if (_issuingReceipt || _draft.Stavke.Count == 0 ||
            CaupoSession.Client is not HttpClient client || !CaupoSession.IsAuthenticated)
            return;

        if (!statusOnly && (_editingNote || MergeOverlay.IsVisible || OrdersOverlay.IsVisible))
            return;

        if (statusOnly && (_pendingReceipt == null || !_pendingReceipt.TryBeginStatusCheck()))
            return;

        var token = CaupoSession.Lifetime;

        if (!IsCurrentReceiptSession(client, token))
            return;

        _issuingReceipt = true;
        UpdateReceiptControls();

        try
        {
            if (_receiptNeedsReview)
            {
                await ReviewDirectReceiptAsync(client, token);
                return;
            }

            if (_pendingReceipt == null)
            {
                await LoadDirectBuyersAsync(client, token);

                if (!IsCurrentReceiptSession(client, token))
                    return;

                int payment = PaymentPicker.SelectedIndex;

                if (payment is < 0 or > 3)
                {
                    await DisplayAlertAsync("Račun", "Odaberite način plaćanja.", "U redu");
                    return;
                }

                if (BuyerPicker.SelectedItem is not OrderBuyer buyer)
                {
                    await DisplayAlertAsync("Račun", "Odaberite kupca.", "U redu");
                    return;
                }

                _pendingReceipt = OrderViewModel.CreateDirectReceipt(_draft.Stavke, buyer.IdKupca, payment);
            }

            if (!statusOnly)
            {
                _pendingReceipt!.RequestStatusCheck();
                SetReceiptProgress(true);
            }

            using var fiscalClient = CaupoApiClient.CreateClient(client.BaseAddress!.Host, client.BaseAddress.Port, ConnectionSettings.Fingerprint);

            fiscalClient.DefaultRequestHeaders.Authorization = client.DefaultRequestHeaders.Authorization;
            fiscalClient.Timeout = TimeSpan.FromSeconds(90);

            var result = await OrderViewModel.IssueAsync(fiscalClient, _pendingReceipt!, token, statusOnly);

            if (!IsCurrentReceiptSession(client, token))
                return;

            _receiptNeedsReview = result.NeedsReview;

            if (!result.Retry)
                _pendingReceipt = null;

            if (result.Finalized)
            {
                _draft.Clear();
                ResetReceiptOptions();
            }

            SetReceiptProgress(false);

            if (result.Finalized && string.IsNullOrWhiteSpace(result.Message))
                ShowToast("Račun je uspješno izdan.");
            else if (!string.IsNullOrWhiteSpace(result.Message))
                await DisplayAlertAsync("Račun", result.Message, "U redu");
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            if (IsCurrentReceiptSession(client, token))
            {
                if (_pendingReceipt != null)
                    await DisplayAlertAsync("Račun", OrderViewModel.ReviewMessage, "U redu");

                OnOrdersSessionExpired();
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CAUPO RECEIPT] {ex}");

            if (IsCurrentReceiptSession(client, token))
            {
                SetReceiptProgress(false);

                string message = _pendingReceipt != null
                    ? OrderViewModel.RetryMessage
                    : "Nije moguće povezivanje sa glavnom kasom.";

                if (!statusOnly)
                    await DisplayAlertAsync("Račun", message, "U redu");
            }
        }
        finally
        {
            if (IsCurrentReceiptSession(client, token))
            {
                _issuingReceipt = false;
                SetReceiptProgress(false);
                UpdateReceiptControls();

                // Provjera tek nakon potvrde poruke o prekidu veze.
                if (_pendingReceipt != null)
                    await ProcessReceiptAsync(true);
            }
        }
    }

    private async Task ReviewDirectReceiptAsync(HttpClient client, CancellationToken token)
    {
        string? result = await DisplayActionSheetAsync(
            OrderViewModel.ReviewMessage, "Odustani", null, "Račun je izdan", "Račun nije izdan");

        if (!IsCurrentReceiptSession(client, token))
            return;

        if (result == "Račun je izdan")
        {
            _receiptNeedsReview = false;
            _draft.Clear();
            ResetReceiptOptions();
        }
        else if (result == "Račun nije izdan")
        {
            _receiptNeedsReview = false;
        }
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

        _turnoverSubscription = hub.On<decimal>("WaiterTurnoverChanged", amount =>
            MainThread.BeginInvokeOnMainThread(() =>
            {
                if (IsCurrentMergeHub(hub) && hub.State == HubConnectionState.Connected)
                    TurnoverLabel.Text = amount.ToString("F2", CultureInfo.InvariantCulture);
            }));

        _receiptReconnectSubscription = hub.On<OrderChanges>("OrdersChanged", changes =>
            MainThread.BeginInvokeOnMainThread(async () =>
            {
                if (changes.All && IsCurrentMergeHub(hub))
                {
                    _pendingReceipt?.RequestStatusCheck();
                    await ProcessReceiptAsync(true);
                }
            }));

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

        _receiptReconnectSubscription?.Dispose();
        _receiptReconnectSubscription = null;

        _turnoverSubscription?.Dispose();
        _turnoverSubscription = null;
        TurnoverLabel.Text = "—";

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
            {
                TurnoverLabel.Text = "—";
                HideMergeRequest();
            }
        });

        return Task.CompletedTask;
    }

    // =====================================================
    // SPAJANJE NARUDŽBI I PROMJENA KONOBARA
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
                ShowToast("Odluka nije potvrđena. Provjerite stanje stolova.");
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
            ShowToast(result.Message);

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

    internal static void ShowToast(string message) =>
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

    private async void Article_Tapped(object? sender, Artikl artikl)
    {
        if (_issuingReceipt || ReceiptLocked || !CaupoSession.IsAuthenticated ||
            !ReferenceEquals(_draftClient, CaupoSession.Client))
            return;

        var aktuelniArtikl = _viewModel.PrikazaniArtikli.FirstOrDefault(a => a.IdArtikla == artikl.IdArtikla);

        if (aktuelniArtikl != null)
        {
            _draft.DodajArtikl(aktuelniArtikl);
            await HideArticleSearchKeyboardAsync();
        }
    }

    private void ReceiptItem_Tapped(object? sender, EventArgs e)
    {
        if (_issuingReceipt || ReceiptLocked)
            return;

        if (sender is Grid { BindingContext: StavkaNarudzbe stavka })
            _draft.SmanjiStavku(stavka);
    }

    private async void ReceiptItem_LongPressed(object? sender, EventArgs e)
    {
        if (_issuingReceipt || ReceiptLocked || _editingNote ||
            sender is not Grid { BindingContext: StavkaNarudzbe stavka } || !_draft.Stavke.Contains(stavka))
            return;

        _editingNote = true;
        UpdateReceiptControls();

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
            UpdateReceiptControls();
        }
    }

    private void DecreaseQuantity_Clicked(object? sender, EventArgs e)
    {
        if (!_issuingReceipt && !ReceiptLocked)
            _draft.SmanjiKolicinuZaUnos();
    }

    private void IncreaseQuantity_Clicked(object? sender, EventArgs e)
    {
        if (!_issuingReceipt && !ReceiptLocked)
            _draft.PovecajKolicinuZaUnos();
    }

    // =====================================================
    // PRETRAGA ARTIKALA
    // =====================================================

    private void OpenArticleSearch_Clicked(object? sender, EventArgs e)
    {
        if (_issuingReceipt || ReceiptLocked)
            return;

        ArticleTypePanel.IsVisible = false;
        ArticleSearchPanel.IsVisible = true;

        ArticleSearchEntry.Dispatcher.Dispatch(() =>
        {
            if (ArticleSearchPanel.IsVisible)
                ArticleSearchEntry.Focus();
        });
    }

    private void ArticleSearch_Focused(object? sender, FocusEventArgs e)
    {
        ArticleSearchEntry.Dispatcher.Dispatch(async () =>
        {
            if (!ArticleSearchPanel.IsVisible || !ArticleSearchEntry.IsEnabled || !ArticleSearchEntry.IsFocused)
                return;

            if (!ArticleSearchEntry.IsSoftInputShowing())
                await ArticleSearchEntry.ShowSoftInputAsync(CancellationToken.None);

            ArticleSearchEntry.CursorPosition = 0;
            ArticleSearchEntry.SelectionLength = ArticleSearchEntry.Text?.Length ?? 0;
        });
    }

    private void ArticleSearch_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (ArticleSearchPanel.IsVisible)
            _viewModel.SearchText = e.NewTextValue ?? string.Empty;
    }

    private async Task HideArticleSearchKeyboardAsync()
    {
        if (!ArticleSearchPanel.IsVisible)
            return;

        if (ArticleSearchEntry.IsSoftInputShowing())
            await ArticleSearchEntry.HideSoftInputAsync(CancellationToken.None);

        ArticleSearchEntry.Unfocus();
    }

    private async void ArticleSearch_Completed(object? sender, EventArgs e) =>
        await HideArticleSearchKeyboardAsync();

    private async void CloseArticleSearch_Clicked(object? sender, EventArgs e)
    {
        await HideArticleSearchKeyboardAsync();
        CloseArticleSearch();
    }

    private void CloseArticleSearch()
    {
        ArticleSearchEntry.Unfocus();
        ArticleSearchPanel.IsVisible = false;
        ArticleTypePanel.IsVisible = true;
        ArticleSearchEntry.Text = string.Empty;
        _viewModel.SearchText = string.Empty;
    }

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