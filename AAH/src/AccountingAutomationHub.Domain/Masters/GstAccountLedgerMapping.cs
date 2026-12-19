using System.Globalization;
using System.Text.RegularExpressions;
using AccountingAutomationHub.Domain.Common;
using AccountingAutomationHub.Domain.Purchases;

namespace AccountingAutomationHub.Domain.Masters;

public static class GstAccountLedgerModules
{
    public const string Purchase = "Purchase";
    public const string Sales = "Sales";
}

public static class GstAccountLedgerRoles
{
    public const string Purchase = "Purchase";
    public const string Sales = "Sales";
    public const string Igst = "IGST";
    public const string Cgst = "CGST";
    public const string Sgst = "SGST";
}

public static class GstAccountLedgerScopes
{
    public const string Any = "Any";
    public const string Local = "Local";
    public const string Interstate = "Interstate";
}

public static class GstLedgerVariants
{
    public const string Normal = "Normal";
    public const string NotShownIn2B = "NotShownIn2B";
    public const string Rcm = "RCM";
}

public static class GstAccountLedgerRateKeys
{
    public const string All = "ALL";

    public static string Format(decimal rate) =>
        Math.Abs(rate) < 0.0001m ? "0" : PurchaseTreatmentPolicy.FormatRate(rate);
}

public sealed record GstAccountLedgerMappingSettings(
    bool SplitLocalInterstate = false,
    bool UseCommonBusinessLedger = false,
    bool UseCommonTaxLedgers = false);

public sealed record GstAccountLedgerMappingRule(
    string Module,
    string Role,
    string RateKey,
    string SupplyScope,
    string Variant,
    string TargetLedgerName,
    string TargetTallyMasterId = "",
    string TargetSource = "");

public sealed record GstLedgerCandidate(
    string Name,
    string ParentGroup,
    string TallyMasterId,
    bool IsLiveTally,
    bool IsAahDefault,
    string SourceLabel = "")
{
    public string SourceBadge =>
        !string.IsNullOrWhiteSpace(SourceLabel)
            ? SourceLabel
            : IsLiveTally
                ? "Live Tally"
                : IsAahDefault
                    ? "AAH Default"
                    : "AAH Local";
}

public sealed class GstAccountLedgerMappingProfile
{
    public GstAccountLedgerMappingProfile(
        string module,
        GstAccountLedgerMappingSettings? settings,
        IReadOnlyList<GstAccountLedgerMappingRule>? rules)
    {
        Module = string.IsNullOrWhiteSpace(module) ? GstAccountLedgerModules.Purchase : module.Trim();
        Settings = settings ?? new GstAccountLedgerMappingSettings();
        Rules = rules?
            .Where(rule => !string.IsNullOrWhiteSpace(rule.TargetLedgerName))
            .ToArray() ?? [];
    }

    public string Module { get; }
    public GstAccountLedgerMappingSettings Settings { get; }
    public IReadOnlyList<GstAccountLedgerMappingRule> Rules { get; }
    public bool HasRules => Rules.Count > 0;

    public static GstAccountLedgerMappingProfile Empty(string module) =>
        new(module, new GstAccountLedgerMappingSettings(), []);

    public string? ResolvePurchaseBusinessLedger(
        decimal rate,
        decimal igst,
        string variant = GstLedgerVariants.Normal,
        bool? isInterstate = null)
    {
        var interstate = isInterstate ?? Math.Abs(igst) > 0.005m;
        var supplyScope = Settings.SplitLocalInterstate
            ? (interstate ? GstAccountLedgerScopes.Interstate : GstAccountLedgerScopes.Local)
            : GstAccountLedgerScopes.Any;
        var resolved = ResolveRule(
            GstAccountLedgerRoles.Purchase,
            GstAccountLedgerRateKeys.Format(rate),
            supplyScope,
            variant,
            Settings.UseCommonBusinessLedger);
        if (resolved is null && !variant.Equals(GstLedgerVariants.Normal, StringComparison.OrdinalIgnoreCase))
        {
            resolved = ResolveRule(
                GstAccountLedgerRoles.Purchase,
                GstAccountLedgerRateKeys.Format(rate),
                supplyScope,
                GstLedgerVariants.Normal,
                Settings.UseCommonBusinessLedger);
        }
        return resolved;
    }

    public string? ResolvePurchaseTaxLedger(
        string taxType,
        decimal invoiceRate,
        string variant = GstLedgerVariants.Normal)
    {
        var role = NormalizeTaxRole(taxType);
        if (role.Length == 0) return null;
        var componentRate = role == GstAccountLedgerRoles.Igst ? invoiceRate : invoiceRate / 2m;
        return ResolveRule(
            role,
            GstAccountLedgerRateKeys.Format(componentRate),
            GstAccountLedgerScopes.Any,
            variant,
            Settings.UseCommonTaxLedgers);
    }

    public string? ResolveSalesBusinessLedger(
        decimal rate,
        decimal igst,
        bool? isInterstate = null)
    {
        var interstate = isInterstate ?? Math.Abs(igst) > 0.005m;
        var supplyScope = Settings.SplitLocalInterstate
            ? (interstate ? GstAccountLedgerScopes.Interstate : GstAccountLedgerScopes.Local)
            : GstAccountLedgerScopes.Any;
        return ResolveRule(
            GstAccountLedgerRoles.Sales,
            GstAccountLedgerRateKeys.Format(rate),
            supplyScope,
            GstLedgerVariants.Normal,
            Settings.UseCommonBusinessLedger);
    }

    public string? ResolveSalesTaxLedger(string taxType, decimal invoiceRate)
    {
        var role = NormalizeTaxRole(taxType);
        if (role.Length == 0) return null;
        var componentRate = role == GstAccountLedgerRoles.Igst ? invoiceRate : invoiceRate / 2m;
        return ResolveRule(
            role,
            GstAccountLedgerRateKeys.Format(componentRate),
            GstAccountLedgerScopes.Any,
            GstLedgerVariants.Normal,
            Settings.UseCommonTaxLedgers);
    }

    public string? FindExactRuleTarget(
        string role,
        string rateKey,
        string supplyScope,
        string variant)
    {
        var rule = Rules.FirstOrDefault(r =>
            r.Role.Equals(role, StringComparison.OrdinalIgnoreCase) &&
            r.RateKey.Equals(rateKey, StringComparison.OrdinalIgnoreCase) &&
            r.SupplyScope.Equals(supplyScope, StringComparison.OrdinalIgnoreCase) &&
            r.Variant.Equals(variant, StringComparison.OrdinalIgnoreCase));
        return rule is null || string.IsNullOrWhiteSpace(rule.TargetLedgerName)
            ? null
            : rule.TargetLedgerName.Trim();
    }

    private string? ResolveRule(
        string role,
        string rateKey,
        string supplyScope,
        string variant,
        bool preferAllRate)
    {
        if (Rules.Count == 0) return null;

        var rateOrder = preferAllRate
            ? new[] { GstAccountLedgerRateKeys.All, rateKey }.Distinct(StringComparer.OrdinalIgnoreCase)
            : new[] { rateKey, GstAccountLedgerRateKeys.All }.Distinct(StringComparer.OrdinalIgnoreCase);

        var scopeOrder = supplyScope.Equals(GstAccountLedgerScopes.Any, StringComparison.OrdinalIgnoreCase)
            ? new[] { GstAccountLedgerScopes.Any }
            : new[] { supplyScope, GstAccountLedgerScopes.Any };

        foreach (var rk in rateOrder)
        {
            foreach (var sc in scopeOrder)
            {
                var match = Rules.FirstOrDefault(r =>
                    r.Role.Equals(role, StringComparison.OrdinalIgnoreCase) &&
                    r.RateKey.Equals(rk, StringComparison.OrdinalIgnoreCase) &&
                    r.SupplyScope.Equals(sc, StringComparison.OrdinalIgnoreCase) &&
                    r.Variant.Equals(variant, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(r.TargetLedgerName));
                if (match is not null)
                    return match.TargetLedgerName.Trim();
            }
        }

        // For split Local/Interstate business ledgers when user disabled split or saved under Any scope on 0%
        if (!preferAllRate && !supplyScope.Equals(GstAccountLedgerScopes.Any, StringComparison.OrdinalIgnoreCase))
        {
            var fallback = FindExactRuleTarget(role, rateKey, GstAccountLedgerScopes.Any, variant);
            if (!string.IsNullOrWhiteSpace(fallback)) return fallback;
        }

        return null;
    }

    private static string NormalizeTaxRole(string? taxType) =>
        (taxType ?? string.Empty).Trim().ToUpperInvariant() switch
        {
            "IGST" => GstAccountLedgerRoles.Igst,
            "CGST" => GstAccountLedgerRoles.Cgst,
            "SGST" => GstAccountLedgerRoles.Sgst,
            _ => string.Empty
        };

    public static string DefaultAahLedgerName(
        string module,
        string role,
        string rateKey,
        string supplyScope = GstAccountLedgerScopes.Any,
        string variant = GstLedgerVariants.Normal)
    {
        if (role.Equals(GstAccountLedgerRoles.Purchase, StringComparison.OrdinalIgnoreCase))
        {
            if (rateKey.Equals("0", StringComparison.OrdinalIgnoreCase))
                return "Exempted Purchase";
            if (rateKey.Equals(GstAccountLedgerRateKeys.All, StringComparison.OrdinalIgnoreCase))
            {
                return supplyScope.Equals(GstAccountLedgerScopes.Local, StringComparison.OrdinalIgnoreCase)
                    ? "Local Purchase"
                    : supplyScope.Equals(GstAccountLedgerScopes.Interstate, StringComparison.OrdinalIgnoreCase)
                        ? "Interstate Purchase"
                        : "Purchase";
            }
            return $"Purchase @ {rateKey}%";
        }

        if (role.Equals(GstAccountLedgerRoles.Sales, StringComparison.OrdinalIgnoreCase))
        {
            if (rateKey.Equals("0", StringComparison.OrdinalIgnoreCase))
                return "Exempted Sales";
            if (rateKey.Equals(GstAccountLedgerRateKeys.All, StringComparison.OrdinalIgnoreCase))
            {
                return supplyScope.Equals(GstAccountLedgerScopes.Local, StringComparison.OrdinalIgnoreCase)
                    ? "Local Sales"
                    : supplyScope.Equals(GstAccountLedgerScopes.Interstate, StringComparison.OrdinalIgnoreCase)
                        ? "Interstate Sales"
                        : "Sales";
            }
            return $"Sales @ {rateKey}%";
        }

        var taxHead = NormalizeTaxRole(role);
        if (taxHead.Length == 0) return string.Empty;

        if (module.Equals(GstAccountLedgerModules.Sales, StringComparison.OrdinalIgnoreCase))
        {
            return rateKey.Equals(GstAccountLedgerRateKeys.All, StringComparison.OrdinalIgnoreCase)
                ? $"Output {taxHead}"
                : $"Output {taxHead} @ {rateKey}%";
        }

        var suffix = variant switch
        {
            GstLedgerVariants.NotShownIn2B => " - Not shown in 2B",
            GstLedgerVariants.Rcm => " RCM",
            _ => string.Empty
        };
        return rateKey.Equals(GstAccountLedgerRateKeys.All, StringComparison.OrdinalIgnoreCase)
            ? $"Input {taxHead}{suffix}"
            : $"Input {taxHead} @ {rateKey}%{suffix}";
    }
}

public static class GstAccountLedgerCatalog
{
    private static readonly Regex RateTokenRegex = new(
        @"(?<![0-9.])(40|28|20|18|14|12|9|6|5|3|2\.5|1\.5|0\.25|0\.1|0\.05|1|0)(?![0-9])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static bool IsTallyMaster(MasterRecord master)
    {
        if (master.IsArchived || !master.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(master.TallyMasterId))
            return true;
        var source = (master.Source ?? string.Empty).Trim();
        return source.Contains("Tally", StringComparison.OrdinalIgnoreCase) ||
               source.Equals("Previous FY carry-forward", StringComparison.OrdinalIgnoreCase) ||
               source.Equals("Local / Unbound", StringComparison.OrdinalIgnoreCase);
    }

    public static bool HasBoundLiveTallyLedgers(
        IReadOnlyList<MasterRecord> masters,
        string? linkedTallyCompany = null)
    {
        if (masters.Count == 0) return false;
        var bound = masters.Where(m =>
            !m.IsArchived &&
            m.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(m.TallyMasterId));
        if (string.IsNullOrWhiteSpace(linkedTallyCompany))
            return bound.Any();
        var trimmedCompany = linkedTallyCompany.Trim();
        return bound.Any(m => m.Company.Trim().Equals(trimmedCompany, StringComparison.OrdinalIgnoreCase)) || bound.Any();
    }

    public static IReadOnlyList<MasterRecord> ResolveEffectiveTallyMasters(
        IReadOnlyList<MasterRecord> masters,
        string? linkedTallyCompany = null)
    {
        if (masters.Count == 0) return [];
        var bound = masters
            .Where(m => !m.IsArchived &&
                        m.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(m.TallyMasterId))
            .ToArray();
        if (bound.Length > 0)
        {
            if (!string.IsNullOrWhiteSpace(linkedTallyCompany))
            {
                var trimmedCompany = linkedTallyCompany.Trim();
                var linkedMatches = bound
                    .Where(m => m.Company.Trim().Equals(trimmedCompany, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (linkedMatches.Length > 0)
                    return linkedMatches;
            }
            return bound;
        }

        return masters.Where(IsTallyMaster).ToArray();
    }

    public static string ResolveTallySourceLabel(MasterRecord master)
    {
        if (!IsTallyMaster(master)) return string.Empty;
        if (!string.IsNullOrWhiteSpace(master.TallyMasterId)) return "Live Tally";
        var source = (master.Source ?? string.Empty).Trim();
        if (source.Equals("Previous FY carry-forward", StringComparison.OrdinalIgnoreCase)) return "Prev FY Tally";
        if (source.Equals("Local / Unbound", StringComparison.OrdinalIgnoreCase)) return "Tally Book";
        return "Tally";
    }

    public static string ResolveTallySourceLabel(
        string? ledgerName,
        IReadOnlyList<MasterRecord> masters,
        string? linkedTallyCompany = null)
    {
        var trimmed = (ledgerName ?? string.Empty).Trim();
        if (trimmed.Length == 0 || masters.Count == 0) return string.Empty;
        var matches = ResolveEffectiveTallyMasters(masters, linkedTallyCompany)
            .Where(m => m.Name.Trim().Equals(trimmed, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(m => !string.IsNullOrWhiteSpace(m.TallyMasterId))
            .ToArray();
        return matches.Length > 0 ? ResolveTallySourceLabel(matches[0]) : string.Empty;
    }

    public static bool IsLiveTallyLedger(
        string? ledgerName,
        IReadOnlyList<MasterRecord> masters,
        string? linkedTallyCompany = null)
    {
        var trimmed = (ledgerName ?? string.Empty).Trim();
        if (trimmed.Length == 0 || masters.Count == 0) return false;
        return ResolveEffectiveTallyMasters(masters, linkedTallyCompany)
            .Any(m => m.Name.Trim().Equals(trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public static string ResolveMasterId(
        string? ledgerName,
        IReadOnlyList<MasterRecord> masters,
        string? linkedTallyCompany = null)
    {
        var trimmed = (ledgerName ?? string.Empty).Trim();
        if (trimmed.Length == 0 || masters.Count == 0) return string.Empty;
        return ResolveEffectiveTallyMasters(masters, linkedTallyCompany)
            .FirstOrDefault(m =>
                m.Name.Trim().Equals(trimmed, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(m.TallyMasterId))
            ?.TallyMasterId.Trim() ?? string.Empty;
    }

    public static IReadOnlyList<GstLedgerCandidate> GetOptionsForGrid(
        string module,
        string role,
        IReadOnlyList<MasterRecord> masters,
        IReadOnlyList<string>? aahObservedNames = null,
        string? linkedTallyCompany = null)
    {
        var (tallyLedgers, aahLedgers) = CollectAllowedLedgersSplit(
            module, role, GstAccountLedgerRateKeys.All, GstAccountLedgerScopes.Any, GstLedgerVariants.Normal,
            masters, aahObservedNames, linkedTallyCompany,
            includeIndirectExpenses: role.Equals(GstAccountLedgerRoles.Purchase, StringComparison.OrdinalIgnoreCase));

        var observedSet = aahObservedNames is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : aahObservedNames.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);

        bool MatchesGridRole(GstLedgerCandidate candidate) =>
            IsTaxRole(role)
                ? MatchesTaxRole(module, role, GstLedgerVariants.Normal, candidate.Name, strictVariant: false, allowAllVariants: true) ||
                  observedSet.Contains(candidate.Name)
                : MatchesBusinessRoleDirection(module, role, candidate.Name) ||
                  observedSet.Contains(candidate.Name);

        var combined = new Dictionary<string, GstLedgerCandidate>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in tallyLedgers.Where(MatchesGridRole))
            combined[item.Name] = item;
        foreach (var item in aahLedgers.Where(MatchesGridRole))
        {
            if (!combined.ContainsKey(item.Name))
                combined[item.Name] = item;
        }

        return combined.Values
            .OrderByDescending(c => c.IsLiveTally)
            .ThenByDescending(c => ScorePrimaryGroupRank(module, role, c.ParentGroup, masters))
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// Strict vice-versa dropdown candidates:
    /// - If the current ledger is a Tally ledger -> return ONLY AAH options for this role/head (default AAH at top).
    /// - If the current ledger is an AAH ledger (or empty) -> return ONLY Tally options for this role/head (best match at top).
    /// </summary>
    public static IReadOnlyList<GstLedgerCandidate> GetViceVersaCandidates(
        string module,
        string role,
        string rateKey,
        string supplyScope,
        string variant,
        string? currentLedgerName,
        IReadOnlyList<MasterRecord> masters,
        string? linkedTallyCompany = null)
    {
        var currentIsTally = IsLiveTallyLedger(currentLedgerName, masters, linkedTallyCompany);
        var defaultAahName = GstAccountLedgerMappingProfile.DefaultAahLedgerName(module, role, rateKey, supplyScope, variant);
        var (rawTally, rawAah) = CollectAllowedLedgersSplit(
            module, role, rateKey, supplyScope, variant, masters,
            string.IsNullOrWhiteSpace(defaultAahName) ? null : [defaultAahName],
            linkedTallyCompany,
            includeIndirectExpenses: role.Equals(GstAccountLedgerRoles.Purchase, StringComparison.OrdinalIgnoreCase) &&
                                     variant.Equals(GstLedgerVariants.Rcm, StringComparison.OrdinalIgnoreCase));

        IReadOnlyList<GstLedgerCandidate> filteredRawTally;
        IReadOnlyList<GstLedgerCandidate> filteredRawAah;
        if (IsTaxRole(role))
        {
            var strictTally = rawTally
                .Where(c => MatchesTaxRole(module, role, variant, c.Name, strictVariant: true))
                .ToArray();
            filteredRawTally = strictTally.Length > 0 || variant == GstLedgerVariants.Normal
                ? strictTally
                : rawTally.Where(c => MatchesTaxRole(module, role, variant, c.Name, strictVariant: false)).ToArray();

            filteredRawAah = rawAah
                .Where(c => c.IsAahDefault || MatchesTaxRole(module, role, variant, c.Name, strictVariant: true))
                .ToArray();
        }
        else
        {
            filteredRawTally = rawTally
                .Where(c => MatchesBusinessRoleDirection(module, role, c.Name))
                .ToArray();
            filteredRawAah = rawAah
                .Where(c => c.IsAahDefault || MatchesBusinessRoleDirection(module, role, c.Name))
                .ToArray();
        }

        var tallyLedgers = filteredRawTally
            .OrderByDescending(c => ScorePrimaryGroupRank(module, role, c.ParentGroup, masters))
            .ThenByDescending(c => ScoreTallyCandidate(module, role, rateKey, supplyScope, variant, c.Name, c.ParentGroup, masters))
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var aahLedgers = filteredRawAah
            .OrderByDescending(c => c.IsAahDefault)
            .ThenByDescending(c => ScoreAahCandidate(module, role, rateKey, supplyScope, variant, c.Name))
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (currentIsTally)
            return aahLedgers.Length > 0 ? aahLedgers : tallyLedgers;

        return tallyLedgers.Length > 0 ? tallyLedgers : aahLedgers;
    }

    public static GstLedgerCandidate? SuggestLiveTallyMatch(
        string module,
        string role,
        string rateKey,
        string supplyScope,
        string variant,
        IReadOnlyList<MasterRecord> masters,
        string? linkedTallyCompany = null)
    {
        // Do not auto-route "Not shown in 2B" tax lines into ordinary claimable Input GST Tally ledgers
        // unless Tally explicitly has a Not-shown-in-2B ledger. Users can still pick any ledger manually.
        var (allTally, _) = CollectAllowedLedgersSplit(
            module, role, rateKey, supplyScope, variant, masters, null, linkedTallyCompany);
        var scopedTally = IsTaxRole(role)
            ? allTally.Where(c => MatchesTaxRole(module, role, variant, c.Name, strictVariant: true)).ToArray()
            : allTally.Where(c => MatchesBusinessRoleDirection(module, role, c.Name)).ToArray();
        if (scopedTally.Length == 0) return null;

        var scored = scopedTally
            .Select(c => (Candidate: c, Score: ScoreTallyCandidate(module, role, rateKey, supplyScope, variant, c.Name, c.ParentGroup, masters)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Candidate.Name.Length)
            .ThenBy(x => x.Candidate.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (scored.Length == 0) return null;

        // Avoid ambiguous ties at the exact top score.
        if (scored.Length >= 2 && scored[0].Score == scored[1].Score)
            return null;

        return scored[0].Candidate;
    }

    private static (IReadOnlyList<GstLedgerCandidate> TallyLedgers, IReadOnlyList<GstLedgerCandidate> AahLedgers) CollectAllowedLedgersSplit(
        string module,
        string role,
        string rateKey,
        string supplyScope,
        string variant,
        IReadOnlyList<MasterRecord> masters,
        IReadOnlyList<string>? extraAahNames,
        string? linkedTallyCompany,
        bool includeIndirectExpenses = false)
    {
        var defaultAahName = GstAccountLedgerMappingProfile.DefaultAahLedgerName(module, role, rateKey, supplyScope, variant);
        var defaultAahTrimmed = (defaultAahName ?? string.Empty).Trim();
        var allowedGroupKeys = ResolveAllowedGroupKeys(module, role, masters, includeIndirectExpenses);

        var effectiveTally = ResolveEffectiveTallyMasters(masters, linkedTallyCompany);
        var effectiveTallyIds = effectiveTally
            .Where(m => m.PersistentId > 0)
            .Select(m => m.PersistentId)
            .ToHashSet();
        var effectiveTallyNames = effectiveTally
            .Select(m => (m.Name ?? string.Empty).Trim())
            .Where(n => n.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var tallyByName = new Dictionary<string, GstLedgerCandidate>(StringComparer.OrdinalIgnoreCase);
        var aahByName = new Dictionary<string, GstLedgerCandidate>(StringComparer.OrdinalIgnoreCase);

        foreach (var master in masters)
        {
            if (master.IsArchived || !master.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase)) continue;
            var name = (master.Name ?? string.Empty).Trim();
            if (name.Length == 0) continue;

            var parentKey = TallyMasterIdentity.Key(master.Parent);
            if (allowedGroupKeys.Count > 0 && !allowedGroupKeys.Contains(parentKey))
                continue;

            var isEffectiveTally = master.PersistentId > 0
                ? effectiveTallyIds.Contains(master.PersistentId)
                : IsTallyMaster(master) && effectiveTallyNames.Contains(name);

            if (isEffectiveTally)
            {
                var candidate = new GstLedgerCandidate(
                    name,
                    (master.Parent ?? string.Empty).Trim(),
                    (master.TallyMasterId ?? string.Empty).Trim(),
                    IsLiveTally: true,
                    IsAahDefault: false,
                    SourceLabel: ResolveTallySourceLabel(master));

                if (!tallyByName.TryGetValue(name, out var existing) ||
                    (string.IsNullOrWhiteSpace(existing.TallyMasterId) && !string.IsNullOrWhiteSpace(candidate.TallyMasterId)))
                    tallyByName[name] = candidate;
                continue;
            }

            // Once real Live Tally ledgers are synced, skip stale carry-forward / other-company Tally shadows.
            if (IsTallyMaster(master))
                continue;

            var isAahDefault = name.Equals(defaultAahTrimmed, StringComparison.OrdinalIgnoreCase);
            if (!aahByName.ContainsKey(name))
            {
                aahByName[name] = new GstLedgerCandidate(
                    name,
                    (master.Parent ?? string.Empty).Trim(),
                    string.Empty,
                    IsLiveTally: false,
                    IsAahDefault: isAahDefault,
                    SourceLabel: isAahDefault ? "AAH Default" : "AAH Local");
            }
        }

        if (extraAahNames is not null)
        {
            foreach (var rawExtra in extraAahNames)
            {
                var name = (rawExtra ?? string.Empty).Trim();
                if (name.Length == 0) continue;
                if (aahByName.ContainsKey(name) || tallyByName.ContainsKey(name)) continue;
                var isAahDefault = name.Equals(defaultAahTrimmed, StringComparison.OrdinalIgnoreCase);
                aahByName[name] = new GstLedgerCandidate(
                    name,
                    DefaultParentForRole(module, role, variant),
                    string.Empty,
                    IsLiveTally: false,
                    IsAahDefault: isAahDefault,
                    SourceLabel: isAahDefault ? "AAH Default" : "AAH Local");
            }
        }

        return (tallyByName.Values.ToArray(), aahByName.Values.ToArray());
    }

    private static string DefaultParentForRole(string module, string role, string variant)
    {
        if (role.Equals(GstAccountLedgerRoles.Purchase, StringComparison.OrdinalIgnoreCase)) return "Purchase Accounts";
        if (role.Equals(GstAccountLedgerRoles.Sales, StringComparison.OrdinalIgnoreCase)) return "Sales Accounts";
        if (module.Equals(GstAccountLedgerModules.Purchase, StringComparison.OrdinalIgnoreCase) &&
            variant.Equals(GstLedgerVariants.NotShownIn2B, StringComparison.OrdinalIgnoreCase))
            return GstMasterClassificationPolicy.InputNotShownInTwoBGroup;
        return "Duties & Taxes";
    }

    private static HashSet<string> ResolveAllowedGroupKeys(string module, string role, IReadOnlyList<MasterRecord> masters, bool includeIndirectExpenses = false)
    {
        var roots = role.Equals(GstAccountLedgerRoles.Purchase, StringComparison.OrdinalIgnoreCase)
            ? (includeIndirectExpenses
                ? new[] { "Purchase Accounts", "Direct Expenses", "Direct Expense", "Indirect Expenses", "Indirect Expense", "Purchase" }
                : new[] { "Purchase Accounts", "Direct Expenses", "Direct Expense", "Purchase" })
            : role.Equals(GstAccountLedgerRoles.Sales, StringComparison.OrdinalIgnoreCase)
                ? new[] { "Sales Accounts", "Direct Incomes", "Direct Income", "Sales" }
                : module.Equals(GstAccountLedgerModules.Purchase, StringComparison.OrdinalIgnoreCase)
                    ? new[] { "Duties & Taxes", "Duties and Taxes", GstMasterClassificationPolicy.InputNotShownInTwoBGroup }
                    : new[] { "Duties & Taxes", "Duties and Taxes" };

        var allowed = new HashSet<string>(
            roots.Select(TallyMasterIdentity.Key).Where(k => k.Length > 0),
            StringComparer.OrdinalIgnoreCase);

        var groups = masters
            .Where(m => !m.IsArchived && m.Type.Equals("Group", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        bool added;
        do
        {
            added = false;
            foreach (var g in groups)
            {
                var gk = TallyMasterIdentity.Key(g.Name);
                var pk = TallyMasterIdentity.Key(g.Parent);
                if (gk.Length == 0 || pk.Length == 0 || allowed.Contains(gk)) continue;
                if (allowed.Contains(pk) && allowed.Add(gk)) added = true;
            }
        }
        while (added);

        return allowed;
    }

    private static int ScorePrimaryGroupRank(string module, string role, string parentGroup, IReadOnlyList<MasterRecord> masters)
    {
        var root = role.Equals(GstAccountLedgerRoles.Purchase, StringComparison.OrdinalIgnoreCase)
            ? "Purchase Accounts"
            : role.Equals(GstAccountLedgerRoles.Sales, StringComparison.OrdinalIgnoreCase)
                ? "Sales Accounts"
                : "Duties & Taxes";
        var primaryKeys = BuildHierarchyKeys(root, masters);
        if (root.Equals("Duties & Taxes", StringComparison.OrdinalIgnoreCase))
            primaryKeys.UnionWith(BuildHierarchyKeys("Duties and Taxes", masters));
        var pk = TallyMasterIdentity.Key(parentGroup);
        if (primaryKeys.Contains(pk)) return 2;
        if (module.Equals(GstAccountLedgerModules.Purchase, StringComparison.OrdinalIgnoreCase) &&
            pk.Equals(TallyMasterIdentity.Key(GstMasterClassificationPolicy.InputNotShownInTwoBGroup), StringComparison.OrdinalIgnoreCase))
            return 1;
        return 0;
    }

    private static HashSet<string> BuildHierarchyKeys(string rootName, IReadOnlyList<MasterRecord> masters)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rootKey = TallyMasterIdentity.Key(rootName);
        if (rootKey.Length == 0) return keys;
        keys.Add(rootKey);

        var groups = masters
            .Where(m => !m.IsArchived && m.Type.Equals("Group", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        bool changed;
        do
        {
            changed = false;
            foreach (var g in groups)
            {
                var gk = TallyMasterIdentity.Key(g.Name);
                var pk = TallyMasterIdentity.Key(g.Parent);
                if (gk.Length > 0 && pk.Length > 0 && !keys.Contains(gk) && keys.Contains(pk) && keys.Add(gk))
                    changed = true;
            }
        }
        while (changed);
        return keys;
    }

    private static bool IsTaxRole(string role) =>
        role is GstAccountLedgerRoles.Igst or GstAccountLedgerRoles.Cgst or GstAccountLedgerRoles.Sgst;

    private static bool HasIgstHead(string upper) =>
        ContainsToken(upper, "IGST") || upper.Contains("I-GST") ||
        upper.Contains("INTEGRATED TAX") || upper.Contains("INTEGRATED GST");

    private static bool HasCgstHead(string upper) =>
        ContainsToken(upper, "CGST") || upper.Contains("C-GST") ||
        upper.Contains("CENTRAL TAX") || upper.Contains("CENTRAL GST");

    private static bool HasSgstHead(string upper) =>
        ContainsToken(upper, "SGST") || upper.Contains("S-GST") ||
        ContainsToken(upper, "UTGST") || upper.Contains("UT-GST") ||
        upper.Contains("STATE TAX") || upper.Contains("STATE GST");

    private static bool IsExcludedNonGstTaxName(string upper) =>
        upper.Contains("PAYABLE") || upper.Contains("RECEIVABLE") || upper.Contains("CLEARING") ||
        upper.Contains("ELECTRONIC") || upper.Contains("REFUND") || upper.Contains("CARRIED") ||
        ContainsToken(upper, "CESS") || ContainsToken(upper, "TDS") || ContainsToken(upper, "TCS") ||
        ContainsToken(upper, "VAT") || ContainsToken(upper, "CST") ||
        upper.Contains("C.S.T") || upper.Contains("C S T");

    private static bool IsRcmTaxName(string upper) =>
        ContainsToken(upper, "RCM") || upper.Contains("REVERSE CHARGE") || ContainsToken(upper, "REVERSE");

    private static bool IsNotShownIn2BTaxName(string upper) =>
        upper.Contains("NOT SHOWN IN 2B") || upper.Contains("NOT IN 2B");

    private static bool HasInputDirection(string upper) =>
        ContainsToken(upper, "INPUT") || upper.Contains("INWARD") || upper.Contains("IN PUT");

    private static bool HasOutputDirection(string upper) =>
        ContainsToken(upper, "OUTPUT") || upper.Contains("OUTWARD") || upper.Contains("OUT PUT");

    private static bool MatchesBusinessRoleDirection(string module, string role, string name)
    {
        if (IsTaxRole(role)) return true;
        var upper = (name ?? string.Empty).ToUpperInvariant();
        if (module == GstAccountLedgerModules.Purchase && ContainsToken(upper, "SALES")) return false;
        if (module == GstAccountLedgerModules.Sales && ContainsToken(upper, "PURCHASE")) return false;
        return true;
    }

    private static bool MatchesTaxRole(
        string module,
        string role,
        string variant,
        string name,
        bool strictVariant,
        bool allowAllVariants = false)
    {
        if (!IsTaxRole(role)) return true;
        var upper = (name ?? string.Empty).ToUpperInvariant();
        if (IsExcludedNonGstTaxName(upper)) return false;

        var hasIgst = HasIgstHead(upper);
        var hasCgst = HasCgstHead(upper);
        var hasSgst = HasSgstHead(upper);

        var matchesHead = role switch
        {
            GstAccountLedgerRoles.Igst => hasIgst && !hasCgst && !hasSgst,
            GstAccountLedgerRoles.Cgst => hasCgst && !hasIgst && !hasSgst,
            GstAccountLedgerRoles.Sgst => hasSgst && !hasIgst && !hasCgst,
            _ => false
        };
        if (!matchesHead) return false;

        if (module == GstAccountLedgerModules.Purchase && HasOutputDirection(upper)) return false;
        if (module == GstAccountLedgerModules.Sales && HasInputDirection(upper)) return false;

        if (allowAllVariants) return true;

        var isRcmName = IsRcmTaxName(upper);
        var isNot2bName = IsNotShownIn2BTaxName(upper);
        if (variant == GstLedgerVariants.Rcm)
            return strictVariant ? isRcmName : !isNot2bName;
        if (variant == GstLedgerVariants.NotShownIn2B)
            return strictVariant ? isNot2bName : !isRcmName;

        return !isRcmName && !isNot2bName;
    }

    private static int ScoreTallyCandidate(
        string module,
        string role,
        string rateKey,
        string supplyScope,
        string variant,
        string name,
        string parentGroup,
        IReadOnlyList<MasterRecord> masters)
    {
        var upper = (name ?? string.Empty).ToUpperInvariant();
        if (IsTaxRole(role))
        {
            if (IsExcludedNonGstTaxName(upper))
                return -1000;

            var hasIgst = HasIgstHead(upper);
            var hasCgst = HasCgstHead(upper);
            var hasSgst = HasSgstHead(upper);

            var wantIgst = role == GstAccountLedgerRoles.Igst;
            var wantCgst = role == GstAccountLedgerRoles.Cgst;
            var wantSgst = role == GstAccountLedgerRoles.Sgst;

            if ((wantIgst && (!hasIgst || hasCgst || hasSgst)) ||
                (wantCgst && (!hasCgst || hasIgst || hasSgst)) ||
                (wantSgst && (!hasSgst || hasIgst || hasCgst)))
                return -1000;

            var isRcmName = IsRcmTaxName(upper);
            var isNot2bName = IsNotShownIn2BTaxName(upper);

            if (variant == GstLedgerVariants.Rcm)
            {
                if (!isRcmName) return -500;
            }
            else if (isRcmName)
            {
                return -1000;
            }

            if (variant == GstLedgerVariants.NotShownIn2B)
            {
                if (!isNot2bName) return -500;
            }
            else if (isNot2bName)
            {
                return -1000;
            }

            var hasInput = HasInputDirection(upper);
            var hasOutput = HasOutputDirection(upper);
            if (module == GstAccountLedgerModules.Purchase && hasOutput) return -1000;
            if (module == GstAccountLedgerModules.Sales && hasInput) return -1000;

            var score = 100;
            if (ScorePrimaryGroupRank(module, role, parentGroup, masters) > 0) score += 25;
            if (module == GstAccountLedgerModules.Purchase && hasInput) score += 80;
            if (module == GstAccountLedgerModules.Sales && hasOutput) score += 80;

            var rateTokens = ExtractRateTokens(upper);
            if (!rateKey.Equals(GstAccountLedgerRateKeys.All, StringComparison.OrdinalIgnoreCase))
            {
                if (rateTokens.Contains(rateKey))
                {
                    score += 120;
                }
                else if (role is GstAccountLedgerRoles.Cgst or GstAccountLedgerRoles.Sgst &&
                         decimal.TryParse(rateKey, NumberStyles.Float, CultureInfo.InvariantCulture, out var halfRate) &&
                         halfRate > 0m &&
                         rateTokens.Contains(GstAccountLedgerRateKeys.Format(halfRate * 2m)))
                {
                    // Some Tally books label half-tax ledgers by the invoice GST slab (e.g. "Input CGST @ 18%" for 9%).
                    score += 90;
                }
                else if (rateTokens.Count > 0)
                {
                    return -500; // Wrong percentage slab (e.g., 6% when looking for 9%)
                }
                else
                {
                    score += 20; // Rate-less common CGST / Central Tax / C-GST fallback
                }
            }
            else
            {
                score += rateTokens.Count == 0 ? 80 : -200;
            }

            return score;
        }

        // Purchase / Sales ledger scoring
        var isPurchase = module == GstAccountLedgerModules.Purchase;
        if (ScorePrimaryGroupRank(module, role, parentGroup, masters) < 2)
        {
            // Keep non-Purchase-Accounts / non-Sales-Accounts ledgers selectable in dropdown,
            // but only auto-suggest ledgers that actually live under Purchase Accounts / Sales Accounts.
            return 0;
        }

        if (isPurchase && ContainsToken(upper, "SALES")) return -1000;
        if (!isPurchase && ContainsToken(upper, "PURCHASE")) return -1000;
        if (upper.Contains("CREDIT NOTE") || upper.Contains("DEBIT NOTE")) return -500;
        if (upper.Contains("RETURN") && !upper.Contains("GST")) return -100;

        var bScore = 100;
        if (isPurchase && ContainsToken(upper, "PURCHASE")) bScore += 40;
        if (!isPurchase && ContainsToken(upper, "SALES")) bScore += 40;

        var isInterstateKw = upper.Contains("INTERSTATE") || upper.Contains("INTER-STATE") || upper.Contains("INTER STATE") ||
                             ContainsToken(upper, "IGST") || ContainsToken(upper, "OMS") || upper.Contains("OUTSIDE STATE");
        var isLocalKw = ContainsToken(upper, "LOCAL") || upper.Contains("INTRA") || ContainsToken(upper, "CGST") || ContainsToken(upper, "SGST");

        if (supplyScope.Equals(GstAccountLedgerScopes.Interstate, StringComparison.OrdinalIgnoreCase))
        {
            if (isInterstateKw) bScore += 90;
            else if (isLocalKw) return -500;
        }
        else if (supplyScope.Equals(GstAccountLedgerScopes.Local, StringComparison.OrdinalIgnoreCase))
        {
            if (isLocalKw) bScore += 90;
            else if (isInterstateKw) return -500;
        }
        else if (!rateKey.Equals("0", StringComparison.OrdinalIgnoreCase) && (isInterstateKw || isLocalKw))
        {
            // Combined mode slightly disfavors split-specific ledgers vs neutral ledgers
            bScore -= 15;
        }

        var isExemptKw = upper.Contains("EXEMPT") || ContainsToken(upper, "NIL") || upper.Contains("ZERO") || ContainsToken(upper, "NILL");
        var bRateTokens = ExtractRateTokens(upper);

        if (rateKey.Equals("0", StringComparison.OrdinalIgnoreCase))
        {
            if (isExemptKw || bRateTokens.Contains("0")) bScore += 120;
            else if (bRateTokens.Count > 0) return -500;
            else bScore += 5;
        }
        else if (rateKey.Equals(GstAccountLedgerRateKeys.All, StringComparison.OrdinalIgnoreCase))
        {
            if (isExemptKw || bRateTokens.Count > 0) bScore -= 80;
            else bScore += 80;
        }
        else
        {
            if (isExemptKw) return -500;
            if (bRateTokens.Contains(rateKey)) bScore += 120;
            else if (bRateTokens.Count > 0) return -500;
            else bScore += 15; // Rate-less e.g. "Purchase GST" / "Local Purchase" / "Sales A/c"
        }

        return bScore;
    }

    private static int ScoreAahCandidate(string module, string role, string rateKey, string supplyScope, string variant, string name)
    {
        var def = GstAccountLedgerMappingProfile.DefaultAahLedgerName(module, role, rateKey, supplyScope, variant);
        if (name.Equals(def, StringComparison.OrdinalIgnoreCase)) return 200;
        if (name.Contains(role, StringComparison.OrdinalIgnoreCase)) return 50;
        return 0;
    }

    private static HashSet<string> ExtractRateTokens(string upper)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in RateTokenRegex.Matches(upper))
        {
            if (decimal.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                set.Add(GstAccountLedgerRateKeys.Format(parsed));
        }
        return set;
    }

    private static bool ContainsToken(string upperText, string token) =>
        Regex.IsMatch(upperText, $@"(?<![A-Z]){Regex.Escape(token)}(?![A-Z])", RegexOptions.CultureInvariant);
}
