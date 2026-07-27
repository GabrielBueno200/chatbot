namespace Chatbot.Infrastructure.Services;

using Chatbot.Application.Services;
using Chatbot.Infrastructure.Settings;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

public class RedisConversationDebouncer : IConversationDebouncer
{
    private readonly IConnectionMultiplexer _redis;
    private readonly RedisSettings _settings;

    public RedisConversationDebouncer(IConnectionMultiplexer redis, IOptions<RedisSettings> settings)
    {
        _redis = redis;
        _settings = settings.Value;
    }

    public TimeSpan DebounceWindow => TimeSpan.FromSeconds(_settings.DebounceWindowSeconds);

    private static string PendingKey(string convId) => $"chatbot:pending:{convId}";
    private static string DebounceKey(string convId) => $"chatbot:debounce:{convId}";
    private static string ProcessingKey(string convId) => $"chatbot:processing:{convId}";

    public async Task<string> EnqueueAsync(string conversationId, Guid messageId)
    {
        var db = _redis.GetDatabase();
        var token = Guid.NewGuid().ToString("N");

        var batch = db.CreateBatch();
        var pushTask = batch.ListRightPushAsync(PendingKey(conversationId), messageId.ToString());
        var setTask = batch.StringSetAsync(
            DebounceKey(conversationId),
            token,
            TimeSpan.FromSeconds(_settings.DebounceWindowSeconds + 30));
        batch.Execute();
        await Task.WhenAll(pushTask, setTask);

        return token;
    }

    public async Task<PendingSnapshot?> TryAcquireProcessingAsync(string conversationId, string debounceToken)
    {
        var db = _redis.GetDatabase();

        var currentToken = await db.StringGetAsync(DebounceKey(conversationId));
        if (!currentToken.HasValue || currentToken != debounceToken)
            return null;

        var lockAcquired = await db.StringSetAsync(
            ProcessingKey(conversationId),
            "1",
            TimeSpan.FromSeconds(_settings.ProcessingLockSeconds),
            When.NotExists);
        if (!lockAcquired)
            return null;

        var items = await db.ListRangeAsync(PendingKey(conversationId));
        var ids = items
            .Where(v => v.HasValue)
            .Select(v => Guid.Parse(v!))
            .ToList();

        if (ids.Count == 0)
        {
            await db.KeyDeleteAsync(ProcessingKey(conversationId));
            return null;
        }

        return new PendingSnapshot(debounceToken, ids);
    }

    public async Task<bool> HasNewMessagesAsync(string conversationId, PendingSnapshot snapshot)
    {
        var db = _redis.GetDatabase();
        var currentLength = await db.ListLengthAsync(PendingKey(conversationId));
        return currentLength > snapshot.MessageIds.Count;
    }

    public async Task CompleteAsync(string conversationId, PendingSnapshot snapshot)
    {
        var db = _redis.GetDatabase();
        await db.ListTrimAsync(PendingKey(conversationId), snapshot.MessageIds.Count, -1);
    }

    public async Task ReleaseLockAsync(string conversationId)
    {
        var db = _redis.GetDatabase();
        await db.KeyDeleteAsync(ProcessingKey(conversationId));
    }

    public async Task<string?> GetLatestDebounceTokenAsync(string conversationId)
    {
        var db = _redis.GetDatabase();
        var value = await db.StringGetAsync(DebounceKey(conversationId));
        return value.HasValue ? value.ToString() : null;
    }
}
