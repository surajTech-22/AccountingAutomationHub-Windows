using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AccountingAutomationHub.Desktop.Controls;
using AccountingAutomationHub.Desktop.Models;
using AccountingAutomationHub.Desktop.Services;
using AccountingAutomationHub.Domain.Common;
using AccountingAutomationHub.Domain.Masters;
using AccountingAutomationHub.Domain.Purchases;
using AccountingAutomationHub.Domain.Sales;
using AccountingAutomationHub.Infrastructure.Clients;

namespace AccountingAutomationHub.Desktop.Views;

public partial class GstAccountLedgerMappingWindow : Window, INotifyPropertyChanged
{
    private static readonly decimal[] StandardInvoiceRates = [0m, 5m, 12m, 18m, 28m];

    private readonly string _module;
    private readonly IReadOnlyList<MasterRecord> _masters;
    private readonly GstAccountLedgerMappingProfile _savedProfile;
    private readonly IReadOnlyCollection<PurchaseImportRecord> _purchaseRows;
    private readonly IReadOnlyCollection<SalesImportRecord> _salesRows;
    private readonly string? _linkedTallyCompany;
    private readonly Dictionary<string, string> _draftTargets = new(StringComparer.OrdinalIgnoreCase);

    private bool _splitLocalInterstate;
    private bool _useCommonBusinessLedger;
    private bool _useCommonTaxLedgers;
    private bool _showUnusedSlabs;
    private bool _saveRulesForFutureImports = true;
    private bool _applyToExistingRows = true;
    private string _footerSummaryText = string.Empty;
    private int _selectedTabIndex;
    private string _partySearchText = string.Empty;
    private string _selectedPartyFilter = "All Parties";
    private bool _updateTallyLedgerMetadata = true;
    private bool _archiveAndDeleteZeroEntryLedgers = true;

    public GstAccountLedgerMappingWindow(
        string module,
        string clientName,
        string financialYear,
        IReadOnlyList<MasterRecord> masters,
        GstAccountLedgerMappingProfile savedProfile,
        IReadOnlyCollection<PurchaseImportRecord>? purchaseRows = null,
        IReadOnlyCollection<SalesImportRecord>? salesRows = null,
        string? linkedTallyCompany = null,
        IReadOnlyList<PartyLedgerMappingRow>? partyRows = null,
        bool startOnPartyTab = false)
    {
        _module = string.Equals(module, GstAccountLedgerModules.Sales, StringComparison.OrdinalIgnoreCase)
            ? GstAccountLedgerModules.Sales
            : GstAccountLedgerModules.Purchase;
        _masters = masters ?? [];
        _savedProfile = savedProfile ?? GstAccountLedgerMappingProfile.Empty(_module);
        _purchaseRows = purchaseRows ?? [];
        _salesRows = salesRows ?? [];
        _linkedTallyCompany = string.IsNullOrWhiteSpace(linkedTallyCompany) ? null : linkedTallyCompany.Trim();

        _splitLocalInterstate = _savedProfile.Settings.SplitLocalInterstate;
        _useCommonBusinessLedger = _savedProfile.Settings.UseCommonBusinessLedger;
        _useCommonTaxLedgers = _savedProfile.Settings.UseCommonTaxLedgers;

        foreach (var rule in _savedProfile.Rules)
            _draftTargets[$"{rule.Role}|{rule.RateKey}|{rule.SupplyScope}|{rule.Variant}"] = rule.TargetLedgerName;

        InitializeComponent();
        DataContext = this;

        HeadingText = _module == GstAccountLedgerModules.Purchase
            ? "Purchase & Input GST Ledger Mapping"
            : "Sales & Output GST Ledger Mapping";
        WindowTitle = $"{HeadingText} · {clientName}";
        SubtitleText = $"{clientName} · FY {financialYear} · Map AAH rate-wise ledgers to existing Live Tally ledgers (or revert Tally ledgers back to AAH defaults).";

        var effectiveTallyMasters = GstAccountLedgerCatalog.ResolveEffectiveTallyMasters(_masters, _linkedTallyCompany);
        var liveCount = effectiveTallyMasters.Count(m => !string.IsNullOrWhiteSpace(m.TallyMasterId));
        var tallyCount = effectiveTallyMasters.Count;
        HasLiveTallyLedgers = tallyCount > 0;
        LiveTallyStatusText = liveCount > 0
            ? string.IsNullOrWhiteSpace(_linkedTallyCompany)
                ? $"{liveCount:N0} Live Tally ledger{(liveCount == 1 ? string.Empty : "s")} synced"
                : $"{liveCount:N0} Live Tally ledger{(liveCount == 1 ? string.Empty : "s")} · {_linkedTallyCompany}"
            : tallyCount > 0
                ? $"{tallyCount:N0} Tally / Previous FY ledger{(tallyCount == 1 ? string.Empty : "s")} available"
                : "No Tally ledgers synced yet (using AAH ledgers)";

        foreach (var row in partyRows ?? [])
            PartyRows.Add(row);
        OnPropertyChanged(nameof(PartyTabHeader));

        _selectedTabIndex = startOnPartyTab && PartyRows.Count > 0 ? 1 : 0;
        OnPropertyChanged(nameof(SelectedTabIndex));

        RebuildRows();
        ApplyPartyFilter();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string WindowTitle { get; }
    public string HeadingText { get; }
    public string SubtitleText { get; }
    public bool HasLiveTallyLedgers { get; }
    public string LiveTallyStatusText { get; }
    public string CommonBusinessLabel =>
        _module == GstAccountLedgerModules.Purchase
            ? "Single common Purchase ledger"
            : "Single common Sales ledger";

    public ObservableCollection<GstLedgerMappingRow> Rows { get; } = [];
    public ObservableCollection<PartyLedgerMappingRow> PartyRows { get; } = [];
    public ObservableCollection<PartyLedgerMappingRow> FilteredPartyRows { get; } = [];

    public IReadOnlyList<string> PartyFilterOptions { get; } =
    [
        "All Parties",
        "Unmatched & Fuzzy",
        "Fuzzy Suggestions",
        "Matched Only",
        "Needs Tally Info Repair"
    ];

    public string PartyTabHeader
    {
        get
        {
            var noun = _module == GstAccountLedgerModules.Sales ? "Customer" : "Supplier";
            return PartyRows.Count > 0
                ? $"{noun} Ledgers ({PartyRows.Count:N0})"
                : $"{noun} Ledgers";
        }
    }

    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set
        {
            if (_selectedTabIndex == value) return;
            _selectedTabIndex = value;
            OnPropertyChanged();
            UpdateFooterSummary();
        }
    }

    public string PartySearchText
    {
        get => _partySearchText;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(_partySearchText, next, StringComparison.Ordinal)) return;
            _partySearchText = next;
            OnPropertyChanged();
            ApplyPartyFilter();
        }
    }

    public string SelectedPartyFilter
    {
        get => _selectedPartyFilter;
        set
        {
            var next = value ?? "All Parties";
            if (string.Equals(_selectedPartyFilter, next, StringComparison.Ordinal)) return;
            _selectedPartyFilter = next;
            OnPropertyChanged();
            ApplyPartyFilter();
        }
    }

    public bool UpdateTallyLedgerMetadata
    {
        get => _updateTallyLedgerMetadata;
        set
        {
            if (_updateTallyLedgerMetadata == value) return;
            _updateTallyLedgerMetadata = value;
            OnPropertyChanged();
            UpdateFooterSummary();
        }
    }

    public bool ArchiveAndDeleteZeroEntryLedgers
    {
        get => _archiveAndDeleteZeroEntryLedgers;
        set
        {
            if (_archiveAndDeleteZeroEntryLedgers == value) return;
            _archiveAndDeleteZeroEntryLedgers = value;
            OnPropertyChanged();
        }
    }

    public IReadOnlyList<PartyLedgerMappingDecision> PartyDecisions { get; private set; } = [];
    public PartyLedgerConsolidationOptions PartyConsolidationOptions { get; private set; } = new();
    public bool HasPartyMappingChanges => PartyDecisions.Count > 0;

    public bool SplitLocalInterstate
    {
        get => _splitLocalInterstate;
        set
        {
            if (_splitLocalInterstate == value) return;
            CaptureDraftTargets();
            _splitLocalInterstate = value;
            OnPropertyChanged();
            RebuildRows();
        }
    }

    public bool UseCommonBusinessLedger
    {
        get => _useCommonBusinessLedger;
        set
        {
            if (_useCommonBusinessLedger == value) return;
            CaptureDraftTargets();
            _useCommonBusinessLedger = value;
            OnPropertyChanged();
            RebuildRows();
        }
    }

    public bool UseCommonTaxLedgers
    {
        get => _useCommonTaxLedgers;
        set
        {
            if (_useCommonTaxLedgers == value) return;
            CaptureDraftTargets();
            _useCommonTaxLedgers = value;
            OnPropertyChanged();
            RebuildRows();
        }
    }

    public bool ShowUnusedSlabs
    {
        get => _showUnusedSlabs;
        set
        {
            if (_showUnusedSlabs == value) return;
            CaptureDraftTargets();
            _showUnusedSlabs = value;
            OnPropertyChanged();
            RebuildRows();
        }
    }

    public bool SaveRulesForFutureImports
    {
        get => _saveRulesForFutureImports;
        set
        {
            if (_saveRulesForFutureImports == value) return;
            _saveRulesForFutureImports = value;
            OnPropertyChanged();
        }
    }

    public bool ApplyToExistingRows
    {
        get => _applyToExistingRows;
        set
        {
            if (_applyToExistingRows == value) return;
            _applyToExistingRows = value;
            OnPropertyChanged();
        }
    }

    public string FooterSummaryText
    {
        get => _footerSummaryText;
        private set
        {
            if (_footerSummaryText == value) return;
            _footerSummaryText = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Profile persisted for future imports, reimports, and Mobile Link.</summary>
    public GstAccountLedgerMappingProfile ResultProfile { get; private set; } =
        GstAccountLedgerMappingProfile.Empty(GstAccountLedgerModules.Purchase);

    /// <summary>Full profile (all dialog slot targets) applied immediately to existing rows.</summary>
    public GstAccountLedgerMappingProfile EffectiveApplyProfile { get; private set; } =
        GstAccountLedgerMappingProfile.Empty(GstAccountLedgerModules.Purchase);

    private void CaptureDraftTargets()
    {
        foreach (var row in Rows)
            _draftTargets[row.DraftKey] = row.TargetLedgerName;
    }

    private void RebuildRows()
    {
        Rows.Clear();
        var businessRole = _module == GstAccountLedgerModules.Purchase
            ? GstAccountLedgerRoles.Purchase
            : GstAccountLedgerRoles.Sales;

        var observedRates = CollectObservedInvoiceRates();
        var invoiceRates = StandardInvoiceRates
            .Concat(observedRates)
            .Distinct()
            .OrderBy(r => r)
            .ToArray();

        // 1. Business Ledger Slots (Purchase or Sales)
        if (_useCommonBusinessLedger)
        {
            if (_splitLocalInterstate)
            {
                AddSlotRow(businessRole, GstAccountLedgerRateKeys.All, GstAccountLedgerScopes.Local, GstLedgerVariants.Normal,
                    $"{businessRole} (All Rates · Local)", "Intra-state CGST + SGST supplies");
                AddSlotRow(businessRole, GstAccountLedgerRateKeys.All, GstAccountLedgerScopes.Interstate, GstLedgerVariants.Normal,
                    $"{businessRole} (All Rates · Interstate)", "Inter-state IGST supplies");
            }
            else
            {
                AddSlotRow(businessRole, GstAccountLedgerRateKeys.All, GstAccountLedgerScopes.Any, GstLedgerVariants.Normal,
                    $"{businessRole} (All Rates)", "Shared ledger across all GST slabs");
            }
        }
        else
        {
            foreach (var rate in invoiceRates)
            {
                var rateKey = GstAccountLedgerRateKeys.Format(rate);
                if (rate == 0m)
                {
                    AddSlotRow(businessRole, "0", GstAccountLedgerScopes.Any, GstLedgerVariants.Normal,
                        $"Exempted / 0% {businessRole}", "0% exempt / nil-rated supplies");
                    continue;
                }

                if (_splitLocalInterstate)
                {
                    AddSlotRow(businessRole, rateKey, GstAccountLedgerScopes.Local, GstLedgerVariants.Normal,
                        $"{businessRole} @ {rateKey}% (Local)", "Intra-state CGST + SGST supplies");
                    AddSlotRow(businessRole, rateKey, GstAccountLedgerScopes.Interstate, GstLedgerVariants.Normal,
                        $"{businessRole} @ {rateKey}% (Interstate)", "Inter-state IGST supplies");
                }
                else
                {
                    AddSlotRow(businessRole, rateKey, GstAccountLedgerScopes.Any, GstLedgerVariants.Normal,
                        $"{businessRole} @ {rateKey}%", "All supplies at this GST slab");
                }
            }
        }

        // 2. Standard Tax Ledger Slots (IGST, CGST, SGST)
        var taxVariants = new List<(string Variant, string LabelSuffix)>
        {
            (GstLedgerVariants.Normal, string.Empty)
        };
        if (_module == GstAccountLedgerModules.Purchase)
        {
            if (HasPurchaseVariant(GstLedgerVariants.NotShownIn2B) ||
                _savedProfile.Rules.Any(r => r.Variant == GstLedgerVariants.NotShownIn2B))
            {
                taxVariants.Add((GstLedgerVariants.NotShownIn2B, " · Not shown in 2B"));
            }
            if (HasPurchaseVariant(GstLedgerVariants.Rcm) ||
                _savedProfile.Rules.Any(r => r.Variant == GstLedgerVariants.Rcm))
            {
                taxVariants.Add((GstLedgerVariants.Rcm, " · RCM"));
            }
        }

        foreach (var (variant, labelSuffix) in taxVariants)
        {
            var taxPrefix = _module == GstAccountLedgerModules.Purchase ? "Input" : "Output";
            if (_useCommonTaxLedgers)
            {
                AddSlotRow(GstAccountLedgerRoles.Igst, GstAccountLedgerRateKeys.All, GstAccountLedgerScopes.Any, variant,
                    $"{taxPrefix} IGST (All Rates){labelSuffix}", "Shared across all IGST slabs");
                AddSlotRow(GstAccountLedgerRoles.Cgst, GstAccountLedgerRateKeys.All, GstAccountLedgerScopes.Any, variant,
                    $"{taxPrefix} CGST (All Rates){labelSuffix}", "Shared across all CGST slabs");
                AddSlotRow(GstAccountLedgerRoles.Sgst, GstAccountLedgerRateKeys.All, GstAccountLedgerScopes.Any, variant,
                    $"{taxPrefix} SGST (All Rates){labelSuffix}", "Shared across all SGST slabs");
            }
            else
            {
                var taxableRates = invoiceRates.Where(r => r > 0m).ToArray();
                foreach (var rate in taxableRates)
                {
                    var rk = GstAccountLedgerRateKeys.Format(rate);
                    AddSlotRow(GstAccountLedgerRoles.Igst, rk, GstAccountLedgerScopes.Any, variant,
                        $"{taxPrefix} IGST @ {rk}%{labelSuffix}", $"Invoice slab {rk}%");
                }
                foreach (var rate in taxableRates)
                {
                    var halfKey = GstAccountLedgerRateKeys.Format(rate / 2m);
                    var fullKey = GstAccountLedgerRateKeys.Format(rate);
                    AddSlotRow(GstAccountLedgerRoles.Cgst, halfKey, GstAccountLedgerScopes.Any, variant,
                        $"{taxPrefix} CGST @ {halfKey}%{labelSuffix}", $"Invoice slab {fullKey}%");
                }
                foreach (var rate in taxableRates)
                {
                    var halfKey = GstAccountLedgerRateKeys.Format(rate / 2m);
                    var fullKey = GstAccountLedgerRateKeys.Format(rate);
                    AddSlotRow(GstAccountLedgerRoles.Sgst, halfKey, GstAccountLedgerScopes.Any, variant,
                        $"{taxPrefix} SGST @ {halfKey}%{labelSuffix}", $"Invoice slab {fullKey}%");
                }
            }
        }

        UpdateFooterSummary();
    }

    private void AddSlotRow(
        string role,
        string rateKey,
        string supplyScope,
        string variant,
        string slotTitle,
        string slotSubtitle)
    {
        var (count, distinctLedgers) = InspectSlotRows(role, rateKey, supplyScope, variant);
        if (count == 0 &&
            !_showUnusedSlabs &&
            HasAnyEligibleModuleRows() &&
            _savedProfile.FindExactRuleTarget(role, rateKey, supplyScope, variant) is null)
        {
            return;
        }

        var defaultAah = GstAccountLedgerMappingProfile.DefaultAahLedgerName(_module, role, rateKey, supplyScope, variant);

        var currentIsMixed = distinctLedgers.Count > 1;
        var currentSummary = distinctLedgers.Count == 1
            ? distinctLedgers[0]
            : distinctLedgers.Count > 1
                ? $"Multiple ({distinctLedgers.Count}: {string.Join(", ", distinctLedgers.Take(2))}…)"
                : _savedProfile.FindExactRuleTarget(role, rateKey, supplyScope, variant) ?? defaultAah;

        var currentIsTally = !currentIsMixed &&
                             GstAccountLedgerCatalog.IsLiveTallyLedger(currentSummary, _masters, _linkedTallyCompany);

        var suggestedTally = GstAccountLedgerCatalog.SuggestLiveTallyMatch(
            _module, role, rateKey, supplyScope, variant, _masters, _linkedTallyCompany);

        var draftKey = $"{role}|{rateKey}|{supplyScope}|{variant}";
        string initialTarget;
        if (_draftTargets.TryGetValue(draftKey, out var drafted) && !string.IsNullOrWhiteSpace(drafted))
        {
            initialTarget = drafted.Trim();
        }
        else if (distinctLedgers.Count == 1)
        {
            initialTarget = distinctLedgers[0];
        }
        else
        {
            initialTarget = _savedProfile.FindExactRuleTarget(role, rateKey, supplyScope, variant)
                            ?? defaultAah;
        }

        var row = new GstLedgerMappingRow(
            _module, role, rateKey, supplyScope, variant,
            slotTitle, slotSubtitle,
            count, currentSummary, currentIsTally, currentIsMixed,
            defaultAah, initialTarget, suggestedTally, _masters, _linkedTallyCompany);
        row.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(GstLedgerMappingRow.TargetLedgerName) or nameof(GstLedgerMappingRow.TargetIsLiveTally))
                UpdateFooterSummary();
        };
        Rows.Add(row);
    }

    private bool HasAnyEligibleModuleRows()
    {
        if (_module == GstAccountLedgerModules.Purchase)
            return _purchaseRows.Any(r => PurchaseTreatmentPolicy.IsTallyPurchaseVoucherSource(r) && !r.IsGstIncludedInCost);

        return _salesRows.Any(r =>
            r.Destination.Equals("Sales", StringComparison.OrdinalIgnoreCase) ||
            r.Destination.Equals("Credit Note", StringComparison.OrdinalIgnoreCase));
    }

    private IEnumerable<decimal> CollectObservedInvoiceRates()
    {
        if (_module == GstAccountLedgerModules.Purchase)
        {
            return _purchaseRows
                .Where(PurchaseTreatmentPolicy.IsTallyPurchaseVoucherSource)
                .Where(r => !r.IsGstIncludedInCost && r.Rate >= 0m)
                .Select(r => decimal.Round(r.Rate, 4, MidpointRounding.AwayFromZero));
        }

        return _salesRows
            .Where(r => r.Destination.Equals("Sales", StringComparison.OrdinalIgnoreCase) ||
                        r.Destination.Equals("Credit Note", StringComparison.OrdinalIgnoreCase))
            .Where(r => r.Rate >= 0m && !r.IsEffectiveMixedGstRate)
            .Select(r => decimal.Round(r.Rate, 4, MidpointRounding.AwayFromZero));
    }

    private bool HasPurchaseVariant(string variant)
    {
        foreach (var row in _purchaseRows)
        {
            if (!PurchaseTreatmentPolicy.IsTallyPurchaseVoucherSource(row)) continue;
            if (variant == GstLedgerVariants.Rcm && PurchaseTreatmentPolicy.IsRcm(row)) return true;
            if (variant == GstLedgerVariants.NotShownIn2B &&
                !PurchaseTreatmentPolicy.IsRcm(row) &&
                !row.IsGstIncludedInCost &&
                PurchaseTreatmentPolicy.IsNotShownInTwoB(row.GstApplicability))
            {
                return true;
            }
        }
        return false;
    }

    private (int Count, IReadOnlyList<string> Ledgers) InspectSlotRows(
        string role,
        string rateKey,
        string supplyScope,
        string variant)
    {
        if (_module == GstAccountLedgerModules.Purchase)
        {
            var matched = new List<PurchaseImportRecord>();
            foreach (var r in _purchaseRows)
            {
                if (!PurchaseTreatmentPolicy.IsTallyPurchaseVoucherSource(r) || r.IsGstIncludedInCost) continue;
                var rowVariant = PurchaseTreatmentPolicy.IsRcm(r)
                    ? GstLedgerVariants.Rcm
                    : PurchaseTreatmentPolicy.IsNotShownInTwoB(r.GstApplicability)
                        ? GstLedgerVariants.NotShownIn2B
                        : GstLedgerVariants.Normal;
                if (!rowVariant.Equals(variant, StringComparison.OrdinalIgnoreCase)) continue;

                if (role == GstAccountLedgerRoles.Purchase)
                {
                    if (!MatchesRate(rateKey, r.Rate)) continue;
                    var isInter = IsPurchaseInterstate(r);
                    if (supplyScope == GstAccountLedgerScopes.Interstate && !isInter) continue;
                    if (supplyScope == GstAccountLedgerScopes.Local && isInter) continue;
                    matched.Add(r);
                }
                else if (role == GstAccountLedgerRoles.Igst && Math.Abs(r.Igst) > 0.005m && MatchesRate(rateKey, r.Rate))
                {
                    matched.Add(r);
                }
                else if (role == GstAccountLedgerRoles.Cgst && Math.Abs(r.Igst) <= 0.005m && Math.Abs(r.Cgst) > 0.005m && MatchesRate(rateKey, r.Rate / 2m))
                {
                    matched.Add(r);
                }
                else if (role == GstAccountLedgerRoles.Sgst && Math.Abs(r.Igst) <= 0.005m && Math.Abs(r.Sgst) > 0.005m && MatchesRate(rateKey, r.Rate / 2m))
                {
                    matched.Add(r);
                }
            }

            var ledgers = matched
                .Select(r => role switch
                {
                    GstAccountLedgerRoles.Purchase => r.PurchaseLedger,
                    GstAccountLedgerRoles.Igst => r.IgstLedger,
                    GstAccountLedgerRoles.Cgst => r.CgstLedger,
                    GstAccountLedgerRoles.Sgst => r.SgstLedger,
                    _ => string.Empty
                })
                .Select(s => (s ?? string.Empty).Trim())
                .Where(s => s.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return (matched.Count, ledgers);
        }

        var salesMatched = new List<SalesImportRecord>();
        foreach (var r in _salesRows)
        {
            if (!r.Destination.Equals("Sales", StringComparison.OrdinalIgnoreCase) &&
                !r.Destination.Equals("Credit Note", StringComparison.OrdinalIgnoreCase))
                continue;

            if (role == GstAccountLedgerRoles.Sales)
            {
                if (!MatchesRate(rateKey, r.Rate)) continue;
                var isInter = IsSalesInterstate(r);
                if (supplyScope == GstAccountLedgerScopes.Interstate && !isInter) continue;
                if (supplyScope == GstAccountLedgerScopes.Local && isInter) continue;
                salesMatched.Add(r);
            }
            else if (role == GstAccountLedgerRoles.Igst && Math.Abs(r.Igst) > 0.005m && MatchesRate(rateKey, r.Rate))
            {
                salesMatched.Add(r);
            }
            else if (role == GstAccountLedgerRoles.Cgst && Math.Abs(r.Igst) <= 0.005m && Math.Abs(r.Cgst) > 0.005m && MatchesRate(rateKey, r.Rate / 2m))
            {
                salesMatched.Add(r);
            }
            else if (role == GstAccountLedgerRoles.Sgst && Math.Abs(r.Igst) <= 0.005m && Math.Abs(r.Sgst) > 0.005m && MatchesRate(rateKey, r.Rate / 2m))
            {
                salesMatched.Add(r);
            }
        }

        var salesLedgers = salesMatched
            .Select(r => role switch
            {
                GstAccountLedgerRoles.Sales => r.SalesLedger,
                GstAccountLedgerRoles.Igst => r.IgstLedger,
                GstAccountLedgerRoles.Cgst => r.CgstLedger,
                GstAccountLedgerRoles.Sgst => r.SgstLedger,
                _ => string.Empty
            })
            .Select(s => (s ?? string.Empty).Trim())
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return (salesMatched.Count, salesLedgers);
    }

    private static bool MatchesRate(string rateKey, decimal actualRate) =>
        rateKey.Equals(GstAccountLedgerRateKeys.All, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(GstAccountLedgerRateKeys.Format(actualRate), rateKey, StringComparison.OrdinalIgnoreCase);

    private static bool IsPurchaseInterstate(PurchaseImportRecord row)
    {
        if (Math.Abs(row.Igst) > 0.005m) return true;
        if (Math.Abs(row.Cgst) > 0.005m || Math.Abs(row.Sgst) > 0.005m) return false;
        var sup = (row.SupplierGstin ?? string.Empty).Trim();
        var cli = (row.ClientGstin ?? string.Empty).Trim();
        return sup.Length >= 2 && cli.Length >= 2 && !sup[..2].Equals(cli[..2], StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSalesInterstate(SalesImportRecord row)
    {
        if (Math.Abs(row.Igst) > 0.005m) return true;
        if (Math.Abs(row.Cgst) > 0.005m || Math.Abs(row.Sgst) > 0.005m) return false;
        var cus = (row.CustomerGstin ?? string.Empty).Trim();
        var cli = (row.ClientGstin ?? string.Empty).Trim();
        return cus.Length >= 2 && cli.Length >= 2 && !cus[..2].Equals(cli[..2], StringComparison.OrdinalIgnoreCase);
    }

    private void SwitchRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: GstLedgerMappingRow row } btn) return;
        row.TryQuickFlip(out var shouldOpenDropDown);
        if (!shouldOpenDropDown) return;

        var parent = VisualTreeHelper.GetParent(btn);
        while (parent is not null && parent is not DataGridRow)
            parent = VisualTreeHelper.GetParent(parent);
        if (parent is DataGridRow gridRow)
        {
            var combo = FindVisualChild<SearchableComboBox>(gridRow);
            combo?.ActivateSelector(true);
        }
    }

    private void TargetCombo_DropDownClosed(object sender, EventArgs e)
    {
        if (sender is not SearchableComboBox { DataContext: GstLedgerMappingRow row }) return;
        row.RebuildViceVersaOptions(preferTallyFirstWhenAah: !row.TargetIsLiveTally);
    }

    private void SuggestFromTally_Click(object sender, RoutedEventArgs e)
    {
        var applied = 0;
        foreach (var row in Rows)
        {
            if (string.IsNullOrWhiteSpace(row.SuggestedLiveTallyName)) continue;
            row.TargetLedgerName = row.SuggestedLiveTallyName;
            row.RebuildViceVersaOptions(preferTallyFirstWhenAah: !row.TargetIsLiveTally);
            applied++;
        }
        UpdateFooterSummary();
        FooterSummaryText = applied > 0
            ? $"Suggested {applied:N0} Live Tally ledger match(es). Review and click Apply & Save."
            : "No unambiguous Live Tally ledger matches were found — pick any Tally ledger manually in Target Ledger.";
    }

    private void ResetDefaults_Click(object sender, RoutedEventArgs e)
    {
        _draftTargets.Clear();
        _splitLocalInterstate = false;
        _useCommonBusinessLedger = false;
        _useCommonTaxLedgers = false;
        OnPropertyChanged(nameof(SplitLocalInterstate));
        OnPropertyChanged(nameof(UseCommonBusinessLedger));
        OnPropertyChanged(nameof(UseCommonTaxLedgers));
        RebuildRows();
        foreach (var row in Rows)
        {
            row.TargetLedgerName = row.CanonicalAahDefault;
            row.RebuildViceVersaOptions(preferTallyFirstWhenAah: true);
        }
        UpdateFooterSummary();
    }

    private void UpdateFooterSummary()
    {
        var tallyCount = Rows.Count(r => r.TargetIsLiveTally);
        var total = Rows.Count;
        if (_selectedTabIndex == 1 && PartyRows.Count > 0)
        {
            var matched = PartyRows.Count(r => PartyLedgerMatcher.IsAutoApplicable(r.EffectiveMatchKind));
            var repair = PartyRows.Count(r => r.NeedsMetadataRepair);
            FooterSummaryText = $"{matched:N0} of {PartyRows.Count:N0} party ledger(s) matched; {repair:N0} with Tally info repair.";
            return;
        }

        var partyNote = PartyRows.Count > 0
            ? $" · {PartyRows.Count(r => PartyLedgerMatcher.IsAutoApplicable(r.EffectiveMatchKind)):N0}/{PartyRows.Count:N0} party ledgers matched"
            : string.Empty;
        FooterSummaryText = $"{tallyCount:N0} of {total:N0} slot(s) mapped to Tally ledgers; {total - tallyCount:N0} on AAH / custom names.{partyNote}";
    }

    private void PartyTargetCombo_DropDownClosed(object sender, EventArgs e)
    {
        if (sender is SearchableComboBox { DataContext: PartyLedgerMappingRow row })
        {
            row.RefreshTargetState();
            UpdateFooterSummary();
        }
    }

    private void AutoMatchParty_Click(object sender, RoutedEventArgs e)
    {
        var applied = 0;
        foreach (var row in PartyRows)
        {
            if (string.IsNullOrWhiteSpace(row.AutoMatchTargetName))
                continue;
            var prev = row.TargetLedgerName;
            row.ApplyAutoMatch();
            if (!string.Equals(prev, row.TargetLedgerName, StringComparison.Ordinal))
                applied++;
        }
        ApplyPartyFilter();
        UpdateFooterSummary();
        FooterSummaryText = applied > 0
            ? $"Auto-matched {applied:N0} party ledger(s) by Name / GSTIN / Saved Rule."
            : "All unambiguous Name / GSTIN / Saved Rule matches are already populated.";
    }

    private void ApplyPartySuggestions_Click(object sender, RoutedEventArgs e)
    {
        var applied = 0;
        foreach (var row in PartyRows)
        {
            if (!row.HasFuzzySuggestion) continue;
            var prev = row.TargetLedgerName;
            row.ApplySuggestion();
            if (!string.Equals(prev, row.TargetLedgerName, StringComparison.Ordinal))
                applied++;
        }
        ApplyPartyFilter();
        UpdateFooterSummary();
        FooterSummaryText = applied > 0
            ? $"Applied {applied:N0} fuzzy name suggestion(s). Verify before clicking Apply & Save."
            : "No fuzzy party suggestions pending review.";
    }

    private void ResetPartyMappings_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in PartyRows)
            row.ResetToSource();
        ApplyPartyFilter();
        UpdateFooterSummary();
    }

    private async void EnrichGstinLookup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button) button.IsEnabled = false;
        try
        {
            var lookup = new GstinProfileLookupService();
            var enriched = 0;
            var targets = PartyRows
                .Where(row => PartyLedgerMatcher.IsValidGstin(row.SourceGstin))
                .ToArray();
            FooterSummaryText = $"Looking up GSTIN profile metadata for {targets.Length:N0} party row(s)...";
            foreach (var row in targets)
            {
                var profile = await lookup.LookupAsync(row.SourceGstin, string.Empty);
                var derivedState = !string.IsNullOrWhiteSpace(profile.State)
                    ? profile.State
                    : PartyLedgerMatcher.StateNameFromGstin(row.SourceGstin);
                var derivedPan = PartyLedgerMatcher.IsValidPan(profile.Pan)
                    ? profile.Pan
                    : (row.SourceGstin.Length == 15 ? row.SourceGstin.Substring(2, 10) : string.Empty);
                if (row.EnrichConfirmedEvidence(new PartyConfirmedMetadata(
                    Gstin: row.SourceGstin,
                    Pan: derivedPan,
                    State: derivedState,
                    Country: "India",
                    Pincode: string.Empty,
                    Address1: string.Empty,
                    Address2: string.Empty,
                    Address3: string.Empty,
                    EvidenceLabel: "GSTIN Lookup")))
                {
                    enriched++;
                }
            }
            ApplyPartyFilter();
            UpdateFooterSummary();
            FooterSummaryText = enriched > 0
                ? $"Enriched GSTIN profile metadata (PAN / State) for {enriched:N0} party ledger(s)."
                : "All valid GSTIN party rows already have PAN and State metadata.";
        }
        catch (Exception ex)
        {
            FooterSummaryText = $"GSTIN lookup enrichment error: {ex.Message}";
        }
        finally
        {
            if (sender is Button btn) btn.IsEnabled = true;
        }
    }

    private void ApplyPartyFilter()
    {
        FilteredPartyRows.Clear();
        var query = (_partySearchText ?? string.Empty).Trim();
        foreach (var row in PartyRows)
        {
            var matchesFilter = _selectedPartyFilter switch
            {
                "Unmatched & Fuzzy" => !PartyLedgerMatcher.IsAutoApplicable(row.EffectiveMatchKind),
                "Fuzzy Suggestions" => row.HasFuzzySuggestion,
                "Matched Only" => PartyLedgerMatcher.IsAutoApplicable(row.EffectiveMatchKind),
                "Needs Tally Info Repair" => row.NeedsMetadataRepair,
                _ => true
            };
            if (!matchesFilter) continue;

            if (query.Length > 0 &&
                !row.SourceDisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !row.SourceGstinDisplay.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !row.TargetLedgerName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !row.MetadataRepairSummary.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            FilteredPartyRows.Add(row);
        }
    }

    public IReadOnlyList<PartyLedgerMappingDecision> BuildPartyDecisionsSnapshot()
    {
        var list = new List<PartyLedgerMappingDecision>();
        foreach (var row in PartyRows)
        {
            var target = (row.TargetLedgerName ?? string.Empty).Trim();
            if (target.Length == 0)
                continue;

            var isMatchedLiveRule = row.InitialMatchKind != PartyLedgerMatchKind.Unmatched &&
                                    PartyLedgerMatcher.IsAutoApplicable(row.InitialMatchKind) &&
                                    row.TargetIsLiveTally;
            var needsRepair = _updateTallyLedgerMetadata && row.NeedsMetadataRepair;

            if (!row.IsRenamedOrMapped &&
                !row.IsChangedFromSourceText &&
                !needsRepair &&
                !isMatchedLiveRule)
            {
                continue;
            }

            list.Add(new PartyLedgerMappingDecision(
                SourceName: row.SourceName,
                SourceGstin: row.SourceGstin,
                TargetLedgerName: target,
                TargetTallyMasterId: row.TargetTallyMasterId,
                TargetMasterPersistentId: row.TargetMasterPersistentId,
                TargetIsLiveTally: row.TargetIsLiveTally,
                ConfirmedEvidence: row.ConfirmedEvidence,
                ApplyMetadataRepair: _updateTallyLedgerMetadata));
        }

        PartyDecisions = list;
        PartyConsolidationOptions = new PartyLedgerConsolidationOptions(
            _updateTallyLedgerMetadata,
            _archiveAndDeleteZeroEntryLedgers);
        return list;
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        var settings = new GstAccountLedgerMappingSettings(
            _splitLocalInterstate,
            _useCommonBusinessLedger,
            _useCommonTaxLedgers);

        var applyRules = new List<GstAccountLedgerMappingRule>();
        var saveRules = new List<GstAccountLedgerMappingRule>();

        foreach (var row in Rows)
        {
            var target = (row.TargetLedgerName ?? string.Empty).Trim();
            if (target.Length == 0) target = row.CanonicalAahDefault;
            var masterId = row.ResolveTargetMasterId();
            var source = row.ResolveTargetSource();

            var rule = new GstAccountLedgerMappingRule(
                _module,
                row.Role,
                row.RateKey,
                row.SupplyScope,
                row.Variant,
                target,
                masterId,
                source);
            applyRules.Add(rule);

            var isDefaultMode = !_splitLocalInterstate && !_useCommonBusinessLedger && !_useCommonTaxLedgers;
            var isCanonicalDefault = string.Equals(target, row.CanonicalAahDefault, StringComparison.OrdinalIgnoreCase);
            if (!isDefaultMode || !isCanonicalDefault)
                saveRules.Add(rule);
        }

        EffectiveApplyProfile = new GstAccountLedgerMappingProfile(_module, settings, applyRules);
        ResultProfile = new GstAccountLedgerMappingProfile(_module, settings, saveRules);
        BuildPartyDecisionsSnapshot();
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DialogResult = false;
        }
    }

    private static T? FindVisualChild<T>(DependencyObject? source) where T : DependencyObject
    {
        if (source is null) return null;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(source); i++)
        {
            var child = VisualTreeHelper.GetChild(source, i);
            if (child is T match) return match;
            var nested = FindVisualChild<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private void OnPropertyChanged([CallerMemberName] string propertyName = "") =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
