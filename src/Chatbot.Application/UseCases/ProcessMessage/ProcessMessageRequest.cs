namespace Chatbot.Application.UseCases.ProcessMessage;

public record ProcessMessageRequest(string ConversationId, string Text);
