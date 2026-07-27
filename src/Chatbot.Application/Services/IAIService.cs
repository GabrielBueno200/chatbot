namespace Chatbot.Application.Services;

using Chatbot.Domain.Entities;

public interface IAIService
{
    Task<string> GenerateResponseAsync(IEnumerable<Message> conversationHistory);
}
