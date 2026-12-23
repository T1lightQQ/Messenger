using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Messenger.Server.Data;

/// <summary>
/// Фабрика для инструментов dotnet ef (занятие 5, ТЗ 3.3):
/// у контекста конструктор с options, поэтому нужен IDesignTimeDbContextFactory.
/// Строка подключения здесь нужна только для построения модели (миграции).
/// </summary>
public sealed class MessengerDbContextFactory : IDesignTimeDbContextFactory<MessengerDbContext>
{
    public MessengerDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<MessengerDbContext>()
            .UseSqlite("Data Source=messenger.db")
            .Options);
}