using Microsoft.EntityFrameworkCore;
using Messenger.Server.Data;
using Messenger.Shared;

namespace Messenger.Server.Services;

/// <summary>
/// Сообщения (ТЗ 5.2, занятие 6): сохранение и история. Сервис не знает про сокеты и HTTP —
/// принимает и возвращает DTO; одни и те же методы вызывают HTTP-обработчик (этап 3)
/// и TCP-обработчик (этап 4) — логика не копируется.
/// </summary>
public sealed class MessageService(DbFactory dbFactory)
{
    public const int MaxTextLength = 2000; // ТЗ 4.1: сообщение — 1–2000 символов
    public const int DefaultTake = 50;     // ТЗ 4.2: take по умолчанию
    public const int MaxTake = 100;        // ТЗ 4.2: take — 1–100

    /// <summary>
    /// Сохранить сообщение: текст непустой и не длиннее 2000 символов, получатель существует
    /// (иначе 404). Возвращает MessageDto с id и sentAt из БД — их клиент ждёт для отрисовки.
    /// </summary>
    public async Task<MessageDto> SaveAsync(AuthUser sender, SendMessageRequest request, CancellationToken ct = default)
    {
        string text = request.Text ?? "";
        // Протокол: сообщение — 1–2000 символов; «пустое» — ровно нулевая длина
        // (пример занятия 6: if (text.Length == 0) throw new ApiException(400, "Пустое сообщение")).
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
            RecipientId = recipientId, // null — общий чат (ТЗ 3.1)
            Text = text,
            SentAt = DateTime.UtcNow,  // всё время в БД — UTC (ТЗ 3.4)
        };
        db.Messages.Add(message);
        await db.SaveChangesAsync(ct);

        return new MessageDto(message.Id, sender.Id, sender.UserName, recipientId, text, message.SentAt);
    }

    /// <summary>
    /// История (ТЗ 4.2): без <paramref name="withUserId"/> — общий чат; с <paramref name="withUserId"/> —
    /// диалог текущего пользователя с указанным (в обе стороны). <paramref name="beforeId"/> — сообщения
    /// с id меньше указанного (постраничная загрузка «назад»). Возвращает последние
    /// <paramref name="take"/> сообщений от старых к новым.
    /// </summary>
    public async Task<List<MessageDto>> GetHistoryAsync(
        AuthUser current, int? withUserId, int? beforeId, int take, CancellationToken ct = default)
    {
        if (take < 1 || take > MaxTake)
            throw new ApiException(400, $"Параметр take должен быть от 1 до {MaxTake}");

        await using var db = dbFactory.Create();
        IQueryable<Message> query = db.Messages;

        if (withUserId == null)
            query = query.Where(m => m.RecipientId == null); // общий чат
        else
        {
            int with = withUserId.Value;
            query = query.Where(m =>
                (m.SenderId == current.Id && m.RecipientId == with) ||
                (m.SenderId == with && m.RecipientId == current.Id));
        }

        if (beforeId != null)
            query = query.Where(m => m.Id < beforeId.Value); // страница «назад»

        var history = await query
            .OrderByDescending(m => m.Id)
            .Take(take)
            .Select(m => new MessageDto(m.Id, m.SenderId, m.Sender.UserName, m.RecipientId, m.Text, m.SentAt))
            .ToListAsync(ct);

        history.Reverse(); // от старых к новым (протокол 4.2)
        return history;
    }
}