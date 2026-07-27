namespace Chatbot.Domain.Repositories;

using Chatbot.Domain.Entities;

public interface IConversationRepository
{
    Task<Conversation?> GetByIdAsync(string conversationId);
    Task<Conversation> CreateAsync(Conversation conversation);
}
