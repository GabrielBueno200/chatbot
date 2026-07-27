namespace Chatbot.Application.UseCases.GetConversation;

using Chatbot.Domain.Repositories;

public class GetConversationUseCase
{
    private readonly IConversationRepository _conversationRepository;
    private readonly IMessageRepository _messageRepository;

    public GetConversationUseCase(
        IConversationRepository conversationRepository,
        IMessageRepository messageRepository)
    {
        _conversationRepository = conversationRepository;
        _messageRepository = messageRepository;
    }

    public async Task<GetConversationResponse> ExecuteAsync(string conversationId)
    {
        var conversation = await _conversationRepository.GetByIdAsync(conversationId)
            ?? throw new InvalidOperationException($"Conversation '{conversationId}' not found.");

        var messages = await _messageRepository.GetByConversationIdAsync(conversationId);

        return new GetConversationResponse(
            conversation.ConversationId,
            conversation.CreatedAt,
            messages.Select(m => new MessageDto(
                m.MessageId,
                m.Role,
                new MessageContentDto(m.Contents.Type, m.Contents.Text),
                m.CreatedAt)));
    }
}
