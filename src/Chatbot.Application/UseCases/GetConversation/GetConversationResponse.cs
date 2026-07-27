namespace Chatbot.Application.UseCases.GetConversation;

public record MessageContentDto(string Type, string Text);
public record MessageDto(Guid MessageId, string Role, MessageContentDto Contents, DateTime CreatedAt);
public record GetConversationResponse(string ConversationId, DateTime CreatedAt, IEnumerable<MessageDto> Messages);
