using Android.Content.Res;
using Android.Widget;
using Microsoft.Maui;
using Microsoft.Maui.Platform;
using CaupoMobile.ViewModels;

namespace CaupoMobile.Views;

public partial class LoginPage : ContentPage
{
    private readonly LoginViewModel _viewModel = new();

    public LoginPage()
    {
        InitializeComponent();
        BindingContext = _viewModel;

        PasswordEntry.Focused += PasswordEntry_Focused;
        PasswordEntry.HandlerChanged += (_, _) => ApplyPasswordAppearance();

        PasswordEntry.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Entry.TextColor))
                ApplyPasswordAppearance();
        };
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _viewModel.Reset();
        ApplyPasswordAppearance();
    }

    private void PasswordEntry_Focused(object? sender, FocusEventArgs e)
    {
        PasswordEntry.Dispatcher.Dispatch(async () =>
        {
            if (PasswordEntry.IsFocused && PasswordEntry.IsEnabled && !PasswordEntry.IsSoftInputShowing())
                await PasswordEntry.ShowSoftInputAsync(CancellationToken.None);
        });
    }

    private void ApplyPasswordAppearance()
    {
        if (PasswordEntry.Handler?.PlatformView is not EditText nativeEntry)
            return;

        nativeEntry.BackgroundTintList = ColorStateList.ValueOf(Android.Graphics.Color.Transparent);

        var cursor = nativeEntry.TextCursorDrawable?.Mutate();

        if (cursor != null)
        {
            cursor.SetTint(PasswordEntry.TextColor.ToPlatform());
            nativeEntry.TextCursorDrawable = cursor;
        }
    }

    private async void Login_Clicked(object? sender, EventArgs e)
    {
        if (_viewModel.IsBusy)
            return;

        PasswordEntry.Unfocus();

        if (await _viewModel.LoginAsync() && Shell.Current is AppShell shell)
            shell.ShowMain();
    }

    private void Settings_Clicked(object? sender, EventArgs e)
    {
        if (_viewModel.IsBusy)
            return;

        PasswordEntry.Unfocus();
        _viewModel.Reset();

        if (Shell.Current is AppShell shell)
            shell.ShowSettings();
    }
}