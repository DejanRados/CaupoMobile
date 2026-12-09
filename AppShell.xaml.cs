using CaupoMobile.Services;

namespace CaupoMobile;

public partial class AppShell : Shell
{
    public AppShell()
    {
        InitializeComponent();

        if (ConnectionSettings.IsConfigured)
            ShowLogin();
        else
            ShowSettings();
    }

    public void ShowLogin()
    {
        CurrentItem = ConnectionSettings.IsConfigured ? LoginItem : SettingsItem;
    }

    public void ShowSettings()
    {
        CurrentItem = SettingsItem;
    }

    public void ShowMain()
    {
        if (CaupoSession.IsAuthenticated)
            CurrentItem = MainItem;
        else
            ShowLogin();
    }
}