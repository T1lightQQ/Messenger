using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Messenger.Server.Data;

/// <summary>
/// SQLite по умолчанию НЕ включает проверку внешних ключей (PRAGMA foreign_keys = OFF
/// на каждое соединение). Без этого ограничения Cascade/Restrict из миграций
/// (ТЗ 3.1, занятие 4) остаются декоративными: удаление пользователя проходило бы,
/// хотя на него ссылаются сообщения. Интерсептор включает проверку внешних ключей
/// на каждом открываемом EF Core соединении, чтобы нарушение ограничений
/// по-настоящему бросало DbUpdateException (занятие 5).
/// </summary>
public sealed class SqliteForeignKeyInterceptor : DbConnectionInterceptor
{
    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys = ON;";
        command.ExecuteNonQuery();
    }
}