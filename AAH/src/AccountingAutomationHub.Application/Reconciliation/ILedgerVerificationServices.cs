using AccountingAutomationHub.Domain.Reconciliation;

namespace AccountingAutomationHub.Application.Reconciliation;

/// <summary>
/// Optional OCR fallback supplied by the desktop host when a scanned PDF or image statement
/// contains no selectable text layer. Keeps Infrastructure independent of WPF/Python hosts.
/// </summary>
public interface IOcrStatementTextExtractor
{
    Task<IReadOnlyList<string>> ExtractPagesTextAsync(string filePath, CancellationToken cancellationToken);
}

public interface IPartyStatementParser
{
    Task<ParsedPartyStatement> ParseAsync(
        string filePath,
        PartyStatementFormatProfile? learnedProfile = null,
        StatementPerspective? perspectiveOverride = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Pluggable book adapter so Accounting (Phase 1) and Audit (Phase 2) feed
/// the exact same Ledger Verification matching & reconciliation engine.
/// </summary>
public interface IPartyLedgerBookSource
{
    IReadOnlyList<PartyVerificationOverviewRow> ListPartyLedgers(long clientId, string financialYear);

    PartyBookLedgerSnapshot LoadPartyBookSnapshot(
        long clientId,
        string financialYear,
        string partyLedgerName);

    IReadOnlyList<LedgerMasterSummaryItem> GetMasterLedgerCatalog(long clientId, string financialYear);
}

public interface ILedgerVerificationRepository
{
    void Initialize();

    IReadOnlyList<PartyStatementFormatProfile> GetFormatProfiles();
    PartyStatementFormatProfile? FindBestFormatProfile(string layoutSignature, string vendorNameKey, string vendorGstin);
    void SaveFormatProfile(PartyStatementFormatProfile profile);
    bool DeleteFormatProfile(long id);

    IReadOnlyList<PartyStatementNarrationRule> GetNarrationRules(string? vendorGstinOrKey = null);
    void SaveNarrationRule(PartyStatementNarrationRule rule);
    bool DeleteNarrationRule(long id);

    void SaveVerificationSnapshot(LedgerVerificationResult result, IEnumerable<string>? resolvedRowKeys = null);
    LedgerVerificationResult? GetLatestVerificationSnapshot(long clientId, string financialYear, string partyLedgerName);
    IReadOnlyDictionary<string, LedgerVerificationResult> GetLatestSnapshotsByClient(long clientId, string financialYear);
}

public interface IPartyLedgerVerificationService
{
    Task<LedgerVerificationResult> VerifyAsync(
        long clientId,
        string financialYear,
        string partyLedgerName,
        string statementFilePath,
        PartyStatementFormatProfile? profileOverride = null,
        StatementPerspective? perspectiveOverride = null,
        CancellationToken cancellationToken = default);

    Task<ParsedPartyStatement> ParseStatementAsync(
        long clientId,
        string statementFilePath,
        PartyStatementFormatProfile? profileOverride = null,
        StatementPerspective? perspectiveOverride = null,
        CancellationToken cancellationToken = default);

    LedgerVerificationResult Reconcile(
        ParsedPartyStatement statement,
        PartyBookLedgerSnapshot books);

    string BuildNormalizedClusterKey(string? remarks, string? statementType, string? refTag);
}

public interface IPartyVoucherActionService
{
    IReadOnlyList<LedgerMasterSummaryItem> GetFilteredCounterLedgers(
        long clientId,
        string financialYear,
        bool counterIsDebit,
        bool includeCrossSide);

    IReadOnlyList<string> GetAvailableLedgerGroups(
        long clientId,
        string financialYear);

    LedgerNaturalSide ClassifyGroupNaturalSide(string? parentGroup);

    string ValidateCrossSide(
        long clientId,
        string financialYear,
        DirectVoucherDraftRequest request);

    Task<DirectVoucherExecutionResult> ExecuteAsync(
        DirectVoucherDraftRequest request,
        CancellationToken cancellationToken = default);

    Task<int> SyncSavedActionToTallyAsync(
        long clientId,
        string financialYear,
        DirectVoucherActionKind actionKind,
        DateTime? minDate,
        DateTime? maxDate,
        bool includeBankRemap,
        DateTime? bankMinDate,
        DateTime? bankMaxDate,
        bool includeCashRemap,
        DateTime? cashMinDate,
        DateTime? cashMaxDate,
        CancellationToken cancellationToken = default);
}

public interface IPartyReconciliationWorkbookExporter
{
    void ExportWorkbook(string destinationPath, LedgerVerificationResult result);
}
