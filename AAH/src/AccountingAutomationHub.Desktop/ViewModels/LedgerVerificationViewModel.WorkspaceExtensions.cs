using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using AccountingAutomationHub.Desktop.Collections;
using AccountingAutomationHub.Desktop.Commands;
using AccountingAutomationHub.Desktop.Services;
using AccountingAutomationHub.Domain.Common;
using AccountingAutomationHub.Domain.Reconciliation;
using AccountingAutomationHub.Infrastructure.Reconciliation;

namespace AccountingAutomationHub.Desktop.ViewModels;

public sealed class VerificationBlockLayoutItem : ViewModelBase
{
    private bool _isBlockVisible;
    private bool _canMoveLeft;
    private bool _canMoveRight;
    private bool _canToggleVisibility = true;

    public required LedgerVerificationBlockKind Kind { get; init; }
    public required string Title { get; init; }
    public required string AccentRole { get; init; } // "Accent", "Info", "Success", "Neutral"

    public bool IsBlockVisible { get => _isBlockVisible; set => SetProperty(ref _isBlockVisible, value); }
    public bool CanMoveLeft { get => _canMoveLeft; set => SetProperty(ref _canMoveLeft, value); }
    public bool CanMoveRight { get => _canMoveRight; set => SetProperty(ref _canMoveRight, value); }
    public bool CanToggleVisibility { get => _canToggleVisibility; set => SetProperty(ref _canToggleVisibility, value); }
}

public sealed class EditableVoucherLineRow : ViewModelBase
{
    private string _drCr = "Dr";
    private string _ledgerName = string.Empty;
    private string _parentGroup = string.Empty;
    private decimal _amount;
    private bool _isAnchorParty;
    private readonly Action _onChanged;

    public EditableVoucherLineRow(Action onChanged) => _onChanged = onChanged;

    public string DrCr
    {
        get => _drCr;
        set { if (SetProperty(ref _drCr, value ?? "Dr")) _onChanged(); }
    }

    public string LedgerName
    {
        get => _ledgerName;
        set { if (SetProperty(ref _ledgerName, value ?? string.Empty)) _onChanged(); }
    }

    public string ParentGroup
    {
        get => _parentGroup;
        set => SetProperty(ref _parentGroup, value ?? string.Empty);
    }

    public decimal Amount
    {
        get => _amount;
        set { if (SetProperty(ref _amount, Math.Max(0m, value))) _onChanged(); }
    }

    public bool IsAnchorParty
    {
        get => _isAnchorParty;
        set => SetProperty(ref _isAnchorParty, value);
    }

    public IReadOnlyList<string> DrCrOptions { get; } = ["Dr", "Cr"];
}

public sealed class ManualLinkCandidateRow
{
    private static readonly CultureInfo IndianCulture = CultureInfo.GetCultureInfo("en-IN");

    public required string SourceSystem { get; init; } // "AAH" or "Tally"
    public required string SourceModule { get; init; }
    public required string TargetEntryKey { get; init; } // EntryId or MasterId
    public required DateTime Date { get; init; }
    public required string DisplayDoc { get; init; }
    public string ReferenceNumber { get; init; } = string.Empty;
    public string OtherLedgers { get; init; } = string.Empty;
    public string Narration { get; init; } = string.Empty;
    public decimal Debit { get; init; }
    public decimal Credit { get; init; }
    public PartyLedgerBookEntry? Entry { get; init; }

    public string DateText => Date == default ? "-" : Date.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture);
    public string AmountText => Debit > 0m
        ? $"Dr ₹{Debit.ToString("N2", IndianCulture)}"
        : $"Cr ₹{Credit.ToString("N2", IndianCulture)}";
    public string SummaryLabel
    {
        get
        {
            var narr = (Narration ?? string.Empty).Trim();
            if (narr.Length > 55) narr = narr[..55] + "…";
            var extra = !string.IsNullOrWhiteSpace(OtherLedgers) ? OtherLedgers.Trim() : narr;
            return $"{DateText} · [{SourceSystem}/{SourceModule}] {DisplayDoc} · {AmountText}{(extra.Length > 0 ? $" · {extra}" : "")}";
        }
    }
}

public sealed class SplitStatementDisplayRow
{
    private static readonly CultureInfo IndianCulture = CultureInfo.GetCultureInfo("en-IN");

    public required LedgerVerificationLineMatch Match { get; init; }
    public required ParsedStatementLine Line { get; init; }
    public bool HideAahDetails { get; init; }
    public string RowKey => Match.RowKey;
    public string StatementLineKey => Match.StatementLineKey;
    public string DateText => Line.Date == default ? "-" : Line.Date.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture);
    public string RefText => !string.IsNullOrWhiteSpace(Line.OdnOrTaxDocNo) ? Line.OdnOrTaxDocNo
        : !string.IsNullOrWhiteSpace(Line.DocNo) ? Line.DocNo
        : !string.IsNullOrWhiteSpace(Line.PaymentRef) ? Line.PaymentRef
        : Line.StatementType;
    public string Particulars => !string.IsNullOrWhiteSpace(Line.Particulars) ? Line.Particulars : Match.OriginalNarration;
    public string DrText => Line.BookDebit > 0m ? Line.BookDebit.ToString("N2", IndianCulture) : "";
    public string CrText => Line.BookCredit > 0m ? Line.BookCredit.ToString("N2", IndianCulture) : "";
    public bool IsMatched => HideAahDetails ? (Match.TallyEntries.Count > 0 || Match.IsResolved) : (Match.AahEntries.Count > 0 || Match.TallyEntries.Count > 0 || Match.IsResolved);
    public string StatusBadge => Match.IsResolved ? $"RESOLVED ({Match.ResolutionKind})"
        : Match.IsManualLink ? "MANUAL PAIR"
        : Match.Status switch
        {
            LedgerMatchStatus.Matched3Way => "MATCHED",
            LedgerMatchStatus.MatchedRounding => "±RND",
            LedgerMatchStatus.ContraLoop => "CONTRA",
            LedgerMatchStatus.CrossLedgerAlert => "CROSS-LEDGER",
            LedgerMatchStatus.MissingInTally => "NO TALLY",
            LedgerMatchStatus.TallyAahMismatch => "DRIFT",
            _ => "UNMATCHED"
        };
    public string StatusCategory => Match.IsResolved || Match.Status is LedgerMatchStatus.Matched3Way or LedgerMatchStatus.MatchedRounding
        ? "Green"
        : Match.Status == LedgerMatchStatus.ContraLoop ? "Blue"
        : Match.Status is LedgerMatchStatus.CrossLedgerAlert or LedgerMatchStatus.TallyAahMismatch ? "Amber"
        : "Red";
}

public sealed class SplitBookDisplayRow
{
    private static readonly CultureInfo IndianCulture = CultureInfo.GetCultureInfo("en-IN");

    public required LedgerVerificationLineMatch Match { get; init; }
    public bool HideAahDetails { get; init; }
    public string RowKey => Match.RowKey;
    public string SystemBadge => HideAahDetails
        ? "TALLY XML"
        : (Match.AahEntries.Count > 0 && Match.TallyEntries.Count > 0
            ? "AAH + TALLY"
            : Match.AahEntries.Count > 0
                ? $"AAH ({Match.PrimaryAahEntry?.CleanModuleName})"
                : "TALLY ONLY");
    public string DateText
    {
        get
        {
            var d = HideAahDetails
                ? (Match.PrimaryTallyEntry?.Date ?? Match.Date)
                : (Match.PrimaryAahEntry?.Date ?? Match.PrimaryTallyEntry?.Date ?? Match.Date);
            return d == default ? "-" : d.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture);
        }
    }
    public string VoucherText
    {
        get
        {
            var tal = Match.TallyEntries.Count > 0 ? string.Join(" + ", Match.TallyEntries.Select(e => e.DisplayDoc)) : "";
            if (HideAahDetails) return tal;
            var aah = Match.AahEntries.Count > 0 ? string.Join(" + ", Match.AahEntries.Select(e => e.DisplayDoc)) : "";
            if (aah.Length > 0 && tal.Length > 0 && !aah.Equals(tal, StringComparison.OrdinalIgnoreCase))
                return $"{aah}  |  Tally: {tal}";
            return aah.Length > 0 ? aah : tal;
        }
    }
    public string DetailText
    {
        get
        {
            var entry = HideAahDetails ? Match.PrimaryTallyEntry : (Match.PrimaryAahEntry ?? Match.PrimaryTallyEntry);
            if (entry is null) return string.Empty;
            var parts = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(entry.OtherLedgers)) parts.Add(entry.OtherLedgers.Trim());
            if (!string.IsNullOrWhiteSpace(entry.Narration)) parts.Add(entry.Narration.Trim());
            return string.Join(" · ", parts);
        }
    }
    public string AahDrCrText => Match.AahDebitTotal > 0m
        ? $"Dr {Match.AahDebitTotal.ToString("N2", IndianCulture)}"
        : Match.AahCreditTotal > 0m ? $"Cr {Match.AahCreditTotal.ToString("N2", IndianCulture)}" : "-";
    public string TallyDrCrText => Match.TallyDebitTotal > 0m
        ? $"Dr {Match.TallyDebitTotal.ToString("N2", IndianCulture)}"
        : Match.TallyCreditTotal > 0m ? $"Cr {Match.TallyCreditTotal.ToString("N2", IndianCulture)}" : "-";
    public bool IsMatchedToStatement => Match.StatementLine is not null;
    public string StatusCategory => Match.IsResolved || (Match.StatementLine is not null && Match.Status is LedgerMatchStatus.Matched3Way or LedgerMatchStatus.MatchedRounding)
        ? "Green"
        : Match.Status is LedgerMatchStatus.TallyAahMismatch or LedgerMatchStatus.MissingInTally ? "Amber"
        : "Red";
}

public sealed class SubLedgerSectionDisplayItem
{
    private static readonly CultureInfo IndianCulture = CultureInfo.GetCultureInfo("en-IN");

    public required ParsedStatementSubLedgerSection Model { get; init; }
    public string SectionTitle => Model.SectionTitle;
    public string OpeningText => LedgerBalanceTextFormatter.FormatSigned(Model.OpeningBalance);
    public string ClosingText => LedgerBalanceTextFormatter.FormatSigned(Model.ClosingBalance);
    public int EntryCount => Model.Entries.Count;
    public string SummaryHeader => $"{SectionTitle}  ({EntryCount} entries · Opening: {OpeningText} · Closing: {ClosingText})";
    public List<SubLedgerEntryDisplayRow> EntryRows { get; init; } = [];
}

public sealed class SubLedgerEntryDisplayRow
{
    private static readonly CultureInfo IndianCulture = CultureInfo.GetCultureInfo("en-IN");

    public required ParsedStatementSubLedgerEntry Model { get; init; }
    public string DateText => Model.Date.HasValue ? Model.Date.Value.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture) : "-";
    public string DocumentNo => Model.DocumentNo;
    public string Narration => Model.Narration;
    public string DebitText => Model.Debit > 0m ? Model.Debit.ToString("N2", IndianCulture) : "";
    public string CreditText => Model.Credit > 0m ? Model.Credit.ToString("N2", IndianCulture) : "";
    public string ClosingText => LedgerBalanceTextFormatter.FormatSigned(Model.ClosingBalance);
}

public sealed partial class LedgerVerificationViewModel
{
    // =========================================================================
    // Extension State Fields (Split View, Voucher Inspector/Alter, Manual Link,
    // Period Drill-Down, Multi-Line Split Journal, Overview Filter, Rule Edit)
    // =========================================================================
    private bool _isSplitViewMode;
    private bool _splitShowUnmatchedOnly;
    private SplitStatementDisplayRow? _selectedSplitStatementRow;
    private SplitBookDisplayRow? _selectedSplitBookRow;
    private string _activePeriodMonthFilter = string.Empty;
    private DateTime? _activePeriodDateFilter;
    private string _overviewFilterMode = "All";

    // Hideable & Rearrangeable Block Layout Preferences
    private LedgerVerificationLayoutPreferences _layoutPreferences = new();
    private bool _forceShowAahInInspector;
    public event EventHandler? BlockLayoutChanged;

    // Multi-selection tracking on Tab 0 DataGrid
    private List<LedgerLineMatchDisplayRow> _selectedLineRows = [];

    // Voucher Inspector & Alter Modal
    private bool _isVoucherInspectorOpen;
    private LedgerVerificationLineMatch? _inspectedLineMatch;
    private VoucherInspectionDetail? _inspectedAahDetail;
    private VoucherInspectionDetail? _inspectedTallyDetail;
    private bool _isAlterModeActive;
    private bool _isDeleteConfirmVisible;
    private string _inspectorErrorMessage = string.Empty;
    private string _inspectorStatusBanner = string.Empty;
    private DateTime _alterVoucherDate = DateTime.Today;
    private string _alterReferenceNumber = string.Empty;
    private string _alterNarration = string.Empty;
    private string _alterCashVoucherType = "Payment";
    private string _alterCashCommonLedger = string.Empty;
    private string _alterMappedLedgerName = string.Empty;
    private decimal _alterCashAmount;
    private string _resolutionKindChoice = "Reconciled";
    private string _resolutionRemarkText = string.Empty;

    // Direct Action Modal extensions (Manual Link + Whole-Client Re-Map Picker + Split Journal)
    private string _manualLinkSearchText = string.Empty;
    private ManualLinkCandidateRow? _selectedManualLinkCandidate;
    private string _manualLinkRemark = string.Empty;
    private string _remapSearchText = string.Empty;
    private CrossLedgerCandidateEntry? _selectedRemapCandidate;
    private bool _useMultiLineSplitJournal;

    // Tab 4 Inline Edit for Learned Rule & Format Profile
    private PartyStatementNarrationRule? _editingNarrationRule;
    private string _editRuleTargetLedger = string.Empty;
    private DirectVoucherActionKind _editRuleActionKind = DirectVoucherActionKind.JournalVoucher;
    private DiscrepancyBucketKind _editRuleBucket = DiscrepancyBucketKind.OtherDifference;
    private PartyStatementFormatProfile? _editingFormatProfile;
    private string _editProfileDisplayName = string.Empty;
    private StatementPerspective _editProfilePerspective = StatementPerspective.VendorMirror;
    private string _editProfileDateFormat = "dd.MM.yyyy";

    // =========================================================================
    // Collections & Commands
    // =========================================================================
    public BulkObservableCollection<VerificationBlockLayoutItem> OrderedBlockItems { get; } = [];
    public BulkObservableCollection<PartyVerificationOverviewRow> FilteredOverviewParties { get; } = [];
    public BulkObservableCollection<SplitStatementDisplayRow> SplitStatementRows { get; } = [];
    public BulkObservableCollection<SplitBookDisplayRow> SplitBookRows { get; } = [];
    public BulkObservableCollection<SubLedgerSectionDisplayItem> SubLedgerSections { get; } = [];
    public BulkObservableCollection<EditableVoucherLineRow> AlterVoucherLines { get; } = [];
    public BulkObservableCollection<EditableVoucherLineRow> CustomSplitJournalLines { get; } = [];
    public BulkObservableCollection<ManualLinkCandidateRow> ManualLinkCandidates { get; } = [];
    public BulkObservableCollection<CrossLedgerCandidateEntry> RemapCandidates { get; } = [];
    public BulkObservableCollection<string> AllClientLedgerNames { get; } = [];

    public IReadOnlyList<string> ResolutionKindOptions { get; } = ["Reconciled", "Timing", "Ignored"];
    public IReadOnlyList<string> CashVoucherTypeChoices { get; } = ["Payment", "Receipt"];
    public IReadOnlyList<DirectVoucherActionKind> EditableRuleActionKinds { get; } =
    [
        DirectVoucherActionKind.JournalVoucher,
        DirectVoucherActionKind.CashOrPaymentReceipt,
        DirectVoucherActionKind.PurchaseOrDebitNote,
        DirectVoucherActionKind.SalesOrCreditNote,
        DirectVoucherActionKind.BankLedgerRemap
    ];
    public IReadOnlyList<DiscrepancyBucketKind> EditableRuleBuckets { get; } = Enum.GetValues<DiscrepancyBucketKind>();
    public IReadOnlyList<StatementPerspective> EditablePerspectives { get; } =
    [
        StatementPerspective.Auto,
        StatementPerspective.VendorMirror,
        StatementPerspective.DirectBooks
    ];

    public ObjectActionCommand InspectLineCommand { get; private set; } = null!;
    public ObjectActionCommand OpenLineInModuleCommand { get; private set; } = null!;
    public ObjectActionCommand OpenManualLinkForLineCommand { get; private set; } = null!;
    public ObjectActionCommand OpenCreateActionForLineCommand { get; private set; } = null!;
    public ObjectActionCommand ImportTallyLineCommand { get; private set; } = null!;
    public ObjectActionCommand SyncLineToTallyCommand { get; private set; } = null!;
    public ObjectActionCommand MarkLineResolvedCommand { get; private set; } = null!;
    public ObjectActionCommand UnlinkOrUnresolveLineCommand { get; private set; } = null!;
    public ObjectActionCommand CopyLineRefNarrationCommand { get; private set; } = null!;

    public RelayCommand ToggleSplitViewCommand { get; private set; } = null!;
    public AsyncRelayCommand LinkSplitSelectionCommand { get; private set; } = null!;
    public AsyncRelayCommand UnlinkSplitSelectionCommand { get; private set; } = null!;
    public RelayCommand InspectSelectedSplitBookCommand { get; private set; } = null!;
    public RelayCommand CreateVoucherForSplitStmtCommand { get; private set; } = null!;
    public RelayCommand ClearPeriodDrilldownCommand { get; private set; } = null!;
    public RelayCommand OpenLedgerMasterCommand { get; private set; } = null!;

    public AsyncRelayCommand BulkLinkSelectedCommand { get; private set; } = null!;
    public AsyncRelayCommand BulkSyncSelectedToTallyCommand { get; private set; } = null!;
    public AsyncRelayCommand BulkMarkReconciledCommand { get; private set; } = null!;

    public RelayCommand CloseVoucherInspectorCommand { get; private set; } = null!;
    public RelayCommand ToggleAlterModeCommand { get; private set; } = null!;
    public RelayCommand AddAlterVoucherLineCommand { get; private set; } = null!;
    public ObjectActionCommand RemoveAlterVoucherLineCommand { get; private set; } = null!;
    public AsyncRelayCommand SaveAlteredVoucherCommand { get; private set; } = null!;
    public RelayCommand OpenInspectedVoucherInModuleCommand { get; private set; } = null!;
    public RelayCommand RequestDeleteInspectedVoucherCommand { get; private set; } = null!;
    public RelayCommand CancelDeleteInspectedVoucherCommand { get; private set; } = null!;
    public AsyncRelayCommand ConfirmDeleteInspectedVoucherCommand { get; private set; } = null!;
    public AsyncRelayCommand ImportInspectedTallyVoucherCommand { get; private set; } = null!;
    public AsyncRelayCommand SyncInspectedAahVoucherCommand { get; private set; } = null!;
    public AsyncRelayCommand SaveInspectorResolutionCommand { get; private set; } = null!;
    public AsyncRelayCommand ClearInspectorResolutionOrLinkCommand { get; private set; } = null!;

    public RelayCommand AddSplitJournalLineCommand { get; private set; } = null!;
    public ObjectActionCommand RemoveSplitJournalLineCommand { get; private set; } = null!;
    public RelayCommand RefreshRemapCandidatesCommand { get; private set; } = null!;

    public ObjectActionCommand ToggleBlockVisibilityCommand { get; private set; } = null!;
    public ObjectActionCommand MoveBlockLeftCommand { get; private set; } = null!;
    public ObjectActionCommand MoveBlockRightCommand { get; private set; } = null!;
    public RelayCommand ResetBlockLayoutCommand { get; private set; } = null!;
    public RelayCommand ToggleInspectorAahPaneCommand { get; private set; } = null!;

    public ObjectActionCommand SetOverviewFilterCommand { get; private set; } = null!;
    public ObjectActionCommand BeginEditNarrationRuleCommand { get; private set; } = null!;
    public AsyncRelayCommand SaveEditedNarrationRuleCommand { get; private set; } = null!;
    public RelayCommand CancelEditNarrationRuleCommand { get; private set; } = null!;
    public ObjectActionCommand BeginEditFormatProfileCommand { get; private set; } = null!;
    public AsyncRelayCommand SaveEditedFormatProfileCommand { get; private set; } = null!;
    public RelayCommand CancelEditFormatProfileCommand { get; private set; } = null!;

    private void InitializeWorkspaceExtensions()
    {
        LoadLayoutPreferencesSafe();

        ToggleBlockVisibilityCommand = new ObjectActionCommand(p =>
        {
            if (p is LedgerVerificationBlockKind kind)
                _ = ToggleBlockVisibilityAsync(kind);
        });
        MoveBlockLeftCommand = new ObjectActionCommand(
            p => { if (p is LedgerVerificationBlockKind kind) NudgeBlock(kind, -1); },
            p => p is LedgerVerificationBlockKind kind && CanMoveBlock(kind, -1));
        MoveBlockRightCommand = new ObjectActionCommand(
            p => { if (p is LedgerVerificationBlockKind kind) NudgeBlock(kind, +1); },
            p => p is LedgerVerificationBlockKind kind && CanMoveBlock(kind, +1));
        ResetBlockLayoutCommand = new RelayCommand(() => _ = ResetBlockLayoutAsync());
        ToggleInspectorAahPaneCommand = new RelayCommand(() => ForceShowAahInInspector = !ForceShowAahInInspector);

        InspectLineCommand = new ObjectActionCommand(
            p => { if (p is LedgerLineMatchDisplayRow row) OpenVoucherInspector(row.Model, startInAlterMode: false); },
            p => !IsBusy && p is LedgerLineMatchDisplayRow row && (row.HasAahOrTallyEntry || row.Model.StatementLine is not null));

        OpenLineInModuleCommand = new ObjectActionCommand(
            p => { if (p is LedgerLineMatchDisplayRow row) OpenAahEntryInSourceModule(row.Model.PrimaryAahEntry); },
            p => !IsBusy && p is LedgerLineMatchDisplayRow row && row.HasAahEntry && _navigateToVoucherModule is not null);

        OpenManualLinkForLineCommand = new ObjectActionCommand(
            p =>
            {
                if (p is LedgerLineMatchDisplayRow row)
                    OpenDirectActionInSpecificMode([row.Model], DirectVoucherActionKind.ManualLinkVoucher);
            },
            p => !IsBusy && CanWriteData && p is LedgerLineMatchDisplayRow row && row.Model.StatementLine is not null);

        OpenCreateActionForLineCommand = new ObjectActionCommand(
            p => { if (p is LedgerLineMatchDisplayRow row) OpenDirectActionForLines([row.Model], null); },
            p => !IsBusy && CanWriteData && p is LedgerLineMatchDisplayRow);

        ImportTallyLineCommand = new ObjectActionCommand(
            p => { if (p is LedgerLineMatchDisplayRow row && row.Model.PrimaryTallyEntry is { } t) _ = ImportTallyMasterToAahAsync(t.MasterId); },
            p => !IsBusy && CanWriteData && p is LedgerLineMatchDisplayRow row && row.CanImportFromTally);

        SyncLineToTallyCommand = new ObjectActionCommand(
            p => { if (p is LedgerLineMatchDisplayRow row) SyncLinesToTallyInBackground([row.Model]); },
            p => !IsBusy && CanWriteData && p is LedgerLineMatchDisplayRow row && row.HasAahEntry);

        MarkLineResolvedCommand = new ObjectActionCommand(
            p => { if (p is LedgerLineMatchDisplayRow row) _ = SaveRowResolutionQuickAsync([row.Model], "Reconciled", "Marked reconciled by user"); },
            p => !IsBusy && CanWriteData && p is LedgerLineMatchDisplayRow row && !row.Model.IsResolved);

        UnlinkOrUnresolveLineCommand = new ObjectActionCommand(
            p => { if (p is LedgerLineMatchDisplayRow row) _ = UnlinkAndClearResolutionAsync(row.Model); },
            p => !IsBusy && CanWriteData && p is LedgerLineMatchDisplayRow row && row.CanUnlinkOrUnresolve);

        CopyLineRefNarrationCommand = new ObjectActionCommand(
            p =>
            {
                if (p is LedgerLineMatchDisplayRow row)
                {
                    var text = $"{row.DateText} | {row.StatementRefText} | {row.StatementParticulars} | AAH: {row.AahVoucherText} | Tally: {row.TallyVoucherText}";
                    try { Clipboard.SetText(text); StatusMessage = "Copied line details to clipboard."; } catch { }
                }
            });

        ToggleSplitViewCommand = new RelayCommand(() => IsSplitViewMode = !IsSplitViewMode, () => HasActiveResult);
        LinkSplitSelectionCommand = new AsyncRelayCommand(LinkSelectedSplitRowsAsync, CanLinkSelectedSplitRows);
        UnlinkSplitSelectionCommand = new AsyncRelayCommand(UnlinkSelectedSplitRowAsync, CanUnlinkSelectedSplitRow);
        InspectSelectedSplitBookCommand = new RelayCommand(
            () => { if (SelectedSplitBookRow is not null) OpenVoucherInspector(SelectedSplitBookRow.Match, startInAlterMode: false); },
            () => !IsBusy && SelectedSplitBookRow is not null);
        CreateVoucherForSplitStmtCommand = new RelayCommand(
            () => { if (SelectedSplitStatementRow is not null) OpenDirectActionForLines([SelectedSplitStatementRow.Match], null); },
            () => !IsBusy && CanWriteData && SelectedSplitStatementRow is not null);
        ClearPeriodDrilldownCommand = new RelayCommand(() => ClearPeriodDrilldownFilter(refresh: true), () => HasActivePeriodFilter);
        OpenLedgerMasterCommand = new RelayCommand(
            () => _openLedgerMasterForParty?.Invoke(SelectedPartyName),
            () => _openLedgerMasterForParty is not null && !string.IsNullOrWhiteSpace(SelectedPartyName));

        BulkLinkSelectedCommand = new AsyncRelayCommand(BulkLinkSelectedRowsAsync, CanBulkLinkSelectedRows);
        BulkSyncSelectedToTallyCommand = new AsyncRelayCommand(BulkSyncSelectedRowsAsync, CanBulkSyncSelectedRows);
        BulkMarkReconciledCommand = new AsyncRelayCommand(BulkMarkSelectedReconciledAsync, CanBulkMarkSelectedReconciled);

        CloseVoucherInspectorCommand = new RelayCommand(CloseVoucherInspector);
        ToggleAlterModeCommand = new RelayCommand(ToggleAlterMode, () => !IsBusy && CanWriteData && InspectedAahDetail is { CanAlterInline: true });
        AddAlterVoucherLineCommand = new RelayCommand(AddAlterVoucherLine, () => IsAlterModeActive && IsAlterJournalMode);
        RemoveAlterVoucherLineCommand = new ObjectActionCommand(
            p => { if (p is EditableVoucherLineRow row && AlterVoucherLines.Count > 2) { AlterVoucherLines.Remove(row); NotifyAlterTotals(); } },
            p => IsAlterModeActive && IsAlterJournalMode && AlterVoucherLines.Count > 2);
        SaveAlteredVoucherCommand = new AsyncRelayCommand(SaveAlteredVoucherAsync, CanSaveAlteredVoucher);
        OpenInspectedVoucherInModuleCommand = new RelayCommand(
            () =>
            {
                if (InspectedAahDetail is not null)
                {
                    var d = InspectedAahDetail;
                    CloseVoucherInspector();
                    _navigateToVoucherModule?.Invoke(d.SourceModule, d.PersistentRecordId, d.VoucherNumber, d.ReferenceNumber);
                }
            },
            () => InspectedAahDetail is not null && _navigateToVoucherModule is not null);
        RequestDeleteInspectedVoucherCommand = new RelayCommand(
            () => IsDeleteConfirmVisible = true,
            () => !IsBusy && CanWriteData && InspectedAahDetail is { CanDeleteInAah: true, PersistentRecordId: > 0 });
        CancelDeleteInspectedVoucherCommand = new RelayCommand(() => IsDeleteConfirmVisible = false);
        ConfirmDeleteInspectedVoucherCommand = new AsyncRelayCommand(DeleteInspectedVoucherAsync, () => !IsBusy && CanWriteData && IsDeleteConfirmVisible);
        ImportInspectedTallyVoucherCommand = new AsyncRelayCommand(
            async () =>
            {
                if (InspectedTallyDetail is { MasterId: var mid } && !string.IsNullOrWhiteSpace(mid))
                {
                    CloseVoucherInspector();
                    await ImportTallyMasterToAahAsync(mid);
                }
            },
            () => !IsBusy && CanWriteData && InspectedTallyDetail is { CanImportFromTally: true } && InspectedAahDetail is null);
        SyncInspectedAahVoucherCommand = new AsyncRelayCommand(
            () =>
            {
                if (_inspectedLineMatch is not null)
                {
                    var match = _inspectedLineMatch;
                    CloseVoucherInspector();
                    SyncLinesToTallyInBackground([match]);
                }
                return Task.CompletedTask;
            },
            () => !IsBusy && CanWriteData && _inspectedLineMatch is { AahEntries.Count: > 0 });
        SaveInspectorResolutionCommand = new AsyncRelayCommand(SaveInspectorResolutionAsync, () => !IsBusy && CanWriteData && _inspectedLineMatch is not null);
        ClearInspectorResolutionOrLinkCommand = new AsyncRelayCommand(
            async () =>
            {
                if (_inspectedLineMatch is not null)
                {
                    var m = _inspectedLineMatch;
                    CloseVoucherInspector();
                    await UnlinkAndClearResolutionAsync(m);
                }
            },
            () => !IsBusy && CanWriteData && _inspectedLineMatch is not null && (_inspectedLineMatch.IsManualLink || _inspectedLineMatch.IsResolved));

        AddSplitJournalLineCommand = new RelayCommand(AddCustomSplitJournalLine, () => IsJournalActionMode);
        RemoveSplitJournalLineCommand = new ObjectActionCommand(
            p =>
            {
                if (p is EditableVoucherLineRow row && !row.IsAnchorParty && CustomSplitJournalLines.Count > 2)
                {
                    CustomSplitJournalLines.Remove(row);
                    NotifySplitJournalTotals();
                }
            },
            p => IsJournalActionMode && p is EditableVoucherLineRow { IsAnchorParty: false } && CustomSplitJournalLines.Count > 2);
        RefreshRemapCandidatesCommand = new RelayCommand(ReloadRemapCandidates);

        SetOverviewFilterCommand = new ObjectActionCommand(p =>
        {
            if (p is string mode && !string.IsNullOrWhiteSpace(mode))
                OverviewFilterMode = mode;
        });

        BeginEditNarrationRuleCommand = new ObjectActionCommand(
            p =>
            {
                if (p is PartyStatementNarrationRule rule)
                {
                    EditingNarrationRule = rule;
                    EditRuleTargetLedger = rule.TargetLedger;
                    EditRuleActionKind = rule.ActionKind;
                    EditRuleBucket = rule.Bucket;
                    EnsureAllClientLedgersLoaded();
                }
            },
            p => !IsBusy && CanWriteData && p is PartyStatementNarrationRule { PersistentId: > 0 });
        SaveEditedNarrationRuleCommand = new AsyncRelayCommand(SaveEditedNarrationRuleAsync, () => !IsBusy && CanWriteData && EditingNarrationRule is not null);
        CancelEditNarrationRuleCommand = new RelayCommand(() => EditingNarrationRule = null);

        BeginEditFormatProfileCommand = new ObjectActionCommand(
            p =>
            {
                if (p is PartyStatementFormatProfile profile)
                {
                    EditingFormatProfile = profile;
                    EditProfileDisplayName = profile.DisplayName;
                    EditProfilePerspective = profile.Perspective;
                    EditProfileDateFormat = profile.DateFormat;
                }
            },
            p => !IsBusy && CanWriteData && p is PartyStatementFormatProfile { PersistentId: > 0 });
        SaveEditedFormatProfileCommand = new AsyncRelayCommand(SaveEditedFormatProfileAsync, () => !IsBusy && CanWriteData && EditingFormatProfile is not null);
        CancelEditFormatProfileCommand = new RelayCommand(() => EditingFormatProfile = null);
    }

    // =========================================================================
    // Hideable & Rearrangeable Block Layout Properties + Logic
    // =========================================================================
    public bool ShowStatementBlock => _layoutPreferences.ShowStatementBlock;
    public bool ShowTallyBlock => _layoutPreferences.ShowTallyBlock;
    public bool ShowAahBlock => _layoutPreferences.ShowAahBlock;
    public bool ShowReconciliationBlock => _layoutPreferences.ShowReconciliationBlock;
    public IReadOnlyList<LedgerVerificationBlockKind> OrderedBlockKinds => _layoutPreferences.BlockOrder;
    public LedgerVerificationCompareMode CurrentCompareMode => ShowAahBlock
        ? LedgerVerificationCompareMode.ThreeWay
        : LedgerVerificationCompareMode.StatementVsTally;

    public string HeaderModeBadgeText => ShowAahBlock
        ? "3-Way: Statement ↔ AAH Books ↔ Tally XML"
        : "2-Way: Statement ↔ Tally Live XML (AAH Hidden)";
    public string BreakdownCardTitle => ShowAahBlock
        ? "3-WAY MATCH BREAKDOWN"
        : "STMT ↔ TALLY MATCH BREAKDOWN";
    public string BridgeTargetCaption => ShowAahBlock
        ? "Target = 0.00 across AAH ↔ Tally ↔ Statement"
        : "Target = 0.00 across Statement ↔ Tally XML";
    public string DiffColumnHeaderText => ShowAahBlock ? "Diff (Stmt - AAH)" : "Diff (Stmt - Tally)";
    public string MissingInStatementFilterLabel => ShowAahBlock ? "Missing in Stmt" : "Extra in Tally";
    public string SplitBookPaneHeader => ShowAahBlock
        ? "AAH BOOKS & TALLY LIVE XML VOUCHERS (Double-click to Inspect / Alter)"
        : "TALLY LIVE XML VOUCHERS (Double-click to Inspect / Import)";
    public bool ForceShowAahInInspector
    {
        get => _forceShowAahInInspector;
        private set
        {
            if (SetProperty(ref _forceShowAahInInspector, value))
            {
                OnPropertyChanged(nameof(ShouldShowAahInInspector));
                BlockLayoutChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }
    public bool ShouldShowAahInInspector => ShowAahBlock || HasInspectedAahDetail || ForceShowAahInInspector;

    private void LoadLayoutPreferencesSafe()
    {
        try
        {
            _layoutPreferences = _verificationRepository.GetLayoutPreferences();
        }
        catch
        {
            _layoutPreferences = new LedgerVerificationLayoutPreferences();
        }
        RebuildOrderedBlockItems();
    }

    private void PersistLayoutPreferencesSafe()
    {
        try
        {
            _verificationRepository.SaveLayoutPreferences(_layoutPreferences);
        }
        catch
        {
            // Best-effort layout persistence
        }
    }

    private void RebuildOrderedBlockItems()
    {
        LedgerVerificationBlockKind[] canonical =
        [
            LedgerVerificationBlockKind.Statement,
            LedgerVerificationBlockKind.Tally,
            LedgerVerificationBlockKind.Aah,
            LedgerVerificationBlockKind.Reconciliation
        ];
        var order = _layoutPreferences.BlockOrder.ToList();
        foreach (var k in canonical)
            if (!order.Contains(k)) order.Add(k);
        _layoutPreferences.BlockOrder = order;

        var visibleCoreCount = (ShowStatementBlock ? 1 : 0) + (ShowTallyBlock ? 1 : 0) + (ShowAahBlock ? 1 : 0);
        var items = new List<VerificationBlockLayoutItem>(order.Count);
        for (var i = 0; i < order.Count; i++)
        {
            var kind = order[i];
            var visible = IsBlockVisible(kind);
            var isCore = kind != LedgerVerificationBlockKind.Reconciliation;
            items.Add(new VerificationBlockLayoutItem
            {
                Kind = kind,
                Title = kind switch
                {
                    LedgerVerificationBlockKind.Statement => "Statement",
                    LedgerVerificationBlockKind.Tally => "Tally XML",
                    LedgerVerificationBlockKind.Aah => "AAH Books",
                    LedgerVerificationBlockKind.Reconciliation => "Status & Diff",
                    _ => kind.ToString()
                },
                AccentRole = kind switch
                {
                    LedgerVerificationBlockKind.Statement => "Accent",
                    LedgerVerificationBlockKind.Tally => "Info",
                    LedgerVerificationBlockKind.Aah => "Success",
                    _ => "Neutral"
                },
                IsBlockVisible = visible,
                CanMoveLeft = i > 0,
                CanMoveRight = i < order.Count - 1,
                CanToggleVisibility = !visible || !isCore || visibleCoreCount > 1
            });
        }
        OrderedBlockItems.ReplaceRange(items);
        NotifyBlockLayoutProperties();
    }

    private bool IsBlockVisible(LedgerVerificationBlockKind kind) => kind switch
    {
        LedgerVerificationBlockKind.Statement => _layoutPreferences.ShowStatementBlock,
        LedgerVerificationBlockKind.Tally => _layoutPreferences.ShowTallyBlock,
        LedgerVerificationBlockKind.Aah => _layoutPreferences.ShowAahBlock,
        LedgerVerificationBlockKind.Reconciliation => _layoutPreferences.ShowReconciliationBlock,
        _ => true
    };

    private bool CanMoveBlock(LedgerVerificationBlockKind kind, int delta)
    {
        var idx = _layoutPreferences.BlockOrder.IndexOf(kind);
        var target = idx + delta;
        return idx >= 0 && target >= 0 && target < _layoutPreferences.BlockOrder.Count;
    }

    private void NudgeBlock(LedgerVerificationBlockKind kind, int delta)
    {
        var idx = _layoutPreferences.BlockOrder.IndexOf(kind);
        var target = idx + delta;
        if (idx < 0 || target < 0 || target >= _layoutPreferences.BlockOrder.Count) return;
        MoveBlockToTarget(kind, _layoutPreferences.BlockOrder[target]);
    }

    public void MoveBlockToTarget(LedgerVerificationBlockKind source, LedgerVerificationBlockKind target)
    {
        if (source == target) return;
        var list = _layoutPreferences.BlockOrder.ToList();
        var srcIdx = list.IndexOf(source);
        var dstIdx = list.IndexOf(target);
        if (srcIdx < 0 || dstIdx < 0) return;

        list.RemoveAt(srcIdx);
        list.Insert(dstIdx, source);
        _layoutPreferences.BlockOrder = list;

        PersistLayoutPreferencesSafe();
        RebuildOrderedBlockItems();
        BlockLayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task ToggleBlockVisibilityAsync(LedgerVerificationBlockKind kind)
    {
        var currentlyVisible = IsBlockVisible(kind);
        if (currentlyVisible && kind != LedgerVerificationBlockKind.Reconciliation)
        {
            var visibleCoreCount = (ShowStatementBlock ? 1 : 0) + (ShowTallyBlock ? 1 : 0) + (ShowAahBlock ? 1 : 0);
            if (visibleCoreCount <= 1)
            {
                StatusMessage = "Keep at least one book block (Statement, Tally XML, or AAH Books) visible.";
                return;
            }
        }

        var prevShowAah = _layoutPreferences.ShowAahBlock;
        switch (kind)
        {
            case LedgerVerificationBlockKind.Statement:
                _layoutPreferences.ShowStatementBlock = !currentlyVisible;
                break;
            case LedgerVerificationBlockKind.Tally:
                _layoutPreferences.ShowTallyBlock = !currentlyVisible;
                break;
            case LedgerVerificationBlockKind.Aah:
                _layoutPreferences.ShowAahBlock = !currentlyVisible;
                break;
            case LedgerVerificationBlockKind.Reconciliation:
                _layoutPreferences.ShowReconciliationBlock = !currentlyVisible;
                break;
        }

        if (!_layoutPreferences.ShowAahBlock && LineFilterMode is "MissingInBooks" or "TallyDiff")
            LineFilterMode = "All";
        if (!_layoutPreferences.ShowAahBlock && OverviewFilterMode == "TallyDrift")
            OverviewFilterMode = "All";

        PersistLayoutPreferencesSafe();
        RebuildOrderedBlockItems();
        BlockLayoutChanged?.Invoke(this, EventArgs.Empty);

        if (prevShowAah != _layoutPreferences.ShowAahBlock && _currentResult is not null && !IsBusy)
        {
            await ReconcileCurrentLiveAsync();
        }
    }

    private async Task ResetBlockLayoutAsync()
    {
        var prevShowAah = _layoutPreferences.ShowAahBlock;
        _layoutPreferences = new LedgerVerificationLayoutPreferences();
        if (LineFilterMode is "MissingInBooks" or "TallyDiff")
            LineFilterMode = "All";
        if (OverviewFilterMode == "TallyDrift")
            OverviewFilterMode = "All";

        PersistLayoutPreferencesSafe();
        RebuildOrderedBlockItems();
        BlockLayoutChanged?.Invoke(this, EventArgs.Empty);
        StatusMessage = "Reset block placement to default: Statement | Tally XML | Diff & Status (AAH hidden).";

        if (prevShowAah != _layoutPreferences.ShowAahBlock && _currentResult is not null && !IsBusy)
        {
            await ReconcileCurrentLiveAsync();
        }
    }

    private void NotifyBlockLayoutProperties()
    {
        OnPropertyChanged(nameof(ShowStatementBlock));
        OnPropertyChanged(nameof(ShowTallyBlock));
        OnPropertyChanged(nameof(ShowAahBlock));
        OnPropertyChanged(nameof(ShowReconciliationBlock));
        OnPropertyChanged(nameof(OrderedBlockKinds));
        OnPropertyChanged(nameof(CurrentCompareMode));
        OnPropertyChanged(nameof(HeaderModeBadgeText));
        OnPropertyChanged(nameof(BreakdownCardTitle));
        OnPropertyChanged(nameof(BridgeTargetCaption));
        OnPropertyChanged(nameof(DiffColumnHeaderText));
        OnPropertyChanged(nameof(MissingInStatementFilterLabel));
        OnPropertyChanged(nameof(SplitBookPaneHeader));
        OnPropertyChanged(nameof(SplitViewToggleLabel));
        OnPropertyChanged(nameof(ShouldShowAahInInspector));
        OnPropertyChanged(nameof(HasOpeningBalanceVariance));
        OnPropertyChanged(nameof(OpeningBalanceVarianceText));
        MoveBlockLeftCommand?.RaiseCanExecuteChanged();
        MoveBlockRightCommand?.RaiseCanExecuteChanged();
    }

    // =========================================================================
    // Opening Balance Variance Banner Properties
    // =========================================================================
    public bool HasOpeningBalanceVariance
    {
        get
        {
            if (_currentResult is null) return false;
            if (!ShowAahBlock || _currentResult.CompareMode == LedgerVerificationCompareMode.StatementVsTally)
                return Math.Abs(_currentResult.StatementOpeningBalance - _currentResult.TallyOpeningBalance) >= 0.01m;

            return Math.Abs(_currentResult.StatementOpeningBalance - _currentResult.AahOpeningBalance) >= 0.01m ||
                   (!string.IsNullOrWhiteSpace(_currentResult.LinkedTallyCompany) &&
                    Math.Abs(_currentResult.TallyOpeningBalance - _currentResult.AahOpeningBalance) >= 0.01m);
        }
    }

    public string OpeningBalanceVarianceText
    {
        get
        {
            if (_currentResult is null) return string.Empty;
            var stmtOb = LedgerBalanceTextFormatter.FormatSigned(_currentResult.StatementOpeningBalance);
            var tallyOb = LedgerBalanceTextFormatter.FormatSigned(_currentResult.TallyOpeningBalance);
            if (!ShowAahBlock || _currentResult.CompareMode == LedgerVerificationCompareMode.StatementVsTally)
            {
                var diffStmtTally = LedgerBalanceTextFormatter.FormatSigned(_currentResult.TallyOpeningBalance - _currentResult.StatementOpeningBalance);
                return $"Opening Balance Variance Detected — Client Stmt OB: {stmtOb}  |  Tally OB: {tallyOb}  (Tally − Stmt Diff: {diffStmtTally})";
            }
            var aahOb = LedgerBalanceTextFormatter.FormatSigned(_currentResult.AahOpeningBalance);
            var diffStmtAah = LedgerBalanceTextFormatter.FormatSigned(_currentResult.AahOpeningBalance - _currentResult.StatementOpeningBalance);
            return $"Opening Balance Variance Detected — Client Stmt OB: {stmtOb}  |  AAH Books OB: {aahOb}  |  Tally OB: {tallyOb}  (AAH − Stmt Diff: {diffStmtAah})";
        }
    }

    // =========================================================================
    // Split View & Period Drill-Down Properties
    // =========================================================================
    public bool IsSplitViewMode
    {
        get => _isSplitViewMode;
        set
        {
            if (SetProperty(ref _isSplitViewMode, value))
            {
                OnPropertyChanged(nameof(IsUnifiedGridMode));
                OnPropertyChanged(nameof(SplitViewToggleLabel));
                if (value) RefreshSplitPanesFromResult();
            }
        }
    }
    public bool IsUnifiedGridMode => !IsSplitViewMode;
    public string SplitViewToggleLabel => IsSplitViewMode
        ? "Switch to Grid View"
        : (ShowAahBlock ? "Split View: Stmt | AAH & Tally" : "Split View: Stmt | Tally");

    public bool SplitShowUnmatchedOnly
    {
        get => _splitShowUnmatchedOnly;
        set { if (SetProperty(ref _splitShowUnmatchedOnly, value)) RefreshSplitPanesFromResult(); }
    }

    public SplitStatementDisplayRow? SelectedSplitStatementRow
    {
        get => _selectedSplitStatementRow;
        set
        {
            if (SetProperty(ref _selectedSplitStatementRow, value))
            {
                if (value is not null && value.IsMatched)
                {
                    var partner = SplitBookRows.FirstOrDefault(b => b.RowKey.Equals(value.RowKey, StringComparison.OrdinalIgnoreCase));
                    if (partner is not null && !ReferenceEquals(_selectedSplitBookRow, partner))
                    {
                        _selectedSplitBookRow = partner;
                        OnPropertyChanged(nameof(SelectedSplitBookRow));
                    }
                }
                LinkSplitSelectionCommand.RaiseCanExecuteChanged();
                UnlinkSplitSelectionCommand.RaiseCanExecuteChanged();
                CreateVoucherForSplitStmtCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public SplitBookDisplayRow? SelectedSplitBookRow
    {
        get => _selectedSplitBookRow;
        set
        {
            if (SetProperty(ref _selectedSplitBookRow, value))
            {
                if (value is not null && value.IsMatchedToStatement)
                {
                    var partner = SplitStatementRows.FirstOrDefault(s => s.RowKey.Equals(value.RowKey, StringComparison.OrdinalIgnoreCase));
                    if (partner is not null && !ReferenceEquals(_selectedSplitStatementRow, partner))
                    {
                        _selectedSplitStatementRow = partner;
                        OnPropertyChanged(nameof(SelectedSplitStatementRow));
                    }
                }
                LinkSplitSelectionCommand.RaiseCanExecuteChanged();
                UnlinkSplitSelectionCommand.RaiseCanExecuteChanged();
                InspectSelectedSplitBookCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasActivePeriodFilter => !string.IsNullOrWhiteSpace(_activePeriodMonthFilter) || _activePeriodDateFilter.HasValue;
    public string ActivePeriodFilterLabel => _activePeriodDateFilter.HasValue
        ? $"Date: {_activePeriodDateFilter.Value:dd-MM-yyyy}"
        : (!string.IsNullOrWhiteSpace(_activePeriodMonthFilter) ? $"Month: {_activePeriodMonthFilter}" : string.Empty);

    public bool HasSubLedgerSections => SubLedgerSections.Count > 0;

    public string OverviewFilterMode
    {
        get => _overviewFilterMode;
        set { if (SetProperty(ref _overviewFilterMode, value)) ApplyOverviewPartyFilter(); }
    }

    // Multi-selection support from Tab 0 DataGrid
    public int SelectedLineCount => _selectedLineRows.Count;
    public bool HasMultiLineSelection => _selectedLineRows.Count > 0;
    public string SelectedLinesSummaryText => _selectedLineRows.Count == 0
        ? string.Empty
        : $"{_selectedLineRows.Count} row(s) selected";

    public void UpdateSelectedLineRows(IReadOnlyList<LedgerLineMatchDisplayRow> rows)
    {
        _selectedLineRows = rows?.ToList() ?? [];
        OnPropertyChanged(nameof(SelectedLineCount));
        OnPropertyChanged(nameof(HasMultiLineSelection));
        OnPropertyChanged(nameof(SelectedLinesSummaryText));
        BulkLinkSelectedCommand.RaiseCanExecuteChanged();
        BulkSyncSelectedToTallyCommand.RaiseCanExecuteChanged();
        BulkMarkReconciledCommand.RaiseCanExecuteChanged();
    }

    // =========================================================================
    // Direct Action Modal Extensions (Manual Link, Whole-Client Remap, Split Journal)
    // =========================================================================
    public bool IsManualLinkMode => SelectedActionKind?.Value == DirectVoucherActionKind.ManualLinkVoucher;
    public bool IsBankRemapMode => SelectedActionKind?.Value == DirectVoucherActionKind.BankLedgerRemap;
    public bool IsJournalActionMode => SelectedActionKind?.Value == DirectVoucherActionKind.JournalVoucher;
    public bool IsSingleVoucherCreateMode => IsVoucherFieldsVisible && !UseMultiLineSplitJournal;

    public string ManualLinkSearchText
    {
        get => _manualLinkSearchText;
        set { if (SetProperty(ref _manualLinkSearchText, value ?? string.Empty)) ReloadManualLinkCandidates(); }
    }

    public ManualLinkCandidateRow? SelectedManualLinkCandidate
    {
        get => _selectedManualLinkCandidate;
        set
        {
            if (SetProperty(ref _selectedManualLinkCandidate, value))
            {
                RebuildLiveDrCrPreview();
                ApplyDirectActionCommand.RaiseCanExecuteChanged();
                OnPropertyChanged(nameof(ApplyDisabledHintText));
                OnPropertyChanged(nameof(HasApplyDisabledHint));
            }
        }
    }

    public string ManualLinkRemark
    {
        get => _manualLinkRemark;
        set => SetProperty(ref _manualLinkRemark, value ?? string.Empty);
    }

    public string RemapSearchText
    {
        get => _remapSearchText;
        set { if (SetProperty(ref _remapSearchText, value ?? string.Empty)) ReloadRemapCandidates(); }
    }

    public CrossLedgerCandidateEntry? SelectedRemapCandidate
    {
        get => _selectedRemapCandidate;
        set
        {
            if (SetProperty(ref _selectedRemapCandidate, value))
            {
                _bankRemapTarget = value;
                RebuildLiveDrCrPreview();
                OnPropertyChanged(nameof(BatchTargetSummary));
                ApplyDirectActionCommand.RaiseCanExecuteChanged();
                OnPropertyChanged(nameof(ApplyDisabledHintText));
                OnPropertyChanged(nameof(HasApplyDisabledHint));
            }
        }
    }

    public bool UseMultiLineSplitJournal
    {
        get => _useMultiLineSplitJournal;
        set
        {
            if (SetProperty(ref _useMultiLineSplitJournal, value))
            {
                if (value && CustomSplitJournalLines.Count == 0)
                    SeedCustomSplitJournalLines();
                NotifyModalLayoutProperties();
                ApplyDirectActionCommand.RaiseCanExecuteChanged();
                ConfirmCrossSideAndApplyCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string CustomSplitDrTotalText => CustomSplitJournalLines.Where(l => l.DrCr.Equals("Dr", StringComparison.OrdinalIgnoreCase)).Sum(l => l.Amount).ToString("N2", IndianCulture);
    public string CustomSplitCrTotalText => CustomSplitJournalLines.Where(l => l.DrCr.Equals("Cr", StringComparison.OrdinalIgnoreCase)).Sum(l => l.Amount).ToString("N2", IndianCulture);
    public bool IsCustomSplitBalanced
    {
        get
        {
            if (CustomSplitJournalLines.Count < 2) return false;
            var dr = CustomSplitJournalLines.Where(l => l.DrCr.Equals("Dr", StringComparison.OrdinalIgnoreCase)).Sum(l => l.Amount);
            var cr = CustomSplitJournalLines.Where(l => l.DrCr.Equals("Cr", StringComparison.OrdinalIgnoreCase)).Sum(l => l.Amount);
            return dr > 0.005m && Math.Abs(dr - cr) <= 0.01m && CustomSplitJournalLines.All(l => !string.IsNullOrWhiteSpace(l.LedgerName) && l.Amount > 0.005m);
        }
    }
    public string CustomSplitBalanceStatusText => IsCustomSplitBalanced
        ? $"Balanced (Dr = Cr = ₹{CustomSplitDrTotalText})"
        : $"Unbalanced — Dr ₹{CustomSplitDrTotalText} vs Cr ₹{CustomSplitCrTotalText} (enter all ledgers & equal Dr/Cr)";

    public string ApplyDisabledHintText
    {
        get
        {
            if (!IsActionModalOpen || IsCrossSideConfirmationVisible || IsBusy || !CanWriteData) return string.Empty;
            var kind = SelectedActionKind?.Value ?? DirectVoucherActionKind.None;
            if (kind == DirectVoucherActionKind.ManualLinkVoucher)
                return SelectedManualLinkCandidate is null ? "Pick an unmatched AAH or Tally voucher from the list above to link." : string.Empty;
            if (kind == DirectVoucherActionKind.BankLedgerRemap)
                return (SelectedRemapCandidate ?? _bankRemapTarget) is null ? "Search & select a Bank, Cash, or Journal entry above to re-map to this party." : string.Empty;
            if (kind == DirectVoucherActionKind.SyncToTally)
                return string.Empty;
            if (kind == DirectVoucherActionKind.JournalVoucher && UseMultiLineSplitJournal)
                return IsCustomSplitBalanced ? string.Empty : "Ensure all split lines have a ledger, amount > 0, and Total Dr = Total Cr.";
            if (!HasValidCounterSelection())
                return "Select a Counter Ledger (or check 'Allow Cross-Side Ledgers' / '+ Create New Ledger').";
            if (ActionAmount <= 0.005m)
                return "Enter an Amount greater than ₹0.00.";
            return string.Empty;
        }
    }
    public bool HasApplyDisabledHint => !string.IsNullOrWhiteSpace(ApplyDisabledHintText);

    // =========================================================================
    // Voucher Inspector & Alter Modal Properties
    // =========================================================================
    public bool IsVoucherInspectorOpen
    {
        get => _isVoucherInspectorOpen;
        private set
        {
            if (SetProperty(ref _isVoucherInspectorOpen, value))
                RaiseExtensionCommandCanExecuteChanged();
        }
    }
    public VoucherInspectionDetail? InspectedAahDetail { get => _inspectedAahDetail; private set => SetProperty(ref _inspectedAahDetail, value); }
    public VoucherInspectionDetail? InspectedTallyDetail { get => _inspectedTallyDetail; private set => SetProperty(ref _inspectedTallyDetail, value); }
    public bool IsAmountReadOnly => !IsAmountEditable;
    public bool HasInspectedAahDetail => InspectedAahDetail is not null;
    public bool NoInspectedAahDetail => InspectedAahDetail is null;
    public bool HasInspectedTallyDetail => InspectedTallyDetail is not null;
    public bool NoInspectedTallyDetail => InspectedTallyDetail is null;
    public bool IsInspectorReadOnlyMode => HasInspectedAahDetail && !IsAlterModeActive;
    public bool HasInspectedStatementLine => _inspectedLineMatch?.StatementLine is not null;
    public string InspectedTitle => _inspectedLineMatch is null
        ? "Voucher Inspector"
        : $"Voucher Inspector — {SelectedPartyName} ({(_inspectedLineMatch.Date == default ? "-" : _inspectedLineMatch.Date.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture))})";
    public string InspectedStatementSummary => _inspectedLineMatch?.StatementLine is { } s
        ? $"Client Stmt: {s.Date:dd-MM-yyyy} · {s.StatementType} {s.BestDocumentKey} · {(s.BookDebit > 0 ? $"Dr ₹{s.BookDebit.ToString("N2", IndianCulture)}" : $"Cr ₹{s.BookCredit.ToString("N2", IndianCulture)}")} · {s.Particulars}"
        : "No Client Statement line paired (Books / Tally entry only)";
    public string InspectedAahHeader => InspectedAahDetail is { } d
        ? $"AAH {d.SourceModule} · {d.VoucherType} #{d.VoucherNumber} · {d.Date:dd-MM-yyyy}"
        : "No AAH Books Voucher on This Line";
    public string InspectedTallyHeader => InspectedTallyDetail is { } d
        ? $"Tally XML · {d.VoucherType} #{d.VoucherNumber} · {d.Date:dd-MM-yyyy} (MasterID {d.MasterId}{(string.IsNullOrWhiteSpace(d.AlterId) ? "" : $", ALTERID {d.AlterId}")})"
        : "No Tally XML Voucher on This Line";
    public bool CanImportInspectedTally => InspectedTallyDetail is { CanImportFromTally: true } && InspectedAahDetail is null && CanWriteData;
    public bool CanClearInspectorLinkOrResolution => _inspectedLineMatch is not null && (_inspectedLineMatch.IsManualLink || _inspectedLineMatch.IsResolved);
    public string ClearInspectorLinkLabel => _inspectedLineMatch?.IsManualLink == true ? "Unlink Manual Pair" : "Clear Resolution";

    public bool IsAlterModeActive
    {
        get => _isAlterModeActive;
        private set
        {
            if (SetProperty(ref _isAlterModeActive, value))
            {
                OnPropertyChanged(nameof(IsInspectorReadOnlyMode));
                OnPropertyChanged(nameof(IsAlterJournalMode));
                OnPropertyChanged(nameof(IsAlterCashMode));
                OnPropertyChanged(nameof(IsAlterBankingMode));
                OnPropertyChanged(nameof(AlterToggleLabel));
                SaveAlteredVoucherCommand.RaiseCanExecuteChanged();
                AddAlterVoucherLineCommand.RaiseCanExecuteChanged();
                RemoveAlterVoucherLineCommand.RaiseCanExecuteChanged();
            }
        }
    }
    public string AlterToggleLabel => IsAlterModeActive ? "Cancel Alter" : "Alter Voucher";
    public bool IsAlterJournalMode => IsAlterModeActive && InspectedAahDetail?.SourceModule.Equals("Journal", StringComparison.OrdinalIgnoreCase) == true;
    public bool IsAlterCashMode => IsAlterModeActive && InspectedAahDetail?.SourceModule.Equals("Cash", StringComparison.OrdinalIgnoreCase) == true;
    public bool IsAlterBankingMode => IsAlterModeActive && InspectedAahDetail?.SourceModule.Equals("Banking", StringComparison.OrdinalIgnoreCase) == true;
    public bool IsDeleteConfirmVisible { get => _isDeleteConfirmVisible; private set { if (SetProperty(ref _isDeleteConfirmVisible, value)) ConfirmDeleteInspectedVoucherCommand.RaiseCanExecuteChanged(); } }
    public string InspectorErrorMessage { get => _inspectorErrorMessage; private set { if (SetProperty(ref _inspectorErrorMessage, value)) OnPropertyChanged(nameof(HasInspectorError)); } }
    public bool HasInspectorError => !string.IsNullOrWhiteSpace(InspectorErrorMessage);
    public string InspectorStatusBanner { get => _inspectorStatusBanner; private set => SetProperty(ref _inspectorStatusBanner, value); }

    public DateTime AlterVoucherDate { get => _alterVoucherDate; set => SetProperty(ref _alterVoucherDate, value); }
    public string AlterReferenceNumber { get => _alterReferenceNumber; set => SetProperty(ref _alterReferenceNumber, value ?? string.Empty); }
    public string AlterNarration { get => _alterNarration; set => SetProperty(ref _alterNarration, value ?? string.Empty); }
    public string AlterCashVoucherType { get => _alterCashVoucherType; set => SetProperty(ref _alterCashVoucherType, value ?? "Payment"); }
    public string AlterCashCommonLedger { get => _alterCashCommonLedger; set => SetProperty(ref _alterCashCommonLedger, value ?? string.Empty); }
    public string AlterMappedLedgerName { get => _alterMappedLedgerName; set { if (SetProperty(ref _alterMappedLedgerName, value ?? string.Empty)) SaveAlteredVoucherCommand.RaiseCanExecuteChanged(); } }
    public decimal AlterCashAmount { get => _alterCashAmount; set { if (SetProperty(ref _alterCashAmount, Math.Max(0m, value))) SaveAlteredVoucherCommand.RaiseCanExecuteChanged(); } }
    public string ResolutionKindChoice { get => _resolutionKindChoice; set => SetProperty(ref _resolutionKindChoice, value ?? "Reconciled"); }
    public string ResolutionRemarkText { get => _resolutionRemarkText; set => SetProperty(ref _resolutionRemarkText, value ?? string.Empty); }

    public string AlterDrTotalText => AlterVoucherLines.Where(l => l.DrCr.Equals("Dr", StringComparison.OrdinalIgnoreCase)).Sum(l => l.Amount).ToString("N2", IndianCulture);
    public string AlterCrTotalText => AlterVoucherLines.Where(l => l.DrCr.Equals("Cr", StringComparison.OrdinalIgnoreCase)).Sum(l => l.Amount).ToString("N2", IndianCulture);
    public bool IsAlterJournalBalanced
    {
        get
        {
            if (AlterVoucherLines.Count < 2) return false;
            var dr = AlterVoucherLines.Where(l => l.DrCr.Equals("Dr", StringComparison.OrdinalIgnoreCase)).Sum(l => l.Amount);
            var cr = AlterVoucherLines.Where(l => l.DrCr.Equals("Cr", StringComparison.OrdinalIgnoreCase)).Sum(l => l.Amount);
            return dr > 0.005m && Math.Abs(dr - cr) <= 0.01m && AlterVoucherLines.All(l => !string.IsNullOrWhiteSpace(l.LedgerName) && l.Amount > 0.005m);
        }
    }

    // Tab 4 Inline Edit Properties
    public PartyStatementNarrationRule? EditingNarrationRule
    {
        get => _editingNarrationRule;
        private set { if (SetProperty(ref _editingNarrationRule, value)) { OnPropertyChanged(nameof(IsEditingNarrationRule)); SaveEditedNarrationRuleCommand.RaiseCanExecuteChanged(); } }
    }
    public bool IsEditingNarrationRule => EditingNarrationRule is not null;
    public string EditRuleTargetLedger { get => _editRuleTargetLedger; set => SetProperty(ref _editRuleTargetLedger, value ?? string.Empty); }
    public DirectVoucherActionKind EditRuleActionKind { get => _editRuleActionKind; set => SetProperty(ref _editRuleActionKind, value); }
    public DiscrepancyBucketKind EditRuleBucket { get => _editRuleBucket; set => SetProperty(ref _editRuleBucket, value); }

    public PartyStatementFormatProfile? EditingFormatProfile
    {
        get => _editingFormatProfile;
        private set { if (SetProperty(ref _editingFormatProfile, value)) { OnPropertyChanged(nameof(IsEditingFormatProfile)); SaveEditedFormatProfileCommand.RaiseCanExecuteChanged(); } }
    }
    public bool IsEditingFormatProfile => EditingFormatProfile is not null;
    public string EditProfileDisplayName { get => _editProfileDisplayName; set => SetProperty(ref _editProfileDisplayName, value ?? string.Empty); }
    public StatementPerspective EditProfilePerspective { get => _editProfilePerspective; set => SetProperty(ref _editProfilePerspective, value); }
    public string EditProfileDateFormat { get => _editProfileDateFormat; set => SetProperty(ref _editProfileDateFormat, value ?? "dd.MM.yyyy"); }

    // =========================================================================
    // Core Extension Hooks Called From LedgerVerificationViewModel.cs
    // =========================================================================
    private void HandlePrimaryActionForRow(LedgerLineMatchDisplayRow row)
    {
        if (row.Model.Status == LedgerMatchStatus.MissingInStatement)
        {
            OpenVoucherInspector(row.Model, startInAlterMode: false);
            return;
        }
        if (row.Model.Status == LedgerMatchStatus.TallyAahMismatch && row.Model.AahEntries.Count == 0 && row.Model.TallyEntries.Count > 0)
        {
            OpenVoucherInspector(row.Model, startInAlterMode: false);
            return;
        }
        OpenDirectActionForLines([row.Model], null);
    }

    public void HandleLineDoubleClick(LedgerLineMatchDisplayRow? row)
    {
        if (row is null || IsBusy) return;
        if (row.HasAahOrTallyEntry)
            OpenVoucherInspector(row.Model, startInAlterMode: false);
        else if (CanWriteData && row.CanTakeAction)
            OpenDirectActionForLines([row.Model], null);
    }

    public void DrillDownToDate(DailyBalanceDisplayRow? row)
    {
        if (row is null || row.IsOpeningRow || _currentResult is null) return;
        _activePeriodMonthFilter = string.Empty;
        _activePeriodDateFilter = row.Model.Date.Date;
        NotifyPeriodFilterChanged();
        SelectedTabIndex = 0;
        ApplyLineMatchFilter();
    }

    public void DrillDownToMonth(MonthlyClosingDisplayRow? row)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.Model.YearMonth) || _currentResult is null) return;
        _activePeriodDateFilter = null;
        _activePeriodMonthFilter = row.Model.YearMonth.Trim();
        NotifyPeriodFilterChanged();
        SelectedTabIndex = 0;
        ApplyLineMatchFilter();
    }

    public void OpenOverviewPartyOnDoubleClick(PartyVerificationOverviewRow? row)
    {
        if (row is null || IsBusy) return;
        SelectedParty = row;
        SelectedTabIndex = 0;
    }

    private bool MatchesPeriodDrilldownFilter(LedgerVerificationLineMatch line)
    {
        if (_activePeriodDateFilter.HasValue)
            return line.Date.Date == _activePeriodDateFilter.Value.Date;
        if (!string.IsNullOrWhiteSpace(_activePeriodMonthFilter))
            return line.Date != default && line.Date.ToString("yyyy-MM", CultureInfo.InvariantCulture)
                .Equals(_activePeriodMonthFilter, StringComparison.OrdinalIgnoreCase);
        return true;
    }

    private void ClearPeriodDrilldownFilter(bool refresh)
    {
        if (!HasActivePeriodFilter) return;
        _activePeriodDateFilter = null;
        _activePeriodMonthFilter = string.Empty;
        NotifyPeriodFilterChanged();
        if (refresh) ApplyLineMatchFilter();
    }

    private void NotifyPeriodFilterChanged()
    {
        OnPropertyChanged(nameof(HasActivePeriodFilter));
        OnPropertyChanged(nameof(ActivePeriodFilterLabel));
        ClearPeriodDrilldownCommand.RaiseCanExecuteChanged();
    }

    private void RefreshWorkspaceExtensionsFromResult(LedgerVerificationResult result)
    {
        OnPropertyChanged(nameof(HasOpeningBalanceVariance));
        OnPropertyChanged(nameof(OpeningBalanceVarianceText));

        var subItems = (result.Statement?.SubLedgerSections ?? [])
            .Select(sec => new SubLedgerSectionDisplayItem
            {
                Model = sec,
                EntryRows = (sec.Entries ?? []).Select(e => new SubLedgerEntryDisplayRow { Model = e }).ToList()
            })
            .ToList();
        SubLedgerSections.ReplaceRange(subItems);
        OnPropertyChanged(nameof(HasSubLedgerSections));
        RefreshSplitPanesFromResult();
    }

    private void ResetWorkspaceModalEditorsForClientSwitch()
    {
        if (IsVoucherInspectorOpen)
            CloseVoucherInspector();
        EditingNarrationRule = null;
        EditingFormatProfile = null;
    }

    private void ClearWorkspaceExtensions()
    {
        SplitStatementRows.ReplaceRange([]);
        SplitBookRows.ReplaceRange([]);
        SubLedgerSections.ReplaceRange([]);
        _selectedLineRows.Clear();
        ClearPeriodDrilldownFilter(refresh: false);
        OnPropertyChanged(nameof(HasOpeningBalanceVariance));
        OnPropertyChanged(nameof(OpeningBalanceVarianceText));
        OnPropertyChanged(nameof(HasSubLedgerSections));
        OnPropertyChanged(nameof(SelectedLineCount));
        OnPropertyChanged(nameof(HasMultiLineSelection));
        OnPropertyChanged(nameof(SelectedLinesSummaryText));
    }

    private void RefreshSplitPanesFromResult()
    {
        if (_currentResult is null)
        {
            SplitStatementRows.ReplaceRange([]);
            SplitBookRows.ReplaceRange([]);
            return;
        }

        var q = (LineSearchText ?? string.Empty).Trim();
        var twoWayTally = !ShowAahBlock;
        var baseRows = _currentResult.LineMatches
            .Where(l => MatchesSideFilter(l, LineSideFilter, twoWayTally) && MatchesPeriodDrilldownFilter(l) && MatchesLineSearch(l, q, twoWayTally))
            .ToList();

        var stmtRows = baseRows
            .Where(l => l.StatementLine is not null)
            .Where(l => !SplitShowUnmatchedOnly || ((twoWayTally || l.AahEntries.Count == 0) && l.TallyEntries.Count == 0 && !l.IsResolved && l.Status != LedgerMatchStatus.ContraLoop))
            .Select(l => new SplitStatementDisplayRow { Match = l, Line = l.StatementLine!, HideAahDetails = twoWayTally })
            .ToList();

        var bookRows = baseRows
            .Where(l => twoWayTally ? l.TallyEntries.Count > 0 : (l.AahEntries.Count > 0 || l.TallyEntries.Count > 0))
            .Where(l => !SplitShowUnmatchedOnly || l.StatementLine is null || (!twoWayTally && l.Status is LedgerMatchStatus.TallyAahMismatch or LedgerMatchStatus.MissingInTally))
            .Select(l => new SplitBookDisplayRow { Match = l, HideAahDetails = twoWayTally })
            .ToList();

        SplitStatementRows.ReplaceRange(stmtRows);
        SplitBookRows.ReplaceRange(bookRows);
    }

    private void ApplyOverviewPartyFilter()
    {
        IEnumerable<PartyVerificationOverviewRow> src = PartyCatalog;
        src = OverviewFilterMode switch
        {
            "TallyDrift" => src.Where(p => p.HasAahVsTallyDrift),
            "ActionRequired" => src.Where(p => p.StatusBadge.Contains("Diff", StringComparison.OrdinalIgnoreCase) || p.StatusBadge.Contains("Action", StringComparison.OrdinalIgnoreCase)),
            "VerifiedGreen" => src.Where(p => p.StatusBadge.Contains("Verified Green", StringComparison.OrdinalIgnoreCase)),
            "Awaiting" => src.Where(p => p.StatusBadge.Contains("Awaiting", StringComparison.OrdinalIgnoreCase)),
            _ => src
        };
        FilteredOverviewParties.ReplaceRange(src.ToList());
    }

    private void OpenDirectActionInSpecificMode(List<LedgerVerificationLineMatch> lines, DirectVoucherActionKind forcedMode)
    {
        OpenDirectActionForLines(lines, null);
        if (!IsActionModalOpen) return;
        var choice = ActionKindOptions.FirstOrDefault(o => o.Value == forcedMode);
        if (choice is not null)
            SelectedActionKind = choice;
    }

    private void PrepareActionModalExtensionState(DirectVoucherActionKind chosenKind)
    {
        _manualLinkSearchText = string.Empty;
        _manualLinkRemark = string.Empty;
        _selectedManualLinkCandidate = null;
        _remapSearchText = string.Empty;
        _selectedRemapCandidate = _bankRemapTarget;
        _useMultiLineSplitJournal = false;
        CustomSplitJournalLines.ReplaceRange([]);
        OnPropertyChanged(nameof(ManualLinkSearchText));
        OnPropertyChanged(nameof(ManualLinkRemark));
        OnPropertyChanged(nameof(SelectedManualLinkCandidate));
        OnPropertyChanged(nameof(RemapSearchText));
        OnPropertyChanged(nameof(SelectedRemapCandidate));
        OnPropertyChanged(nameof(UseMultiLineSplitJournal));

        EnsureAllClientLedgersLoaded();
        if (chosenKind == DirectVoucherActionKind.ManualLinkVoucher)
            ReloadManualLinkCandidates();
        else if (chosenKind == DirectVoucherActionKind.BankLedgerRemap)
            ReloadRemapCandidates();
        NotifyActionModalExtensionProperties();
    }

    private void OnActionKindChangedExtension(DirectVoucherActionKind kind)
    {
        if (kind != DirectVoucherActionKind.JournalVoucher && _useMultiLineSplitJournal)
        {
            _useMultiLineSplitJournal = false;
            OnPropertyChanged(nameof(UseMultiLineSplitJournal));
        }
        if (kind == DirectVoucherActionKind.ManualLinkVoucher)
            ReloadManualLinkCandidates();
        else if (kind == DirectVoucherActionKind.BankLedgerRemap)
            ReloadRemapCandidates();
        NotifyActionModalExtensionProperties();
    }

    private void NotifyActionModalExtensionProperties()
    {
        OnPropertyChanged(nameof(IsManualLinkMode));
        OnPropertyChanged(nameof(IsBankRemapMode));
        OnPropertyChanged(nameof(IsJournalActionMode));
        OnPropertyChanged(nameof(IsSingleVoucherCreateMode));
        OnPropertyChanged(nameof(IsAmountReadOnly));
        OnPropertyChanged(nameof(ApplyDisabledHintText));
        OnPropertyChanged(nameof(HasApplyDisabledHint));
        AddSplitJournalLineCommand?.RaiseCanExecuteChanged();
        RemoveSplitJournalLineCommand?.RaiseCanExecuteChanged();
    }

    private bool CanExecuteApplyDirectActionForCurrentMode()
    {
        var kind = SelectedActionKind?.Value ?? DirectVoucherActionKind.None;
        if (kind == DirectVoucherActionKind.ManualLinkVoucher)
            return SelectedManualLinkCandidate is not null && _actionTargetLines.Any(l => l.StatementLine is not null);
        if (kind == DirectVoucherActionKind.BankLedgerRemap)
            return (SelectedRemapCandidate ?? _bankRemapTarget) is not null;
        if (kind == DirectVoucherActionKind.SyncToTally)
            return true;
        if (kind == DirectVoucherActionKind.JournalVoucher && UseMultiLineSplitJournal)
            return IsCustomSplitBalanced;
        return HasValidCounterSelection() && ActionAmount > 0.005m;
    }

    private void ReloadManualLinkCandidates()
    {
        var list = new List<ManualLinkCandidateRow>();
        if (_currentResult is not null)
        {
            var q = (ManualLinkSearchText ?? string.Empty).Trim();
            foreach (var m in _currentResult.LineMatches)
            {
                if (m.StatementLine is not null && m.Status is LedgerMatchStatus.Matched3Way or LedgerMatchStatus.MatchedRounding)
                    continue;
                if (ShowAahBlock)
                {
                    foreach (var a in m.AahEntries)
                    {
                        var row = new ManualLinkCandidateRow
                        {
                            SourceSystem = "AAH",
                            SourceModule = a.CleanModuleName,
                            TargetEntryKey = a.EntryId,
                            Date = a.Date,
                            DisplayDoc = a.DisplayDoc,
                            ReferenceNumber = a.ReferenceNumber,
                            OtherLedgers = a.OtherLedgers,
                            Narration = a.Narration,
                            Debit = a.Debit,
                            Credit = a.Credit,
                            Entry = a
                        };
                        if (q.Length == 0 || row.SummaryLabel.Contains(q, StringComparison.OrdinalIgnoreCase))
                            list.Add(row);
                    }
                }
                foreach (var t in m.TallyEntries)
                {
                    var row = new ManualLinkCandidateRow
                    {
                        SourceSystem = "Tally",
                        SourceModule = "TallyXml",
                        TargetEntryKey = !string.IsNullOrWhiteSpace(t.MasterId) ? t.MasterId : t.EntryId,
                        Date = t.Date,
                        DisplayDoc = t.DisplayDoc,
                        ReferenceNumber = t.ReferenceNumber,
                        OtherLedgers = t.OtherLedgers,
                        Narration = t.Narration,
                        Debit = t.Debit,
                        Credit = t.Credit,
                        Entry = t
                    };
                    if (q.Length == 0 || row.SummaryLabel.Contains(q, StringComparison.OrdinalIgnoreCase))
                        list.Add(row);
                }
            }
        }

        ManualLinkCandidates.ReplaceRange(list.OrderByDescending(x => x.Date).ToList());
        if (SelectedManualLinkCandidate is null && ManualLinkCandidates.Count > 0)
        {
            var targetAmt = ActionAmount;
            SelectedManualLinkCandidate = ManualLinkCandidates
                .OrderBy(c => Math.Abs(Math.Max(c.Debit, c.Credit) - targetAmt))
                .FirstOrDefault();
        }
    }

    private void ReloadRemapCandidates()
    {
        var client = _clientContext.CurrentClient;
        if (client is null)
        {
            RemapCandidates.ReplaceRange([]);
            return;
        }

        var items = _bookSource.SearchAllClientVoucherCandidates(
            client.Id, client.FinancialYear, SelectedPartyName, RemapSearchText).ToList();

        if (_bankRemapTarget is not null &&
            !items.Any(c => c.RecordId == _bankRemapTarget.RecordId && c.SourceModule.Equals(_bankRemapTarget.SourceModule, StringComparison.OrdinalIgnoreCase)))
        {
            items.Insert(0, _bankRemapTarget);
        }

        RemapCandidates.ReplaceRange(items);
        if (SelectedRemapCandidate is null && _bankRemapTarget is not null)
        {
            SelectedRemapCandidate = RemapCandidates.FirstOrDefault(c =>
                c.RecordId == _bankRemapTarget.RecordId && c.SourceModule.Equals(_bankRemapTarget.SourceModule, StringComparison.OrdinalIgnoreCase));
        }
    }

    private async Task ExecuteManualLinkFromModalAsync()
    {
        var client = _clientContext.CurrentClient;
        var stmtRow = _actionTargetLines.FirstOrDefault(l => l.StatementLine is not null);
        var cand = SelectedManualLinkCandidate;
        if (client is null || stmtRow is null || cand is null)
            return;

        var stmtKey = !string.IsNullOrWhiteSpace(stmtRow.StatementLineKey)
            ? stmtRow.StatementLineKey
            : LedgerVerificationEngine.BuildStatementLineKey(stmtRow.StatementLine!, 1);

        IsBusy = true;
        try
        {
            await Task.Run(() =>
            {
                _verificationRepository.SaveManualLink(new PartyLedgerManualLink
                {
                    ClientId = client.Id,
                    FinancialYear = client.FinancialYear,
                    PartyLedgerName = SelectedPartyName,
                    StatementKey = stmtKey,
                    TargetSystem = cand.SourceSystem,
                    TargetEntryKey = cand.TargetEntryKey,
                    Remark = ManualLinkRemark
                });
            });

            CloseActionModal(skipPendingRefresh: true);
            await ReconcileCurrentLiveAsync();
            StatusMessage = $"Manually linked statement line to {cand.SourceSystem} {cand.DisplayDoc} (persisted across live syncs).";
        }
        catch (Exception ex)
        {
            ActionErrorMessage = $"Could not link voucher: {ex.Message}";
            StatusMessage = ActionErrorMessage;
        }
        finally
        {
            IsBusy = false;
        }
    }

    // =========================================================================
    // Multi-Line Split Journal Helpers
    // =========================================================================
    private void SeedCustomSplitJournalLines()
    {
        EnsureAllClientLedgersLoaded();
        var partyIsDr = !CounterIsDebit;
        var amt = Math.Max(0m, ActionAmount);
        var counterName = SelectedCounterLedger?.Name ?? string.Empty;
        var counterGroup = SelectedCounterLedger?.ParentGroup ?? string.Empty;

        var rows = new List<EditableVoucherLineRow>
        {
            new(NotifySplitJournalTotals)
            {
                DrCr = partyIsDr ? "Dr" : "Cr",
                LedgerName = SelectedPartyName,
                ParentGroup = _currentResult?.PartyGroup ?? "Party",
                Amount = amt,
                IsAnchorParty = true
            },
            new(NotifySplitJournalTotals)
            {
                DrCr = partyIsDr ? "Cr" : "Dr",
                LedgerName = counterName,
                ParentGroup = counterGroup,
                Amount = amt,
                IsAnchorParty = false
            }
        };
        CustomSplitJournalLines.ReplaceRange(rows);
        NotifySplitJournalTotals();
    }

    private void AddCustomSplitJournalLine()
    {
        EnsureAllClientLedgersLoaded();
        var dr = CustomSplitJournalLines.Where(l => l.DrCr.Equals("Dr", StringComparison.OrdinalIgnoreCase)).Sum(l => l.Amount);
        var cr = CustomSplitJournalLines.Where(l => l.DrCr.Equals("Cr", StringComparison.OrdinalIgnoreCase)).Sum(l => l.Amount);
        var diff = Math.Round(Math.Abs(dr - cr), 2, MidpointRounding.AwayFromZero);
        CustomSplitJournalLines.Add(new EditableVoucherLineRow(NotifySplitJournalTotals)
        {
            DrCr = dr >= cr ? "Cr" : "Dr",
            LedgerName = string.Empty,
            Amount = diff,
            IsAnchorParty = false
        });
        NotifySplitJournalTotals();
    }

    private void NotifySplitJournalTotals()
    {
        OnPropertyChanged(nameof(CustomSplitDrTotalText));
        OnPropertyChanged(nameof(CustomSplitCrTotalText));
        OnPropertyChanged(nameof(IsCustomSplitBalanced));
        OnPropertyChanged(nameof(CustomSplitBalanceStatusText));
        OnPropertyChanged(nameof(BatchTargetSummary));
        OnPropertyChanged(nameof(ApplyDisabledHintText));
        OnPropertyChanged(nameof(HasApplyDisabledHint));
        RebuildLiveDrCrPreview();
        ApplyDirectActionCommand.RaiseCanExecuteChanged();
        ConfirmCrossSideAndApplyCommand.RaiseCanExecuteChanged();
        RemoveSplitJournalLineCommand?.RaiseCanExecuteChanged();
    }

    private List<DirectVoucherLineDraft> BuildCustomSplitLinesDraft()
    {
        var client = _clientContext.CurrentClient;
        var catalog = client is null
            ? new Dictionary<string, LedgerMasterSummaryItem>(StringComparer.OrdinalIgnoreCase)
            : _bookSource.GetMasterLedgerCatalog(client.Id, client.FinancialYear)
                .ToDictionary(m => TallyMasterIdentity.Key(m.Name), StringComparer.OrdinalIgnoreCase);

        return CustomSplitJournalLines.Select(l =>
        {
            catalog.TryGetValue(TallyMasterIdentity.Key(l.LedgerName), out var meta);
            return new DirectVoucherLineDraft
            {
                DrCr = l.DrCr,
                LedgerName = l.LedgerName.Trim(),
                ParentGroup = meta?.ParentGroup ?? l.ParentGroup,
                LedgerNaturalSide = meta?.NaturalSide ?? LedgerNaturalSide.Unknown,
                Amount = Math.Round(Math.Abs(l.Amount), 2, MidpointRounding.AwayFromZero),
                IsAnchorParty = l.IsAnchorParty
            };
        }).ToList();
    }

    // =========================================================================
    // Voucher Inspector & Inline Alter / Delete / Import Workflow
    // =========================================================================
    private void OpenVoucherInspector(LedgerVerificationLineMatch match, bool startInAlterMode)
    {
        var client = _clientContext.CurrentClient;
        if (client is null || match is null) return;

        _inspectedLineMatch = match;
        InspectorErrorMessage = string.Empty;
        InspectorStatusBanner = string.Empty;
        IsDeleteConfirmVisible = false;
        IsAlterModeActive = false;

        InspectedAahDetail = match.PrimaryAahEntry is { } aah
            ? _bookSource.LoadAahVoucherDetail(client.Id, client.FinancialYear, aah)
            : null;
        InspectedTallyDetail = match.PrimaryTallyEntry is { } tally && !string.IsNullOrWhiteSpace(tally.MasterId)
            ? _bookSource.LoadTallyVoucherDetail(client.Id, client.FinancialYear, tally.MasterId)
            : null;

        ResolutionKindChoice = !string.IsNullOrWhiteSpace(match.ResolutionKind) ? match.ResolutionKind : "Reconciled";
        ResolutionRemarkText = match.ResolutionRemark ?? string.Empty;

        ForceShowAahInInspector = false;
        OnPropertyChanged(nameof(HasInspectedAahDetail));
        OnPropertyChanged(nameof(NoInspectedAahDetail));
        OnPropertyChanged(nameof(ShouldShowAahInInspector));
        OnPropertyChanged(nameof(HasInspectedTallyDetail));
        OnPropertyChanged(nameof(NoInspectedTallyDetail));
        OnPropertyChanged(nameof(IsInspectorReadOnlyMode));
        OnPropertyChanged(nameof(HasInspectedStatementLine));
        OnPropertyChanged(nameof(InspectedTitle));
        OnPropertyChanged(nameof(InspectedStatementSummary));
        OnPropertyChanged(nameof(InspectedAahHeader));
        OnPropertyChanged(nameof(InspectedTallyHeader));
        OnPropertyChanged(nameof(CanImportInspectedTally));
        OnPropertyChanged(nameof(CanClearInspectorLinkOrResolution));
        OnPropertyChanged(nameof(ClearInspectorLinkLabel));

        if (startInAlterMode && InspectedAahDetail is { CanAlterInline: true })
            PopulateAlterFormFromDetail(InspectedAahDetail);

        IsVoucherInspectorOpen = true;
        BlockLayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private void CloseVoucherInspector()
    {
        IsVoucherInspectorOpen = false;
        ForceShowAahInInspector = false;
        IsAlterModeActive = false;
        IsDeleteConfirmVisible = false;
        InspectorErrorMessage = string.Empty;
        _inspectedLineMatch = null;
        InspectedAahDetail = null;
        InspectedTallyDetail = null;
        AlterVoucherLines.ReplaceRange([]);

        if (_pendingLiveRefreshAfterModal && _isPageActive && !_disposed && !IsActionModalOpen)
        {
            _pendingLiveRefreshAfterModal = false;
            ScheduleDebouncedLiveRefresh(delayMs: 150);
        }
    }

    private void ToggleAlterMode()
    {
        if (IsAlterModeActive)
        {
            IsAlterModeActive = false;
            InspectorErrorMessage = string.Empty;
            return;
        }
        if (InspectedAahDetail is not { CanAlterInline: true } detail)
            return;
        PopulateAlterFormFromDetail(detail);
    }

    private void PopulateAlterFormFromDetail(VoucherInspectionDetail detail)
    {
        EnsureAllClientLedgersLoaded();
        AlterVoucherDate = detail.Date != default ? detail.Date : DateTime.Today;
        AlterReferenceNumber = detail.ReferenceNumber;
        AlterNarration = detail.Narration;
        AlterCashVoucherType = string.IsNullOrWhiteSpace(detail.VoucherType) ? "Payment" : detail.VoucherType;
        AlterCashCommonLedger = detail.CommonLedger;
        AlterMappedLedgerName = detail.PartyLedgerName;
        AlterCashAmount = Math.Max(detail.TotalDebit, detail.TotalCredit);

        var editLines = detail.Lines.Select(l => new EditableVoucherLineRow(NotifyAlterTotals)
        {
            DrCr = l.DrCr,
            LedgerName = l.LedgerName,
            ParentGroup = l.ParentGroup,
            Amount = l.Amount
        }).ToList();
        AlterVoucherLines.ReplaceRange(editLines);
        IsAlterModeActive = true;
        NotifyAlterTotals();
    }

    private void AddAlterVoucherLine()
    {
        var dr = AlterVoucherLines.Where(l => l.DrCr.Equals("Dr", StringComparison.OrdinalIgnoreCase)).Sum(l => l.Amount);
        var cr = AlterVoucherLines.Where(l => l.DrCr.Equals("Cr", StringComparison.OrdinalIgnoreCase)).Sum(l => l.Amount);
        AlterVoucherLines.Add(new EditableVoucherLineRow(NotifyAlterTotals)
        {
            DrCr = dr >= cr ? "Cr" : "Dr",
            LedgerName = string.Empty,
            Amount = Math.Round(Math.Abs(dr - cr), 2, MidpointRounding.AwayFromZero)
        });
        NotifyAlterTotals();
    }

    private void NotifyAlterTotals()
    {
        OnPropertyChanged(nameof(AlterDrTotalText));
        OnPropertyChanged(nameof(AlterCrTotalText));
        OnPropertyChanged(nameof(IsAlterJournalBalanced));
        SaveAlteredVoucherCommand.RaiseCanExecuteChanged();
        RemoveAlterVoucherLineCommand.RaiseCanExecuteChanged();
    }

    private bool CanSaveAlteredVoucher()
    {
        if (IsBusy || !CanWriteData || !IsAlterModeActive || InspectedAahDetail is null) return false;
        if (IsAlterJournalMode) return IsAlterJournalBalanced;
        if (IsAlterCashMode) return AlterCashAmount > 0.005m && !string.IsNullOrWhiteSpace(AlterMappedLedgerName) && !string.IsNullOrWhiteSpace(AlterCashCommonLedger);
        if (IsAlterBankingMode) return !string.IsNullOrWhiteSpace(AlterMappedLedgerName);
        return false;
    }

    private async Task SaveAlteredVoucherAsync()
    {
        var client = _clientContext.CurrentClient;
        var detail = InspectedAahDetail;
        if (client is null || detail is null) return;

        IsBusy = true;
        InspectorErrorMessage = string.Empty;
        try
        {
            var req = new VoucherAlterRequest
            {
                ClientId = client.Id,
                FinancialYear = client.FinancialYear,
                SourceModule = detail.SourceModule,
                PersistentRecordId = detail.PersistentRecordId,
                PartyLedgerName = SelectedPartyName,
                VoucherDate = AlterVoucherDate,
                VoucherNumber = detail.VoucherNumber,
                ReferenceNumber = AlterReferenceNumber,
                Narration = AlterNarration,
                NewMappedLedger = AlterMappedLedgerName,
                CommonLedger = AlterCashCommonLedger,
                VoucherType = AlterCashVoucherType,
                IsPartyDebit = AlterCashVoucherType.Equals("Payment", StringComparison.OrdinalIgnoreCase),
                Amount = AlterCashAmount,
                Lines = AlterVoucherLines.Select(l => new VoucherDetailLine
                {
                    DrCr = l.DrCr,
                    LedgerName = l.LedgerName.Trim(),
                    ParentGroup = l.ParentGroup,
                    Amount = l.Amount
                }).ToList()
            };

            var res = await Task.Run(() => _actionService.AlterVoucherAsync(req, CancellationToken.None));
            if (!res.Success)
            {
                InspectorErrorMessage = res.Message;
                return;
            }

            var liveArea = detail.SourceModule.Equals("Journal", StringComparison.OrdinalIgnoreCase)
                ? AccountingLiveArea.Journal
                : AccountingLiveArea.Banking;
            _isInternalPublish = true;
            try
            {
                _liveChangeHub.Publish(client.Id, client.FinancialYear, liveArea, res.Message);
                _liveChangeHub.Publish(client.Id, client.FinancialYear, AccountingLiveArea.Statements, res.Message);
            }
            finally { _isInternalPublish = false; }

            CloseVoucherInspector();
            await ReconcileCurrentLiveAsync();
            StatusMessage = res.Message;
        }
        catch (Exception ex)
        {
            InspectorErrorMessage = $"Alter failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task DeleteInspectedVoucherAsync()
    {
        var client = _clientContext.CurrentClient;
        var detail = InspectedAahDetail;
        if (client is null || detail is null || detail.PersistentRecordId <= 0) return;

        IsBusy = true;
        InspectorErrorMessage = string.Empty;
        try
        {
            var res = await Task.Run(() => _actionService.DeleteVoucherAsync(new VoucherDeleteRequest
            {
                ClientId = client.Id,
                FinancialYear = client.FinancialYear,
                SourceModule = detail.SourceModule,
                PersistentRecordId = detail.PersistentRecordId,
                VoucherNumber = detail.VoucherNumber
            }, CancellationToken.None));

            if (!res.Success)
            {
                InspectorErrorMessage = res.Message;
                return;
            }

            var liveArea = detail.SourceModule.Equals("Journal", StringComparison.OrdinalIgnoreCase)
                ? AccountingLiveArea.Journal
                : detail.SourceModule.Equals("Purchase", StringComparison.OrdinalIgnoreCase)
                    ? AccountingLiveArea.Purchase
                    : AccountingLiveArea.Banking;
            _isInternalPublish = true;
            try
            {
                _liveChangeHub.Publish(client.Id, client.FinancialYear, liveArea, res.Message);
                _liveChangeHub.Publish(client.Id, client.FinancialYear, AccountingLiveArea.Statements, res.Message);
            }
            finally { _isInternalPublish = false; }

            CloseVoucherInspector();
            await ReconcileCurrentLiveAsync();
            StatusMessage = res.Message;
        }
        catch (Exception ex)
        {
            InspectorErrorMessage = $"Delete failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ImportTallyMasterToAahAsync(string masterId)
    {
        var client = _clientContext.CurrentClient;
        if (client is null || string.IsNullOrWhiteSpace(masterId)) return;

        IsBusy = true;
        try
        {
            var res = await Task.Run(() => _actionService.ImportTallyVoucherToAahAsync(
                client.Id, client.FinancialYear, SelectedPartyName, masterId, confirmCrossSide: true, CancellationToken.None));
            if (!res.Success)
            {
                StatusMessage = res.Message;
                return;
            }

            _isInternalPublish = true;
            try
            {
                if (res.CreatedNewCounterLedger)
                    _liveChangeHub.Publish(client.Id, client.FinancialYear, AccountingLiveArea.Masters, res.Message);
                _liveChangeHub.Publish(client.Id, client.FinancialYear, AccountingLiveArea.Journal, res.Message);
                _liveChangeHub.Publish(client.Id, client.FinancialYear, AccountingLiveArea.Statements, res.Message);
            }
            finally { _isInternalPublish = false; }

            await ReconcileCurrentLiveAsync();
            StatusMessage = res.Message;
        }
        catch (Exception ex)
        {
            StatusMessage = $"Tally import failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void SyncLinesToTallyInBackground(List<LedgerVerificationLineMatch> lines)
    {
        var client = _clientContext.CurrentClient;
        if (client is null || lines.Count == 0) return;

        var request = new DirectVoucherDraftRequest
        {
            ClientId = client.Id,
            FinancialYear = client.FinancialYear,
            PartyLedgerName = SelectedPartyName,
            ActionKind = DirectVoucherActionKind.SyncToTally,
            VoucherDate = lines[0].Date,
            QueueOrExportToTally = true,
            DeferTallySyncToCaller = false,
            TargetLines = lines
        };
        StatusMessage = $"Queued {lines.Count} voucher(s) for background Tally sync…";
        _ = RunDirectSyncToTallyInBackgroundAsync(request);
    }

    private void OpenAahEntryInSourceModule(PartyLedgerBookEntry? entry)
    {
        if (entry is null || _navigateToVoucherModule is null) return;
        _navigateToVoucherModule(entry.CleanModuleName, entry.PersistentRecordId, entry.VoucherNumber,
            !string.IsNullOrWhiteSpace(entry.ReferenceNumber) ? entry.ReferenceNumber : entry.VoucherNumber);
    }

    // =========================================================================
    // Split View Pairing, Bulk Selection Actions & Resolutions
    // =========================================================================
    private bool CanLinkSelectedSplitRows() =>
        !IsBusy && CanWriteData &&
        SelectedSplitStatementRow is not null &&
        SelectedSplitBookRow is not null &&
        !SelectedSplitStatementRow.IsMatched &&
        !SelectedSplitBookRow.IsMatchedToStatement;

    private async Task LinkSelectedSplitRowsAsync()
    {
        if (!CanLinkSelectedSplitRows()) return;
        await SaveManualLinksBetweenAsync(SelectedSplitStatementRow!.Match, SelectedSplitBookRow!.Match, "Linked via Split View");
    }

    private bool CanUnlinkSelectedSplitRow() =>
        !IsBusy && CanWriteData &&
        ((SelectedSplitStatementRow?.Match.IsManualLink == true) ||
         (SelectedSplitBookRow?.Match.IsManualLink == true));

    private async Task UnlinkSelectedSplitRowAsync()
    {
        var target = SelectedSplitStatementRow?.Match.IsManualLink == true
            ? SelectedSplitStatementRow.Match
            : SelectedSplitBookRow?.Match;
        if (target is not null)
            await UnlinkAndClearResolutionAsync(target);
    }

    private bool CanBulkLinkSelectedRows()
    {
        if (IsBusy || !CanWriteData || _selectedLineRows.Count < 2) return false;
        var stmts = _selectedLineRows.Where(r => r.Model.StatementLine is not null && (!ShowAahBlock || r.Model.AahEntries.Count == 0) && r.Model.TallyEntries.Count == 0).ToList();
        var books = _selectedLineRows.Where(r => r.Model.StatementLine is null && ((ShowAahBlock && r.Model.AahEntries.Count > 0) || r.Model.TallyEntries.Count > 0)).ToList();
        return stmts.Count == 1 && books.Count >= 1;
    }

    private async Task BulkLinkSelectedRowsAsync()
    {
        if (!CanBulkLinkSelectedRows()) return;
        var stmt = _selectedLineRows.First(r => r.Model.StatementLine is not null && (!ShowAahBlock || r.Model.AahEntries.Count == 0) && r.Model.TallyEntries.Count == 0).Model;
        var books = _selectedLineRows.Where(r => r.Model.StatementLine is null && ((ShowAahBlock && r.Model.AahEntries.Count > 0) || r.Model.TallyEntries.Count > 0)).Select(r => r.Model).ToList();
        foreach (var b in books)
            await SaveManualLinksBetweenAsync(stmt, b, "Bulk manual link", skipReconcile: true);
        await ReconcileCurrentLiveAsync();
        StatusMessage = $"Manually linked statement row with {books.Count} selected book/Tally entry(ies).";
    }

    private bool CanBulkSyncSelectedRows() =>
        !IsBusy && CanWriteData && _selectedLineRows.Any(r => r.HasAahEntry);

    private Task BulkSyncSelectedRowsAsync()
    {
        var targets = _selectedLineRows.Where(r => r.HasAahEntry).Select(r => r.Model).ToList();
        if (targets.Count > 0)
            SyncLinesToTallyInBackground(targets);
        return Task.CompletedTask;
    }

    private bool CanBulkMarkSelectedReconciled() =>
        !IsBusy && CanWriteData && _selectedLineRows.Any(r => !r.Model.IsResolved);

    private Task BulkMarkSelectedReconciledAsync()
    {
        var targets = _selectedLineRows.Where(r => !r.Model.IsResolved).Select(r => r.Model).ToList();
        return SaveRowResolutionQuickAsync(targets, "Reconciled", "Marked reconciled (bulk)");
    }

    private async Task SaveManualLinksBetweenAsync(
        LedgerVerificationLineMatch stmtMatch,
        LedgerVerificationLineMatch bookMatch,
        string remark,
        bool skipReconcile = false)
    {
        var client = _clientContext.CurrentClient;
        if (client is null || stmtMatch.StatementLine is null) return;

        var stmtKey = !string.IsNullOrWhiteSpace(stmtMatch.StatementLineKey)
            ? stmtMatch.StatementLineKey
            : LedgerVerificationEngine.BuildStatementLineKey(stmtMatch.StatementLine, 1);

        IsBusy = true;
        try
        {
            await Task.Run(() =>
            {
                foreach (var a in bookMatch.AahEntries)
                {
                    _verificationRepository.SaveManualLink(new PartyLedgerManualLink
                    {
                        ClientId = client.Id,
                        FinancialYear = client.FinancialYear,
                        PartyLedgerName = SelectedPartyName,
                        StatementKey = stmtKey,
                        TargetSystem = "AAH",
                        TargetEntryKey = a.EntryId,
                        Remark = remark
                    });
                }
                foreach (var t in bookMatch.TallyEntries)
                {
                    _verificationRepository.SaveManualLink(new PartyLedgerManualLink
                    {
                        ClientId = client.Id,
                        FinancialYear = client.FinancialYear,
                        PartyLedgerName = SelectedPartyName,
                        StatementKey = stmtKey,
                        TargetSystem = "Tally",
                        TargetEntryKey = !string.IsNullOrWhiteSpace(t.MasterId) ? t.MasterId : t.EntryId,
                        Remark = remark
                    });
                }
            });

            if (!skipReconcile)
            {
                await ReconcileCurrentLiveAsync();
                StatusMessage = "Saved manual pairing cleanly (persisted across live syncs).";
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task SaveInspectorResolutionAsync()
    {
        if (_inspectedLineMatch is null) return;
        var match = _inspectedLineMatch;
        var kind = ResolutionKindChoice;
        var remark = ResolutionRemarkText;
        CloseVoucherInspector();
        await SaveRowResolutionQuickAsync([match], kind, remark);
    }

    private async Task SaveRowResolutionQuickAsync(List<LedgerVerificationLineMatch> matches, string kind, string remark)
    {
        var client = _clientContext.CurrentClient;
        if (client is null || matches.Count == 0) return;

        IsBusy = true;
        try
        {
            await Task.Run(() =>
            {
                foreach (var m in matches)
                {
                    var key = !string.IsNullOrWhiteSpace(m.StatementLineKey) ? m.StatementLineKey : m.RowKey;
                    _verificationRepository.SaveRowResolution(new PartyLedgerRowResolution
                    {
                        ClientId = client.Id,
                        FinancialYear = client.FinancialYear,
                        PartyLedgerName = SelectedPartyName,
                        RowKey = key,
                        ResolutionKind = kind,
                        Remark = remark
                    });
                }
            });
            await ReconcileCurrentLiveAsync();
            StatusMessage = $"Marked {matches.Count} row(s) as {kind}.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task UnlinkAndClearResolutionAsync(LedgerVerificationLineMatch match)
    {
        var client = _clientContext.CurrentClient;
        if (client is null || match is null) return;

        IsBusy = true;
        try
        {
            await Task.Run(() =>
            {
                if (match.IsManualLink && !string.IsNullOrWhiteSpace(match.StatementLineKey))
                    _verificationRepository.DeleteManualLinksForStatementKey(client.Id, client.FinancialYear, SelectedPartyName, match.StatementLineKey);
                if (match.ManualLinkId > 0)
                    _verificationRepository.DeleteManualLink(match.ManualLinkId);
                if (!string.IsNullOrWhiteSpace(match.StatementLineKey))
                    _verificationRepository.DeleteRowResolution(client.Id, client.FinancialYear, SelectedPartyName, match.StatementLineKey);
                if (!string.IsNullOrWhiteSpace(match.RowKey))
                    _verificationRepository.DeleteRowResolution(client.Id, client.FinancialYear, SelectedPartyName, match.RowKey);
            });
            await ReconcileCurrentLiveAsync();
            StatusMessage = "Removed manual link / resolution and re-verified live.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    // =========================================================================
    // Tab 4 Inline Edit Handlers
    // =========================================================================
    private async Task SaveEditedNarrationRuleAsync()
    {
        if (EditingNarrationRule is null) return;
        var rule = EditingNarrationRule;
        rule.TargetLedger = EditRuleTargetLedger.Trim();
        rule.ActionKind = EditRuleActionKind;
        rule.Bucket = EditRuleBucket;

        IsBusy = true;
        try
        {
            await Task.Run(() => _verificationRepository.UpdateNarrationRule(rule));
            EditingNarrationRule = null;
            await RefreshLearnedListsAsync();
            StatusMessage = $"Updated narration rule '{rule.NormalizedPattern}' → '{rule.TargetLedger}'.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not update narration rule: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task SaveEditedFormatProfileAsync()
    {
        if (EditingFormatProfile is null) return;
        var profile = EditingFormatProfile;
        profile.DisplayName = EditProfileDisplayName.Trim();
        profile.Perspective = EditProfilePerspective;
        profile.DateFormat = string.IsNullOrWhiteSpace(EditProfileDateFormat) ? "dd.MM.yyyy" : EditProfileDateFormat.Trim();

        IsBusy = true;
        try
        {
            await Task.Run(() => _verificationRepository.UpdateFormatProfile(profile));
            EditingFormatProfile = null;
            await RefreshLearnedListsAsync();
            StatusMessage = $"Updated format profile '{profile.DisplayName}'.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not update format profile: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void EnsureAllClientLedgersLoaded()
    {
        var client = _clientContext.CurrentClient;
        if (client is null)
        {
            AllClientLedgerNames.ReplaceRange([]);
            return;
        }
        var names = _bookSource.GetMasterLedgerCatalog(client.Id, client.FinancialYear)
            .Select(m => m.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
        AllClientLedgerNames.ReplaceRange(names);
    }

    private void RaiseExtensionCommandCanExecuteChanged()
    {
        ToggleBlockVisibilityCommand?.RaiseCanExecuteChanged();
        MoveBlockLeftCommand?.RaiseCanExecuteChanged();
        MoveBlockRightCommand?.RaiseCanExecuteChanged();
        ResetBlockLayoutCommand?.RaiseCanExecuteChanged();
        ToggleInspectorAahPaneCommand?.RaiseCanExecuteChanged();
        InspectLineCommand?.RaiseCanExecuteChanged();
        OpenLineInModuleCommand?.RaiseCanExecuteChanged();
        OpenManualLinkForLineCommand?.RaiseCanExecuteChanged();
        OpenCreateActionForLineCommand?.RaiseCanExecuteChanged();
        ImportTallyLineCommand?.RaiseCanExecuteChanged();
        SyncLineToTallyCommand?.RaiseCanExecuteChanged();
        MarkLineResolvedCommand?.RaiseCanExecuteChanged();
        UnlinkOrUnresolveLineCommand?.RaiseCanExecuteChanged();
        ToggleSplitViewCommand?.RaiseCanExecuteChanged();
        LinkSplitSelectionCommand?.RaiseCanExecuteChanged();
        UnlinkSplitSelectionCommand?.RaiseCanExecuteChanged();
        InspectSelectedSplitBookCommand?.RaiseCanExecuteChanged();
        CreateVoucherForSplitStmtCommand?.RaiseCanExecuteChanged();
        ClearPeriodDrilldownCommand?.RaiseCanExecuteChanged();
        OpenLedgerMasterCommand?.RaiseCanExecuteChanged();
        BulkLinkSelectedCommand?.RaiseCanExecuteChanged();
        BulkSyncSelectedToTallyCommand?.RaiseCanExecuteChanged();
        BulkMarkReconciledCommand?.RaiseCanExecuteChanged();
        ToggleAlterModeCommand?.RaiseCanExecuteChanged();
        AddAlterVoucherLineCommand?.RaiseCanExecuteChanged();
        RemoveAlterVoucherLineCommand?.RaiseCanExecuteChanged();
        SaveAlteredVoucherCommand?.RaiseCanExecuteChanged();
        OpenInspectedVoucherInModuleCommand?.RaiseCanExecuteChanged();
        RequestDeleteInspectedVoucherCommand?.RaiseCanExecuteChanged();
        ConfirmDeleteInspectedVoucherCommand?.RaiseCanExecuteChanged();
        ImportInspectedTallyVoucherCommand?.RaiseCanExecuteChanged();
        SyncInspectedAahVoucherCommand?.RaiseCanExecuteChanged();
        SaveInspectorResolutionCommand?.RaiseCanExecuteChanged();
        ClearInspectorResolutionOrLinkCommand?.RaiseCanExecuteChanged();
        AddSplitJournalLineCommand?.RaiseCanExecuteChanged();
        RemoveSplitJournalLineCommand?.RaiseCanExecuteChanged();
        BeginEditNarrationRuleCommand?.RaiseCanExecuteChanged();
        SaveEditedNarrationRuleCommand?.RaiseCanExecuteChanged();
        BeginEditFormatProfileCommand?.RaiseCanExecuteChanged();
        SaveEditedFormatProfileCommand?.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(ApplyDisabledHintText));
        OnPropertyChanged(nameof(HasApplyDisabledHint));
    }
}
