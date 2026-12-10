using CaupoMobile.Services;
using CaupoMobile.ViewModels;

namespace CaupoMobile;

public partial class MainPage : ContentPage
{
    private readonly MainViewModel _viewModel = new();

    public MainPage()
    {
        InitializeComponent();

        BindingContext = _viewModel;

        _viewModel.SessionExpired += ShowLogin;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();

        await LoadArticlesAsync();
    }

    private async Task LoadArticlesAsync()
    {
        await _viewModel.LoadAsync();

        if (!CaupoSession.IsAuthenticated)
            ShowLogin();
    }

    private static void ShowLogin()
    {
        if (Shell.Current is AppShell shell)
            shell.ShowLogin();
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