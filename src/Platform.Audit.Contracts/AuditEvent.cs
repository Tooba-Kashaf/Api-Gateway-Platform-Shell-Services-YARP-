namespace Platform.Audit.Contracts;

/// <summary>
/// The shared wire contract for a business/security audit event. This is
/// "who did what, to what, when, in which tenant" — distinct from operational
/// logging (Serilog/OTel). Emitted by feature services, consumed by the worker.
/// </summary>
public sealed record AuditEvent
{
    public required Guid EventId { get; init; }
    public required string TenantId { get; init; }
    public required string SubjectId { get; init; }   // actor
    public required string Action { get; init; }       // e.g. "documents:create"
    public required string Resource { get; init; }     // e.g. "document/XYZ"
    public string? CorrelationId { get; init; }
    public DateTimeOffset OccurredAt { get; init; }
    public string? Details { get; init; }              // JSON blob, optional
}
