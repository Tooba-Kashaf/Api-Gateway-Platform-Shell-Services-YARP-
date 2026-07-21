using System.Text.Json;
using Platform.Audit.Contracts;

namespace Platform.Audit.Outbox;

public interface IAuditRecorder
{
    /// <summary>
    /// Stages an audit event into the outbox. Does NOT call SaveChanges — the
    /// caller commits it as part of the business transaction, giving atomicity.
    /// </summary>
    void Record(AuditEvent evt);
}

public sealed class AuditRecorder : IAuditRecorder
{
    private readonly IOutboxDbContext _db;
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    public AuditRecorder(IOutboxDbContext db) => _db = db;

    public void Record(AuditEvent evt)
    {
        _db.Outbox.Add(new OutboxMessage
        {
            EventId = evt.EventId,
            Payload = JsonSerializer.Serialize(evt, _json),
            CreatedAt = evt.OccurredAt,
        });
    }
}
