namespace Messenger.Server.Data;

public class Message
{
    public int Id { get; set; }

    public string Text { get; set; } = "";

    public DateTime SentAt { get; set; }

    public int SenderId { get; set; }

    public User Sender { get; set; } = null!;

    public int? RecipientId { get; set; }

    public User? Recipient { get; set; }
}