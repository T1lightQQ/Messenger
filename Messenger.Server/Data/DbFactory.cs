using Microsoft.EntityFrameworkCore;

namespace Messenger.Server.Data;

public sealed class DbFactory(string connectionString)
{
    private readonly DbContextOptions<MessengerDbContext> _options =
        new DbContextOptionsBuilder<MessengerDbContext>()
            .UseSqlite(connectionString)
            .AddInterceptors(new SqliteForeignKeyInterceptor())
            .Options;

    public MessengerDbContext Create() => new(_options);
}