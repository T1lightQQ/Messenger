namespace Messenger.Server.Data;

public class Session
{
    public int Id { get; set; }

    public string Token { get; set; } = "";

    public int UserId { get; set; }

    public User User { get; set; } = null!;

    public DateTime CreatedAt { get; set; }

    public DateTime ExpiresAt { get; set; }
}