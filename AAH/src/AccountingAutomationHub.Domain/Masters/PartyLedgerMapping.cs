using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AccountingAutomationHub.Domain.Common;

namespace AccountingAutomationHub.Domain.Masters;

public enum PartyLedgerMatchKind
{
    SavedRule,
    ExactTallyName,
    ExactGstin,
    NormalizedBusinessName,
    FuzzySuggestion,
    Unmatched
}

public sealed record PartyLedgerMappingRule(
    long Id,
    long ClientId,
    string FinancialYear,
    string Module,
    string SourceName,
    string SourceNormalizedKey,
    string SourceBusinessKey,
    string SourceGstin,
    string TargetLedgerName,
    string TargetTallyMasterId,
    DateTime UpdatedUtc);

public sealed record PartyLedgerCandidate(
    long PersistentId,
    string Name,
    string ParentGroup,
    string TallyMasterId,
    string Gstin,
    string Pan,
    string State,
    string Country,
    string Pincode,
    string Address1,
    string Address2,
    string Address3,
    bool IsLiveTally,
    decimal? OpeningBalance,
    string SourceLabel = "")
{
    public string SourceBadge =>
        !string.IsNullOrWhiteSpace(SourceLabel)
            ? SourceLabel
            : IsLiveTally
                ? "Live Tally"
                : "AAH Local";
}

public sealed record PartyConfirmedMetadata(
    string Gstin,
    string Pan,
    string State,
    string Country,
    string Pincode,
    string Address1,
    string Address2,
    string Address3,
    string EvidenceLabel = "");

public sealed record PartyMetadataMergePlan(
    bool NeedsUpdate,
    MasterRecord EnrichedMaster,
    IReadOnlyList<string> Changes,
    string Summary);

public sealed record PartyLedgerMatchResult(
    PartyLedgerMatchKind Kind,
    PartyLedgerCandidate? MatchedCandidate,
    string TargetLedgerName,
    double Score);

public sealed record PendingTallyPartyMetadataUpdate(
    long Id,
    long ClientId,
    string FinancialYear,
    string CompanyKey,
    long MasterPersistentId,
    string LedgerName,
    string Parent,
    string Gstin,
    string Pan,
    string State,
    string Country,
    string Pincode,
    string Address1,
    string Address2,
    string Address3,
    string Status,
    string LastError,
    DateTime UpdatedUtc);

public static partial class PartyLedgerMatcher
{
    private static readonly Regex GstinRegex = MyGstinRegex();
    private static readonly Regex PanRegex = MyPanRegex();
    private static readonly Regex PincodeRegex = MyPincodeRegex();

    private static readonly IReadOnlyDictionary<string, string> GstStateByCode =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["01"] = "Jammu & Kashmir",
            ["02"] = "Himachal Pradesh",
            ["03"] = "Punjab",
            ["04"] = "Chandigarh",
            ["05"] = "Uttarakhand",
            ["06"] = "Haryana",
            ["07"] = "Delhi",
            ["08"] = "Rajasthan",
            ["09"] = "Uttar Pradesh",
            ["10"] = "Bihar",
            ["11"] = "Sikkim",
            ["12"] = "Arunachal Pradesh",
            ["13"] = "Nagaland",
            ["14"] = "Manipur",
            ["15"] = "Mizoram",
            ["16"] = "Tripura",
            ["17"] = "Meghalaya",
            ["18"] = "Assam",
            ["19"] = "West Bengal",
            ["20"] = "Jharkhand",
            ["21"] = "Odisha",
            ["22"] = "Chhattisgarh",
            ["23"] = "Madhya Pradesh",
            ["24"] = "Gujarat",
            ["25"] = "Daman and Diu",
            ["26"] = "Dadra & Nagar Haveli and Daman & Diu",
            ["27"] = "Maharashtra",
            ["28"] = "Andhra Pradesh",
            ["29"] = "Karnataka",
            ["30"] = "Goa",
            ["31"] = "Lakshadweep",
            ["32"] = "Kerala",
            ["33"] = "Tamil Nadu",
            ["34"] = "Puducherry",
            ["35"] = "Andaman & Nicobar Islands",
            ["36"] = "Telangana",
            ["37"] = "Andhra Pradesh",
            ["38"] = "Ladakh",
            ["97"] = "Other Territory"
        };

    private static readonly HashSet<string> StopPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "M", "S", "MS", "MESSRS"
    };

    private static readonly HashSet<string> TrailingRoleTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "CR", "DR", "SUPPLIER", "CUSTOMER", "DEBTOR", "CREDITOR", "VENDOR", "PARTY", "BUYER", "SELLER"
    };

    private static readonly Dictionary<string, string> HonorificSynonyms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SHRI"] = "SRI",
        ["SHREE"] = "SRI",
        ["SREE"] = "SRI",
        ["SHRE"] = "SRI",
        ["SRI"] = "SRI",
        ["ENTERPRISES"] = "ENTERPRISE",
        ["ENTERPRISE"] = "ENTERPRISE",
        ["TRADERS"] = "TRADER",
        ["TRADER"] = "TRADER",
        ["INDUSTRIES"] = "INDUSTRY",
        ["INDUSTRY"] = "INDUSTRY",
        ["SOLUTIONS"] = "SOLUTION",
        ["SOLUTION"] = "SOLUTION",
        ["SERVICES"] = "SERVICE",
        ["SERVICE"] = "SERVICE",
        ["AGENCIES"] = "AGENCY",
        ["AGENCY"] = "AGENCY",
        ["CORPORATION"] = "CORP",
        ["CORP"] = "CORP",
        ["INCORPORATED"] = "INC",
        ["INC"] = "INC"
    };

    public static string NormalizeGstin(string? value) =>
        new((value ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    public static bool IsValidGstin(string? value)
    {
        var norm = NormalizeGstin(value);
        return norm.Length == 15 && GstinRegex.IsMatch(norm);
    }

    public static string NormalizePan(string? value) =>
        new((value ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    public static bool IsValidPan(string? value)
    {
        var norm = NormalizePan(value);
        return norm.Length == 10 && PanRegex.IsMatch(norm);
    }

    public static string StateNameFromGstin(string? gstin)
    {
        var norm = NormalizeGstin(gstin);
        if (norm.Length < 2) return string.Empty;
        return GstStateByCode.TryGetValue(norm[..2], out var name) ? name : string.Empty;
    }

    public static bool IsValidPincode(string? value)
    {
        var digits = new string((value ?? string.Empty).Where(char.IsDigit).ToArray());
        if (!PincodeRegex.IsMatch(digits)) return false;
        return digits.Distinct().Count() > 1;
    }

    public static IReadOnlyList<string> TokenizeBusinessName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        var text = AccountingText.CleanWhitespace(raw)
            .Normalize(NormalizationForm.FormKC)
            .ToUpperInvariant();

        // Normalize common leading prefix forms like M/S, M/S., M.S. before splitting.
        text = Regex.Replace(text, @"^\s*(M\s*/?\s*S\.?|MESSRS\.?)\s+", string.Empty, RegexOptions.CultureInvariant);
        text = text.Replace("&", " AND ", StringComparison.Ordinal);

        // Strip trailing parenthetical role tags such as "(Cr)", "(Supplier)", "(Blr)".
        text = Regex.Replace(text, @"\(([^)]+)\)\s*$", match =>
        {
            var inner = match.Groups[1].Value.Trim();
            var innerNorm = new string(inner.Where(char.IsLetterOrDigit).ToArray());
            return TrailingRoleTags.Contains(innerNorm) ? string.Empty : " " + inner;
        }, RegexOptions.CultureInvariant);

        var rawTokens = new List<string>();
        var current = new StringBuilder();
        foreach (var c in text)
        {
            if (char.IsLetterOrDigit(c))
            {
                current.Append(c);
            }
            else if (current.Length > 0)
            {
                rawTokens.Add(current.ToString());
                current.Clear();
            }
        }
        if (current.Length > 0) rawTokens.Add(current.ToString());

        while (rawTokens.Count > 1 && StopPrefixes.Contains(rawTokens[0]))
            rawTokens.RemoveAt(0);

        // Merge single-letter initials into compact tokens when separated (e.g. "K R STEEL" -> "KR", "STEEL")
        var merged = new List<string>(rawTokens.Count);
        for (var i = 0; i < rawTokens.Count; i++)
        {
            var tok = rawTokens[i];
            if (tok.Length == 1 && !string.Equals(tok, "A", StringComparison.Ordinal) &&
                i + 1 < rawTokens.Count && rawTokens[i + 1].Length == 1)
            {
                var sb = new StringBuilder(tok);
                while (i + 1 < rawTokens.Count && rawTokens[i + 1].Length == 1)
                {
                    i++;
                    sb.Append(rawTokens[i]);
                }
                merged.Add(sb.ToString());
            }
            else
            {
                merged.Add(tok);
            }
        }

        var normalized = new List<string>(merged.Count);
        for (var i = 0; i < merged.Count; i++)
        {
            var tok = merged[i];
            var next = i + 1 < merged.Count ? merged[i + 1] : string.Empty;

            if ((tok == "PRIVATE" || tok == "PVT" || tok == "P") && (next == "LIMITED" || next == "LTD"))
            {
                normalized.Add("PVTLTD");
                i++;
                continue;
            }
            if (tok == "PVT")
            {
                normalized.Add("PVTLTD");
                continue;
            }
            if (tok == "LIMITED" || tok == "LTD")
            {
                normalized.Add("LTD");
                continue;
            }
            if (tok == "COMPANY" || tok == "CO")
            {
                normalized.Add("CO");
                continue;
            }
            if (HonorificSynonyms.TryGetValue(tok, out var syn))
            {
                normalized.Add(syn);
                continue;
            }
            normalized.Add(tok);
        }

        return normalized;
    }

    public static string NormalizeBusinessName(string? raw)
    {
        var tokens = TokenizeBusinessName(raw);
        return tokens.Count == 0 ? string.Empty : string.Concat(tokens);
    }

    public static string NormalizeCoreBusinessName(string? raw)
    {
        var tokens = TokenizeBusinessName(raw);
        if (tokens.Count == 0) return string.Empty;
        var core = tokens
            .Where(t => t is not ("PVTLTD" or "LTD" or "LLP" or "CO" or "CORP" or "INC"))
            .ToArray();
        return core.Length == 0 ? string.Concat(tokens) : string.Concat(core);
    }

    public static IReadOnlyList<PartyLedgerCandidate> FilterPartyCandidates(
        string module,
        IReadOnlyList<MasterRecord> masters,
        string? linkedTallyCompany = null)
    {
        if (masters.Count == 0) return [];

        var isSales = string.Equals(module, GstAccountLedgerModules.Sales, StringComparison.OrdinalIgnoreCase);
        var rootGroup = isSales ? "Sundry Debtors" : "Sundry Creditors";

        var groupRecords = masters
            .Where(m => !m.IsArchived && m.Type.Equals("Group", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        var allowedGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            TallyMasterIdentity.Key(rootGroup)
        };
        if (isSales)
            allowedGroups.Add(TallyMasterIdentity.Key("Cash-in-Hand"));

        bool added;
        do
        {
            added = false;
            foreach (var g in groupRecords)
            {
                var gk = TallyMasterIdentity.Key(g.Name);
                var pk = TallyMasterIdentity.Key(g.Parent);
                if (gk.Length > 0 && pk.Length > 0 && allowedGroups.Contains(pk) && allowedGroups.Add(gk))
                    added = true;
            }
        }
        while (added);

        var effectiveTally = GstAccountLedgerCatalog.ResolveEffectiveTallyMasters(masters, linkedTallyCompany);
        var effectiveTallyIds = effectiveTally.Where(m => m.PersistentId > 0).Select(m => m.PersistentId).ToHashSet();
        var effectiveTallyNames = effectiveTally.Select(m => (m.Name ?? string.Empty).Trim())
            .Where(n => n.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var byKey = new Dictionary<string, PartyLedgerCandidate>(StringComparer.OrdinalIgnoreCase);
        foreach (var master in masters)
        {
            if (master.IsArchived || !master.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase))
                continue;
            var name = (master.Name ?? string.Empty).Trim();
            if (name.Length == 0) continue;

            var parentKey = TallyMasterIdentity.Key(master.Parent);
            if (!allowedGroups.Contains(parentKey))
                continue;

            var isEffectiveTally = master.PersistentId > 0
                ? effectiveTallyIds.Contains(master.PersistentId)
                : MasterAuthority.IsTallySource(master.Source) && effectiveTallyNames.Contains(name);

            var badge = isEffectiveTally
                ? GstAccountLedgerCatalog.ResolveTallySourceLabel(master)
                : string.Empty;

            var candidate = new PartyLedgerCandidate(
                PersistentId: master.PersistentId,
                Name: name,
                ParentGroup: (master.Parent ?? string.Empty).Trim(),
                TallyMasterId: (master.TallyMasterId ?? string.Empty).Trim(),
                Gstin: NormalizeGstin(master.Gstin).Length > 0 ? master.Gstin.Trim().ToUpperInvariant() : string.Empty,
                Pan: (master.Pan ?? string.Empty).Trim().ToUpperInvariant(),
                State: (master.State ?? string.Empty).Trim(),
                Country: (master.Country ?? string.Empty).Trim(),
                Pincode: (master.Pincode ?? string.Empty).Trim(),
                Address1: (master.Address1 ?? string.Empty).Trim(),
                Address2: (master.Address2 ?? string.Empty).Trim(),
                Address3: (master.Address3 ?? string.Empty).Trim(),
                IsLiveTally: isEffectiveTally,
                OpeningBalance: master.OpeningBalance,
                SourceLabel: badge);

            var dedupKey = TallyMasterIdentity.Key(name);
            if (!byKey.TryGetValue(dedupKey, out var existing) ||
                CandidatePriority(candidate) > CandidatePriority(existing))
            {
                byKey[dedupKey] = candidate;
            }
        }

        return byKey.Values
            .OrderByDescending(c => c.IsLiveTally)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static bool IsAutoApplicable(PartyLedgerMatchKind kind) =>
        kind is PartyLedgerMatchKind.SavedRule
            or PartyLedgerMatchKind.ExactTallyName
            or PartyLedgerMatchKind.ExactGstin
            or PartyLedgerMatchKind.NormalizedBusinessName;

    public static PartyLedgerMatchResult Match(
        string? sourceName,
        string? sourceGstin,
        IReadOnlyList<PartyLedgerMappingRule> savedRules,
        IReadOnlyList<PartyLedgerCandidate> partyCandidates)
    {
        var cleanSource = AccountingText.CleanWhitespace(sourceName);
        var normGstin = NormalizeGstin(sourceGstin);
        var hasValidGstin = IsValidGstin(normGstin);
        var sourceKey = TallyMasterIdentity.Key(cleanSource);
        var bizKey = NormalizeBusinessName(cleanSource);

        bool CompatibleGstin(PartyLedgerCandidate candidate)
        {
            if (!hasValidGstin) return true;
            var candGstin = NormalizeGstin(candidate.Gstin);
            if (!IsValidGstin(candGstin)) return true; // Tally has no GSTIN yet -> compatible!
            return candGstin.Equals(normGstin, StringComparison.OrdinalIgnoreCase);
        }

        PartyLedgerCandidate? FindCandidateByTargetName(string targetName) =>
            partyCandidates
                .Where(c => TallyMasterIdentity.Equivalent(c.Name, targetName))
                .OrderByDescending(CandidatePriority)
                .FirstOrDefault();

        // 1. Saved rule: match by valid GSTIN first, then exact normalized name, then business key.
        if (savedRules.Count > 0)
        {
            PartyLedgerMappingRule? rule = null;
            if (hasValidGstin)
            {
                rule = savedRules
                    .Where(r => IsValidGstin(r.SourceGstin) &&
                                NormalizeGstin(r.SourceGstin).Equals(normGstin, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(r => r.UpdatedUtc)
                    .FirstOrDefault();
            }
            if (rule is null && sourceKey.Length > 0)
            {
                rule = savedRules
                    .Where(r => r.SourceNormalizedKey.Equals(sourceKey, StringComparison.OrdinalIgnoreCase) &&
                                (!hasValidGstin || !IsValidGstin(r.SourceGstin) || NormalizeGstin(r.SourceGstin).Equals(normGstin, StringComparison.OrdinalIgnoreCase)))
                    .OrderByDescending(r => r.UpdatedUtc)
                    .FirstOrDefault();
            }
            if (rule is null && bizKey.Length >= 4)
            {
                rule = savedRules
                    .Where(r => r.SourceBusinessKey.Equals(bizKey, StringComparison.OrdinalIgnoreCase) &&
                                (!hasValidGstin || !IsValidGstin(r.SourceGstin) || NormalizeGstin(r.SourceGstin).Equals(normGstin, StringComparison.OrdinalIgnoreCase)))
                    .OrderByDescending(r => r.UpdatedUtc)
                    .FirstOrDefault();
            }

            if (rule is not null && !string.IsNullOrWhiteSpace(rule.TargetLedgerName))
            {
                var linkedCandidate = FindCandidateByTargetName(rule.TargetLedgerName);
                var resolvedName = linkedCandidate?.Name ?? rule.TargetLedgerName.Trim();
                return new PartyLedgerMatchResult(PartyLedgerMatchKind.SavedRule, linkedCandidate, resolvedName, 1.0);
            }
        }

        if (partyCandidates.Count == 0 || (cleanSource.Length == 0 && !hasValidGstin))
            return new PartyLedgerMatchResult(PartyLedgerMatchKind.Unmatched, null, string.Empty, 0.0);

        // Separate Live Tally candidates from local AAH candidates so a stale local ledger with
        // the exact source name never shadows a genuine Live Tally match (e.g., matching by
        // GSTIN or NormalizedBusinessName when a local Manual/2B ledger was already created).
        var liveCandidates = partyCandidates.Where(c => c.IsLiveTally).ToArray();

        PartyLedgerMatchResult? TryMatchPool(IReadOnlyList<PartyLedgerCandidate> pool, bool allowFuzzy)
        {
            if (pool.Count == 0) return null;

            // Exact Tally/Master name match (TallyMasterIdentity.Key). Works even when Tally has NO GSTIN.
            if (sourceKey.Length > 0)
            {
                var exact = pool
                    .Where(c => TallyMasterIdentity.Key(c.Name).Equals(sourceKey, StringComparison.OrdinalIgnoreCase) &&
                                CompatibleGstin(c))
                    .OrderByDescending(CandidatePriority)
                    .FirstOrDefault();
                if (exact is not null)
                    return new PartyLedgerMatchResult(PartyLedgerMatchKind.ExactTallyName, exact, exact.Name, 1.0);
            }

            // Exact valid GSTIN match against Master (catches Trade Name vs Legal Name).
            if (hasValidGstin)
            {
                var gstMatches = pool
                    .Where(c => IsValidGstin(c.Gstin) &&
                                NormalizeGstin(c.Gstin).Equals(normGstin, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(CandidatePriority)
                    .ThenByDescending(c => ComputeNameSimilarity(cleanSource, c.Name))
                    .ToArray();
                if (gstMatches.Length > 0)
                {
                    var chosen = gstMatches[0];
                    return new PartyLedgerMatchResult(PartyLedgerMatchKind.ExactGstin, chosen, chosen.Name, 0.99);
                }
            }

            // Normalized Indian business name + unique core-business fallback.
            if (bizKey.Length >= 4)
            {
                PartyLedgerCandidate[] ResolveUniqueTier(IEnumerable<PartyLedgerCandidate> candidates)
                {
                    var matches = candidates.OrderByDescending(CandidatePriority).ToArray();
                    if (matches.Length == 0) return [];
                    var distinctKeys = matches
                        .Select(c => TallyMasterIdentity.Key(c.Name))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Count();
                    return distinctKeys == 1 ? matches : [];
                }

                var exactBizTier = ResolveUniqueTier(pool.Where(c =>
                    CompatibleGstin(c) &&
                    NormalizeBusinessName(c.Name).Equals(bizKey, StringComparison.OrdinalIgnoreCase)));
                if (exactBizTier.Length > 0)
                {
                    var chosen = exactBizTier[0];
                    return new PartyLedgerMatchResult(PartyLedgerMatchKind.NormalizedBusinessName, chosen, chosen.Name, 0.95);
                }

                var coreKey = NormalizeCoreBusinessName(cleanSource);
                if (coreKey.Length >= 8)
                {
                    var coreTier = ResolveUniqueTier(pool.Where(c =>
                        CompatibleGstin(c) &&
                        NormalizeCoreBusinessName(c.Name).Equals(coreKey, StringComparison.OrdinalIgnoreCase)));
                    if (coreTier.Length > 0)
                    {
                        var chosen = coreTier[0];
                        return new PartyLedgerMatchResult(PartyLedgerMatchKind.NormalizedBusinessName, chosen, chosen.Name, 0.94);
                    }
                }
            }

            // Fuzzy suggestion for UI review only (never auto-applied blindly on import).
            if (allowFuzzy && cleanSource.Length >= 3)
            {
                PartyLedgerCandidate? bestCandidate = null;
                var bestScore = 0.0;
                foreach (var candidate in pool)
                {
                    if (!CompatibleGstin(candidate)) continue;
                    var score = ComputeNameSimilarity(cleanSource, candidate.Name);
                    if (candidate.IsLiveTally) score += 0.01;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestCandidate = candidate;
                    }
                }

                if (bestCandidate is not null && bestScore >= 0.74)
                {
                    return new PartyLedgerMatchResult(
                        PartyLedgerMatchKind.FuzzySuggestion,
                        bestCandidate,
                        bestCandidate.Name,
                        Math.Min(0.94, bestScore));
                }
            }

            return null;
        }

        // 2-4A. Always prioritize unambiguous matches against Live Tally ledgers first.
        var liveMatch = TryMatchPool(liveCandidates, allowFuzzy: false);
        if (liveMatch is not null)
            return liveMatch;

        // 5A. Surface Live Tally fuzzy suggestions (even if a local AAH copy exists) so review UI highlights them.
        var liveFuzzy = TryMatchPool(liveCandidates, allowFuzzy: true);
        if (liveFuzzy is not null)
            return liveFuzzy;

        // 2-5B. Fall back to local/remaining candidates when no Live Tally match/suggestion exists.
        return TryMatchPool(partyCandidates, allowFuzzy: true)
            ?? new PartyLedgerMatchResult(PartyLedgerMatchKind.Unmatched, null, string.Empty, 0.0);
    }

    public static double ComputeNameSimilarity(string? left, string? right)
    {
        var tokensA = TokenizeBusinessName(left);
        var tokensB = TokenizeBusinessName(right);
        if (tokensA.Count == 0 || tokensB.Count == 0) return 0.0;

        static bool IsLegalSuffix(string tok) => tok is "PVTLTD" or "LTD" or "LLP" or "CO" or "CORP" or "INC";

        var coreA = tokensA.Where(t => !IsLegalSuffix(t)).ToArray();
        var coreB = tokensB.Where(t => !IsLegalSuffix(t)).ToArray();
        if (coreA.Length == 0) coreA = tokensA.ToArray();
        if (coreB.Length == 0) coreB = tokensB.ToArray();

        var setA = coreA.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var setB = coreB.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var intersection = setA.Count(setB.Contains);
        var union = setA.Count + setB.Count - intersection;
        var jaccard = union > 0 ? (double)intersection / union : 0.0;

        var strA = string.Concat(coreA);
        var strB = string.Concat(coreB);
        var maxLen = Math.Max(strA.Length, strB.Length);
        var minLen = Math.Min(strA.Length, strB.Length);
        var levRatio = maxLen == 0 ? 0.0 : 1.0 - (double)LevenshteinDistance(strA, strB) / maxLen;

        var weighted = (0.45 * jaccard) + (0.55 * levRatio);
        if (minLen >= 8 && levRatio >= 0.84)
        {
            weighted = Math.Max(weighted, Math.Min(0.92, levRatio * 0.92));
        }

        return weighted;
    }

    private static int LevenshteinDistance(string a, string b)
    {
        var n = a.Length;
        var m = b.Length;
        var prev = new int[m + 1];
        var curr = new int[m + 1];
        for (var j = 0; j <= m; j++) prev[j] = j;

        for (var i = 1; i <= n; i++)
        {
            curr[0] = i;
            for (var j = 1; j <= m; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(
                    Math.Min(curr[j - 1] + 1, prev[j] + 1),
                    prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return prev[m];
    }

    private static int CandidatePriority(PartyLedgerCandidate c) =>
        (c.IsLiveTally ? 100 : 0) +
        (!string.IsNullOrWhiteSpace(c.TallyMasterId) ? 20 : 0) +
        (IsValidGstin(c.Gstin) ? 5 : 0);

    [GeneratedRegex(@"^(0[1-9]|[12][0-9]|3[0-8]|97|99)[A-Z]{5}[0-9]{4}[A-Z][1-9A-Z]Z[0-9A-Z]$", RegexOptions.CultureInvariant)]
    private static partial Regex MyGstinRegex();

    [GeneratedRegex(@"^[A-Z]{5}[0-9]{4}[A-Z]$", RegexOptions.CultureInvariant)]
    private static partial Regex MyPanRegex();

    [GeneratedRegex(@"^[1-9][0-9]{5}$", RegexOptions.CultureInvariant)]
    private static partial Regex MyPincodeRegex();
}

public static class PartyMetadataMerger
{
    private static readonly HashSet<string> PlaceholderTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "NA", "N/A", "NAN", "NIL", "NONE", "NULL", "TEST", "TESTING", "DUMMY", "SAMPLE",
        "XYZ", "ABC", "XXX", "XXXX", "UNKNOWN", "TBD", "PENDING", "NOTAVAILABLE",
        "NOTAPPLICABLE", "ADDRESS", "ADDR", "CITY", "STATE", "COUNTRY", "RANDOM",
        "0", "00", "000", "0000", "00000", "000000", "123", "1234", "12345", "123456"
    };

    private static readonly HashSet<string> AddressOnlyPlaceholders = new(StringComparer.OrdinalIgnoreCase)
    {
        "INDIA"
    };

    public static bool IsImproperOrRandomText(string? value, bool isAddress = false)
    {
        var clean = AccountingText.CleanWhitespace(value);
        if (clean.Length == 0) return true;

        var alnum = new string(clean.Where(char.IsLetterOrDigit).ToArray());
        if (alnum.Length < (isAddress ? 4 : 2)) return true;
        if (PlaceholderTokens.Contains(clean) || PlaceholderTokens.Contains(alnum)) return true;
        if (isAddress && (AddressOnlyPlaceholders.Contains(clean) || AddressOnlyPlaceholders.Contains(alnum))) return true;

        // Repeated identical characters like "aaaa" / "11111"
        if (alnum.Distinct().Count() == 1) return true;

        // Address consisting purely of numbers (when not a pincode / door+street) without any letters
        if (isAddress && !clean.Any(char.IsLetter)) return true;

        return false;
    }

    public static bool IsProperState(string? value, string? confirmedGstin)
    {
        var clean = AccountingText.CleanWhitespace(value);
        if (IsImproperOrRandomText(clean) || !clean.Any(char.IsLetter))
            return false;

        var expectedState = PartyLedgerMatcher.StateNameFromGstin(confirmedGstin);
        if (expectedState.Length == 0)
            return true;

        return StatesEquivalent(clean, expectedState);
    }

    public static PartyMetadataMergePlan BuildPlan(
        MasterRecord existing,
        PartyConfirmedMetadata confirmed,
        bool allowOverwriteValidConflictingGstin = false)
    {
        var changes = new List<string>();

        var existingGstinRaw = (existing.Gstin ?? string.Empty).Trim();
        var existingGstinNorm = PartyLedgerMatcher.NormalizeGstin(existingGstinRaw);
        var existingGstinValid = PartyLedgerMatcher.IsValidGstin(existingGstinNorm);

        var confGstinNorm = PartyLedgerMatcher.NormalizeGstin(confirmed.Gstin);
        var confGstinValid = PartyLedgerMatcher.IsValidGstin(confGstinNorm);

        var nextGstin = existingGstinValid ? existingGstinNorm : string.Empty;
        if (confGstinValid)
        {
            if (!existingGstinValid)
            {
                nextGstin = confGstinNorm;
                changes.Add(string.IsNullOrWhiteSpace(existingGstinRaw) ? "+GSTIN" : "Fix GSTIN");
            }
            else if (allowOverwriteValidConflictingGstin &&
                     !existingGstinNorm.Equals(confGstinNorm, StringComparison.OrdinalIgnoreCase))
            {
                nextGstin = confGstinNorm;
                changes.Add("Update GSTIN");
            }
        }

        // PAN: valid existing PAN wins; missing/random/mismatched PAN is repaired from confirmed PAN or valid GSTIN.
        var existingPanNorm = PartyLedgerMatcher.NormalizePan(existing.Pan);
        var existingPanValid = PartyLedgerMatcher.IsValidPan(existingPanNorm);
        var derivedPanFromGstin = PartyLedgerMatcher.IsValidGstin(nextGstin) ? nextGstin.Substring(2, 10) : string.Empty;
        var confPanNorm = PartyLedgerMatcher.NormalizePan(confirmed.Pan);
        var bestPan = PartyLedgerMatcher.IsValidPan(confPanNorm)
            ? confPanNorm
            : (PartyLedgerMatcher.IsValidPan(derivedPanFromGstin) ? derivedPanFromGstin : string.Empty);

        var nextPan = existingPanValid ? existingPanNorm : string.Empty;
        if (bestPan.Length == 10 && !existingPanValid)
        {
            nextPan = bestPan;
            changes.Add(string.IsNullOrWhiteSpace(existing.Pan) ? "+PAN" : "Fix PAN");
        }
        else if (allowOverwriteValidConflictingGstin &&
                 PartyLedgerMatcher.IsValidPan(derivedPanFromGstin) &&
                 !string.Equals(existingPanNorm, derivedPanFromGstin, StringComparison.OrdinalIgnoreCase))
        {
            nextPan = derivedPanFromGstin;
            changes.Add("Update PAN");
        }

        // State: keep proper non-conflicting existing State; repair missing, placeholder, or GSTIN-contradicting State.
        var bestState = AccountingText.CleanWhitespace(confirmed.State);
        if (IsImproperOrRandomText(bestState) || !bestState.Any(char.IsLetter))
            bestState = string.Empty;
        var stateFromGstin = PartyLedgerMatcher.StateNameFromGstin(nextGstin);
        if (stateFromGstin.Length > 0 && (bestState.Length == 0 || !StatesEquivalent(bestState, stateFromGstin)))
            bestState = stateFromGstin;

        var existingState = (existing.State ?? string.Empty).Trim();
        var nextState = existingState;
        if (bestState.Length > 0 && !IsProperState(existingState, nextGstin))
        {
            nextState = bestState;
            changes.Add(string.IsNullOrWhiteSpace(existingState) ? "+State" : "Fix State");
        }

        // Country
        var existingCountry = (existing.Country ?? string.Empty).Trim();
        var confCountry = AccountingText.CleanWhitespace(confirmed.Country);
        var nextCountry = existingCountry;
        if (IsImproperOrRandomText(existingCountry) || !existingCountry.Any(char.IsLetter))
        {
            var candidateCountry = !IsImproperOrRandomText(confCountry) && confCountry.Any(char.IsLetter)
                ? confCountry
                : (PartyLedgerMatcher.IsValidGstin(nextGstin) || bestState.Length > 0 ? "India" : string.Empty);
            if (candidateCountry.Length > 0)
            {
                nextCountry = candidateCountry;
                if (!string.Equals(existingCountry, nextCountry, StringComparison.OrdinalIgnoreCase))
                    changes.Add(string.IsNullOrWhiteSpace(existingCountry) ? "+Country" : "Fix Country");
            }
        }

        // Pincode
        var existingPin = (existing.Pincode ?? string.Empty).Trim();
        var confPin = new string((confirmed.Pincode ?? string.Empty).Where(char.IsDigit).ToArray());
        var nextPin = PartyLedgerMatcher.IsValidPincode(existingPin) ? existingPin : string.Empty;
        if (PartyLedgerMatcher.IsValidPincode(confPin) && !PartyLedgerMatcher.IsValidPincode(existingPin))
        {
            nextPin = confPin;
            changes.Add(string.IsNullOrWhiteSpace(existingPin) ? "+Pincode" : "Fix Pincode");
        }

        // Address lines: only replace when ALL existing lines are missing or clearly improper/random placeholders.
        var existingAddresses = new[] { existing.Address1, existing.Address2, existing.Address3 };
        var existingAddressProper = existingAddresses.Any(line => !IsImproperOrRandomText(line, isAddress: true));
        var confAddresses = new[]
        {
            AccountingText.CleanWhitespace(confirmed.Address1),
            AccountingText.CleanWhitespace(confirmed.Address2),
            AccountingText.CleanWhitespace(confirmed.Address3)
        }.Where(line => !IsImproperOrRandomText(line, isAddress: true)).Take(3).ToArray();

        var nextA1 = existing.Address1?.Trim() ?? string.Empty;
        var nextA2 = existing.Address2?.Trim() ?? string.Empty;
        var nextA3 = existing.Address3?.Trim() ?? string.Empty;
        if (!existingAddressProper && confAddresses.Length > 0)
        {
            var hadAnyJunk = existingAddresses.Any(line => !string.IsNullOrWhiteSpace(line));
            nextA1 = confAddresses.Length > 0 ? confAddresses[0] : string.Empty;
            nextA2 = confAddresses.Length > 1 ? confAddresses[1] : string.Empty;
            nextA3 = confAddresses.Length > 2 ? confAddresses[2] : string.Empty;
            changes.Add(hadAnyJunk ? "Fix Address" : "+Address");
        }

        var enriched = new MasterRecord
        {
            PersistentId = existing.PersistentId,
            ClientId = existing.ClientId,
            FinancialYear = existing.FinancialYear,
            Name = existing.Name,
            Parent = existing.Parent,
            Type = existing.Type,
            Company = existing.Company,
            Source = existing.Source,
            OpeningBalance = existing.OpeningBalance,
            IsArchived = existing.IsArchived,
            IsUserEdited = existing.IsUserEdited,
            TallyMasterId = existing.TallyMasterId,
            TallyGuid = existing.TallyGuid,
            TallyAlterId = existing.TallyAlterId,
            Gstin = nextGstin,
            Pan = nextPan,
            State = nextState,
            Country = nextCountry,
            Pincode = nextPin,
            Address1 = nextA1,
            Address2 = nextA2,
            Address3 = nextA3
        };

        var needsUpdate = changes.Count > 0;
        var summary = needsUpdate ? string.Join(", ", changes) : string.Empty;
        return new PartyMetadataMergePlan(needsUpdate, enriched, changes, summary);
    }

    private static bool StatesEquivalent(string left, string right)
    {
        var a = new string(left.Where(char.IsLetter).Select(char.ToUpperInvariant).ToArray());
        var b = new string(right.Where(char.IsLetter).Select(char.ToUpperInvariant).ToArray());
        if (a.Length == 0 || b.Length == 0) return false;
        if (a.Equals(b, StringComparison.Ordinal)) return true;
        // Handle minor variants such as "JAMMUKASHMIR" vs "JAMMUANDKASHMIR", "ORISSA" vs "ODISHA", "PONDICHERRY" vs "PUDUCHERRY"
        a = a.Replace("AND", string.Empty, StringComparison.Ordinal);
        b = b.Replace("AND", string.Empty, StringComparison.Ordinal);
        if (a.Equals(b, StringComparison.Ordinal)) return true;
        if ((a == "ORISSA" && b == "ODISHA") || (a == "ODISHA" && b == "ORISSA")) return true;
        if ((a == "PONDICHERRY" && b == "PUDUCHERRY") || (a == "PUDUCHERRY" && b == "PONDICHERRY")) return true;
        return false;
    }
}
