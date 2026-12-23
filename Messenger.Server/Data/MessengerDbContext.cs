using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Messenger.Server.Data;

/// <summary>
/// Контекст БД мессенджера (ТЗ 3.1, занятие 4). Схема управляется миграциями (EnsureCreated не используется).
/// DbContext не потокобезопасен: сервер создаёт контекст на операцию через <see cref="DbFactory"/>.
/// </summary>
public class MessengerDbContext(DbContextOptions<MessengerDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<Message> Messages => Set<Message>();
    public DbSet<Session> Sessions => Set<Session>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // User: UserName — до 32 символов (минимум 3 и допустимые символы проверяет приложение),
        // уникальный индекс (ТЗ 3.1).
        modelBuilder.Entity<User>(entity =>
        {
            entity.Property(x => x.UserName).HasMaxLength(32);
            entity.HasIndex(x => x.UserName).IsUnique();
        });

        // Message: текст до 2000 символов; непустота — проверка приложения (ТЗ 4.2).
        // Sender → Cascade: при удалении пользователя его сообщения удаляются;
        // Recipient → Restrict: удалить пользователя, которому кто-то писал, запрещено
        // (занятие 4, ТЗ 3.1).
        modelBuilder.Entity<Message>(entity =>
        {
            entity.Property(x => x.Text).HasMaxLength(2000);

            entity.HasOne(x => x.Sender)
                .WithMany(u => u.SentMessages)
                .HasForeignKey(x => x.SenderId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(x => x.Recipient)
                .WithMany()
                .HasForeignKey(x => x.RecipientId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // Session: Token — до 64 символов, уникальный индекс;
        // при удалении пользователя его сессии удаляются (Cascade) (ТЗ 3.1).
        modelBuilder.Entity<Session>(entity =>
        {
            entity.Property(x => x.Token).HasMaxLength(64);
            entity.HasIndex(x => x.Token).IsUnique();

            entity.HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // ТЗ 3.4: всё время в БД — UTC. SQLite хранит DateTime текстом без часового пояса,
        // поэтому при чтении восстанавливаем Kind=Utc: тогда System.Text.Json выдаёт
        // ISO 8601 с «Z» (протокол 4.1), а клиентский ToLocalTime() работает верно.
        // Порядок аргументов ValueConverter: первый — модель→провайдер (запись в БД),
        // второй — провайдер→модель (чтение из БД). Запись — как есть (Kind в текст всё
        // равно не сохраняется), чтение — навешивает Kind=Utc.
        foreach (var property in modelBuilder.Model.GetEntityTypes().SelectMany(t => t.GetProperties()))
        {
            if (property.ClrType == typeof(DateTime))
            {
                property.SetValueConverter(new ValueConverter<DateTime, DateTime>(
                    v => v,
                    v => DateTime.SpecifyKind(v, DateTimeKind.Utc)));
            }
            else if (property.ClrType == typeof(DateTime?))
            {
                property.SetValueConverter(new ValueConverter<DateTime?, DateTime?>(
                    v => v,
                    v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : (DateTime?)null));
            }
        }
    }
}