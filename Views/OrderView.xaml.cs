using Android.Content.Res;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using CaupoMobile.Models;
using CaupoMobile.Services;
using CaupoMobile.ViewModels;
using Microsoft.AspNetCore.SignalR.Client;

namespace CaupoMobile.Views;

public partial class OrderView : ContentView
{
    private static readonly CultureInfo BrojFormat = CultureInfo.GetCultureInfo("bs-Latn-BA");
    private readonly OrderViewModel _viewModel = new();
    private HttpClient? _client;
    private string _sala = string.Empty;
    private int _idStola;
    private bool _ready, _receiptNeedsReview, _refreshPending, _refreshing;
    private CancellationTokenSource? _orderLifetime;
    private IDisposable? _orderSubscription;

    private bool _busy;
    private ReceiptSubmission? _pendingReceipt;
    public bool IsBusy => _busy || _pendingReceipt != null;
    public event Action? CloseRequested;
    public event Action? SessionExpired;
    public event Action? OrderUnavailable;

    public OrderView()
    {
        InitializeComponent();

        OrderList.ItemsSource = _viewModel.Stavke;
        GuestList.ItemsSource = _viewModel.GostStavke;
        PaymentPicker.ItemsSource = new[] { "Gotovina", "Kartica", "Ček", "Virman" };
    }

    private void Input_HandlerChanged(object? sender, EventArgs e)
    {
        if (sender is not VisualElement element || element.Handler?.PlatformView is not Android.Widget.EditText native)
            return;

        native.BackgroundTintList = ColorStateList.ValueOf(Android.Graphics.Color.Transparent);

        int right = element is Picker ? (int)Math.Ceiling(22 * (native.Resources?.DisplayMetrics?.Density ?? 1f)) : 0;

        native.SetPadding(0, 0, right, 0);
    }

    // =====================================================
    // OTVARANJE NARUDŽBE
    // =====================================================

    public async Task OpenAsync(Sala sala, Sto sto)
    {
        if (CaupoSession.Client is not HttpClient client || !CaupoSession.IsAuthenticated)
            return;

        if (IsVisible && ReferenceEquals(_client, client) && _sala == sala.Name && _idStola == sto.Id)
        {
            await RefreshFromSignalAsync();
            return;
        }

        Close();

        _orderLifetime = CancellationTokenSource.CreateLinkedTokenSource(CaupoSession.Lifetime);
        var token = _orderLifetime.Token;

        _client = client;
        _sala = sala.Name;
        _idStola = sto.Id;

        TableLabel.Text = sto.PrikazNaziva;
        SalaLabel.Text = sala.PrikazNaziva;
        QuantityEntry.Text = "1";
        PaymentPicker.SelectedIndex = 0;
        BuyerPicker.ItemsSource = null;

        IsVisible = true;

        SetBusy(true, "Učitavam narudžbu");

        if (CaupoSession.Updates is HubConnection hub)
        {
            _orderSubscription = hub.On<OrderChanges>("OrdersChanged", changes =>
                MainThread.BeginInvokeOnMainThread(async () =>
                {
                    if (!IsCurrent(client, token) || !ReferenceEquals(CaupoSession.Updates, hub))
                        return;

                    if (changes.All)
                    {
                        _pendingReceipt?.RequestStatusCheck();
                        await ProcessReceiptAsync(true);
                    }

                    if (IsCurrent(client, token) && (changes.All || changes.Tables.Any(x => x.Sala == _sala && x.IdStola == _idStola)))
                        await RefreshFromSignalAsync();
                }));
        }

        bool close = false;

        try
        {
            await _viewModel.LoadAsync(client, _sala, _idStola, token);

            if (!IsCurrent(client, token))
                return;

            if (!_viewModel.ImaStavki)
            {
                close = true;
                await NotifyAsync("Sto nema otvorenu narudžbu.");
                return;
            }

            var buyers = await OrderViewModel.LoadBuyersAsync(client, token);

            if (!IsCurrent(client, token))
                return;

            BuyerPicker.ItemsSource = buyers;

            BuyerPicker.SelectedItem = buyers.FirstOrDefault(x => string.Equals(x.Kupac?.Trim(), "Gradjani",
                StringComparison.OrdinalIgnoreCase)) ?? buyers.FirstOrDefault();

            _ready = true;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            if (IsCurrent(client, token))
                SessionExpired?.Invoke();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CAUPO ORDER DETAIL] {ex}");

            if (IsCurrent(client, token))
            {
                close = true;

                await NotifyAsync(ex is InvalidOperationException ||
                    ex is HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.NotFound }
                    ? ex.Message : "Narudžbu nije moguće učitati.");
            }
        }
        finally
        {
            if (IsCurrent(client, token))
            {
                SetBusy(false);

                if (close)
                    CloseRequested?.Invoke();
                else
                    await DrainRefreshAsync();
            }
        }
    }

    public void Close()
    {
        _orderSubscription?.Dispose();
        _orderSubscription = null;
        _orderLifetime?.Cancel();
        _orderLifetime?.Dispose();
        _orderLifetime = null;

        _client = null;
        _ready = _receiptNeedsReview = _refreshPending = _refreshing = false;
        _pendingReceipt = null;

        _viewModel.Clear();

        IsVisible = false;

        SetBusy(false);
    }

    private bool IsCurrent(HttpClient client, CancellationToken token) =>
        !token.IsCancellationRequested && IsVisible && ReferenceEquals(_client, client) &&
        ReferenceEquals(CaupoSession.Client, client);

    // =====================================================
    // SIGNALR OSVJEŽAVANJE NARUDŽBE
    // =====================================================

    public Task RefreshFromSignalAsync()
    {
        if (!IsVisible || _client == null)
            return Task.CompletedTask;

        _refreshPending = true;
        Refresh();

        return DrainRefreshAsync();
    }

    private async Task DrainRefreshAsync()
    {
        if (!_refreshPending || _refreshing || IsBusy || !_ready || _client is not HttpClient client || _orderLifetime == null)
            return;

        var token = _orderLifetime.Token;
        _refreshing = true;
        Refresh();

        bool unavailable = false;

        try
        {
            while (_refreshPending && !IsBusy && IsCurrent(client, token))
            {
                _refreshPending = false;

                bool splitChanged = await _viewModel.RefreshAsync(client, _sala, _idStola, token);

                if (!IsCurrent(client, token))
                    return;

                if (!_viewModel.ImaStavki)
                {
                    unavailable = true;
                    break;
                }

                Refresh();

                if (splitChanged)
                    await NotifyAsync("Podjela računa je ažurirana zbog izmjene izdvojenih stavki. Provjerite podjelu prije izdavanja računa.");
            }
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            if (IsCurrent(client, token))
                SessionExpired?.Invoke();
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        {
            unavailable = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CAUPO ORDER SYNC] {ex.Message}");

            if (IsCurrent(client, token))
            {
                _refreshPending = true;
                await NotifyAsync("Narudžbu nije moguće osvježiti. Ponovo otvorite sto.");
            }
        }
        finally
        {
            if (IsCurrent(client, token))
            {
                _refreshing = false;

                if (unavailable)
                {
                    _ready = false;
                    Refresh();

                    if (OrderUnavailable != null)
                        OrderUnavailable.Invoke();
                    else
                        CloseRequested?.Invoke();
                }
                else
                    Refresh();
            }
        }
    }

    // =====================================================
    // PRIKAZ NARUDŽBE
    // =====================================================

    private void Refresh()
    {
        bool split = _viewModel.ImaPodjelu;

        GuestRow.Height = split ? GridLength.Star : new GridLength(0);
        GuestPanel.IsVisible = split;

        OrderTotal.Text = _viewModel.Ukupno.ToString("F2", BrojFormat);
        GuestTotal.Text = _viewModel.GostUkupno.ToString("F2", BrojFormat);

        ReceiptButton.IsEnabled = _ready && !_busy && !_refreshing &&
            (_pendingReceipt != null || (!_refreshPending && !_receiptNeedsReview && _viewModel.ImaStavki));

        PaymentPicker.IsEnabled = BuyerPicker.IsEnabled = QuantityEntry.IsEnabled = _pendingReceipt == null;
    }

    private void SetBusy(bool busy, string message = "", bool showProgress = true)
    {
        _busy = busy;

        OrderContent.IsEnabled = !busy;
        BusyLabel.Text = message;
        BusyOverlay.IsVisible = busy && showProgress;
        BusyIndicator.IsRunning = busy && showProgress;

        Refresh();
    }

    private bool TryQuantity(out decimal quantity) =>
        decimal.TryParse(QuantityEntry.Text?.Trim().Replace(',', '.'), NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out quantity) && quantity > 0m;

    private void Decrease_Clicked(object? sender, EventArgs e)
    {
        if (IsBusy)
            return;

        if (!TryQuantity(out decimal quantity))
            quantity = 1m;

        QuantityEntry.Text = Math.Max(1m, quantity - 1m).ToString("0.###", BrojFormat);
    }

    private void Increase_Clicked(object? sender, EventArgs e)
    {
        if (IsBusy)
            return;

        if (!TryQuantity(out decimal quantity))
            quantity = 1m;

        if (quantity < 999999m)
            QuantityEntry.Text = (quantity + 1m).ToString("0.###", BrojFormat);
    }

    private async void Row_Tapped(object? sender, EventArgs e)
    {
        if (IsBusy || !_ready || sender is not Grid { BindingContext: OrderRow row })
            return;

        if (!TryQuantity(out decimal quantity))
        {
            await NotifyAsync("Unesite ispravnu količinu.");
            return;
        }

        QuantityEntry.Unfocus();

        _viewModel.Transfer(row, quantity);

        Refresh();
    }

    // =====================================================
    // IZDAVANJE RAČUNA
    // =====================================================

    private async void Receipt_Clicked(object? sender, EventArgs e) => await ProcessReceiptAsync();

    private async Task ProcessReceiptAsync(bool statusOnly = false)
    {
        if (_busy || !_ready || _refreshing ||
            (_pendingReceipt == null && (_refreshPending || _receiptNeedsReview || !_viewModel.ImaStavki)) ||
            _client is not HttpClient client || _orderLifetime == null)
            return;

        if (statusOnly && (_pendingReceipt == null || !_pendingReceipt.TryBeginStatusCheck()))
            return;

        if (_pendingReceipt == null)
        {
            int payment = PaymentPicker.SelectedIndex;

            if (payment is < 0 or > 3 || (BuyerPicker.ItemsSource?.Count > 0 && BuyerPicker.SelectedItem == null))
            {
                await NotifyAsync("Odaberite način plaćanja i kupca.");
                return;
            }

            int? buyer = (BuyerPicker.SelectedItem as OrderBuyer)?.IdKupca;
            _pendingReceipt = _viewModel.CreateOrderReceipt(_sala, _idStola, buyer, payment);
        }

        var token = _orderLifetime.Token;

        QuantityEntry.Unfocus();

        if (!statusOnly)
            _pendingReceipt!.RequestStatusCheck();

        SetBusy(true, "Izdajem račun", !statusOnly);

        bool close = false;
        bool finalized = false;

        try
        {
            using var fiscalClient = CaupoApiClient.CreateClient(client.BaseAddress!.Host, client.BaseAddress.Port, ConnectionSettings.Fingerprint);

            fiscalClient.DefaultRequestHeaders.Authorization = client.DefaultRequestHeaders.Authorization;
            fiscalClient.Timeout = TimeSpan.FromSeconds(90);

            var result = await OrderViewModel.IssueAsync(fiscalClient, _pendingReceipt!, token, statusOnly);

            if (!IsCurrent(client, token))
                return;

            _receiptNeedsReview = result.NeedsReview;
            finalized = result.Finalized;

            if (!result.Retry)
                _pendingReceipt = null;

            if (finalized && string.IsNullOrWhiteSpace(result.Message))
                MainPage.ShowToast("Račun je uspješno izdan.");
            else if (!string.IsNullOrWhiteSpace(result.Message))
                await NotifyAsync(result.Message);

            if (finalized)
            {
                BusyLabel.Text = "Osvježavam narudžbu";
                _refreshPending = false;

                await _viewModel.LoadAsync(client, _sala, _idStola, token);

                if (!IsCurrent(client, token))
                    return;

                close = !_viewModel.ImaStavki;
                QuantityEntry.Text = "1";

                Refresh();
            }
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            if (IsCurrent(client, token))
            {
                if (_pendingReceipt != null)
                    await NotifyAsync(OrderViewModel.ReviewMessage);

                SessionExpired?.Invoke();
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CAUPO RECEIPT] {ex}");

            if (IsCurrent(client, token))
            {
                if (finalized)
                    _receiptNeedsReview = true;

                if (!statusOnly || finalized)
                    await NotifyAsync(finalized ? "Račun je izdan, ali narudžba nije osvježena. Ponovo otvorite sto." :
                        _pendingReceipt != null ? OrderViewModel.RetryMessage :
                        "Nije moguće povezivanje sa glavnom kasom.");
            }
        }
        finally
        {
            if (IsCurrent(client, token))
            {
                SetBusy(false);

                if (close)
                    CloseRequested?.Invoke();
                else if (_pendingReceipt != null)
                    await ProcessReceiptAsync(true);
                else
                    await DrainRefreshAsync();
            }
        }
    }

    // =====================================================
    // PONAVLJANJE BLOKOVA
    // =====================================================

    private async void Sank_Clicked(object? sender, EventArgs e) => await ReprintAsync(0);

    private async void Kuhinja_Clicked(object? sender, EventArgs e) => await ReprintAsync(1);

    private async Task ReprintAsync(int proizvod)
    {
        if (IsBusy || !_ready || _refreshing || _refreshPending || !_viewModel.ImaStavki ||
            _client is not HttpClient client || _orderLifetime == null)
            return;

        var token = _orderLifetime.Token;

        SetBusy(true, "Ponavljam blok");

        try
        {
            string message = await OrderViewModel.ReprintAsync(client, _sala, _idStola, proizvod, token);

            if (IsCurrent(client, token))
                await NotifyAsync(message);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            if (IsCurrent(client, token))
                SessionExpired?.Invoke();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CAUPO BLOCK] {ex}");

            if (IsCurrent(client, token))
                await NotifyAsync("Ispis bloka nije potvrđen. Provjerite štampač.");
        }
        finally
        {
            if (IsCurrent(client, token))
            {
                SetBusy(false);
                await DrainRefreshAsync();
            }
        }
    }

    private static async Task NotifyAsync(string message)
    {
        if (Shell.Current?.CurrentPage is Page page)
            await page.DisplayAlertAsync("Narudžba", message, "U redu");
    }

    private void Back_Clicked(object? sender, EventArgs e)
    {
        if (!IsBusy)
            CloseRequested?.Invoke();
    }
}