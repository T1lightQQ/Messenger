using System.Windows.Input;

namespace Messenger.Client.Commands;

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