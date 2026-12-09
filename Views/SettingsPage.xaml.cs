using System.Diagnostics;
using Android.Media;
using CaupoMobile.Services;
using CaupoMobile.ViewModels;
using Microsoft.Maui.ApplicationModel;
using ZXing.Net.Maui;
using ZXing.Net.Maui.Controls;

namespace CaupoMobile.Views;

public partial class SettingsPage : ContentPage
{
    private readonly SettingsViewModel _viewModel = new();
    private readonly BoxView _captureFlash = new()
    {
        Color = Colors.Black,
        IsVisible = false,
        InputTransparent = true,
        ZIndex = 1
    };

    private CameraBarcodeReaderView? _camera;
    private MediaActionSound? _shutterSound;
    private string? _lastQrCode;
    private bool _busy;
    private bool _pageVisible;
    private bool _startingCamera;

    public SettingsPage()
    {
        InitializeComponent();
        BindingContext = _viewModel;
        CameraHost.Children.Add(_captureFlash);
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();

        _pageVisible = true;
        _lastQrCode = null;
        _viewModel.Load();

        await StartScannerAsync();
    }

    protected override void OnDisappearing()
    {
        _pageVisible = false;
        StopScanner();

        base.OnDisappearing();
    }

    private async Task StartScannerAsync()
    {
        if (_camera != null || _startingCamera)
            return;

        _startingCamera = true;
        CameraStatus.Text = "Pokretanje kamere...";
        CameraStatus.IsVisible = true;

        try
        {
            if (!BarcodeScanning.IsSupported)
            {
                CameraStatus.Text = "Kamera nije dostupna.";
                return;
            }

            var permission = await Permissions.CheckStatusAsync<Permissions.Camera>();

            if (permission != PermissionStatus.Granted)
                permission = await Permissions.RequestAsync<Permissions.Camera>();

            if (!_pageVisible)
                return;

            if (permission != PermissionStatus.Granted)
            {
                CameraStatus.Text = "Dozvolite pristup kameri u podešavanjima telefona.";
                return;
            }

            try
            {
                _shutterSound = new MediaActionSound();
                _shutterSound.Load(MediaActionSoundType.ShutterClick);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[CAUPO SOUND] {ex}");
            }

            _camera = new CameraBarcodeReaderView
            {
                CameraLocation = CameraLocation.Rear,
                IsDetecting = !_busy,
                HorizontalOptions = LayoutOptions.Fill,
                VerticalOptions = LayoutOptions.Fill,
                Options = new BarcodeReaderOptions
                {
                    Formats = BarcodeFormat.QrCode,
                    AutoRotate = true,
                    Multiple = false
                }
            };

            _camera.BarcodesDetected += Camera_BarcodesDetected;

            CameraHost.Children.Add(_camera);
            CameraStatus.IsVisible = false;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CAUPO QR] {ex}");

            StopScanner();
            CameraStatus.Text = "Kameru nije moguće pokrenuti.";
        }
        finally
        {
            _startingCamera = false;
        }
    }

    private void Camera_BarcodesDetected(object? sender, BarcodeDetectionEventArgs e)
    {
        string? value = e.Results.FirstOrDefault()?.Value;

        if (string.IsNullOrWhiteSpace(value))
            return;

        MainThread.BeginInvokeOnMainThread(async () =>
        {
            if (!_pageVisible || _busy || _camera == null || !ReferenceEquals(sender, _camera))
                return;

            if (_captureFlash.IsVisible || string.Equals(_lastQrCode, value, StringComparison.Ordinal))
                return;

            _lastQrCode = value;

            if (!_viewModel.ApplyQrCode(value))
                return;

            var camera = _camera;
            _captureFlash.IsVisible = true;

            try
            {
                try
                {
                    _shutterSound?.Play(MediaActionSoundType.ShutterClick);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[CAUPO SOUND] {ex}");
                }

                Android.Widget.Toast.MakeText(Android.App.Application.Context,
                    "QR kod uspješno očitan.", Android.Widget.ToastLength.Short)?.Show();

                await Task.Delay(1000);
            }
            finally
            {
                if (ReferenceEquals(camera, _camera))
                    _captureFlash.IsVisible = false;
            }
        });
    }

    private void StopScanner()
    {
        _captureFlash.IsVisible = false;

        var camera = _camera;

        if (camera != null)
        {
            _camera = null;
            camera.IsDetecting = false;
            camera.BarcodesDetected -= Camera_BarcodesDetected;

            CameraHost.Children.Remove(camera);
            camera.Handler?.DisconnectHandler();
        }

        if (_shutterSound != null)
        {
            _shutterSound.Release();
            _shutterSound.Dispose();
            _shutterSound = null;
        }

        CameraStatus.IsVisible = true;
    }

    private async void Test_Clicked(object? sender, EventArgs e)
    {
        if (_busy || !_viewModel.Validate(out _))
            return;

        SetBusy(true);

        try
        {
            ConnectionProgress.IsVisible = true;
            ConnectionProgress.IsRunning = true;

            await _viewModel.TestAsync();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CAUPO SETTINGS] {ex}");
            _viewModel.StatusMessage = "Test veze nije uspio.";
        }
        finally
        {
            ConnectionProgress.IsRunning = false;
            ConnectionProgress.IsVisible = false;

            SetBusy(false);
        }
    }

    private void Save_Clicked(object? sender, EventArgs e)
    {
        if (_busy || !_viewModel.Save())
            return;

        if (Application.Current is not null)
            Application.Current.UserAppTheme = ConnectionSettings.SelectedTheme;

        if (Shell.Current is AppShell shell)
            shell.ShowLogin();
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;

        TestButton.IsEnabled = !busy;
        SaveButton.IsEnabled = !busy;
        ServerFields.IsEnabled = !busy;
        ThemeFields.IsEnabled = !busy;

        if (_camera != null)
            _camera.IsDetecting = !busy;
    }
}
