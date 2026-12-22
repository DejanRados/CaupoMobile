using System.Diagnostics;
using System.Globalization;
using System.Net;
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
    private bool _ready;
    private MainActivity? _activity;

    private const double MapMargin = 6;
    private double _mapWidth, _mapHeight, _mapZoom = 1, _minZoom = 1;
    private double _lastSpan;
    private bool _pinchArmed, _pinching;

    public event Action? SessionExpired;

    public OrdersView()
    {
        InitializeComponent();
    }

    public async Task OpenAsync()
    {
        if (IsVisible || CaupoSession.Client is not HttpClient client || !CaupoSession.IsAuthenticated)
            return;

        var load = CancellationTokenSource.CreateLinkedTokenSource(CaupoSession.Lifetime);
        _load = load;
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
        LoadingPanel.IsVisible = true;
        LoadingIndicator.IsRunning = true;
        IsVisible = true;

        try
        {
            await _viewModel.LoadAsync(client, load.Token);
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
                _load = null;
                LoadingIndicator.IsRunning = false;
                LoadingPanel.IsVisible = false;
            }

            load.Dispose();
        }
    }

    public void Close()
    {
        if (_activity != null)
            _activity.OrdersMapTouchHandler = null;

        _activity = null;
        _pinchArmed = _pinching = false;
        _load?.Cancel();
        _load = null;
        _ready = false;
        LoadingIndicator.IsRunning = false;
        LoadingPanel.IsVisible = false;
        IsVisible = false;
    }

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
        if (!_ready || MapViewport.Width <= 0 || MapViewport.Height <= 0)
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

        AbsoluteLayout.SetLayoutBounds((BindableObject)TableCanvas,
            new Rect(offsetX, MapMargin, _mapWidth, _mapHeight));

        TableCanvas.Scale = _mapZoom;
    }

    private bool HandleMapTouch(MotionEvent e)
    {
        if (!_ready || !IsVisible || _minZoom >= 1)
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

        var tap = new TapGestureRecognizer { CommandParameter = sto };
        tap.Tapped += Table_Tapped;
        table.GestureRecognizers.Add(tap);

        return table;
    }

    private void Sala_Clicked(object? sender, EventArgs e)
    {
        if (sender is not Button { CommandParameter: Sala sala } || ReferenceEquals(sala, _viewModel.OdabranaSala))
            return;

        _viewModel.OdaberiSalu(sala);
        _mapZoom = 1;
        _pinchArmed = _pinching = false;
        SelectedLabel.IsVisible = false;

        RenderSalaTabs();
        RenderMap();
        _ = MapScroll.ScrollToAsync(0, 0, false);
    }

    private void Table_Tapped(object? sender, TappedEventArgs e)
    {
        if (e.Parameter is not Sto sto || _viewModel.OdabranaSala == null)
            return;

        _viewModel.OdaberiSto(sto);
        var zauzeti = _viewModel.GetZauzetiSto(sto);

        SelectedLabel.Text = $"{_viewModel.OdabranaSala.PrikazNaziva} · {sto.PrikazNaziva} · " +
            (zauzeti == null ? "Slobodan" : $"{zauzeti.Konobar ?? "Zauzet"} · {zauzeti.Total.ToString("F2", BrojFormat)}");

        SelectedLabel.IsVisible = true;

        foreach (var table in TableCanvas.Children.OfType<Border>())
        {
            if (table.BindingContext is not Sto s)
                continue;

            table.StrokeThickness = ReferenceEquals(s, sto) ? 2.4 : 1.6;
        }
    }

    private void MapViewport_SizeChanged(object? sender, EventArgs e) => RenderMap();

    private void ShowStatus(string text)
    {
        StatusLabel.Text = text;
        StatusLabel.IsVisible = true;
    }

    private void Back_Clicked(object? sender, EventArgs e) => Close();
}