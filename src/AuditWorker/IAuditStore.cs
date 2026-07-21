using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Platform.Audit.Contracts;

namespace Platform.AuditWorker;

public interface IAuditStore
{
    /// <summary>Idempotent append. Skips if EventId already stored; else chains + persists.</summary>
    void Append(AuditEvent evt);
}

/// <summary>
/// Persists audit events to Postgres, hash-chained and deduped. Registered as a
/// singleton (the consumer is a singleton), so it creates a DI scope per append
/// to get a fresh DbContext, and serializes appends with a lock to keep the hash
/// chain strictly ordered.
/// </summary>
public sealed class PostgresAuditStore : IAuditStore
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<PostgresAuditStore> _logger;
    private readonly object _gate = new();
    private string? _lastHash;   // cache of the tail hash, to avoid re-querying each time

    public PostgresAuditStore(IServiceScopeFactory scopeFactory, ILogger<PostgresAuditStore> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public void Append(AuditEvent evt)
    {
        lock (_gate)
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AuditDbContext>();

            // Dedupe: at-least-once delivery means the same event can arrive twice.
            if (db.AuditRecords.Any(r => r.EventId == evt.EventId)) return;

            // Link to the previous record's hash (cached, else read the tail, else genesis).
            var prevHash = _lastHash ??=
                db.AuditRecords.OrderByDescending(r => r.Sequence).Select(r => r.Hash).FirstOrDefault()
                ?? HashChain.Genesis;

            var record = new AuditRecord
            {
                EventId = evt.EventId,
                TenantId = evt.TenantId,
                SubjectId = evt.SubjectId,
                Action = evt.Action,
                Resource = evt.Resource,
                CorrelationId = evt.CorrelationId,
                // Truncate to microseconds so the value hashed here matches exactly
                // what Postgres (microsecond resolution) stores and reads back —
                // otherwise the recomputed hash in /audit/verify won't match.
                OccurredAt = ToMicroseconds(evt.OccurredAt),
                RecordedAt = ToMicroseconds(DateTimeOffset.UtcNow),
                Details = evt.Details,
                PrevHash = prevHash,
            };
            record.Hash = HashChain.Compute(record, prevHash);

            db.AuditRecords.Add(record);
            db.SaveChanges();          // Sequence assigned here by the DB
            _lastHash = record.Hash;

            _logger.LogInformation(
                "AUDIT #{Seq} tenant={Tenant} actor={Actor} action={Action} resource={Resource} hash={Hash} prev={Prev}",
                record.Sequence, record.TenantId, record.SubjectId, record.Action, record.Resource,
                record.Hash[..12], record.PrevHash[..12]);
        }
    }

    // 1 microsecond = 10 ticks. Floor to a 10-tick boundary so the value is
    // already at Postgres's resolution and survives the DB round-trip unchanged.
    private static DateTimeOffset ToMicroseconds(DateTimeOffset t)
        => new(t.Ticks - (t.Ticks % 10), t.Offset);
}
