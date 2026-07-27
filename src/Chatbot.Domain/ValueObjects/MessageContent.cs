namespace Chatbot.Domain.ValueObjects;

public class MessageContent
{
    public string Type { get; set; } = "text";
    public string Text { get; set; } = string.Empty;
}
