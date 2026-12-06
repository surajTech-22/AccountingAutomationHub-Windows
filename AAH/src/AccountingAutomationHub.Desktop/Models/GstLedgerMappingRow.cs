using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using AccountingAutomationHub.Desktop.Controls;
using AccountingAutomationHub.Domain.Common;
using AccountingAutomationHub.Domain.Masters;

namespace AccountingAutomationHub.Desktop.Models;

public sealed class GstLedgerOptionItem : ISuggestionTextItem
{
    public string Name { get; init; } = string.Empty;
    public string ParentGroup { get; init; } = string.Empty;
    public string TallyMasterId { get; init; } = string.Empty;
    public bool IsLiveTally { get; init; }
    public bool IsAahDefault { get; init; }
    public string SourceLabel { get; init; } = string.Empty;

    public string SourceBadge =>
        !string.IsNullOrWhiteSpace(SourceLabel)
            ? SourceLabel
            : IsLiveTally
                ? "Live Tally"
                : IsAahDefault
                    ? "AAH Default"
                    : "AAH Local";

    public string SuggestionValue => Name;

    public string SuggestionDisplay =>
        string.IsNullOrWhiteSpace(ParentGroup)
            ? $"{Name}  [{SourceBadge}]"
            : $"{Name}  [{SourceBadge} · {ParentGroup}]";

    // Prevent editable WPF ComboBox focus-loss from replacing Name with SuggestionDisplay.
    public override string ToString() => Name;

    public static GstLedgerOptionItem FromCandidate(GstLedgerCandidate candidate) =>
        new()
        {
            Name = candidate.Name,
            ParentGroup = candidate.ParentGroup,
            TallyMasterId = candidate.TallyMasterId,
            IsLiveTally = candidate.IsLiveTally,
            IsAahDefault = candidate.IsAahDefault,
            SourceLabel = candidate.SourceLabel
        };
}

public sealed class GstLedgerMappingRow : INotifyPropertyChanged
{
    private readonly IReadOnlyList<MasterRecord> _masters;
    private readonly string? _linkedTallyCompany;
    private readonly bool _hasAnyTallyLedgerInRole;
    private string _targetLedgerName = string.Empty;
    private bool _targetIsLiveTally;

    public GstLedgerMappingRow(
        string module,
        string role,
        string rateKey,
        string supplyScope,
        string variant,
        string slotTitle,
        string slotSubtitle,
        int rowCount,
        string currentLedgerSummary,
        bool currentIsLiveTally,
        bool currentIsMixed,
        string canonicalAahDefault,
        string initialTargetLedgerName,
        GstLedgerCandidate? suggestedLiveTally,
        IReadOnlyList<MasterRecord> masters,
        string? linkedTallyCompany = null)
    {
        Module = module;
        Role = role;
        RateKey = rateKey;
        SupplyScope = supplyScope;
        Variant = variant;
        SlotTitle = slotTitle;
        SlotSubtitle = slotSubtitle;
        RowCount = rowCount;
        CurrentLedgerSummary = currentLedgerSummary;
        CurrentIsLiveTally = currentIsLiveTally;
        CurrentIsMixed = currentIsMixed;
        CanonicalAahDefault = canonicalAahDefault;
        SuggestedLiveTallyName = suggestedLiveTally?.Name ?? string.Empty;
        SuggestedLiveTallyMasterId = suggestedLiveTally?.TallyMasterId ?? string.Empty;
        _masters = masters;
        _linkedTallyCompany = string.IsNullOrWhiteSpace(linkedTallyCompany) ? null : linkedTallyCompany.Trim();
        _hasAnyTallyLedgerInRole = GstAccountLedgerCatalog
            .GetViceVersaCandidates(Module, Role, RateKey, SupplyScope, Variant, string.Empty, _masters, _linkedTallyCompany)
            .Any(c => c.IsLiveTally);

        TargetLedgerName = initialTargetLedgerName;
        var initialTargetIsTally = GstAccountLedgerCatalog.IsLiveTallyLedger(initialTargetLedgerName, _masters, _linkedTallyCompany);
        RebuildViceVersaOptions(preferTallyFirstWhenAah: !initialTargetIsTally);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Module { get; }
    public string Role { get; }
    public string RateKey { get; }
    public string SupplyScope { get; }
    public string Variant { get; }
    public string SlotTitle { get; }
    public string SlotSubtitle { get; }
    public int RowCount { get; }
    public string RowCountText => RowCount == 1 ? "1 row" : $"{RowCount:N0} rows";

    public string CurrentLedgerSummary { get; }
    public bool CurrentIsLiveTally { get; }
    public bool CurrentIsMixed { get; }
    public string CurrentSourceBadge =>
        CurrentIsMixed
            ? "Mixed"
            : CurrentIsLiveTally
                ? ResolveTallyBadge(CurrentLedgerSummary)
                : string.IsNullOrWhiteSpace(CurrentLedgerSummary) || CurrentLedgerSummary == "—"
                    ? "Default"
                    : "AAH";

    public string CanonicalAahDefault { get; }
    public string SuggestedLiveTallyName { get; }
    public string SuggestedLiveTallyMasterId { get; }

    public ObservableCollection<GstLedgerOptionItem> TargetOptions { get; } = [];

    public string DraftKey => $"{Role}|{RateKey}|{SupplyScope}|{Variant}";

    public string TargetLedgerName
    {
        get => _targetLedgerName;
        set
        {
            var next = value ?? string.Empty;
            if (!SetField(ref _targetLedgerName, next)) return;
            UpdateTargetMetadata();
        }
    }

    public bool TargetIsLiveTally
    {
        get => _targetIsLiveTally;
        private set
        {
            if (!SetField(ref _targetIsLiveTally, value)) return;
            OnPropertyChanged(nameof(TargetSourceBadge));
            OnPropertyChanged(nameof(QuickFlipLabel));
            OnPropertyChanged(nameof(QuickFlipToolTip));
            OnPropertyChanged(nameof(CanQuickFlip));
        }
    }

    public string TargetSourceBadge =>
        string.IsNullOrWhiteSpace(_targetLedgerName)
            ? "Default"
            : TargetIsLiveTally
                ? ResolveTallyBadge(_targetLedgerName)
                : string.Equals(_targetLedgerName.Trim(), CanonicalAahDefault, StringComparison.OrdinalIgnoreCase)
                    ? "AAH Default"
                    : "AAH / Custom";

    private string ResolveTallyBadge(string? ledgerName)
    {
        var label = GstAccountLedgerCatalog.ResolveTallySourceLabel(ledgerName, _masters, _linkedTallyCompany);
        return string.IsNullOrWhiteSpace(label) ? "Tally" : label;
    }

    public bool HasAnyLiveTallyOption => _hasAnyTallyLedgerInRole;

    public string QuickFlipLabel => TargetIsLiveTally ? "→ AAH" : "→ Tally";

    public bool CanQuickFlip =>
        TargetIsLiveTally
            ? !string.IsNullOrWhiteSpace(CanonicalAahDefault)
            : HasAnyLiveTallyOption;

    public string QuickFlipToolTip
    {
        get
        {
            if (TargetIsLiveTally)
                return $"Currently on Tally. Click to switch back to AAH default '{CanonicalAahDefault}'.";
            if (!string.IsNullOrWhiteSpace(SuggestedLiveTallyName))
                return $"Currently on AAH. Click to switch to Tally ledger '{SuggestedLiveTallyName}'.";
            if (HasAnyLiveTallyOption)
                return "Currently on AAH. Click to view & pick an existing Tally ledger.";
            return "No synced Live Tally ledger found in this group yet. Sync masters from Tally or choose/type a ledger.";
        }
    }

    public string ResolveTargetMasterId() => GstAccountLedgerCatalog.ResolveMasterId(TargetLedgerName, _masters, _linkedTallyCompany);

    public string ResolveTargetSource() =>
        TargetIsLiveTally
            ? ResolveTallyBadge(TargetLedgerName)
            : string.Equals(TargetLedgerName.Trim(), CanonicalAahDefault, StringComparison.OrdinalIgnoreCase)
                ? "AAH Default"
                : "AAH Local";

    /// <summary>
    /// Flips between Tally and AAH. Returns true if the caller should open the dropdown
    /// (because multiple Live Tally ledgers exist with no single unambiguous auto-match).
    /// </summary>
    public bool TryQuickFlip(out bool shouldOpenDropDown)
    {
        shouldOpenDropDown = false;
        if (TargetIsLiveTally)
        {
            TargetLedgerName = CanonicalAahDefault;
            RebuildViceVersaOptions(preferTallyFirstWhenAah: true);
            return true;
        }

        if (!string.IsNullOrWhiteSpace(SuggestedLiveTallyName))
        {
            TargetLedgerName = SuggestedLiveTallyName;
            RebuildViceVersaOptions(preferTallyFirstWhenAah: false);
            return true;
        }

        var liveTally = GstAccountLedgerCatalog
            .GetViceVersaCandidates(Module, Role, RateKey, SupplyScope, Variant, string.Empty, _masters, _linkedTallyCompany)
            .Where(o => o.IsLiveTally)
            .ToArray();
        if (liveTally.Length == 1)
        {
            TargetLedgerName = liveTally[0].Name;
            RebuildViceVersaOptions(preferTallyFirstWhenAah: false);
            return true;
        }

        if (liveTally.Length > 1)
        {
            RebuildViceVersaOptions(preferTallyFirstWhenAah: true);
            shouldOpenDropDown = true;
            return false;
        }

        return false;
    }

    public void RebuildViceVersaOptions(bool preferTallyFirstWhenAah)
    {
        IReadOnlyList<GstLedgerCandidate> candidates;
        if (preferTallyFirstWhenAah)
        {
            candidates = GstAccountLedgerCatalog.GetViceVersaCandidates(
                Module, Role, RateKey, SupplyScope, Variant, string.Empty, _masters, _linkedTallyCompany);
        }
        else
        {
            var tallyProbe = !string.IsNullOrWhiteSpace(TargetLedgerName) &&
                             GstAccountLedgerCatalog.IsLiveTallyLedger(TargetLedgerName, _masters, _linkedTallyCompany)
                ? TargetLedgerName
                : GstAccountLedgerCatalog.ResolveEffectiveTallyMasters(_masters, _linkedTallyCompany).FirstOrDefault()?.Name ?? string.Empty;
            candidates = GstAccountLedgerCatalog.GetViceVersaCandidates(
                Module, Role, RateKey, SupplyScope, Variant, tallyProbe, _masters, _linkedTallyCompany);
        }

        TargetOptions.Clear();
        foreach (var candidate in candidates)
            TargetOptions.Add(GstLedgerOptionItem.FromCandidate(candidate));

        OnPropertyChanged(nameof(HasAnyLiveTallyOption));
        OnPropertyChanged(nameof(CanQuickFlip));
        OnPropertyChanged(nameof(QuickFlipToolTip));
    }

    private void UpdateTargetMetadata()
    {
        TargetIsLiveTally = GstAccountLedgerCatalog.IsLiveTallyLedger(_targetLedgerName, _masters, _linkedTallyCompany);
        OnPropertyChanged(nameof(TargetSourceBadge));
        OnPropertyChanged(nameof(QuickFlipLabel));
        OnPropertyChanged(nameof(QuickFlipToolTip));
        OnPropertyChanged(nameof(CanQuickFlip));
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string propertyName = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string propertyName = "") =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
