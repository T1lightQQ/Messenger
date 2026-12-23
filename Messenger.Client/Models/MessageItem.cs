using Messenger.Shared;

namespace Messenger.Client.Models;

/// <summary>
/// Сообщение в ленте (ТЗ 6.2.2): автор, время в местном часовом поясе
/// (SentAt.ToLocalTime()), текст; IsOwn — свои сообщения визуально отличаются.
/// </summary>
public sealed record MessageItem(int Id, string Author, string TimeText, string Text, bool IsOwn)
{
    public static MessageItem FromDto(MessageDto message, int selfId) => new(
        message.Id,
        message.SenderId == selfId ? "я" : message.SenderName,
        message.SentAt.ToLocalTime().ToString("dd.MM HH:mm"),
        message.Text,
        message.SenderId == selfId);
}