namespace Chatbot.Application.Services;

public interface IDebounceScheduler
{
    ValueTask ScheduleAsync(string conversationId, string debounceToken, CancellationToken cancellationToken = default);
}
