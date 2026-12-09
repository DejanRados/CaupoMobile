using Android.App;
using Android.Content.PM;
using Android.Content.Res;
using Android.OS;
using AndroidX.Core.View;
using MauiApplication = Microsoft.Maui.Controls.Application;

namespace CaupoMobile;

[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode |
    ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public class MainActivity : MauiAppCompatActivity
{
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