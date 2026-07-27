namespace Chatbot.Application.Services;

public interface IConversationDebouncer
{
    TimeSpan DebounceWindow { get; }

    Task<string> EnqueueAsync(string conversationId, Guid messageId);

    Task<PendingSnapshot?> TryAcquireProcessingAsync(string conversationId, string debounceToken);

    Task<bool> HasNewMessagesAsync(string conversationId, PendingSnapshot snapshot);

    Task CompleteAsync(string conversationId, PendingSnapshot snapshot);

    Task ReleaseLockAsync(string conversationId);

    Task<string?> GetLatestDebounceTokenAsync(string conversationId);
}

public record PendingSnapshot(string DebounceToken, IReadOnlyList<Guid> MessageIds);
