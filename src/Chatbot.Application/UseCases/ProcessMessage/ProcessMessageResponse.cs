namespace Chatbot.Application.UseCases.ProcessMessage;

public record ProcessMessageResponse(Guid MessageId, string ConversationId, DateTime CreatedAt);
