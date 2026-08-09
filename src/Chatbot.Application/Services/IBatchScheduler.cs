namespace Chatbot.Application.Services;

public interface IBatchScheduler
{
    Task ScheduleAsync(string key, Func<IServiceProvider, Task> action);
}
