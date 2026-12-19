namespace AccountingAutomationHub.Domain.Tally;

/// <summary>
/// Durable queue item for background deletion of a Tally voucher that was proven
/// to be exclusively created by AAH and whose owning AAH source record has been deleted.
/// </summary>
public sealed record PendingTallyVoucherDeleteRecord(
    long Id,
    long ClientId,
    string FinancialYear,
    string CompanyKey,
    string EntityType,
    string SourceAnchor,
    string SourceKey,
    string TallyMasterId,
    string VoucherDate,
    string VoucherType,
    string Reference,
    string PartyLedger,
    decimal Amount,
    string Reason,
    string Status,
    string LastError,
    DateTime CreatedUtc,
    DateTime UpdatedUtc,
    DateTime? CompletedUtc);
