using Messenger.Shared;

namespace Messenger.Client.Models;

public sealed record MessageItem(int Id, string Author, string TimeText, string Text, bool IsOwn)
{
    public static MessageItem FromDto(MessageDto message, int selfId) => new(
        message.Id,
        message.SenderId == selfId ? "я" : message.SenderName,
        message.SentAt.ToLocalTime().ToString("dd.MM HH:mm"),
        message.Text,
        message.SenderId == selfId);
}