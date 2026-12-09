using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using AccountingAutomationHub.Domain.Common;
using AccountingAutomationHub.Domain.Masters;

namespace AccountingAutomationHub.Desktop.Models;

public sealed class PartyLedgerMappingRow : INotifyPropertyChanged
{
    private readonly IReadOnlyList<PartyLedgerCandidate> _allCandidates;
    private readonly IReadOnlyDictionary<long, MasterRecord> _mastersById;
    private readonly PartyLedgerMatchResult _initialMatch;

    private string _targetLedgerName = string.Empty;
    private long _targetMasterPersistentId;
    private string _targetTallyMasterId = string.Empty;
    private bool _targetIsLiveTally;
    private string _targetSourceBadge = "Custom";
    private PartyLedgerMatchKind _effectiveMatchKind;
    private string _matchStatusText = "Unmatched";
    private string _matchStatusTone = "Muted";
    private string _metadataRepairSummary = "No confirmed info";
    private bool _needsMetadataRepair;

    public PartyLedgerMappingRow(
        string sourceName,
        string sourceGstin,
        int voucherCount,
        string sourceOriginSummary,
        PartyConfirmedMetadata? confirmedEvidence,
        IReadOnlyList<PartyLedgerCandidate> allCandidates,
        IReadOnlyDictionary<long, MasterRecord> mastersById,
        PartyLedgerMatchResult initialMatch)
    {
        SourceName = AccountingText.CleanWhitespace(sourceName);
        SourceGstin = PartyLedgerMatcher.NormalizeGstin(sourceGstin);
        if (!PartyLedgerMatcher.IsValidGstin(SourceGstin))
            SourceGstin = string.Empty;
        VoucherCount = Math.Max(0, voucherCount);
        SourceOriginSummary = string.IsNullOrWhiteSpace(sourceOriginSummary) ? "AAH Party" : sourceOriginSummary.Trim();
        ConfirmedEvidence = confirmedEvidence;
        _allCandidates = allCandidates ?? [];
        _mastersById = mastersById ?? new Dictionary<long, MasterRecord>();
        _initialMatch = initialMatch;

        SuggestedTargetName = initialMatch.Kind != PartyLedgerMatchKind.Unmatched
            ? (initialMatch.TargetLedgerName ?? string.Empty).Trim()
            : string.Empty;
        AutoMatchTargetName = PartyLedgerMatcher.IsAutoApplicable(initialMatch.Kind)
            ? SuggestedTargetName
            : string.Empty;

        BuildTargetOptions();

        // Pre-fill automatic non-fuzzy matches + exact saved rules; leave fuzzy suggestions for review.
        _targetLedgerName = PartyLedgerMatcher.IsAutoApplicable(initialMatch.Kind) &&
                            !string.IsNullOrWhiteSpace(initialMatch.TargetLedgerName)
            ? initialMatch.TargetLedgerName.Trim()
            : SourceName;

        RefreshTargetState();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string SourceName { get; }
    public string SourceGstin { get; }
    public int VoucherCount { get; }
    public string SourceOriginSummary { get; }
    public PartyConfirmedMetadata? ConfirmedEvidence { get; }
    public string SuggestedTargetName { get; }
    public string AutoMatchTargetName { get; }
    public double InitialScore => _initialMatch.Score;
    public PartyLedgerMatchKind InitialMatchKind => _initialMatch.Kind;

    public string SourceDisplayName => SourceName.Length > 0 ? SourceName : SourceGstin;
    public string SourceGstinDisplay => SourceGstin.Length > 0 ? SourceGstin : "No GSTIN";
    public string VoucherCountText => VoucherCount > 0 ? $"{VoucherCount:N0}" : "Master only";
    public bool HasFuzzySuggestion => _initialMatch.Kind == PartyLedgerMatchKind.FuzzySuggestion && SuggestedTargetName.Length > 0;

    public ObservableCollection<GstLedgerOptionItem> TargetOptions { get; } = [];

    public string TargetLedgerName
    {
        get => _targetLedgerName;
        set
        {
            var next = (value ?? string.Empty).Trim();
            if (string.Equals(_targetLedgerName, next, StringComparison.Ordinal))
                return;
            _targetLedgerName = next;
            OnPropertyChanged();
            RefreshTargetState();
        }
    }

    public long TargetMasterPersistentId
    {
        get => _targetMasterPersistentId;
        private set
        {
            if (_targetMasterPersistentId == value) return;
            _targetMasterPersistentId = value;
            OnPropertyChanged();
        }
    }

    public string TargetTallyMasterId
    {
        get => _targetTallyMasterId;
        private set
        {
            if (string.Equals(_targetTallyMasterId, value, StringComparison.Ordinal)) return;
            _targetTallyMasterId = value;
            OnPropertyChanged();
        }
    }

    public bool TargetIsLiveTally
    {
        get => _targetIsLiveTally;
        private set
        {
            if (_targetIsLiveTally == value) return;
            _targetIsLiveTally = value;
            OnPropertyChanged();
        }
    }

    public string TargetSourceBadge
    {
        get => _targetSourceBadge;
        private set
        {
            if (string.Equals(_targetSourceBadge, value, StringComparison.Ordinal)) return;
            _targetSourceBadge = value;
            OnPropertyChanged();
        }
    }

    public PartyLedgerMatchKind EffectiveMatchKind
    {
        get => _effectiveMatchKind;
        private set
        {
            if (_effectiveMatchKind == value) return;
            _effectiveMatchKind = value;
            OnPropertyChanged();
        }
    }

    public string MatchStatusText
    {
        get => _matchStatusText;
        private set
        {
            if (string.Equals(_matchStatusText, value, StringComparison.Ordinal)) return;
            _matchStatusText = value;
            OnPropertyChanged();
        }
    }

    public string MatchStatusTone
    {
        get => _matchStatusTone;
        private set
        {
            if (string.Equals(_matchStatusTone, value, StringComparison.Ordinal)) return;
            _matchStatusTone = value;
            OnPropertyChanged();
        }
    }

    public string MetadataRepairSummary
    {
        get => _metadataRepairSummary;
        private set
        {
            if (string.Equals(_metadataRepairSummary, value, StringComparison.Ordinal)) return;
            _metadataRepairSummary = value;
            OnPropertyChanged();
        }
    }

    public bool NeedsMetadataRepair
    {
        get => _needsMetadataRepair;
        private set
        {
            if (_needsMetadataRepair == value) return;
            _needsMetadataRepair = value;
            OnPropertyChanged();
        }
    }

    public bool IsRenamedOrMapped =>
        TargetLedgerName.Length > 0 &&
        !TallyMasterIdentity.Key(SourceName).Equals(TallyMasterIdentity.Key(TargetLedgerName), StringComparison.OrdinalIgnoreCase);

    public bool IsChangedFromSourceText =>
        TargetLedgerName.Length > 0 &&
        !string.Equals(SourceName, TargetLedgerName, StringComparison.Ordinal);

    public void ApplySuggestion()
    {
        if (!string.IsNullOrWhiteSpace(SuggestedTargetName))
        {
            TargetLedgerName = SuggestedTargetName;
        }
    }

    public void ApplyAutoMatch()
    {
        if (!string.IsNullOrWhiteSpace(AutoMatchTargetName))
        {
            TargetLedgerName = AutoMatchTargetName;
        }
    }

    public void ResetToSource() => TargetLedgerName = SourceName;

    public void RefreshTargetState()
    {
        var currentTarget = (_targetLedgerName ?? string.Empty).Trim();
        var targetKey = TallyMasterIdentity.Key(currentTarget);

        var matchedCandidate = targetKey.Length == 0
            ? null
            : _allCandidates
                .Where(c => TallyMasterIdentity.Key(c.Name).Equals(targetKey, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(c => c.IsLiveTally)
                .ThenBy(c => c.PersistentId)
                .FirstOrDefault();

        if (matchedCandidate is not null)
        {
            TargetMasterPersistentId = matchedCandidate.PersistentId;
            TargetTallyMasterId = matchedCandidate.TallyMasterId;
            TargetIsLiveTally = matchedCandidate.IsLiveTally;
            TargetSourceBadge = matchedCandidate.IsLiveTally ? "Live Tally" : "AAH Local";
        }
        else
        {
            TargetMasterPersistentId = 0;
            TargetTallyMasterId = string.Empty;
            TargetIsLiveTally = false;
            TargetSourceBadge = currentTarget.Length == 0 ? "Unset" : "New / Custom";
        }

        // Determine display match status & tone.
        if (currentTarget.Length > 0 &&
            !string.IsNullOrWhiteSpace(_initialMatch.TargetLedgerName) &&
            TallyMasterIdentity.Key(currentTarget).Equals(
                TallyMasterIdentity.Key(_initialMatch.TargetLedgerName),
                StringComparison.OrdinalIgnoreCase) &&
            _initialMatch.Kind != PartyLedgerMatchKind.Unmatched)
        {
            EffectiveMatchKind = _initialMatch.Kind;
            (MatchStatusText, MatchStatusTone) = _initialMatch.Kind switch
            {
                PartyLedgerMatchKind.SavedRule => ("Saved Rule", "Success"),
                PartyLedgerMatchKind.ExactTallyName => ("Exact Name", "Success"),
                PartyLedgerMatchKind.ExactGstin => ("GSTIN Match", "Success"),
                PartyLedgerMatchKind.NormalizedBusinessName => ("Name Match", "Success"),
                PartyLedgerMatchKind.FuzzySuggestion => ($"Suggestion ({(int)Math.Round(_initialMatch.Score * 100)}%)", "Warning"),
                _ => ("Matched", "Info")
            };
        }
        else if (matchedCandidate is not null && IsRenamedOrMapped)
        {
            EffectiveMatchKind = PartyLedgerMatchKind.SavedRule;
            MatchStatusText = matchedCandidate.IsLiveTally ? "Manual -> Tally" : "Manual -> AAH";
            MatchStatusTone = "Info";
        }
        else if (_initialMatch.Kind == PartyLedgerMatchKind.FuzzySuggestion && SuggestedTargetName.Length > 0)
        {
            EffectiveMatchKind = PartyLedgerMatchKind.FuzzySuggestion;
            MatchStatusText = $"Suggest: {SuggestedTargetName}";
            MatchStatusTone = "Warning";
        }
        else if (matchedCandidate is not null)
        {
            EffectiveMatchKind = PartyLedgerMatchKind.ExactTallyName;
            MatchStatusText = matchedCandidate.IsLiveTally ? "Exact Name" : "Local Only";
            MatchStatusTone = matchedCandidate.IsLiveTally ? "Success" : "Muted";
        }
        else
        {
            EffectiveMatchKind = PartyLedgerMatchKind.Unmatched;
            MatchStatusText = "Unmatched";
            MatchStatusTone = "Muted";
        }

        // Compute Tally / AAH metadata repair plan for the selected target master.
        if (ConfirmedEvidence is null)
        {
            MetadataRepairSummary = "No confirmed info";
            NeedsMetadataRepair = false;
            return;
        }

        if (matchedCandidate is not null && _mastersById.TryGetValue(matchedCandidate.PersistentId, out var masterRecord))
        {
            var plan = PartyMetadataMerger.BuildPlan(masterRecord, ConfirmedEvidence);
            if (plan.NeedsUpdate)
            {
                MetadataRepairSummary = plan.Summary;
                NeedsMetadataRepair = true;
            }
            else
            {
                MetadataRepairSummary = "Already complete";
                NeedsMetadataRepair = false;
            }
        }
        else
        {
            MetadataRepairSummary = "Create with confirmed info";
            NeedsMetadataRepair = false;
        }
    }

    private void BuildTargetOptions()
    {
        TargetOptions.Clear();

        var ordered = _allCandidates
            .OrderByDescending(c =>
                !string.IsNullOrWhiteSpace(SuggestedTargetName) &&
                TallyMasterIdentity.Key(c.Name).Equals(TallyMasterIdentity.Key(SuggestedTargetName), StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(c => c.IsLiveTally)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        foreach (var c in ordered)
        {
            TargetOptions.Add(new GstLedgerOptionItem
            {
                Name = c.Name,
                ParentGroup = string.IsNullOrWhiteSpace(c.Gstin)
                    ? c.ParentGroup
                    : $"{c.ParentGroup} · {c.Gstin}",
                TallyMasterId = c.TallyMasterId,
                IsLiveTally = c.IsLiveTally,
                IsAahDefault = !c.IsLiveTally,
                SourceLabel = c.SourceBadge
            });
        }
    }

    private void OnPropertyChanged([CallerMemberName] string propertyName = "") =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
