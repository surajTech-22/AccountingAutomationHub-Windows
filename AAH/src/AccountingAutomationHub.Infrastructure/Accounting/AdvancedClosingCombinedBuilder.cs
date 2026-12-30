using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AccountingAutomationHub.Domain.Banking;
using AccountingAutomationHub.Domain.Journals;
using AccountingAutomationHub.Infrastructure.Journals;

namespace AccountingAutomationHub.Infrastructure.Accounting;

/// <summary>
/// Builds a single auto-balanced multi-ledger Year-End Closure entry for either
/// Journal or Cash mode, including both Debit-closing (reversed Cr) and Credit-closing
/// (opposite-side, reversed Dr) ledgers in one voucher.
/// </summary>
public static class AdvancedClosingCombinedBuilder
{
    public const string CombinedCashJobPrefix = "ACLOSE-MULTI-CASH:";
    public const string CombinedJournalRunPrefix = "ADV-CLOSE|YEAR-MULTI|";
    public const string CombinedCashRunPrefix = "ADV-CLOSE|YEAR-MULTI-CASH|";
    private const decimal Tolerance = 0.005m;

    public sealed record PeriodCutoff(
        DateTime PeriodStart,
        DateTime PeriodEnd,
        string Label,
        string Code);

    public sealed record PeriodicLedgerSeries(
        string LedgerName,
        string GroupName,
        decimal OpeningBalance,
        IReadOnlyList<(DateTime Date, decimal SignedAmount)> Movements);

    public sealed record PeriodicCombinedPlan(
        PeriodCutoff Cutoff,
        CombinedClosurePlan Plan);

    public sealed record CombinedClosureCandidate(
        string LedgerName,
        string GroupName,
        decimal ClosingBalance);

    public sealed record CombinedClosureLeg(
        string LedgerName,
        string GroupName,
        decimal Amount,
        string DrCr);

    public sealed record CombinedClosurePlan(
        IReadOnlyList<CombinedClosureLeg> Legs,
        IReadOnlyList<(string LedgerName, string Reason)> Skipped,
        decimal TotalDr,
        decimal TotalCr,
        decimal NetDifference,
        decimal BalancingAmount,
        string BalancingDrCr,
        string EffectiveVoucherType,
        bool NeedsBalancingLedger,
        bool UsesCashNetting,
        string DeterministicToken,
        string Error);

    public static IReadOnlyList<PeriodCutoff> BuildPeriodCutoffs(
        DateTime fyFrom,
        DateTime fyTo,
        string method)
    {
        var start = fyFrom.Date;
        var end = fyTo.Date;
        if (end < start) return [];

        if (method.Equals("Monthly", StringComparison.OrdinalIgnoreCase))
        {
            var list = new List<PeriodCutoff>(12);
            var cursor = new DateTime(start.Year, start.Month, 1);
            while (cursor <= end)
            {
                var pStart = cursor < start ? start : cursor;
                var monthEnd = cursor.AddMonths(1).AddDays(-1);
                var pEnd = monthEnd > end ? end : monthEnd;
                list.Add(new PeriodCutoff(
                    pStart,
                    pEnd,
                    pEnd.ToString("MMM yyyy", CultureInfo.InvariantCulture),
                    $"MO-{pEnd:yyyyMM}"));
                cursor = cursor.AddMonths(1);
            }
            return list;
        }

        if (method.Equals("Weekly", StringComparison.OrdinalIgnoreCase))
        {
            var list = new List<PeriodCutoff>(54);
            var pStart = start;
            while (pStart <= end)
            {
                // Close each week on Sunday (or FY end if earlier).
                var daysUntilSunday = ((int)DayOfWeek.Sunday - (int)pStart.DayOfWeek + 7) % 7;
                var weekEnd = pStart.AddDays(daysUntilSunday);
                var pEnd = weekEnd > end ? end : weekEnd;
                list.Add(new PeriodCutoff(
                    pStart,
                    pEnd,
                    $"Wk {pEnd:dd.MM.yyyy}",
                    $"WK-{pEnd:yyyyMMdd}"));
                pStart = pEnd.AddDays(1);
            }
            return list;
        }

        return [new PeriodCutoff(start, end, "Year End", "YE")];
    }

    /// <summary>
    /// Computes future-safe periodic closing allocations for a single ledger across ordered
    /// period cutoffs.
    /// Rules:
    /// 1. If the ledger's net FY closing balance is already 0.00, returns all zeros (never
    ///    churns already-settled or previously closed ledgers).
    /// 2. Every non-zero period allocation has the EXACT SAME sign as the final FY closing
    ///    balance and never exceeds the balance available at that cutoff or prematurely
    ///    closes balances that a later Bank/Voucher settlement naturally offsets.
    /// 3. The sum of all period allocations equals the ledger's final FY closing balance.
    /// </summary>
    public static decimal[] ComputePeriodicAllocations(
        decimal openingBalance,
        IReadOnlyList<(DateTime Date, decimal SignedAmount)> movements,
        IReadOnlyList<PeriodCutoff> cutoffs)
    {
        var allocations = new decimal[cutoffs.Count];
        if (cutoffs.Count == 0) return allocations;

        var fyFrom = cutoffs[0].PeriodStart;
        var fyTo = cutoffs[^1].PeriodEnd;
        var sorted = (movements ?? [])
            .Where(m => m.Date.Date >= fyFrom && m.Date.Date <= fyTo && Math.Abs(m.SignedAmount) >= Tolerance)
            .OrderBy(m => m.Date.Date)
            .ToArray();

        var rawBalances = new decimal[cutoffs.Count];
        var running = Round(openingBalance);
        var idx = 0;
        for (var i = 0; i < cutoffs.Count; i++)
        {
            var end = cutoffs[i].PeriodEnd;
            while (idx < sorted.Length && sorted[idx].Date.Date <= end)
            {
                running = Round(running + sorted[idx].SignedAmount);
                idx++;
            }
            rawBalances[i] = running;
        }

        var finalClosing = rawBalances[^1];
        if (Math.Abs(finalClosing) < Tolerance)
            return allocations;

        var safeCeiling = new decimal[cutoffs.Count];
        if (finalClosing > 0m)
        {
            var minSoFar = finalClosing;
            for (var i = cutoffs.Count - 1; i >= 0; i--)
            {
                if (rawBalances[i] < minSoFar) minSoFar = rawBalances[i];
                safeCeiling[i] = minSoFar > 0m ? Round(minSoFar) : 0m;
            }
        }
        else
        {
            var maxSoFar = finalClosing;
            for (var i = cutoffs.Count - 1; i >= 0; i--)
            {
                if (rawBalances[i] > maxSoFar) maxSoFar = rawBalances[i];
                safeCeiling[i] = maxSoFar < 0m ? Round(maxSoFar) : 0m;
            }
        }

        var closedSoFar = 0m;
        for (var i = 0; i < cutoffs.Count; i++)
        {
            var delta = Round(safeCeiling[i] - closedSoFar);
            if (Math.Abs(delta) >= Tolerance)
            {
                allocations[i] = delta;
                closedSoFar = Round(closedSoFar + delta);
            }
        }

        return allocations;
    }

    public static IReadOnlyList<PeriodicCombinedPlan> BuildPeriodicPlans(
        long clientId,
        string financialYear,
        DateTime fyFrom,
        DateTime fyTo,
        string method,
        bool isJournalMode,
        string balancingLedger,
        IReadOnlyList<PeriodicLedgerSeries> series)
    {
        var cutoffs = BuildPeriodCutoffs(fyFrom, fyTo, method);
        if (cutoffs.Count == 0 || series is null || series.Count == 0)
            return [];

        var distinctSeries = series
            .Where(s => !string.IsNullOrWhiteSpace(s.LedgerName))
            .GroupBy(s => s.LedgerName.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToArray();

        // Precompute future-safe periodic allocations per ledger so each period closes
        // ONLY the share of that ledger's actual net FY closing balance that has permanently
        // arisen by PeriodEnd (never touching 0.00-closing ledgers and never creating fake
        // opposite-side refunds when a later Bank receipt/payment settles earlier invoices).
        var perLedgerAllocations = new (PeriodicLedgerSeries Series, decimal[] Allocations)[distinctSeries.Length];
        for (var s = 0; s < distinctSeries.Length; s++)
        {
            var item = distinctSeries[s];
            perLedgerAllocations[s] = (item, ComputePeriodicAllocations(item.OpeningBalance, item.Movements, cutoffs));
        }

        var result = new List<PeriodicCombinedPlan>();
        for (var i = 0; i < cutoffs.Count; i++)
        {
            var cutoff = cutoffs[i];
            var candidates = new List<CombinedClosureCandidate>();
            foreach (var (item, allocations) in perLedgerAllocations)
            {
                var bal = allocations[i];
                if (Math.Abs(bal) >= Tolerance)
                    candidates.Add(new CombinedClosureCandidate(item.LedgerName.Trim(), item.GroupName, bal));
            }

            if (candidates.Count == 0) continue;

            var plan = BuildPlan(clientId, financialYear, cutoff.PeriodEnd, isJournalMode, balancingLedger, candidates);
            if (plan.Legs.Count == 0) continue;

            result.Add(new PeriodicCombinedPlan(cutoff, plan));
        }

        return result;
    }

    public static CombinedClosurePlan BuildPlan(
        long clientId,
        string financialYear,
        DateTime closingDate,
        bool isJournalMode,
        string balancingLedger,
        IReadOnlyList<CombinedClosureCandidate> candidates)
    {
        var trimmedBalance = (balancingLedger ?? string.Empty).Trim();
        var legs = new List<CombinedClosureLeg>();
        var skipped = new List<(string LedgerName, string Reason)>();

        foreach (var candidate in (candidates ?? Array.Empty<CombinedClosureCandidate>())
                     .Where(c => !string.IsNullOrWhiteSpace(c.LedgerName))
                     .GroupBy(c => c.LedgerName.Trim(), StringComparer.OrdinalIgnoreCase)
                     .Select(g => g.First()))
        {
            var name = candidate.LedgerName.Trim();
            var group = (candidate.GroupName ?? string.Empty).Trim();
            var closing = Round(candidate.ClosingBalance);
            if (Math.Abs(closing) < Tolerance)
            {
                skipped.Add((name, "Closing balance is already zero."));
                continue;
            }

            if (!isJournalMode && (IsCashOrBankGroup(group) ||
                (trimmedBalance.Length > 0 && name.Equals(trimmedBalance, StringComparison.OrdinalIgnoreCase))))
            {
                skipped.Add((name, $"Cash mode cannot close {group} / Cash ledger against Cash."));
                continue;
            }

            // To close a Debit closing (+), reverse with Credit ("Cr").
            // To close a Credit closing (-), reverse with Debit ("Dr").
            var reverseDrCr = closing > 0m ? "Cr" : "Dr";
            legs.Add(new CombinedClosureLeg(name, group, Round(Math.Abs(closing)), reverseDrCr));
        }

        var totalDr = Round(legs.Where(l => l.DrCr == "Dr").Sum(l => l.Amount));
        var totalCr = Round(legs.Where(l => l.DrCr == "Cr").Sum(l => l.Amount));
        var netDiff = Round(totalDr - totalCr);
        var balancingAmt = Round(Math.Abs(netDiff));
        var needsBalancing = balancingAmt >= Tolerance;
        var balancingDrCr = !needsBalancing ? string.Empty : (netDiff > 0m ? "Cr" : "Dr");

        var error = string.Empty;
        if (legs.Count == 0)
        {
            error = "No eligible non-zero ledgers selected for the combined Year-End entry.";
        }
        else if (needsBalancing && trimmedBalance.Length == 0)
        {
            error = isJournalMode
                ? $"Selected Dr ({totalDr:N2}) and Cr ({totalCr:N2}) differ by {balancingAmt:N2}. Choose a Balancing / Opposite Journal Ledger to auto-balance."
                : "Cash Ledger could not be resolved from Cash Entry settings.";
        }
        else if (needsBalancing && isJournalMode &&
                 legs.Any(l => l.LedgerName.Equals(trimmedBalance, StringComparison.OrdinalIgnoreCase)))
        {
            error = $"Balancing Ledger '{trimmedBalance}' is also selected as a closing ledger while Net Difference is {balancingAmt:N2}. Uncheck it or choose a different Balancing Ledger.";
        }

        // In Cash mode:
        // - If Dr > Cr (netDiff > 0): net outflow => Payment (Cr Cash for netDiff)
        // - If Cr > Dr (netDiff < 0): net inflow => Receipt (Dr Cash for |netDiff|)
        // - If Dr == Cr (netDiff == 0): zero Cash impact => self-balanced multi-ledger Journal!
        var usesCashNetting = !isJournalMode && needsBalancing;
        var effectiveVoucherType = isJournalMode || !needsBalancing
            ? "Journal"
            : (netDiff > 0m ? "Payment" : "Receipt");

        var token = ComputeToken(clientId, financialYear, closingDate, effectiveVoucherType, trimmedBalance, legs);

        return new CombinedClosurePlan(
            legs,
            skipped,
            totalDr,
            totalCr,
            netDiff,
            balancingAmt,
            balancingDrCr,
            effectiveVoucherType,
            needsBalancing,
            usesCashNetting,
            token,
            error);
    }

    public static JournalVoucher BuildJournalVoucher(
        long clientId,
        string financialYear,
        DateTime closingDate,
        CombinedClosurePlan plan,
        string balancingLedger,
        string createdBy,
        string? periodLabel = null,
        string? periodCode = null,
        bool autoNarration = true,
        string? customNarration = null)
    {
        if (!string.IsNullOrEmpty(plan.Error))
            throw new InvalidOperationException(plan.Error);

        var date = closingDate.Date;
        var periodKey = GstJournalGenerationService.PeriodKey(date, "Monthly");
        var lines = new List<JournalLine>(plan.Legs.Count + (plan.NeedsBalancingLedger ? 1 : 0));
        var lineNo = 1;

        // Place Dr lines first, then Cr lines (standard Tally Journal order).
        foreach (var leg in plan.Legs.Where(l => l.DrCr == "Dr").OrderBy(l => l.LedgerName, StringComparer.OrdinalIgnoreCase))
        {
            lines.Add(new JournalLine
            {
                LineNumber = lineNo++,
                LedgerName = leg.LedgerName,
                Amount = leg.Amount,
                DrCr = "Dr",
                LineRole = "Advanced Closing"
            });
        }
        if (plan.NeedsBalancingLedger && plan.BalancingDrCr == "Dr")
        {
            lines.Add(new JournalLine
            {
                LineNumber = lineNo++,
                LedgerName = balancingLedger.Trim(),
                Amount = plan.BalancingAmount,
                DrCr = "Dr",
                LineRole = "Advanced Closing Auto-Balance"
            });
        }
        foreach (var leg in plan.Legs.Where(l => l.DrCr == "Cr").OrderBy(l => l.LedgerName, StringComparer.OrdinalIgnoreCase))
        {
            lines.Add(new JournalLine
            {
                LineNumber = lineNo++,
                LedgerName = leg.LedgerName,
                Amount = leg.Amount,
                DrCr = "Cr",
                LineRole = "Advanced Closing"
            });
        }
        if (plan.NeedsBalancingLedger && plan.BalancingDrCr == "Cr")
        {
            lines.Add(new JournalLine
            {
                LineNumber = lineNo++,
                LedgerName = balancingLedger.Trim(),
                Amount = plan.BalancingAmount,
                DrCr = "Cr",
                LineRole = "Advanced Closing Auto-Balance"
            });
        }

        var checkDr = Round(lines.Where(l => l.DrCr == "Dr").Sum(l => l.Amount));
        var checkCr = Round(lines.Where(l => l.DrCr == "Cr").Sum(l => l.Amount));
        if (Math.Abs(checkDr - checkCr) > Tolerance)
            throw new InvalidOperationException($"Combined Year-End Journal failed balance gate (Dr {checkDr:N2} vs Cr {checkCr:N2}).");

        var resolvedLabel = string.IsNullOrWhiteSpace(periodLabel) ? "Year End" : periodLabel.Trim();
        var resolvedCode = string.IsNullOrWhiteSpace(periodCode) ? "YE" : periodCode.Trim().ToUpperInvariant();
        var narration = autoNarration
            ? (plan.NeedsBalancingLedger
                ? $"Being {resolvedLabel.ToLowerInvariant()} combined closing adjustment of {plan.Legs.Count:N0} ledger(s) auto-balanced via {balancingLedger.Trim()} ({plan.BalancingAmount:N2} {plan.BalancingDrCr})."
                : $"Being {resolvedLabel.ToLowerInvariant()} combined self-balanced closing adjustment of {plan.Legs.Count:N0} ledger(s) ({checkDr:N2}).")
            : (customNarration ?? string.Empty).Trim();

        return new JournalVoucher
        {
            ClientId = clientId,
            FinancialYear = financialYear,
            PeriodKey = periodKey,
            PeriodLabel = GstJournalGenerationService.PeriodLabel(periodKey, "Monthly"),
            VoucherDate = date,
            VoucherNumber = $"ACLOSE-{resolvedCode}-{plan.DeterministicToken}",
            VoucherType = "Journal",
            Narration = narration,
            GenerationMode = "Manual",
            WorkflowStatus = "Ready",
            ReferenceNumber = $"{resolvedLabel} Multi-Ledger",
            SourceRunId = $"{CombinedJournalRunPrefix}{plan.DeterministicToken}",
            SourceJobId = "MULTI-001",
            CreatedBy = string.IsNullOrWhiteSpace(createdBy) ? Environment.UserName : createdBy,
            IsUserEdited = true,
            CreatedUtc = DateTime.UtcNow,
            UpdatedUtc = DateTime.UtcNow,
            Lines = lines
        };
    }

    public static IReadOnlyList<CashEntryRecord> BuildCashRecords(
        long clientId,
        string financialYear,
        DateTime closingDate,
        CombinedClosurePlan plan,
        string cashLedger,
        string createdBy,
        string? periodLabel = null,
        bool autoNarration = true,
        string? customNarration = null)
    {
        if (!string.IsNullOrEmpty(plan.Error))
            throw new InvalidOperationException(plan.Error);
        if (!plan.UsesCashNetting)
            throw new InvalidOperationException("Combined Cash voucher requires a non-zero net Cash balance; zero-net entries must be posted as a balanced Journal.");

        var date = closingDate.Date;
        var common = cashLedger.Trim();
        var runId = $"{CombinedCashRunPrefix}{plan.DeterministicToken}";
        var groupJobId = $"{CombinedCashJobPrefix}{plan.DeterministicToken}";
        var prefix = plan.EffectiveVoucherType.Equals("Payment", StringComparison.OrdinalIgnoreCase) ? "CMP" : "CMR";
        var reference = $"{prefix}-{plan.DeterministicToken}";
        var resolvedLabel = string.IsNullOrWhiteSpace(periodLabel) ? "year-end" : periodLabel.Trim().ToLowerInvariant();
        var narration = autoNarration
            ? $"Being {resolvedLabel} combined {plan.EffectiveVoucherType.ToLowerInvariant()} closing of {plan.Legs.Count:N0} ledger(s) (Net Cash {plan.BalancingAmount:N2} {plan.BalancingDrCr})."
            : (customNarration ?? string.Empty).Trim();

        var records = new List<CashEntryRecord>(plan.Legs.Count);
        var ordered = plan.Legs
            .OrderByDescending(l => l.DrCr == "Dr")
            .ThenBy(l => l.LedgerName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        for (var i = 0; i < ordered.Length; i++)
        {
            var leg = ordered[i];
            var isDr = leg.DrCr == "Dr";
            records.Add(new CashEntryRecord
            {
                ClientId = clientId,
                FinancialYear = financialYear,
                EntryDate = date,
                EntryLedger = leg.LedgerName,
                CommonLedger = common,
                MappedMasterLedger = leg.LedgerName,
                Narration = narration,
                Debit = isDr ? leg.Amount : 0m,
                Credit = isDr ? 0m : leg.Amount,
                SingleAmount = leg.Amount,
                SingleDrCr = isDr ? "Dr" : "Cr",
                VoucherType = plan.EffectiveVoucherType,
                WorkflowStatus = "Ready",
                Status = "Ready",
                EntryId = $"ACLOSE-MC-{plan.DeterministicToken}-{i + 1:D3}",
                ReferenceNumber = reference,
                SourceRunId = runId,
                SourceJobId = groupJobId,
                CreatedBy = string.IsNullOrWhiteSpace(createdBy) ? Environment.UserName : createdBy,
                IsUserEdited = true,
                UpdatedUtc = DateTime.UtcNow
            });
        }

        return records;
    }

    private static string ComputeToken(
        long clientId,
        string financialYear,
        DateTime date,
        string voucherType,
        string balancingLedger,
        IReadOnlyList<CombinedClosureLeg> legs)
    {
        var sb = new StringBuilder();
        sb.Append(clientId).Append('|').Append(financialYear.Trim()).Append('|')
          .Append(date.ToString("yyyyMMdd", CultureInfo.InvariantCulture)).Append('|')
          .Append(voucherType).Append('|').Append(balancingLedger.Trim().ToUpperInvariant());
        foreach (var leg in legs.OrderBy(l => l.LedgerName, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append('|').Append(leg.LedgerName.Trim().ToUpperInvariant())
              .Append(':').Append(leg.DrCr)
              .Append(':').Append(leg.Amount.ToString("0.00", CultureInfo.InvariantCulture));
        }
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash)[..8];
    }

    private static bool IsCashOrBankGroup(string groupName)
    {
        var key = new string((groupName ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
        return key is "CASHINHAND" or "BANKACCOUNTS" or "BANKODAC" or "BANKOCCAC";
    }

    private static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
}
