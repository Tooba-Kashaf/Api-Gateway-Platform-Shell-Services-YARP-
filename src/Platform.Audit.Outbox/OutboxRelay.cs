using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Platform.Audit.Outbox;

/// <summary>
/// Polls the outbox for committed-but-undispatched rows and ships them to the
/// broker with publisher confirms. Only marks a row dispatched AFTER the broker
/// confirms, so a crash mid-flight re-sends (at-least-once) rather than loses.
/// Consumers dedupe on EventId to make that idempotent.
/// </summary>
public sealed class OutboxRelay<TContext> : BackgroundService
    where TContext : DbContext, IOutboxDbContext
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IEventPublisher _publisher;
    private readonly ILogger<OutboxRelay<TContext>> _logger;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private const int BatchSize = 100;

    public OutboxRelay(IServiceScopeFactory scopeFactory, IEventPublisher publisher,
        ILogger<OutboxRelay<TContext>> logger)
    {
        _scopeFactory = scopeFactory;
        _publisher = publisher;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PumpAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Outbox relay pump failed; will retry.");
            }
            await Task.Delay(PollInterval, stoppingToken);
        }
    }

    private async Task PumpAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TContext>();

        var batch = await db.Outbox
            .Where(m => m.DispatchedAt == null)
            .OrderBy(m => m.Id)
            .Take(BatchSize)
            .ToListAsync(ct);

        foreach (var msg in batch)
        {
            _publisher.PublishConfirmed(msg.Payload, msg.EventId); // throws if unconfirmed
            msg.DispatchedAt = DateTimeOffset.UtcNow;
            msg.Attempts++;
        }

        if (batch.Count > 0)
        {
            await db.SaveChangesAsync(ct);
            _logger.LogInformation("Dispatched {Count} audit events.", batch.Count);
        }
    }
}
