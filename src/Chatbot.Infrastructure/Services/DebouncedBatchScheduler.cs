namespace Chatbot.Infrastructure.Services;

using Chatbot.Application.Services;
using Chatbot.Infrastructure.Services.Debounce;
using Chatbot.Infrastructure.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

public class DebouncedBatchScheduler : IBatchScheduler
{
    private readonly DistributedDebouncer _debouncer;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<DebouncedBatchScheduler> _logger;
    private readonly TimeSpan _window;

    public DebouncedBatchScheduler(
        DistributedDebouncer debouncer,
        IServiceScopeFactory scopeFactory,
        IOptions<RedisSettings> settings,
        ILogger<DebouncedBatchScheduler> logger)
    {
        _debouncer = debouncer;
        _scopeFactory = scopeFactory;
        _logger = logger;
        _window = TimeSpan.FromSeconds(settings.Value.DebounceWindowSeconds);
    }

    public Task ScheduleAsync(string key, Func<IServiceProvider, Task> action) =>
        _debouncer.DispatchAsync(key, _window, async () =>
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
