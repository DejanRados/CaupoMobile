using System.Diagnostics;
using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.SignalR.Client;
using CaupoMobile.Models;
using CaupoMobile.Services;
using CaupoMobile.ViewModels;
using Microsoft.Maui.Graphics;
using Microsoft.Maui.Controls.Shapes;
using MotionEvent = Android.Views.MotionEvent;
using MotionEventActions = Android.Views.MotionEventActions;
using AndroidView = Android.Views.View;

namespace CaupoMobile.Views;

public partial class OrdersView : ContentView
{
    private static readonly CultureInfo BrojFormat = CultureInfo.GetCultureInfo("bs-Latn-BA");
    private readonly OrdersViewModel _viewModel = new();
    private CancellationTokenSource? _load;
    private bool _ready, _detailFromDraft;
    private MainActivity? _activity;
    private OrderDraftViewModel? _draft;
    private (Sala Sala, Sto Sto)? _moveSource;
    private bool _mergeMode, _refreshAfterMergePending;
    private bool _mapRefreshPending, _layoutRefreshPending, _mapRefreshing;
    private IDisposable? _ordersSubscription, _layoutSubscription;
    private (Sala Sala, Sto Sto, OrdersViewModel.OrderSubmission Request)? _pendingOrder;
    private bool _orderStatusRequested, _orderNeedsReview;

    private const double MapMargin = 6;
    private double _mapWidth, _mapHeight, _mapZoom = 1, _minZoom = 1;
    private double _lastSpan;
    private bool _pinchArmed, _pinching;

    public bool IsSaving { get; private set; }
    public bool CanAcceptMerge => !IsSaving && _pendingOrder == null && !OrderDetail.IsBusy;
    public event Action? SessionExpired;

    public OrdersView()
    {
        InitializeComponent();

        OrderDetail.CloseRequested += Back;

        OrderDetail.OrderUnavailable += async () =>
        {
            var draft = _draft;
            Close();

            if (draft != null)
                await OpenAsync(draft);
        };

        OrderDetail.SessionExpired += () =>
        {
            Close();
            SessionExpired?.Invoke();
        };
    }

    public async Task OpenAsync(OrderDraftViewModel draft)
    {
        if (IsVisible || CaupoSession.Client is not HttpClient client || !CaupoSession.IsAuthenticated)
            return;

        var load = CancellationTokenSource.CreateLinkedTokenSource(CaupoSession.Lifetime);

        _load = load;
        var token = load.Token;
        _draft = draft;
        MapContent.IsVisible = true;

        _ready = false;
        _mapZoom = 1;
        _minZoom = 1;
        _pinchArmed = _pinching = false;

        _activity = Microsoft.Maui.ApplicationModel.Platform.CurrentActivity as MainActivity;

        if (_activity != null)
            _activity.OrdersMapTouchHandler = HandleMapTouch;

        SalaTabs.Children.Clear();
        TableCanvas.Children.Clear();

        StatusLabel.IsVisible = false;
        SelectedLabel.IsVisible = false;
        WaiterLabel.Text = CaupoSession.Radnik;
        LoadingMessage.Text = "Učitavam sale i stolove";
        LoadingPanel.IsVisible = true;
        LoadingIndicator.IsRunning = true;

        IsVisible = true;

        if (CaupoSession.Updates is HubConnection hub)
        {
            _ordersSubscription = hub.On<OrderChanges>("OrdersChanged", changes =>
                MainThread.BeginInvokeOnMainThread(async () =>
                {
                    if (!ReferenceEquals(_load, load) || !ReferenceEquals(CaupoSession.Updates, hub))
                        return;

                    if (changes.All && _pendingOrder != null && !_orderNeedsReview)
                    {
                        _orderStatusRequested = true;
                        await CheckPendingOrderAsync();
                    }

                    if (ReferenceEquals(_load, load) && (changes.All || changes.Tables.Length > 0))
                        await QueueMapRefreshAsync(false);
                }));

            _layoutSubscription = hub.On("LayoutChanged", () =>
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    if (ReferenceEquals(_load, load) && ReferenceEquals(CaupoSession.Updates, hub))
                        _ = QueueMapRefreshAsync(true);
                }));
        }

        try
        {
            await _viewModel.LoadAsync(client, token);

            if (!ReferenceEquals(_load, load))
                return;

            _ready = true;

            RenderSalaTabs();
            RenderMap();

            _ = MapScroll.ScrollToAsync(0, 0, false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            if (ReferenceEquals(_load, load))
            {
                Close();
                SessionExpired?.Invoke();
            }
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CAUPO ORDERS] {ex}");

            if (ReferenceEquals(_load, load))
                ShowStatus("Nije moguće učitati sale i stolove.");
        }
        finally
        {
            if (ReferenceEquals(_load, load))
            {
                LoadingIndicator.IsRunning = false;
                LoadingPanel.IsVisible = false;

                await DrainMapRefreshAsync();
            }
        }
    }

    public void Close()
    {
        if (_activity != null)
            _activity.OrdersMapTouchHandler = null;

        _activity = null;

        OrderDetail.Close();

        MapContent.IsVisible = true;
        _detailFromDraft = false;
        _draft = null;
        _pendingOrder = null;
        _orderStatusRequested = _orderNeedsReview = false;
        _refreshAfterMergePending = false;
        CancelMove();

        IsSaving = false;

        _pinchArmed = _pinching = false;

        _ordersSubscription?.Dispose();
        _layoutSubscription?.Dispose();
        _ordersSubscription = _layoutSubscription = null;

        var load = _load;
        _load = null;
        load?.Cancel();
        load?.Dispose();

        _ready = _mapRefreshPending = _layoutRefreshPending = _mapRefreshing = false;

        LoadingIndicator.IsRunning = false;
        LoadingPanel.IsVisible = false;

        IsVisible = false;
    }

    // =====================================================
    // SALE I RASPORED STOLOVA
    // =====================================================

    private void RenderSalaTabs()
    {
        SalaTabs.Children.Clear();

        foreach (var sala in _viewModel.Sale)
        {
            var button = new Button
            {
                Text = sala.PrikazNaziva,
                Style = (Style)Resources[ReferenceEquals(sala, _viewModel.OdabranaSala) ? "SelectedSalaTabStyle" : "SalaTabStyle"],
                FontSize = 13,
                Padding = new Thickness(14, 0),
                MinimumHeightRequest = 38,
                HeightRequest = 38,
                CommandParameter = sala
            };

            button.Clicked += Sala_Clicked;

            SalaTabs.Children.Add(button);
        }
    }

    private void RenderMap()
    {
        if (!_ready || !MapContent.IsVisible || MapViewport.Width <= 0 || MapViewport.Height <= 0)
            return;

        TableCanvas.Children.Clear();
        StatusLabel.IsVisible = false;
        _minZoom = 1;

        if (_viewModel.OdabranaSala is not Sala sala)
        {
            ShowStatus("Nema definisanih sala.");
            return;
        }

        var stolovi = sala.Buttons.Where(s => s.Width > 0 && s.Height > 0).ToArray();

        if (stolovi.Length == 0)
        {
            ShowStatus("U ovoj sali nema stolova.");
            return;
        }

        const double minTableSize = 64;

        double left = stolovi.Min(s => s.X);
        double top = stolovi.Min(s => s.Y);
        double width = stolovi.Max(s => s.X + s.Width) - left;
        double height = stolovi.Max(s => s.Y + s.Height) - top;

        double availableWidth = Math.Max(1, MapViewport.Width - 2 * MapMargin);
        double availableHeight = Math.Max(1, MapViewport.Height - 2 * MapMargin);

        double fitScale = Math.Min(availableWidth / width, availableHeight / height);
        double minScale = minTableSize / stolovi.Min(s => Math.Min(s.Width, s.Height));
        double scale = Math.Max(fitScale, minScale) * 0.8;

        _mapWidth = width * scale;
        _mapHeight = height * scale;
        _minZoom = Math.Min(1, fitScale / scale);

        foreach (var sto in stolovi)
        {
            double w = sto.Width * scale;
            double h = sto.Height * scale;

            var table = CreateTable(sto, w, h);

            AbsoluteLayout.SetLayoutBounds((BindableObject)table, new Rect((sto.X - left) * scale, (sto.Y - top) * scale, w, h));

            TableCanvas.Children.Add(table);
        }

        ApplyMapZoom(_mapZoom);
    }

    private void ApplyMapZoom(double zoom)
    {
        _mapZoom = Math.Clamp(zoom, _minZoom, 1);

        double width = Math.Max(MapViewport.Width, _mapWidth * _mapZoom + 2 * MapMargin);
        double height = Math.Max(MapViewport.Height, _mapHeight * _mapZoom + 2 * MapMargin);
        double offsetX = (width - _mapWidth * _mapZoom) / 2;

        MapExtent.WidthRequest = width;
        MapExtent.HeightRequest = height;

        AbsoluteLayout.SetLayoutBounds((BindableObject)TableCanvas, new Rect(offsetX, MapMargin, _mapWidth, _mapHeight));

        TableCanvas.Scale = _mapZoom;
    }

    private bool HandleMapTouch(MotionEvent e)
    {
        if (!_ready || !IsVisible || !IsEnabled || !MapContent.IsVisible || IsSaving || TableMenuOverlay.IsVisible || _minZoom >= 1)
            return false;

        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                _pinchArmed = IsInsideMap(e, 0);
                _pinching = false;
                return false;

            case MotionEventActions.PointerDown:

                if (_pinching)
                    return true;

                if (!_pinchArmed || e.PointerCount != 2 || !IsInsideMap(e, 0) || !IsInsideMap(e, 1))
                    return false;

                _lastSpan = GetSpan(e);
                _pinching = _lastSpan > 0;

                return _pinching;

            case MotionEventActions.Move:

                if (!_pinching)
                    return false;

                if (e.PointerCount == 2)
                {
                    double span = GetSpan(e);

                    if (span > 0 && _lastSpan > 0)
                    {
                        double zoom = Math.Clamp(_mapZoom * span / _lastSpan, _minZoom, 1);

                        if (zoom != _mapZoom)
                            ApplyMapZoom(zoom);
                    }

                    _lastSpan = span;
                }

                return true;

            case MotionEventActions.PointerUp:
            case MotionEventActions.Up:
            case MotionEventActions.Cancel:

                bool wasPinching = _pinching;

                _pinchArmed = _pinching = false;

                if (wasPinching && _mapZoom <= _minZoom + 0.001)
                    _ = MapScroll.ScrollToAsync(0, 0, false);

                return wasPinching;
        }

        return false;
    }

    private bool IsInsideMap(MotionEvent e, int pointer)
    {
        if (MapViewport.Handler?.PlatformView is not AndroidView view || !view.IsShown)
            return false;

        var location = new int[2];

        view.GetLocationInWindow(location);

        double x = e.GetX(pointer) - location[0];
        double y = e.GetY(pointer) - location[1];

        return x >= 0 && y >= 0 && x < view.Width && y < view.Height;
    }

    private static double GetSpan(MotionEvent e)
    {
        double dx = e.GetX(1) - e.GetX(0);
        double dy = e.GetY(1) - e.GetY(0);

        return Math.Sqrt(dx * dx + dy * dy);
    }

    private Border CreateTable(Sto sto, double width, double height)
    {
        var zauzeti = _viewModel.GetZauzetiSto(sto);

        double velicina = Math.Min(width, height);
        double fontIznosa = Math.Clamp(velicina * 0.17, 8, 11);

        var table = new Border
        {
            Style = (Style)Resources[zauzeti == null ? "FreeTableStyle" : "OccupiedTableStyle"],
            BindingContext = sto,
            Padding = new Thickness(2),
            StrokeThickness = ReferenceEquals(sto, _viewModel.OdabraniSto) ? 2.4 : 1.6
        };

        var content = new Grid
        {
            InputTransparent = true,
            RowDefinitions =
            {
                new RowDefinition { Height = new GridLength(28, GridUnitType.Star) },
                new RowDefinition { Height = new GridLength(47, GridUnitType.Star) },
                new RowDefinition { Height = new GridLength(25, GridUnitType.Star) }
            }
        };

        var header = new Grid
        {
            ColumnSpacing = 3,
            Margin = new Thickness(2, 0),
            ColumnDefinitions =
            {
                new ColumnDefinition { Width = GridLength.Star },
                new ColumnDefinition { Width = GridLength.Auto }
            }
        };

        if (zauzeti != null)
        {
            header.Children.Add(new Label
            {
                Text = zauzeti.Total.ToString("F2", BrojFormat),
                FontSize = fontIznosa,
                VerticalTextAlignment = TextAlignment.Center,
                MaxLines = 1
            });
        }

        var dot = new Ellipse
        {
            WidthRequest = 5,
            HeightRequest = 5,
            HorizontalOptions = LayoutOptions.End,
            VerticalOptions = LayoutOptions.Center
        };

        dot.SetBinding(Shape.FillProperty, new Binding(nameof(Border.Stroke), source: table));

        Grid.SetColumn((BindableObject)dot, 1);

        header.Children.Add(dot);
        content.Children.Add(header);

        var title = new Label
        {
            Text = sto.PrikazNaziva,
            FontFamily = "OpenSansSemibold",
            FontSize = Math.Clamp(velicina * 0.25, 12, 16),
            HorizontalTextAlignment = TextAlignment.Center,
            VerticalTextAlignment = TextAlignment.Center,
            LineBreakMode = LineBreakMode.TailTruncation,
            MaxLines = 1
        };

        Grid.SetRow((BindableObject)title, 1);

        content.Children.Add(title);

        var footer = new Grid
        {
            Margin = new Thickness(2, 0),
            RowDefinitions =
            {
                new RowDefinition { Height = new GridLength(1) },
                new RowDefinition { Height = GridLength.Star }
            }
        };

        footer.Children.Add(new BoxView { Style = (Style)Resources["TableFooterLineStyle"] });

        if (zauzeti != null)
        {
            var waiter = new Label
            {
                Text = string.IsNullOrWhiteSpace(zauzeti.Konobar) ? "Zauzet" : zauzeti.Konobar,
                FontSize = fontIznosa - 1,
                VerticalTextAlignment = TextAlignment.Center,
                LineBreakMode = LineBreakMode.TailTruncation,
                MaxLines = 1
            };

            Grid.SetRow((BindableObject)waiter, 1);

            footer.Children.Add(waiter);
        }

        Grid.SetRow((BindableObject)footer, 2);

        content.Children.Add(footer);

        table.Content = content;

        async void NativeClick(object? sender, EventArgs e)
        {
            if (TableCanvas.Children.Contains(table))
                await TableTappedAsync(sto);
        }

        void NativeLongClick(object? sender, AndroidView.LongClickEventArgs e)
        {
            e.Handled = true;

            if (TableCanvas.Children.Contains(table))
                TableLongPressed(sto);
        }

        table.HandlerChanged += (_, _) =>
        {
            if (table.Handler?.PlatformView is not AndroidView native)
                return;

            native.Clickable = true;
            native.LongClickable = true;
            native.Click += NativeClick;
            native.LongClick += NativeLongClick;
        };

        table.HandlerChanging += (_, e) =>
        {
            if (e.OldHandler?.PlatformView is AndroidView native)
            {
                native.Click -= NativeClick;
                native.LongClick -= NativeLongClick;
            }
        };

        return table;
    }

    private void Sala_Clicked(object? sender, EventArgs e)
    {
        if (IsSaving || _pendingOrder != null || !IsEnabled || !MapContent.IsVisible || TableMenuOverlay.IsVisible ||
            sender is not Button { CommandParameter: Sala sala } || ReferenceEquals(sala, _viewModel.OdabranaSala))
            return;

        _viewModel.OdaberiSalu(sala);

        _mapZoom = 1;
        _pinchArmed = _pinching = false;

        SelectedLabel.IsVisible = false;

        RenderSalaTabs();
        RenderMap();

        _ = MapScroll.ScrollToAsync(0, 0, false);
    }

    private async Task TableTappedAsync(Sto sto)
    {
        if (!_ready || !IsEnabled || IsSaving || !MapContent.IsVisible || TableMenuOverlay.IsVisible ||
            _viewModel.OdabranaSala is not Sala sala || !sala.Buttons.Contains(sto))
            return;

        if (_pendingOrder is { } pending)
        {
            if (pending.Sala.Name != sala.Name || pending.Sto.Id != sto.Id)
                return;

            if (_orderNeedsReview)
                await ReviewPendingOrderAsync();
            else
                await ProcessPendingOrderAsync(false);

            return;
        }

        if (_moveSource != null && MovePanel.IsVisible)
        {
            await ChangeOrderAsync(sala, sto);
            return;
        }

        var zauzeti = _viewModel.GetZauzetiSto(sto);

        if (!string.IsNullOrWhiteSpace(zauzeti?.KonobarId) && zauzeti.KonobarId != CaupoSession.IdRadnika.ToString())
        {
            if (Shell.Current?.CurrentPage is Page page)
                await page.DisplayAlertAsync("Narudžba", "Narudžba ne pripada Vama.", "U redu");

            return;
        }

        _viewModel.OdaberiSto(sto);

        SelectedLabel.Text = $"{_viewModel.OdabranaSala.PrikazNaziva} · {sto.PrikazNaziva} · " +
            (zauzeti == null ? "Slobodan" : $"{zauzeti.Konobar ?? "Zauzet"} · {zauzeti.Total.ToString("F2", BrojFormat)}");

        SelectedLabel.IsVisible = true;

        foreach (var table in TableCanvas.Children.OfType<Border>())
        {
            if (table.BindingContext is not Sto s)
                continue;

            table.StrokeThickness = ReferenceEquals(s, sto) ? 2.4 : 1.6;
        }

        if (_draft?.Stavke.Count > 0)
            await SaveDraftAsync(sala, sto);
        else if (zauzeti != null)
            await OpenDetailAsync(sala, sto, false);
    }

    // =====================================================
    // MENI ZAUZETOG STOLA
    // =====================================================

    private void TableLongPressed(Sto sto)
    {
        if (!_ready || !IsEnabled || IsSaving || _pendingOrder != null || !IsVisible || !MapContent.IsVisible || _moveSource != null ||
            _viewModel.OdabranaSala is not Sala sala || !sala.Buttons.Contains(sto))
            return;

        var zauzeti = _viewModel.GetZauzetiSto(sto);

        if (zauzeti == null || zauzeti.KonobarId != CaupoSession.IdRadnika.ToString())
            return;

        _moveSource = (sala, sto);
        _pinchArmed = _pinching = false;
        TableMenuTitle.Text = sto.PrikazNaziva;
        TableMenuActions.IsVisible = true;
        WaiterSelectionPanel.IsVisible = false;
        TableMenuOverlay.IsVisible = true;
    }

    private void BeginMove_Clicked(object? sender, EventArgs e) => BeginTableSelection(false);

    private void BeginMerge_Clicked(object? sender, EventArgs e) => BeginTableSelection(true);

    private void BeginTableSelection(bool merge)
    {
        if (IsSaving || _moveSource is not { } source || !TableMenuOverlay.IsVisible)
            return;

        _mergeMode = merge;
        TableMenuOverlay.IsVisible = false;
        SelectedLabel.IsVisible = false;

        MoveInstruction.Text = $"{source.Sala.PrikazNaziva} · {source.Sto.PrikazNaziva} — odaberite {(merge ? "zauzeti" : "slobodan")} sto.";
        MovePanel.IsVisible = true;
    }

    private void CancelMove()
    {
        _moveSource = null;
        _mergeMode = false;
        TableMenuOverlay.IsVisible = false;
        MovePanel.IsVisible = false;
        TableMenuActions.IsVisible = true;
        WaiterSelectionPanel.IsVisible = false;
        WaiterSelectionStatus.IsVisible = false;
        BindableLayout.SetItemsSource(WaiterList, null);
    }

    private void CancelMove_Clicked(object? sender, EventArgs e)
    {
        if (!IsSaving)
            CancelMove();
    }

    // =====================================================
    // PROMJENA KONOBARA
    // =====================================================

    private async void BeginWaiterTransfer_Clicked(object? sender, EventArgs e)
    {
        if (IsSaving || !IsEnabled || _moveSource == null || !TableMenuOverlay.IsVisible ||
            _draft is not OrderDraftViewModel draft || CaupoSession.Client is not HttpClient client)
            return;

        IsSaving = true;
        TableMenuTitle.Text = "Odaberite konobara";
        TableMenuActions.IsVisible = false;
        WaiterSelectionPanel.IsVisible = true;
        WaiterSelectionStatus.Text = "Učitavam konobare";
        WaiterSelectionStatus.IsVisible = true;

        try
        {
            var waiters = await OrdersViewModel.LoadWaitersAsync(client, CaupoSession.Lifetime);

            if (!IsCurrentOrderSession(client, draft))
                return;

            BindableLayout.SetItemsSource(WaiterList, waiters);
            WaiterSelectionStatus.Text = "Nema drugih konobara.";
            WaiterSelectionStatus.IsVisible = waiters.Count == 0;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            if (IsCurrentOrderSession(client, draft))
            {
                Close();
                SessionExpired?.Invoke();
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CAUPO WAITER LIST] {ex.Message}");

            if (IsCurrentOrderSession(client, draft))
                WaiterSelectionStatus.Text = "Nije moguće učitati konobare.";
        }
        finally
        {
            if (IsCurrentOrderSession(client, draft))
            {
                IsSaving = false;

                if (_refreshAfterMergePending)
                    await RefreshAfterMergeAsync();
                else
                    await DrainMapRefreshAsync();
            }
        }
    }

    private async void WaiterSelected_Clicked(object? sender, EventArgs e)
    {
        if (IsSaving || !IsEnabled || !WaiterSelectionPanel.IsVisible || _moveSource is not { } source ||
            sender is not Button { CommandParameter: OrderWaiter waiter } ||
            _draft is not OrderDraftViewModel draft || CaupoSession.Client is not HttpClient client)
            return;

        if (CaupoSession.Updates is not HubConnection hub || hub.State != HubConnectionState.Connected)
        {
            WaiterSelectionStatus.Text = "Veza sa glavnom kasom nije uspostavljena.";
            WaiterSelectionStatus.IsVisible = true;
            return;
        }

        IsSaving = true;
        CancelMove();
        SelectedLabel.IsVisible = false;
        LoadingMessage.Text = "Šaljem zahtjev";
        LoadingPanel.IsVisible = LoadingIndicator.IsRunning = true;

        OrderApprovalReply reply;

        try
        {
            reply = await _viewModel.RequestWaiterTransferAsync(hub, source.Sala, source.Sto, waiter.IdRadnika, CaupoSession.Lifetime);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CAUPO WAITER TRANSFER] {ex.Message}");
            reply = new(false, "Slanje zahtjeva nije potvrđeno.", null);
        }

        if (!IsCurrentOrderSession(client, draft))
            return;

        IsSaving = false;
        LoadingPanel.IsVisible = LoadingIndicator.IsRunning = false;

        bool refreshPending = _refreshAfterMergePending;
        _refreshAfterMergePending = false;

        if (!reply.Success)
            await NotifyAsync(reply.Message);
        else if (!refreshPending)
            Android.Widget.Toast.MakeText(Android.App.Application.Context, "Zahtjev je poslan.", Android.Widget.ToastLength.Short)?.Show();

        if (refreshPending)
            await RefreshAfterMergeAsync();
        else
            await DrainMapRefreshAsync();
    }

    // =====================================================
    // PRENOS I SPAJANJE NARUDŽBI
    // =====================================================

    private async Task ChangeOrderAsync(Sala sala, Sto sto)
    {
        if (IsSaving || _moveSource is not { } source || _draft is not OrderDraftViewModel draft ||
            CaupoSession.Client is not HttpClient client || !CaupoSession.IsAuthenticated)
            return;

        if (source.Sala.Name == sala.Name && source.Sto.Id == sto.Id)
        {
            await NotifyAsync("Odaberite drugi sto.");
            return;
        }

        var occupied = _viewModel.GetZauzetiSto(sto);
        bool merge = _mergeMode;
        int targetWaiterId = 0;

        if (!merge && occupied != null)
        {
            await NotifyAsync($"{sto.PrikazNaziva} je zauzet. Koristite funkciju 'Spoji narudžbe'.");
            return;
        }

        if (merge && occupied == null)
        {
            await NotifyAsync($"{sto.PrikazNaziva} nije zauzet. Koristite funkciju 'Prenesi na drugi sto'.");
            return;
        }

        if (merge && (!int.TryParse(occupied?.KonobarId, out targetWaiterId) || targetWaiterId <= 0))
        {
            await NotifyAsync("Nije moguće odrediti konobara ciljnog stola.");
            return;
        }

        bool requestApproval = merge && targetWaiterId != CaupoSession.IdRadnika;
        var hub = CaupoSession.Updates;

        if (requestApproval && hub?.State != HubConnectionState.Connected)
        {
            await NotifyAsync("Veza sa glavnom kasom nije uspostavljena.");
            return;
        }

        IsSaving = true;
        LoadingMessage.Text = requestApproval ? "Šaljem zahtjev" : merge ? "Spajam narudžbe" : "Prenosim narudžbu";
        LoadingPanel.IsVisible = LoadingIndicator.IsRunning = true;

        var token = CaupoSession.Lifetime;
        (bool Moved, string Message) result;

        try
        {
            if (requestApproval)
            {
                var reply = await _viewModel.RequestMergeAsync(hub!, source.Sala, source.Sto, sala, sto, targetWaiterId, token);
                result = (reply.Success, reply.Message);
            }
            else if (merge)
                result = await _viewModel.MergeOwnOrdersAsync(client, source.Sala, source.Sto, sala, sto, targetWaiterId, token);
            else
                result = await _viewModel.MoveOrderAsync(client, source.Sala, source.Sto, sala, sto, token);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            if (IsCurrentOrderSession(client, draft))
            {
                Close();
                SessionExpired?.Invoke();
            }

            return;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CAUPO CHANGE ORDER] {ex.Message}");

            result = (false, requestApproval ? "Slanje zahtjeva nije potvrđeno." :
                merge ? OrdersViewModel.UnconfirmedMergeMessage : OrdersViewModel.UnconfirmedMoveMessage);
        }

        if (!IsCurrentOrderSession(client, draft))
            return;

        CancelMove();

        if (!result.Moved)
            _mapRefreshPending = true;

        IsSaving = false;
        LoadingPanel.IsVisible = LoadingIndicator.IsRunning = false;

        bool refreshPending = _refreshAfterMergePending;
        _refreshAfterMergePending = false;

        if (result.Moved && !requestApproval)
            await OpenDetailAsync(sala, sto, false);
        else if (result.Moved && !refreshPending)
            Android.Widget.Toast.MakeText(Android.App.Application.Context, "Zahtjev je poslan.", Android.Widget.ToastLength.Short)?.Show();
        else if (!result.Moved)
        {
            await DrainMapRefreshAsync();

            if (IsCurrentOrderSession(client, draft))
                await NotifyAsync(result.Message);
        }

        if (refreshPending && MapContent.IsVisible)
            await RefreshAfterMergeAsync();
        else
            await DrainMapRefreshAsync();
    }

    // =====================================================
    // OSVJEŽAVANJE STOLOVA
    // =====================================================

    public Task RefreshAfterMergeAsync(bool isWaiterTransfer = false)
    {
        if (!IsVisible || !MapContent.IsVisible)
            return Task.CompletedTask;

        _refreshAfterMergePending = IsSaving;

        if (isWaiterTransfer)
            SelectedLabel.IsVisible = false;

        return QueueMapRefreshAsync(false);
    }

    private Task QueueMapRefreshAsync(bool layout)
    {
        if (!IsVisible || !MapContent.IsVisible)
            return Task.CompletedTask;

        _mapRefreshPending = true;
        _layoutRefreshPending |= layout;

        return DrainMapRefreshAsync();
    }

    private async Task DrainMapRefreshAsync()
    {
        if (!_mapRefreshPending || _mapRefreshing || !_ready || IsSaving || _pendingOrder != null || !MapContent.IsVisible ||
            _load is not { } load || CaupoSession.Client is not HttpClient client)
            return;

        _mapRefreshing = true;
        var token = load.Token;

        try
        {
            while (_mapRefreshPending && !IsSaving && _pendingOrder == null && MapContent.IsVisible && ReferenceEquals(_load, load))
            {
                bool layout = _layoutRefreshPending;
                _mapRefreshPending = _layoutRefreshPending = false;

                if (layout)
                {
                    string? salaName = _viewModel.OdabranaSala?.Name;
                    int? selectedId = _viewModel.OdabraniSto?.Id;

                    await _viewModel.LoadAsync(client, token);

                    if (!ReferenceEquals(_load, load))
                        return;

                    if (!MapContent.IsVisible)
                        continue;

                    bool sameSala = _viewModel.OdabranaSala?.Name == salaName;
                    double x = sameSala ? MapScroll.ScrollX : 0;
                    double y = sameSala ? MapScroll.ScrollY : 0;

                    if (!sameSala)
                        _mapZoom = 1;

                    var selected = sameSala ? _viewModel.OdabranaSala?.Buttons.FirstOrDefault(t => t.Id == selectedId) : null;

                    if (selected != null)
                        _viewModel.OdaberiSto(selected);
                    else
                        SelectedLabel.IsVisible = false;

                    RenderSalaTabs();
                    RenderMap();

                    await MapScroll.ScrollToAsync(x, y, false);
                }
                else
                {
                    var previous = _viewModel.Sale.SelectMany(s => s.Buttons.Select(t =>
                        (Key: (s.Name, t.Id), Occupied: _viewModel.GetZauzetiSto(s, t))))
                        .ToDictionary(x => x.Key, x => x.Occupied);

                    await _viewModel.RefreshOccupiedAsync(client, token);

                    if (!ReferenceEquals(_load, load))
                        return;

                    if (!MapContent.IsVisible)
                        continue;

                    UpdateTableButtons(previous);
                }

                if (!ReferenceEquals(_load, load) || !MapContent.IsVisible)
                    return;

                if (_moveSource is { } source)
                {
                    var room = _viewModel.Sale.FirstOrDefault(s => s.Name == source.Sala.Name);
                    var table = room?.Buttons.FirstOrDefault(t => t.Id == source.Sto.Id);

                    if (room == null || table == null ||
                        _viewModel.GetZauzetiSto(room, table)?.KonobarId != CaupoSession.IdRadnika.ToString())
                        CancelMove();
                    else
                        _moveSource = (room, table);
                }

                if (_pendingOrder == null && SelectedLabel.IsVisible && _viewModel.OdabranaSala is Sala sala && _viewModel.OdabraniSto is Sto sto)
                {
                    var occupied = _viewModel.GetZauzetiSto(sto);

                    SelectedLabel.Text = $"{sala.PrikazNaziva} · {sto.PrikazNaziva} · " +
                        (occupied == null ? "Slobodan" : $"{occupied.Konobar ?? "Zauzet"} · {occupied.Total.ToString("F2", BrojFormat)}");
                }

                if (StatusLabel.Text == "Stanje stolova nije osvježeno.")
                    StatusLabel.IsVisible = false;
            }
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            if (ReferenceEquals(_load, load))
            {
                Close();
                SessionExpired?.Invoke();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CAUPO ORDER SYNC] {ex.Message}");

            if (ReferenceEquals(_load, load))
            {
                _mapRefreshPending = true;
                _layoutRefreshPending = true;

                if (MapContent.IsVisible)
                    ShowStatus("Stanje stolova nije osvježeno.");
            }
        }
        finally
        {
            if (ReferenceEquals(_load, load))
                _mapRefreshing = false;
        }
    }

    private void UpdateTableButtons(Dictionary<(string Sala, int IdStola), ZauzetiSto?> previous)
    {
        if (_viewModel.OdabranaSala is not Sala sala)
            return;

        for (int i = 0; i < TableCanvas.Children.Count; i++)
        {
            if (TableCanvas.Children[i] is not Border table || table.BindingContext is not Sto sto)
                continue;

            previous.TryGetValue((sala.Name, sto.Id), out var old);
            var current = _viewModel.GetZauzetiSto(sto);

            if (old?.KonobarId == current?.KonobarId && old?.Konobar == current?.Konobar &&
                old?.Total == current?.Total)
                continue;

            var bounds = AbsoluteLayout.GetLayoutBounds((BindableObject)table);
            var updated = CreateTable(sto, bounds.Width, bounds.Height);

            AbsoluteLayout.SetLayoutBounds((BindableObject)updated, bounds);
            TableCanvas.Children.RemoveAt(i);
            TableCanvas.Children.Insert(i, updated);
        }
    }

    private static async Task NotifyAsync(string message)
    {
        if (Shell.Current?.CurrentPage is Page page)
            await page.DisplayAlertAsync("Narudžba", message, "U redu");
    }

    // =====================================================
    // SPREMANJE NOVE TURE
    // =====================================================

    private async Task SaveDraftAsync(Sala sala, Sto sto)
    {
        if (IsSaving || _pendingOrder != null || _draft is not OrderDraftViewModel draft || draft.Stavke.Count == 0)
            return;

        _pendingOrder = (sala, sto, OrdersViewModel.CreateOrder(sala, sto, draft.Stavke));

        await ProcessPendingOrderAsync(false);
    }

    private async Task CheckPendingOrderAsync()
    {
        if (IsSaving || !_orderStatusRequested || _pendingOrder == null || _orderNeedsReview ||
            CaupoSession.Updates?.State != HubConnectionState.Connected)
            return;

        _orderStatusRequested = false;
        await ProcessPendingOrderAsync(true);
    }

    private void ShowPendingOrderStatus(string message)
    {
        SelectedLabel.Text = message;
        SelectedLabel.IsVisible = true;
    }

    private async Task ProcessPendingOrderAsync(bool statusOnly)
    {
        if (IsSaving || _orderNeedsReview || _pendingOrder is not { } pending ||
            _draft is not OrderDraftViewModel draft || CaupoSession.Client is not HttpClient client ||
            !CaupoSession.IsAuthenticated)
            return;

        IsSaving = true;
        LoadingMessage.Text = statusOnly ? "Provjeravam narudžbu" : "Spremam narudžbu";
        LoadingPanel.IsVisible = true;
        LoadingIndicator.IsRunning = true;

        try
        {
            OrdersViewModel.OrderSaveResult result;

            try
            {
                result = await _viewModel.SaveOrderAsync(client, pending.Request, CaupoSession.Lifetime, statusOnly);

                if (!IsCurrentOrderSession(client, draft))
                    return;

                if (statusOnly && result.Status == OrdersViewModel.OrderSaveStatus.NotReceived)
                {
                    Debug.WriteLine($"[CAUPO ORDER] Automatsko ponovno slanje zahtjeva {pending.Request.RequestId:N}.");

                    LoadingMessage.Text = "Spremam narudžbu";

                    result = await _viewModel.SaveOrderAsync(client, pending.Request, CaupoSession.Lifetime);
                }
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                if (IsCurrentOrderSession(client, draft))
                {
                    Close();
                    SessionExpired?.Invoke();
                }

                return;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[CAUPO ORDER] {ex.Message}");
                result = new(OrdersViewModel.OrderSaveStatus.Unconfirmed, OrdersViewModel.UnconfirmedOrderMessage);
            }

            if (!IsCurrentOrderSession(client, draft))
                return;

            LoadingPanel.IsVisible = false;
            LoadingIndicator.IsRunning = false;

            switch (result.Status)
            {
                case OrdersViewModel.OrderSaveStatus.Saved:
                    _pendingOrder = null;
                    _orderStatusRequested = false;
                    _refreshAfterMergePending = false;
                    draft.Clear();

                    await OpenDetailAsync(pending.Sala, pending.Sto, true);

                    if (statusOnly && string.IsNullOrWhiteSpace(result.Message))
                        MainPage.ShowToast("Narudžba je spremljena.");
                    else if (!string.IsNullOrWhiteSpace(result.Message))
                        await NotifyAsync(result.Message);

                    break;

                case OrdersViewModel.OrderSaveStatus.Rejected:
                    Close();
                    await NotifyAsync(result.Message);
                    break;

                case OrdersViewModel.OrderSaveStatus.Unknown:
                    _orderNeedsReview = true;
                    ShowPendingOrderStatus($"Provjerite stanje stola {pending.Sto.PrikazNaziva} na glavnoj kasi.");
                    await NotifyAsync(result.Message);
                    break;

                default:
                    ShowPendingOrderStatus($"Čekam potvrdu narudžbe za {pending.Sto.PrikazNaziva}.");

                    if (!statusOnly)
                    {
                        _orderStatusRequested = true;
                        await NotifyAsync(result.Message);
                    }

                    break;
            }
        }
        finally
        {
            if (IsCurrentOrderSession(client, draft))
            {
                IsSaving = false;
                LoadingPanel.IsVisible = false;
                LoadingIndicator.IsRunning = false;

                if (_orderStatusRequested)
                    await CheckPendingOrderAsync();
            }
        }
    }

    private async Task ReviewPendingOrderAsync()
    {
        if (IsSaving || !_orderNeedsReview || _pendingOrder is not { } pending ||
            _draft is not OrderDraftViewModel draft || CaupoSession.Client is not HttpClient client ||
            Shell.Current?.CurrentPage is not Page page)
            return;

        IsSaving = true;

        try
        {
            string? answer = await page.DisplayActionSheetAsync(
                $"Provjerite stanje stola {pending.Sto.PrikazNaziva} na glavnoj kasi.",
                "Odustani", null, "Narudžba je spremljena", "Narudžba nije spremljena");

            if (!IsCurrentOrderSession(client, draft))
                return;

            if (answer == "Narudžba je spremljena")
            {
                _pendingOrder = null;
                _orderNeedsReview = _orderStatusRequested = false;
                draft.Clear();
                await OpenDetailAsync(pending.Sala, pending.Sto, true);
            }
            else if (answer == "Narudžba nije spremljena")
            {
                Close();
            }
        }
        finally
        {
            if (IsCurrentOrderSession(client, draft))
                IsSaving = false;
        }
    }

    private bool IsCurrentOrderSession(HttpClient client, OrderDraftViewModel draft) =>
        IsVisible && ReferenceEquals(_draft, draft) && ReferenceEquals(CaupoSession.Client, client);

    private void MapViewport_SizeChanged(object? sender, EventArgs e) => RenderMap();

    private void ShowStatus(string text)
    {
        StatusLabel.Text = text;
        StatusLabel.IsVisible = true;
    }

    private async Task OpenDetailAsync(Sala sala, Sto sto, bool fromDraft)
    {
        _detailFromDraft = fromDraft;
        _pinchArmed = _pinching = false;

        MapContent.IsVisible = false;

        await OrderDetail.OpenAsync(sala, sto);
    }

    public async void Back()
    {
        if (IsSaving || OrderDetail.IsBusy)
            return;

        if (_pendingOrder != null)
        {
            if (_orderNeedsReview)
                await ReviewPendingOrderAsync();
            else
                await NotifyAsync("Sačekajte potvrdu narudžbe ili ponovo dodirnite odabrani sto.");

            return;
        }

        if (_moveSource != null)
        {
            CancelMove();
            return;
        }

        bool returnToMap = OrderDetail.IsVisible && !_detailFromDraft;
        var draft = _draft;

        Close();

        if (returnToMap && draft != null)
            await OpenAsync(draft);
    }

    private void Back_Clicked(object? sender, EventArgs e) => Back();
}