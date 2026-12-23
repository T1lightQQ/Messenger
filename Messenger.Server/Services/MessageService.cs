using Microsoft.EntityFrameworkCore;
using Messenger.Server.Data;
using Messenger.Shared;

namespace Messenger.Server.Services;

public sealed class MessageService(DbFactory dbFactory)
{
    public const int MaxTextLength = 2000;
    public const int DefaultTake = 50;
    public const int MaxTake = 100;

    // Сохранение сообщения в базе данных
    public async Task<MessageDto> SaveAsync(AuthUser sender, SendMessageRequest request, CancellationToken ct = default)
    {
        string text = request.Text ?? "";
        if (text.Length == 0)
            throw new ApiException(400, "Пустое сообщение");
        if (text.Length > MaxTextLength)
            throw new ApiException(400, $"Сообщение слишком длинное: максимум {MaxTextLength} символов");

        await using var db = dbFactory.Create();
        int? recipientId = request.RecipientId;
        if (recipientId != null && !await db.Users.AnyAsync(u => u.Id == recipientId, ct))
            throw new ApiException(404, "Получатель не найден");

        var message = new Message
        {
            SenderId = sender.Id,
            RecipientId = recipientId,
            Text = text,
            SentAt = DateTime.UtcNow,
        };
        db.Messages.Add(message);
        await db.SaveChangesAsync(ct);

        return new MessageDto(message.Id, sender.Id, sender.UserName, recipientId, text, message.SentAt);
    }

    public async Task<List<MessageDto>> GetHistoryAsync(
        AuthUser current, int? withUserId, int? beforeId, int take, CancellationToken ct = default)
    {
        if (take < 1 || take > MaxTake)
            throw new ApiException(400, $"Параметр take должен быть от 1 до {MaxTake}");

        await using var db = dbFactory.Create();
        IQueryable<Message> query = db.Messages;

        if (withUserId == null)
            query = query.Where(m => m.RecipientId == null);
        else
        {
            int with = withUserId.Value;
            query = query.Where(m =>
                (m.SenderId == current.Id && m.RecipientId == with) ||
                (m.SenderId == with && m.RecipientId == current.Id));
        }

        if (beforeId != null)
            query = query.Where(m => m.Id < beforeId.Value);

        var history = await query
            .OrderByDescending(m => m.Id)
            .Take(take)
            .Select(m => new MessageDto(m.Id, m.SenderId, m.Sender.UserName, m.RecipientId, m.Text, m.SentAt))
            .ToListAsync(ct);

        history.Reverse();
        return history;
    }
}
