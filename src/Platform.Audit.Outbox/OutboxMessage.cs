namespace Platform.Audit.Outbox;

/// <summary>
/// A row in the feature service's OWN database. The whole point of the outbox
/// pattern: the business change and this audit record are written in the SAME
/// transaction, so you can never perform the action without recording it — even
/// if the broker is down. A relay ships committed rows to RabbitMQ afterwards.
/// </summary>
public sealed class OutboxMessage
{
    public long Id { get; set; }                       // identity / sequence
    public Guid EventId { get; set; }
    public string Payload { get; set; } = default!;    // serialized AuditEvent
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? DispatchedAt { get; set; }  // null = not yet published
    public int Attempts { get; set; }
}

/// <summary>Implement on the feature service's DbContext so the outbox table is mapped.</summary>
public interface IOutboxDbContext
{
    Microsoft.EntityFrameworkCore.DbSet<OutboxMessage> Outbox { get; }
}
