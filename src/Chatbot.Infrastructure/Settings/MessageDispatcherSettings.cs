namespace Chatbot.Infrastructure.Settings;

public class MessageDispatcherSettings
{
    public string? WebhookUrl { get; set; }
    public int TimeoutSeconds { get; set; } = 10;
}
