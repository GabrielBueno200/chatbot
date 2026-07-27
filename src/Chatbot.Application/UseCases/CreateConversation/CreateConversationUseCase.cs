namespace Chatbot.Application.UseCases.CreateConversation;

using Chatbot.Domain.Entities;
using Chatbot.Domain.Repositories;

public class CreateConversationUseCase
{
    private readonly IConversationRepository _conversationRepository;

    public CreateConversationUseCase(IConversationRepository conversationRepository)
    {
        _conversationRepository = conversationRepository;
    }

    public async Task<CreateConversationResponse> ExecuteAsync()
    {
        var conversation = new Conversation
        {
            ConversationId = Guid.NewGuid().ToString(),
            CreatedAt = DateTime.UtcNow
        };

        var created = await _conversationRepository.CreateAsync(conversation);
        return new CreateConversationResponse(created.ConversationId, created.CreatedAt);
    }
}
