using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Messenger.Client.Commands;
using Messenger.ClientCore;
using Messenger.Shared;

namespace Messenger.Client.ViewModels;

/// <summary>Результат успешного входа: данные, которые нужны окну чата (ТЗ 6.2.5).</summary>
public sealed record LoginResult(ApiClient Api, UserDto User, string Host);

/// <summary>
/// Модель окна входа (ТЗ 6.2.1–6.2.5): адрес сервера, логин, пароль (PasswordBox —
/// из code-behind); «Найти в сети» — список серверов, выбор подставляет адрес;
/// «Войти»/«Регистрация» — асинхронные команды (кнопки недоступны, видна индикация);
/// ошибки — текстом в окне, приложение не падает.
/// </summary>
public sealed class LoginViewModel : INotifyPropertyChanged
{
    private string _serverAddress = "127.0.0.1";
    private string _login = "";
    private string _password = "";
    private bool _isBusy;
    private string _statusMessage = "";
    private string _errorMessage = "";
    private DiscoveredServer? _selectedServer;

    public ObservableCollection<DiscoveredServer> FoundServers { get; } = new();

    public string ServerAddress { get => _serverAddress; set => SetField(ref _serverAddress, value); }
    public string Login { get => _login; set => SetField(ref _login, value); }

    /// <summary>Пароль передаётся из code-behind: PasswordBox не привязывается через Binding (ТЗ 6.2.1).</summary>
    public string Password { get => _password; set => SetField(ref _password, value); }

    /// <summary>Идёт запрос: кнопки недоступны (через CanExecute команд), статус — индикация (ТЗ 6.2.3).</summary>
    public bool IsBusy { get => _isBusy; set => SetField(ref _isBusy, value); }

    /// <summary>Статус/индикация: «Выполняется вход...», «Найдено серверов: N» и т.п.</summary>
    public string StatusMessage { get => _statusMessage; set => SetField(ref _statusMessage, value); }

    /// <summary>Ошибки («логин занят», «неверный пароль», «сервер недоступен») — текстом в окне (ТЗ 6.2.4).</summary>
    public string ErrorMessage { get => _errorMessage; set => SetField(ref _errorMessage, value); }

    /// <summary>Выбор сервера из списка «Найти в сети» подставляет адрес (ТЗ 6.2.2).</summary>
    public DiscoveredServer? SelectedServer
    {
        get => _selectedServer;
        set
        {
            if (SetField(ref _selectedServer, value) && value != null)
                ServerAddress = value.Address.ToString();
        }
    }

    public AsyncRelayCommand FindServersCommand { get; }
    public AsyncRelayCommand LoginCommand { get; }
    public AsyncRelayCommand RegisterCommand { get; }

    /// <summary>Срабатывает после успешного входа — окно открывает чат и закрывается (ТЗ 6.2.5).</summary>
    public event Action<LoginResult>? LoginSucceeded;

    public LoginViewModel()
    {
        FindServersCommand = new AsyncRelayCommand(FindServersAsync);
        LoginCommand = new AsyncRelayCommand(LoginAsync);
        RegisterCommand = new AsyncRelayCommand(RegisterAsync);
    }

    private async Task FindServersAsync()
    {
        IsBusy = true;
        ErrorMessage = "";
        StatusMessage = "Поиск серверов в сети...";
        try
        {
            List<DiscoveredServer> servers = await ServerDiscovery.DiscoverAsync(ServerDiscovery.DefaultTimeoutMs);
            FoundServers.Clear();
            foreach (DiscoveredServer server in servers)
                FoundServers.Add(server);
            StatusMessage = servers.Count == 0
                ? "Серверы не найдены"
                : $"Найдено серверов: {servers.Count}. Выберите сервер из списка.";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Не удалось выполнить поиск: {ex.Message}";
            StatusMessage = "";
        }
        finally { IsBusy = false; }
    }

    private async Task LoginAsync()
    {
        if (!ValidateInputs())
            return;
        IsBusy = true;
        ErrorMessage = "";
        StatusMessage = "Выполняется вход...";
        string host = ServerAddress.Trim();
        ApiClient api = new(host);
        try
        {
            LoginResponse response = await api.LoginAsync(new LoginRequest(Login.Trim(), Password));
            StatusMessage = "";
            LoginSucceeded?.Invoke(new LoginResult(api, response.User, host));
        }
        catch (Exception ex)
        {
            api.Dispose();
            StatusMessage = "";
            ErrorMessage = ex is ApiClientException apiEx
                ? apiEx.Message
                : $"Не удалось подключиться к серверу: {ex.Message}";
        }
        finally { IsBusy = false; }
    }

    private async Task RegisterAsync()
    {
        if (!ValidateInputs())
            return;
        IsBusy = true;
        ErrorMessage = "";
        StatusMessage = "Регистрация...";
        string host = ServerAddress.Trim();
        ApiClient api = new(host);
        try
        {
            await api.RegisterAsync(new RegisterRequest(Login.Trim(), Password));
            // Успешная регистрация сразу переходит ко входу — открывается окно чата
            // (сценарий ТЗ 4.5.2: «register (если нужно) → login → токен»).
            LoginResponse response = await api.LoginAsync(new LoginRequest(Login.Trim(), Password));
            StatusMessage = "";
            LoginSucceeded?.Invoke(new LoginResult(api, response.User, host));
        }
        catch (Exception ex)
        {
            api.Dispose();
            StatusMessage = "";
            ErrorMessage = ex is ApiClientException apiEx
                ? apiEx.Message
                : $"Не удалось зарегистрироваться: {ex.Message}";
        }
        finally { IsBusy = false; }
    }

    private bool ValidateInputs()
    {
        ErrorMessage = "";
        if (string.IsNullOrWhiteSpace(ServerAddress)) { ErrorMessage = "Укажите адрес сервера"; return false; }
        if (string.IsNullOrWhiteSpace(Login)) { ErrorMessage = "Укажите логин"; return false; }
        if (string.IsNullOrEmpty(Password)) { ErrorMessage = "Укажите пароль"; return false; }
        return true;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}