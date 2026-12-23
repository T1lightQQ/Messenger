using System.Windows.Input;

namespace Messenger.Client.Commands;

/// <summary>
/// Асинхронная команда для кнопок (ТЗ 6.2.3): пока задача выполняется, CanExecute ложен —
/// кнопки недоступны, «пока идёт запрос, кнопки недоступны». Индикация — в статусном тексте
/// ViewModel. Исключения из метода.execute перехватывает сама ViewModel
/// (ТЗ 6.2.3: исключение из async void роняет приложение).
/// </summary>
public sealed class AsyncRelayCommand : ICommand
{
    private readonly Func<Task> _execute;
    private readonly Func<bool>? _canExecute;
    private bool _isBusy;

    public AsyncRelayCommand(Func<Task> execute, Func<bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    /// <summary>Идёт ли сейчас запрос (на него переставляются CanExecute кнопок).</summary>
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (_isBusy == value)
                return;
            _isBusy = value;
            CanExecuteChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool CanExecute(object? parameter) => !IsBusy && (_canExecute?.Invoke() ?? true);

    public void Execute(object? parameter) => _ = RunAsync();

    private async Task RunAsync()
    {
        if (IsBusy)
            return;
        IsBusy = true;
        try { await _execute(); }
        finally { IsBusy = false; }
    }
}