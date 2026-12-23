using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Messenger.Client.Models;

/// <summary>
/// Разговор в левой панели (ТЗ 6.2.1): «Общий чат» или диалог с пользователем.
/// IsOnline — индикатор «в сети» (зелёная/серая точка), UnreadCount — счётчик непрочитанных
/// у неактивных разговоров (ТЗ 6.2.7).
/// </summary>
public sealed class ConversationItem : INotifyPropertyChanged
{
    public ConversationItem(bool isCommon, int? userId, string userName)
    {
        IsCommon = isCommon;
        UserId = userId;
        DisplayName = isCommon ? "Общий чат" : userName;
    }

    public bool IsCommon { get; }
    public int? UserId { get; }
    public string DisplayName { get; }

    private bool _isOnline;

    public bool IsOnline
    {
        get => _isOnline;
        set => SetField(ref _isOnline, value);
    }

    private int _unreadCount;

    public int UnreadCount
    {
        get => _unreadCount;
        set
        {
            if (SetField(ref _unreadCount, value))
                OnPropertyChanged(nameof(UnreadText));
        }
    }

    /// <summary>Бейдж разговора: число непрочитанных; пусто — бейджа нет.</summary>
    public string UnreadText => UnreadCount > 0 ? UnreadCount.ToString() : "";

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