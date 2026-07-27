namespace Chatbot.Infrastructure.Settings;

public class RedisSettings
{
    public string ConnectionString { get; set; } = "localhost:6379";
    public int DebounceWindowSeconds { get; set; } = 3;
    public int ProcessingLockSeconds { get; set; } = 120;
}
