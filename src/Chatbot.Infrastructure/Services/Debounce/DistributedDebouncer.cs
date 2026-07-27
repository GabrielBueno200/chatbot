namespace Chatbot.Infrastructure.Services.Debounce;

using Microsoft.Extensions.Logging;
using StackExchange.Redis;

/// <summary>
/// In-house reproduction of the <c>DistributedDebounceThrottle</c> library's DebounceDispatcher
/// algorithm. Coordinates debouncing across multiple app instances using three Redis keys per
/// dispatch id (:init, :time, :lock) and a single-instance lock via SET NX PX.
/// </summary>
public class DistributedDebouncer
{
    private readonly IDatabase _db;
    private readonly ILogger<DistributedDebouncer> _logger;
    private readonly string _keyPrefix;
    private readonly TimeSpan _lockTtl;

    public DistributedDebouncer(
        IConnectionMultiplexer mux,
        ILogger<DistributedDebouncer> logger,
        string keyPrefix,
        TimeSpan lockTtl)
    {
        _db = mux.GetDatabase();
        _logger = logger;
        _keyPrefix = keyPrefix;
        _lockTtl = lockTtl;
    }

    /// <summary>
    /// Schedules <paramref name="action"/> to run once, after <paramref name="interval"/> of idle.
    /// Repeated calls with the same <paramref name="key"/> inside the interval collapse into a single
    /// invocation of the latest closure.
    /// </summary>
    public async Task DispatchAsync(string key, TimeSpan interval, Func<Task> action)
    {
        var keys = new KeySet(_keyPrefix, key);
        var lockToken = Guid.NewGuid().ToString("N");

        if (!await _db.LockTakeAsync(keys.Lock, lockToken, _lockTtl))
        {
            return;
        }

        try
        {
            var nowTicks = DateTime.UtcNow.Ticks;
            await _db.StringSetAsync(keys.Time, nowTicks);

            var initValue = await _db.StringGetAsync(keys.Init);
            if (!initValue.HasValue)
            {
                await _db.StringSetAsync(keys.Init, nowTicks);
            }

            _ = Task.Run(() => AttemptAsync(keys, interval, action));
        }
        finally
        {
            await _db.LockReleaseAsync(keys.Lock, lockToken);
        }
    }

    private async Task AttemptAsync(KeySet keys, TimeSpan interval, Func<Task> action)
    {
        await Task.Delay(interval);

        var lockToken = Guid.NewGuid().ToString("N");
        if (!await _db.LockTakeAsync(keys.Lock, lockToken, _lockTtl))
        {
            return;
        }

        try
        {
            var timeValue = await _db.StringGetAsync(keys.Time);
            if (!timeValue.HasValue || !long.TryParse(timeValue, out var lastTicks))
            {
                return;
            }

            var elapsedTicks = DateTime.UtcNow.Ticks - lastTicks;
            if (elapsedTicks < interval.Ticks)
            {
                return;
            }

            try
            {
                await action();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Debounced action threw for {Key}", keys.Base);
            }
            finally
            {
                await _db.KeyDeleteAsync(keys.Time);
                await _db.KeyDeleteAsync(keys.Init);
            }
        }
        finally
        {
            await _db.LockReleaseAsync(keys.Lock, lockToken);
        }
    }

    private readonly record struct KeySet(string Prefix, string Base)
    {
        public RedisKey Init => $"{Prefix}debounce:{Base}:init";
        public RedisKey Time => $"{Prefix}debounce:{Base}:time";
        public RedisKey Lock => $"{Prefix}debounce:{Base}:lock";
    }
}
