namespace Platform.AuditWorker;

/// <summary>
/// A persisted audit row. Append-only + tamper-evident: each row stores a hash
/// over its own content AND the previous row's hash, forming a chain. Any later
/// edit or deletion breaks the chain and is detectable — important for a
/// regulator-facing audit trail.
/// </summary>
public sealed class AuditRecord
{
    public long Sequence { get; set; }
    public Guid EventId { get; set; }
    public string TenantId { get; set; } = default!;
    public string SubjectId { get; set; } = default!;
    public string Action { get; set; } = default!;
    public string Resource { get; set; } = default!;
    public string? CorrelationId { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
    public string? Details { get; set; }

    public string PrevHash { get; set; } = default!;
    public string Hash { get; set; } = default!;
}
