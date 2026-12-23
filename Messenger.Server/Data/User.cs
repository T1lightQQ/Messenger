namespace Messenger.Server.Data;

public class User
{
    public int Id { get; set; }

    public string UserName { get; set; } = "";

    public string PasswordHash { get; set; } = "";

    public string PasswordSalt { get; set; } = "";

    public DateTime CreatedAt { get; set; }

    public DateTime? LastSeenAt { get; set; }

    public ICollection<Message> SentMessages { get; set; } = new List<Message>();
}