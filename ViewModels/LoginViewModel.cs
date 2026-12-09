using CaupoMobile.Services;

namespace CaupoMobile.ViewModels;

public class LoginViewModel : BindableObject
{
    private string _password = string.Empty;
    private string _statusMessage = string.Empty;
    private bool _isBusy;

    public string Password
    {
        get => _password;
        set
        {
            value ??= string.Empty;

            if (_password == value) return;

            _password = value;
            OnPropertyChanged();
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set
        {
            if (_statusMessage == value) return;

            _statusMessage = value;
            OnPropertyChanged();
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (_isBusy == value) return;

            _isBusy = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanInteract));
        }
    }

    public bool CanInteract => !IsBusy;

    public void Reset()
    {
        Password = string.Empty;
        StatusMessage = string.Empty;
    }

    public async Task<bool> LoginAsync()
    {
        if (IsBusy)
            return false;

        if (string.IsNullOrWhiteSpace(Password))
        {
            StatusMessage = "Unesite lozinku.";
            return false;
        }

        IsBusy = true;
        StatusMessage = "Prijava...";

        try
        {
            var result = await CaupoSession.LoginAsync(Password);

            StatusMessage = result.Message;

            return result.Success;
        }
        finally
        {
            Password = string.Empty;
            IsBusy = false;
        }
    }
}