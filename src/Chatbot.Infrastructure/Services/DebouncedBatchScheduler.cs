namespace Chatbot.Infrastructure.Services;

using Chatbot.Application.Services;
using Chatbot.Infrastructure.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RedisDebounceThrottle;

public class DebouncedBatchScheduler : IBatchScheduler
{
    private readonly IDebounceThrottle _debounceThrottle;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<DebouncedBatchScheduler> _logger;
    private readonly TimeSpan _window;

    public DebouncedBatchScheduler(
        IDebounceThrottle debounceThrottle,
        IServiceScopeFactory scopeFactory,
        IOptions<RedisSettings> settings,
        ILogger<DebouncedBatchScheduler> logger)
    {
        _debounceThrottle = debounceThrottle;
        _scopeFactory = scopeFactory;
        _logger = logger;
        _window = TimeSpan.FromSeconds(settings.Value.DebounceWindowSeconds);
    }

    public Task ScheduleAsync(string key, Func<IServiceProvider, Task> action) =>
        _debounceThrottle
            .DebounceDispatcher(key, _window)
            .DispatchAsync(async () =>
            {
                using var scope = _scopeFactory.CreateScope();
                try
                {
                    await action(scope.ServiceProvider);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Batch failed for {Key}", key);
                }
            });
}
