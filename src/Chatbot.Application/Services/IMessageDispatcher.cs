namespace Chatbot.Application.Services;

using Chatbot.Domain.Entities;

public interface IMessageDispatcher
{
    Task DispatchAsync(Message assistantMessage, CancellationToken cancellationToken = default);
}
