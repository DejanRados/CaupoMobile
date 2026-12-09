using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using CaupoMobile.Services;

namespace CaupoMobile;

public partial class App : Application
{
    public App()
    {
        InitializeComponent();
        UserAppTheme = ConnectionSettings.SelectedTheme;
    }

    protected override Window CreateWindow(IActivationState? activationState)
    {
        var shell = new AppShell();

        var lightBackground = (Color)Resources["LightGlobalBackground"];
        var darkBackground = (Color)Resources["DarkGlobalBackground"];
        var lightForeground = (Color)Resources["LightGlobalFont"];
        var darkForeground = (Color)Resources["DarkGlobalFont"];

        shell.SetAppThemeColor(Shell.BackgroundColorProperty, lightBackground, darkBackground);
        shell.SetAppThemeColor(Shell.TabBarBackgroundColorProperty, lightBackground, darkBackground);
        shell.SetAppThemeColor(Shell.ForegroundColorProperty, lightForeground, darkForeground);
        shell.SetAppThemeColor(Shell.TitleColorProperty, lightForeground, darkForeground);

        return new Window(shell)
        {
            StatusBarTheme = StatusBarTheme.Default
        };
    }
}