namespace Chatbot.Domain.Entities;

using Chatbot.Domain.ValueObjects;

public class Message
{
    public Guid MessageId { get; set; }
    public string ConversationId { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public MessageContent Contents { get; set; } = new();
    public DateTime CreatedAt { get; set; }
    public bool Processed { get; set; }
}
