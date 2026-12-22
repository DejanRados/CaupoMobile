using Android.App;
using Android.Content.PM;
using Android.Content.Res;
using Android.OS;
using Android.Views;
using AndroidX.Core.View;
using MauiApplication = Microsoft.Maui.Controls.Application;

namespace CaupoMobile;

[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode |
    ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public class MainActivity : MauiAppCompatActivity
{
    internal Func<MotionEvent, bool>? OrdersMapTouchHandler { get; set; }
    private bool _mapTouchCaptured;

    public override bool DispatchTouchEvent(MotionEvent? ev)
    {
        if (ev == null)
            return base.DispatchTouchEvent(ev);

        if (ev.ActionMasked == MotionEventActions.Down)
            _mapTouchCaptured = false;

        bool handled = OrdersMapTouchHandler?.Invoke(ev) == true;

        if (handled && !_mapTouchCaptured)
        {
            using var cancel = MotionEvent.Obtain(ev);
            if (cancel != null)
            {
                cancel.Action = MotionEventActions.Cancel;
                base.DispatchTouchEvent(cancel);
                cancel.Recycle();
            }

            _mapTouchCaptured = true;
        }

        if (_mapTouchCaptured)
        {
            if (ev.ActionMasked is MotionEventActions.Up or MotionEventActions.Cancel)
                _mapTouchCaptured = false;

            return true;
        }

        return base.DispatchTouchEvent(ev);
    }

    protected override void OnResume()
    {
        base.OnResume();
        ApplyNavigationBar();
    }

    public override void OnConfigurationChanged(Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        ApplyNavigationBar();
    }

    private void ApplyNavigationBar()
    {
        if (Window is null)
            return;

        bool isDark = MauiApplication.Current?.RequestedTheme == AppTheme.Dark;

        Window.NavigationBarContrastEnforced = false;

        var controller = WindowCompat.GetInsetsController(Window, Window.DecorView);
        controller.AppearanceLightNavigationBars = !isDark;
    }
}