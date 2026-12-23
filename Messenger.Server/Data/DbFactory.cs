using Microsoft.EntityFrameworkCore;

namespace Messenger.Server.Data;

/// <summary>
/// Фабрика контекста (занятие 6): сервер одновременно обрабатывает HTTP, TCP и UDP —
/// DbContext не потокобезопасен, поэтому каждая операция создаёт свой контекст
/// и освобождает его через await using.
/// </summary>
public sealed class DbFactory(string connectionString)
{
    private readonly DbContextOptions<MessengerDbContext> _options =
        new DbContextOptionsBuilder<MessengerDbContext>()
            .UseSqlite(connectionString)
            .AddInterceptors(new SqliteForeignKeyInterceptor()) // PRAGMA foreign_keys = ON (занятие 5)
            .Options;

    public MessengerDbContext Create() => new(_options);
}