namespace Means.Core;

/// <summary>
/// Console audit event shown in the enterprise admin UI.
/// The first version records coarse actions rather than full request payloads to avoid leaking secrets.
/// </summary>
public sealed record AuditEntry(
    long Id,
    DateTimeOffset OccurredAt,
    string Actor,
    string Action,
    string Resource,
    string Status,
    string? Message,
    long SequenceNumber = 0,
    string? PreviousHash = null,
    string? EntryHash = null);

/// <summary>
/// Integrity verification report for the SHA-256 hash-chained audit log.
/// </summary>
public sealed record AuditChainVerificationResult(
    bool IsValid,
    long TotalEntries,
    long VerifiedEntries,
    long? FirstBrokenSequence = null,
    string? FirstBrokenReason = null,
    string? LatestEntryHash = null);
