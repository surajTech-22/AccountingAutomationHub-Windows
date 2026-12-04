using System.Globalization;
using AccountingAutomationHub.Domain.Common;
using AccountingAutomationHub.Domain.Masters;
using AccountingAutomationHub.Domain.Tally;

namespace AccountingAutomationHub.Infrastructure.Tally;

public sealed record TallyVoucherDuplicateDeletePlan(
    DateTime Date,
    string VoucherType,
    string MasterId,
    string RetainedMasterId,
    string LiveIdentityKey,
    string Reason);

/// <summary>
/// Plans fail-closed MASTERID-bound deletes for exact or merge-created duplicate Tally vouchers.
/// Never deletes a bound MASTERID, never merges vouchers with different amounts, narrations, or
/// references, and never deletes unless a strictly older retained MASTERID exists.
/// </summary>
public static class TallyDuplicateVoucherCleanupPlanner
{
    public static IReadOnlyList<TallyVoucherDuplicateDeletePlan> Build(
        IReadOnlyList<TallyVoucherIndexRecord> vouchers,
        IReadOnlySet<string> boundMasterIds,
        IReadOnlyDictionary<string, string>? ledgerMergeAliases = null)
    {
        ArgumentNullException.ThrowIfNull(vouchers);
        ArgumentNullException.ThrowIfNull(boundMasterIds);

        if (vouchers.Count < 2) return Array.Empty<TallyVoucherDuplicateDeletePlan>();

        var normalizedAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (ledgerMergeAliases is not null)
        {
            foreach (var pair in ledgerMergeAliases)
            {
                var sourceKey = TallyMasterIdentity.Key(pair.Key);
                var targetName = (pair.Value ?? string.Empty).Trim();
                if (sourceKey.Length > 0 && targetName.Length > 0)
                    normalizedAliases[sourceKey] = targetName;
            }
        }

        string CanonicalKey(string? rawName)
        {
            var current = (rawName ?? string.Empty).Trim();
            if (current.Length == 0) return string.Empty;
            var key = TallyMasterIdentity.Key(current);
            if (key.Length == 0 || normalizedAliases.Count == 0) return key;

            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var hop = 0; hop < 6 && visited.Add(key); hop++)
            {
                if (!normalizedAliases.TryGetValue(key, out var mapped)) break;
                var nextKey = TallyMasterIdentity.Key(mapped);
                if (nextKey.Length == 0 || nextKey.Equals(key, StringComparison.OrdinalIgnoreCase)) break;
                key = nextKey;
            }
            return key;
        }

        var entries = new List<CandidateEntry>();
        foreach (var voucher in vouchers)
        {
            var masterId = voucher.MasterId.Trim();
            if (masterId.Length == 0 ||
                !long.TryParse(masterId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var masterIdNumber) ||
                masterIdNumber <= 0 ||
                voucher.VoucherDate is not DateTime date)
                continue;

            var voucherType = voucher.VoucherType.Trim();
            if (voucherType.Length == 0) continue;

            var absAmount = Math.Round(Math.Abs(voucher.Amount), 2, MidpointRounding.AwayFromZero);
            if (absAmount <= 0m) continue;

            var normRef = NormalizeSpace(voucher.Reference).ToUpperInvariant();
            var normNarr = NormalizeSpace(voucher.Narration).ToUpperInvariant();
            var normVchNo = NormalizeSpace(voucher.VoucherNumber).ToUpperInvariant();

            var canonicalSig = BuildPostingSignature(voucher, CanonicalKey);
            var rawSig = BuildPostingSignature(voucher, TallyMasterIdentity.Key);
            if (canonicalSig.Length == 0) continue;

            var strictKey = string.Join(
                "|",
                date.Date.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                voucherType.ToUpperInvariant(),
                absAmount.ToString("0.00", CultureInfo.InvariantCulture),
                normRef,
                normNarr,
                canonicalSig);

            entries.Add(new CandidateEntry(
                voucher,
                date.Date,
                voucherType,
                masterId,
                masterIdNumber,
                boundMasterIds.Contains(masterId),
                normRef,
                normNarr,
                normVchNo,
                rawSig,
                canonicalSig,
                strictKey));
        }

        var plans = new List<TallyVoucherDuplicateDeletePlan>();
        foreach (var group in entries.GroupBy(item => item.StrictKey, StringComparer.Ordinal))
        {
            var ordered = group
                .GroupBy(item => item.MasterId, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(item => item.MasterIdNumber)
                .ToArray();
            if (ordered.Length < 2) continue;

            var bound = ordered.Where(item => item.IsBound).ToArray();
            var retained = bound.Length > 0 ? bound : new[] { ordered[0] };
            var minRetainedId = retained.Min(item => item.MasterIdNumber);

            foreach (var candidate in ordered)
            {
                if (candidate.IsBound) continue;
                if (candidate.MasterIdNumber <= minRetainedId) continue;

                // Match against the nearest older retained voucher (prefer bound).
                var anchor = retained
                    .Where(item => item.MasterIdNumber < candidate.MasterIdNumber)
                    .OrderByDescending(item => item.IsBound)
                    .ThenBy(item => item.MasterIdNumber)
                    .FirstOrDefault();
                if (anchor is null) continue;

                var exactRawMatch = anchor.RawSignature.Equals(candidate.RawSignature, StringComparison.Ordinal);
                var mergeAliasMatch = !exactRawMatch &&
                                      anchor.CanonicalSignature.Equals(candidate.CanonicalSignature, StringComparison.Ordinal) &&
                                      normalizedAliases.Count > 0;

                if (!exactRawMatch && !mergeAliasMatch) continue;
                var hasRefOrNarr = candidate.NormalizedReference.Length > 0 || candidate.NormalizedNarration.Length > 0;
                var sameNonEmptyVoucherNo = candidate.NormalizedVoucherNumber.Length > 0 &&
                                            candidate.NormalizedVoucherNumber.Equals(anchor.NormalizedVoucherNumber, StringComparison.Ordinal);
                if (mergeAliasMatch || anchor.IsBound)
                {
                    if (!hasRefOrNarr && !sameNonEmptyVoucherNo)
                        continue;
                }
                else if (candidate.NormalizedReference.Length == 0 && !sameNonEmptyVoucherNo)
                {
                    continue;
                }

                var reason = mergeAliasMatch
                    ? $"Unbound newer merge-alias duplicate of retained MASTERID {anchor.MasterId}."
                    : $"Unbound newer exact duplicate of retained MASTERID {anchor.MasterId}.";

                plans.Add(new TallyVoucherDuplicateDeletePlan(
                    candidate.Date,
                    candidate.VoucherType,
                    candidate.MasterId,
                    anchor.MasterId,
                    candidate.StrictKey,
                    reason));
            }
        }

        return plans
            .OrderBy(plan => plan.Date)
            .ThenBy(plan => long.Parse(plan.MasterId, CultureInfo.InvariantCulture))
            .ToArray();
    }

    private static string BuildPostingSignature(
        TallyVoucherIndexRecord voucher,
        Func<string?, string> resolveKey)
    {
        if (voucher.LedgerPostings.Count > 0)
        {
            var postings = voucher.LedgerPostings
                .Select(p => string.Join(
                    ":",
                    p.IsDebit ? "DR" : "CR",
                    resolveKey(p.LedgerName),
                    Math.Round(Math.Abs(p.Amount), 2, MidpointRounding.AwayFromZero)
                        .ToString("0.00", CultureInfo.InvariantCulture)))
                .Where(text => text.Length > 0)
                .OrderBy(text => text, StringComparer.Ordinal)
                .ToArray();
            if (postings.Length > 0)
                return string.Join(";", postings);
        }

        static string[] StripOptionalRoundOff(string[] keys)
        {
            var nonRoundOff = keys
                .Where(key => !key.Equals("ROUNDOFF", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            return nonRoundOff.Length > 0 ? nonRoundOff : keys;
        }

        var debits = StripOptionalRoundOff(
            SplitPipeLedgers(voucher.DebitLedgers)
                .Select(resolveKey)
                .Where(key => key.Length > 0)
                .OrderBy(key => key, StringComparer.Ordinal)
                .ToArray());
        var credits = StripOptionalRoundOff(
            SplitPipeLedgers(voucher.CreditLedgers)
                .Select(resolveKey)
                .Where(key => key.Length > 0)
                .OrderBy(key => key, StringComparer.Ordinal)
                .ToArray());
        var party = resolveKey(voucher.PartyLedger);

        if (debits.Length == 0 && credits.Length == 0 && party.Length == 0)
            return string.Empty;

        return $"P={party};D={string.Join(",", debits)};C={string.Join(",", credits)}";
    }

    private static IEnumerable<string> SplitPipeLedgers(string? value) =>
        (value ?? string.Empty)
            .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(name => name.Length > 0);

    private static string NormalizeSpace(string? value) =>
        string.Join(
            " ",
            (value ?? string.Empty)
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private sealed record CandidateEntry(
        TallyVoucherIndexRecord Record,
        DateTime Date,
        string VoucherType,
        string MasterId,
        long MasterIdNumber,
        bool IsBound,
        string NormalizedReference,
        string NormalizedNarration,
        string NormalizedVoucherNumber,
        string RawSignature,
        string CanonicalSignature,
        string StrictKey);
}
