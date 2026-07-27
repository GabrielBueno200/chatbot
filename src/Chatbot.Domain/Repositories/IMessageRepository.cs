namespace Chatbot.Domain.Repositories;

using Chatbot.Domain.Entities;

public interface IMessageRepository
{
    Task<IEnumerable<Message>> GetByConversationIdAsync(string conversationId);
    Task<Message> CreateAsync(Message message);
    Task<IReadOnlyList<Message>> GetUnprocessedAsync(string conversationId);
    Task<IReadOnlyList<Message>> GetUpToAsync(string conversationId, DateTime cutoff);
    Task<bool> HasUnprocessedAfterAsync(string conversationId, DateTime cutoff);
    Task MarkProcessedAsync(IEnumerable<Guid> messageIds);
}
