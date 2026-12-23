using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Messenger.Server.Data;

public sealed class MessengerDbContextFactory : IDesignTimeDbContextFactory<MessengerDbContext>
{
    public MessengerDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<MessengerDbContext>()
            .UseSqlite("Data Source=messenger.db")
            .Options);
}