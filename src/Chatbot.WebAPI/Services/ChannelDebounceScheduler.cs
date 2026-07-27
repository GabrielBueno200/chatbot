namespace Chatbot.WebAPI.Services;

using System.Threading.Channels;
using Chatbot.Application.Services;
using Chatbot.Application.UseCases.ProcessMessage;

public class ChannelDebounceScheduler : IDebounceScheduler
{
    private readonly Channel<DebounceJob> _channel;

    public ChannelDebounceScheduler()
    {
        _channel = Channel.CreateUnbounded<DebounceJob>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
    }

    public ChannelReader<DebounceJob> Reader => _channel.Reader;

    public ValueTask ScheduleAsync(string conversationId, string debounceToken, CancellationToken cancellationToken = default)
        => _channel.Writer.WriteAsync(new DebounceJob(conversationId, debounceToken), cancellationToken);
}

public record DebounceJob(string ConversationId, string DebounceToken);

public class DebounceProcessorService : BackgroundService
{
    private readonly ChannelDebounceScheduler _scheduler;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConversationDebouncer _debouncer;
    private readonly ILogger<DebounceProcessorService> _logger;
    private readonly TimeSpan _delayBuffer = TimeSpan.FromMilliseconds(200);

    public DebounceProcessorService(
        ChannelDebounceScheduler scheduler,
        IServiceScopeFactory scopeFactory,
        IConversationDebouncer debouncer,
        ILogger<DebounceProcessorService> logger)
    {
        _scheduler = scheduler;
        _scopeFactory = scopeFactory;
        _debouncer = debouncer;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var job in _scheduler.Reader.ReadAllAsync(stoppingToken))
        {
            _ = RunJobAsync(job, stoppingToken);
        }
    }

    private async Task RunJobAsync(DebounceJob job, CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(_debouncer.DebounceWindow + _delayBuffer, stoppingToken);

            using var scope = _scopeFactory.CreateScope();
            var useCase = scope.ServiceProvider.GetRequiredService<ProcessMessageUseCase>();
            await useCase.ProcessBatchAsync(job.ConversationId, job.DebounceToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Debounce job failed for conversation {ConversationId}", job.ConversationId);
        }
    }
}
