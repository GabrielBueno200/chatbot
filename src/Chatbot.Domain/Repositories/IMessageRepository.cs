namespace Chatbot.Domain.Repositories;

using Chatbot.Domain.Entities;

public interface IMessageRepository
{
    Task<IEnumerable<Message>> GetByConversationIdAsync(string conversationId);
    Task<Message> CreateAsync(Message message);
}
