namespace Chatbot.Infrastructure.Settings;

public class RedisSettings
{
    public string ConnectionString { get; set; } = "localhost:6379";
    public int DebounceWindowSeconds { get; set; } = 3;
    public int RedLockExpirySeconds { get; set; } = 120;
    public string RedisKeysPrefix { get; set; } = "chatbot:";
}
