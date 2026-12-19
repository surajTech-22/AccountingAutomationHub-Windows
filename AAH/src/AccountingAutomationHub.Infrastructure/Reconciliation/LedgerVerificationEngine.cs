using System.Globalization;
using System.Text.RegularExpressions;
using AccountingAutomationHub.Application.Reconciliation;
using AccountingAutomationHub.Domain.Reconciliation;

namespace AccountingAutomationHub.Infrastructure.Reconciliation;

/// <summary>
/// Two-stage core Ledger Verification & 3-Way Reconciliation Engine:
/// Stage 1: Contra Loop Collapse -> Multi-Key Document/UTR/Date Matching (1->1, 1->Many, Many->1, +-1 Rounding)
///          -> Cross-Ledger Misclassification Scan -> Daily Running Balance & Monthly Closing Checks.
/// Stage 2: AAH vs Tally Sync Matrix -> Self-Learning Bucket Classification -> Waterfall Bridge (0.00 Proof).
/// </summary>
public sealed class LedgerVerificationEngine(
    IPartyStatementParser parser,
    IPartyLedgerBookSource bookSource,
    ILedgerVerificationRepository repository) : IPartyLedgerVerificationService
{
    private const decimal AmountTolerance = 0.05m;
    private const decimal RoundingTolerance = 1.50m;

    public async Task<LedgerVerificationResult> VerifyAsync(
        long clientId,
        string financialYear,
        string partyLedgerName,
        string statementFilePath,
        PartyStatementFormatProfile? profileOverride = null,
        StatementPerspective? perspectiveOverride = null,
        CancellationToken cancellationToken = default)
    {
        var statement = await parser.ParseAsync(statementFilePath, profileOverride, perspectiveOverride, cancellationToken)
            .ConfigureAwait(false);
        var books = bookSource.LoadPartyBookSnapshot(clientId, financialYear, partyLedgerName);
        var result = Reconcile(statement, books);
        try { repository.SaveVerificationSnapshot(result); } catch { /* best-effort snapshot cache */ }
        return result;
    }

    public string BuildNormalizedClusterKey(string? remarks, string? statementType, string? refTag) =>
        PartyStatementClusterHelper.BuildClusterKey(remarks, statementType, refTag);

    public LedgerVerificationResult Reconcile(ParsedPartyStatement statement, PartyBookLedgerSnapshot books)
    {
        var result = new LedgerVerificationResult
        {
            ClientId = books.ClientId,
            FinancialYear = books.FinancialYear,
            PartyLedgerName = books.PartyLedgerName,
            PartyGroup = books.PartyGroup,
            LinkedTallyCompany = books.LinkedTallyCompany,
            VerifiedUtc = DateTime.UtcNow,
            Statement = statement,
            AahOpeningBalance = books.AahOpeningBalance,
            AahClosingBalance = books.AahClosingBalance,
            TallyOpeningBalance = books.TallyOpeningBalance,
            TallyClosingBalance = books.TallyClosingBalance,
            StatementOpeningBalance = statement.OpeningBalanceSigned,
            StatementClosingBalance = statement.ClosingBalanceSigned,
            SecurityDepositBooksBalance = books.SecurityDepositAssetBalance,
            SecurityDepositBooksLedger = books.SecurityDepositAssetLedgerName
        };

        var vendorKey = !string.IsNullOrWhiteSpace(books.PartyGstin)
            ? books.PartyGstin
            : statement.FormatProfile.VendorNameKey;
        var learnedRules = repository.GetNarrationRules(vendorKey);

        // =========================================================================
        // STAGE 1A: Detect & collapse zero-net Contra Loops on Statement lines
        // =========================================================================
        var stmtLines = statement.Lines.ToList();
        foreach (var sl in stmtLines)
        {
            if (string.IsNullOrWhiteSpace(sl.NormalizedClusterKey))
                sl.NormalizedClusterKey = PartyStatementClusterHelper.BuildClusterKey(sl.Particulars, sl.StatementType, sl.RefTag);
            if (string.IsNullOrWhiteSpace(sl.ClusterLabel))
                sl.ClusterLabel = PartyStatementClusterHelper.BuildFriendlyClusterLabel(sl.Particulars, sl.StatementType, sl.RefTag);
        }
        var contraPairs = DetectContraLoopPairs(stmtLines);

        // =========================================================================
        // STAGE 1B: Multi-Key 3-Way Match (Statement <-> AAH Books <-> Tally XML)
        // =========================================================================
        var availableAah = books.AahEntries.ToList();
        var availableTally = books.TallyEntries.ToList();
        var usedAah = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedTally = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lineMatches = new List<LedgerVerificationLineMatch>(stmtLines.Count + 16);

        // Pass 1: Strong ID Matches (GST ODN / Tax Doc No, UTR / Pay Ref)
        var pass1Map = new Dictionary<int, (List<PartyLedgerBookEntry> Aah, List<PartyLedgerBookEntry> Tally, string Rule, decimal RoundDelta)>();
        foreach (var line in stmtLines)
        {
            if (contraPairs.ContainsKey(line.LineNumber)) continue;

            var matchedAah = FindStrongKeyMatches(line, availableAah, usedAah, out var aahRule, out var aahRound);
            var matchedTally = FindStrongKeyMatches(line, availableTally, usedTally, out var tallyRule, out var tallyRound);

            if (matchedAah.Count > 0 || matchedTally.Count > 0)
            {
                foreach (var a in matchedAah) usedAah.Add(a.EntryId);
                foreach (var t in matchedTally) usedTally.Add(t.EntryId);
                pass1Map[line.LineNumber] = (matchedAah, matchedTally, aahRule.Length > 0 ? aahRule : tallyRule, Math.Abs(aahRound) > 0.005m ? aahRound : tallyRound);
            }
        }

        // Pass 2: Date + Exact Amount (<= 7d), Subset 1->Many / Many->1, or Same-Month/31d Exact Amount Timing Match
        foreach (var line in stmtLines)
        {
            if (contraPairs.ContainsKey(line.LineNumber)) continue;
            if (pass1Map.TryGetValue(line.LineNumber, out var existing))
            {
                // Fill missing side if only one book matched in Pass 1!
                if (existing.Aah.Count == 0)
                {
                    var moreAah = FindFuzzyOrAmountMatches(line, availableAah, usedAah, out var r1, out var rd1);
                    if (moreAah.Count > 0) { foreach (var a in moreAah) usedAah.Add(a.EntryId); existing.Aah.AddRange(moreAah); }
                }
                if (existing.Tally.Count == 0)
                {
                    var moreTally = FindFuzzyOrAmountMatches(line, availableTally, usedTally, out var r2, out var rd2);
                    if (moreTally.Count > 0) { foreach (var t in moreTally) usedTally.Add(t.EntryId); existing.Tally.AddRange(moreTally); }
                }
                continue;
            }

            var mAah = FindFuzzyOrAmountMatches(line, availableAah, usedAah, out var ruleA, out var rndA);
            var mTally = FindFuzzyOrAmountMatches(line, availableTally, usedTally, out var ruleT, out var rndT);
            if (mAah.Count > 0 || mTally.Count > 0)
            {
                foreach (var a in mAah) usedAah.Add(a.EntryId);
                foreach (var t in mTally) usedTally.Add(t.EntryId);
                pass1Map[line.LineNumber] = (mAah, mTally, ruleA.Length > 0 ? ruleA : ruleT, Math.Abs(rndA) > 0.005m ? rndA : rndT);
            }
        }

        var partyKeywords = ExtractVendorTokens(books.PartyLedgerName);

        // Materialize every Statement line's 3-way alignment
        foreach (var line in stmtLines)
        {
            var rowKey = $"STMT-{line.LineNumber}";
            if (contraPairs.TryGetValue(line.LineNumber, out var contraPairId))
            {
                lineMatches.Add(new LedgerVerificationLineMatch
                {
                    RowKey = rowKey,
                    Date = line.Date,
                    StatementLine = line,
                    Status = LedgerMatchStatus.ContraLoop,
                    Bucket = DiscrepancyBucketKind.ContraSelfCancelling,
                    ContraPairGroupId = contraPairId,
                    MatchRule = "Auto-Paired Contra Loop (₹0 Net)",
                    NormalizedClusterKey = line.NormalizedClusterKey,
                    ClusterLabel = line.ClusterLabel,
                    OriginalNarration = BuildCleanOriginalNarration(line),
                    Note = $"Self-cancelling contra pair ({contraPairId})"
                });
                continue;
            }

            if (pass1Map.TryGetValue(line.LineNumber, out var m))
            {
                var hasAah = m.Aah.Count > 0;
                var hasTally = m.Tally.Count > 0;
                var crossHit = !hasAah ? FindCrossLedgerHit(line, books.OtherLedgerPaymentsAndReceipts, partyKeywords) : null;

                var status = hasAah && hasTally
                    ? (Math.Abs(m.RoundDelta) > 0.005m ? LedgerMatchStatus.MatchedRounding : LedgerMatchStatus.Matched3Way)
                    : crossHit is not null ? LedgerMatchStatus.CrossLedgerAlert
                    : (hasTally && !hasAah) || (hasAah && !hasTally && !string.IsNullOrWhiteSpace(books.LinkedTallyCompany))
                        ? LedgerMatchStatus.TallyAahMismatch
                        : hasAah ? LedgerMatchStatus.Matched3Way
                        : LedgerMatchStatus.MissingInBooks;

                var bucket = Math.Abs(m.RoundDelta) > 0.005m
                    ? DiscrepancyBucketKind.InvoiceRounding
                    : crossHit is not null ? DiscrepancyBucketKind.CrossLedgerMisclassification
                    : DiscrepancyBucketKind.Matched;

                // Note: If Statement & Tally matched 13,000 but AAH was in Drawings, keep CrossLedgerMisclassification bridge!
                var signedDiffVsAah = !hasAah
                    ? (line.BookDebit - line.BookCredit)
                    : m.RoundDelta;

                var matchRow = new LedgerVerificationLineMatch
                {
                    RowKey = rowKey,
                    Date = line.Date,
                    StatementLine = line,
                    AahEntries = m.Aah,
                    TallyEntries = m.Tally,
                    CrossLedgerHit = crossHit,
                    Status = status,
                    Bucket = bucket,
                    MatchRule = m.Rule,
                    RoundingDelta = m.RoundDelta,
                    SignedDifference = signedDiffVsAah,
                    NormalizedClusterKey = line.NormalizedClusterKey,
                    ClusterLabel = line.ClusterLabel,
                    SuggestedAction = crossHit is not null ? DirectVoucherActionKind.BankLedgerRemap : DirectVoucherActionKind.None,
                    SuggestedContraLedger = crossHit is not null ? books.PartyLedgerName : string.Empty,
                    OriginalNarration = BuildCleanOriginalNarration(line),
                    Note = crossHit is not null
                        ? $"Matched in Tally ({m.Tally.FirstOrDefault()?.DisplayDoc}); AAH has {crossHit.AmountLabel()} mapped to '{crossHit.MappedLedgerName}'"
                        : Math.Abs(m.RoundDelta) > 0.005m
                            ? $"Matched within ±₹1 rounding ({m.RoundDelta:+0.00;-0.00})"
                            : !hasTally && !string.IsNullOrWhiteSpace(books.LinkedTallyCompany)
                                ? "Matched in AAH Books; not yet synced/exported to Tally"
                                : m.Rule
                };
                lineMatches.Add(matchRow);
                continue;
            }

            // Unmatched Statement row -> check Cross-Ledger first, then classify by Learned Rules / Scheme Patterns!
            var cross = FindCrossLedgerHit(line, books.OtherLedgerPaymentsAndReceipts, partyKeywords);
            if (cross is not null)
            {
                lineMatches.Add(new LedgerVerificationLineMatch
                {
                    RowKey = rowKey,
                    Date = line.Date,
                    StatementLine = line,
                    CrossLedgerHit = cross,
                    Status = LedgerMatchStatus.CrossLedgerAlert,
                    Bucket = DiscrepancyBucketKind.CrossLedgerMisclassification,
                    MatchRule = "Cross-Ledger Candidate Match",
                    SignedDifference = line.BookDebit - line.BookCredit,
                    NormalizedClusterKey = line.NormalizedClusterKey,
                    ClusterLabel = line.ClusterLabel,
                    SuggestedAction = DirectVoucherActionKind.BankLedgerRemap,
                    SuggestedContraLedger = books.PartyLedgerName,
                    OriginalNarration = BuildCleanOriginalNarration(line),
                    Note = $"Found on {cross.Date:dd-MM-yyyy} in '{cross.MappedLedgerName}' ({cross.Narration})"
                });
                continue;
            }

            var (bucketKind, actionKind, suggestedContra) = ClassifyUnmatchedLine(line, learnedRules, books);
            lineMatches.Add(new LedgerVerificationLineMatch
            {
                RowKey = rowKey,
                Date = line.Date,
                StatementLine = line,
                Status = LedgerMatchStatus.MissingInBooks,
                Bucket = bucketKind,
                MatchRule = "Unmatched in Books & Tally",
                SignedDifference = line.BookDebit - line.BookCredit,
                NormalizedClusterKey = line.NormalizedClusterKey,
                ClusterLabel = line.ClusterLabel,
                SuggestedAction = actionKind,
                SuggestedContraLedger = suggestedContra,
                OriginalNarration = BuildCleanOriginalNarration(line),
                Note = BuildUnmatchedNote(bucketKind, line)
            });
        }

        // Remaining Books-only (AAH & Tally entries not matched to any Statement line)
        var unmatchedAah = availableAah.Where(a => !usedAah.Contains(a.EntryId)).ToList();
        var unmatchedTally = availableTally.Where(t => !usedTally.Contains(t.EntryId)).ToList();
        var pairedBookOnlyTally = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var a in unmatchedAah)
        {
            var tMatch = unmatchedTally.FirstOrDefault(t =>
                !pairedBookOnlyTally.Contains(t.EntryId) &&
                Math.Abs(t.Date.Date.Subtract(a.Date.Date).TotalDays) <= 5 &&
                Math.Abs((t.Debit - t.Credit) - (a.Debit - a.Credit)) <= AmountTolerance);
            if (tMatch is not null) pairedBookOnlyTally.Add(tMatch.EntryId);

            lineMatches.Add(new LedgerVerificationLineMatch
            {
                RowKey = $"BOOK-{a.EntryId}",
                Date = a.Date,
                AahEntries = [a],
                TallyEntries = tMatch is not null ? [tMatch] : [],
                Status = LedgerMatchStatus.MissingInStatement,
                Bucket = DiscrepancyBucketKind.OtherDifference,
                MatchRule = tMatch is not null ? "In AAH & Tally (Not on Statement)" : "In AAH Only (Not on Statement)",
                SignedDifference = -(a.Debit - a.Credit),
                OriginalNarration = a.Narration,
                Note = $"{a.DisplayDoc} not reflected on Party Statement"
            });
        }

        foreach (var t in unmatchedTally.Where(t => !pairedBookOnlyTally.Contains(t.EntryId)))
        {
            lineMatches.Add(new LedgerVerificationLineMatch
            {
                RowKey = $"TALLY-{t.EntryId}",
                Date = t.Date,
                TallyEntries = [t],
                Status = LedgerMatchStatus.TallyAahMismatch,
                Bucket = DiscrepancyBucketKind.TallyAahSyncDrift,
                MatchRule = "In Tally XML Only (Missing in AAH & Statement)",
                SuggestedAction = DirectVoucherActionKind.InspectTallyVoucher,
                OriginalNarration = t.Narration,
                Note = $"{t.DisplayDoc} (MasterId {t.MasterId}) exists in Tally ({LedgerBalanceTextFormatter.FormatSigned(t.Debit - t.Credit)}) but is absent from AAH Books"
            });
        }

        result.LineMatches = lineMatches.OrderBy(m => m.Date).ThenBy(m => m.RowKey).ToList();

        // =========================================================================
        // STAGE 1C & 1D: Daily Running Balance + Monthly Closing Verification (Apr->Mar)
        // =========================================================================
        result.DailyRows = BuildDailyComparison(statement, books);
        result.MonthlyRows = BuildMonthlyComparison(statement, books);

        // =========================================================================
        // STAGE 2: Clusters, Reconciliation Waterfall Bridge & Summary Metrics
        // =========================================================================
        result.SimilarClusters = BuildPeriodEntryClusters(result.LineMatches);
        result.BridgeBuckets = BuildBridgeBuckets(result);

        result.Matched3WayCount = result.LineMatches.Count(m => m.Status == LedgerMatchStatus.Matched3Way);
        result.MatchedRoundingCount = result.LineMatches.Count(m => m.Status == LedgerMatchStatus.MatchedRounding);
        result.ContraLoopCount = result.LineMatches.Count(m => m.Status == LedgerMatchStatus.ContraLoop);
        result.CrossLedgerAlertCount = result.LineMatches.Count(m => m.Status == LedgerMatchStatus.CrossLedgerAlert);
        result.TallyAahMismatchCount = result.LineMatches.Count(m => m.Status == LedgerMatchStatus.TallyAahMismatch);
        result.ActionRequiredCount = result.LineMatches.Count(m => m.Status is LedgerMatchStatus.MissingInBooks or LedgerMatchStatus.CrossLedgerAlert && !m.IsResolved);

        result.ExplainedBridgeTotal = Math.Round(result.BridgeBuckets.Sum(b => b.SignedAdjustmentDelta), 2, MidpointRounding.AwayFromZero);
        result.UnexplainedDifference = Math.Round(
            (result.AahOpeningBalance - result.StatementOpeningBalance) == 0m
                ? (result.AahClosingBalance + result.ExplainedBridgeTotal) - result.StatementClosingBalance
                : (result.AahClosingBalance - (result.AahOpeningBalance - result.StatementOpeningBalance) + result.ExplainedBridgeTotal) - result.StatementClosingBalance,
            2,
            MidpointRounding.AwayFromZero);

        return result;
    }

    private static Dictionary<int, string> DetectContraLoopPairs(List<ParsedStatementLine> lines)
    {
        var paired = new Dictionary<int, string>();
        var groupCounter = 1;

        void TryPairByClusterKeys(string keyA, string keyB, string prefix, bool allowSubsetSum)
        {
            var listA = lines.Where(l => !paired.ContainsKey(l.LineNumber) && l.NormalizedClusterKey.Contains(keyA, StringComparison.OrdinalIgnoreCase)).ToList();
            var listB = lines.Where(l => !paired.ContainsKey(l.LineNumber) && l.NormalizedClusterKey.Contains(keyB, StringComparison.OrdinalIgnoreCase)).ToList();
            var usedB = new HashSet<int>();

            // Exact 1-to-1 amount pairs first (works cleanly for Parked A/C Holds & 194R Scheme gross-ups!)
            foreach (var a in listA)
            {
                var amtA = a.BookDebit > 0 ? a.BookDebit : a.BookCredit;
                var b = listB.FirstOrDefault(x =>
                    !usedB.Contains(x.LineNumber) &&
                    Math.Abs((x.BookDebit > 0 ? x.BookDebit : x.BookCredit) - amtA) <= AmountTolerance &&
                    ((a.BookDebit > 0 && x.BookCredit > 0) || (a.BookCredit > 0 && x.BookDebit > 0)));
                if (b is not null)
                {
                    usedB.Add(b.LineNumber);
                    var tag = $"{prefix}-{groupCounter++}";
                    paired[a.LineNumber] = tag;
                    paired[b.LineNumber] = tag;
                }
            }

            if (!allowSubsetSum) return;

            // Total-pool self-cancellation (e.g., Shree 54,000 + 1,000 AMT TRF TO SD <-> 55,000 SD ADJUSTED)
            var remA = listA.Where(l => !paired.ContainsKey(l.LineNumber)).ToList();
            var remB = listB.Where(l => !paired.ContainsKey(l.LineNumber)).ToList();
            if (remA.Count > 0 && remB.Count > 0)
            {
                var sumA = remA.Sum(x => x.BookCredit - x.BookDebit);
                var sumB = remB.Sum(x => x.BookCredit - x.BookDebit);
                if (Math.Abs(sumA + sumB) <= AmountTolerance)
                {
                    var tag = $"{prefix}-{groupCounter++}";
                    foreach (var x in remA) paired[x.LineNumber] = tag;
                    foreach (var x in remB) paired[x.LineNumber] = tag;
                }
            }
        }

        TryPairByClusterKeys("PARKED_AC_HOLD", "PARKED_AC_RELEASE", "PARKED", allowSubsetSum: false);
        TryPairByClusterKeys("SD_TRF_TO_DEPOSIT", "SD_ADJUST_OR_TRF_OUT", "SD-LOOP", allowSubsetSum: true);

        // Pair 194R Perquisite CRN <-> DRN (same NormalizedClusterKey = PERQUISITE_194R_SCHEME on opposite sides)
        var perq = lines.Where(l => !paired.ContainsKey(l.LineNumber) && l.NormalizedClusterKey.Contains("PERQUISITE_194R_SCHEME", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var crn in perq.Where(x => x.BookDebit > 0))
        {
            var drn = perq.FirstOrDefault(x => !paired.ContainsKey(x.LineNumber) && x.BookCredit > 0 && Math.Abs(x.BookCredit - crn.BookDebit) <= AmountTolerance);
            if (drn is not null)
            {
                var tag = $"194R-PAIR-{groupCounter++}";
                paired[crn.LineNumber] = tag;
                paired[drn.LineNumber] = tag;
            }
        }

        return paired;
    }

    private static List<PartyLedgerBookEntry> FindStrongKeyMatches(
        ParsedStatementLine line,
        List<PartyLedgerBookEntry> pool,
        HashSet<string> usedIds,
        out string rule,
        out decimal roundingDelta)
    {
        rule = string.Empty;
        roundingDelta = 0m;
        var isStmtBookDebit = line.BookDebit > 0m;
        var stmtAmt = isStmtBookDebit ? line.BookDebit : line.BookCredit;
        if (stmtAmt <= 0m) return [];

        // 1. ODN / GST Invoice or Credit Note Doc Key (must come from ODN/DocNo, never PCC remarks!)
        var odnKey = NormalizeAlnum(line.OdnOrTaxDocNo);
        if (odnKey.Length >= 5)
        {
            var cands = pool.Where(b => !usedIds.Contains(b.EntryId) && SameSide(b, isStmtBookDebit) &&
                                        (b.DocumentKey.Equals(odnKey, StringComparison.OrdinalIgnoreCase) ||
                                         NormalizeAlnum(b.VoucherNumber).Equals(odnKey, StringComparison.OrdinalIgnoreCase) ||
                                         NormalizeAlnum(b.ReferenceNumber).Equals(odnKey, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(b => Math.Abs((isStmtBookDebit ? b.Debit : b.Credit) - stmtAmt))
                .ToList();

            var exact = cands.FirstOrDefault(b => Math.Abs((isStmtBookDebit ? b.Debit : b.Credit) - stmtAmt) <= AmountTolerance);
            if (exact is not null)
            {
                rule = $"Exact Doc Key ({line.OdnOrTaxDocNo})";
                return [exact];
            }

            // Rounded invoice check (+- 1.50 INR whole-rupee rounding!)
            var rounded = cands.FirstOrDefault(b => Math.Abs((isStmtBookDebit ? b.Debit : b.Credit) - stmtAmt) <= RoundingTolerance);
            if (rounded is not null)
            {
                var bookAmt = isStmtBookDebit ? rounded.Debit : rounded.Credit;
                roundingDelta = Math.Round((isStmtBookDebit ? stmtAmt - bookAmt : bookAmt - stmtAmt), 2, MidpointRounding.AwayFromZero);
                rule = $"Doc Key + Rounding ({line.OdnOrTaxDocNo})";
                return [rounded];
            }
        }

        // 2. Payment / UTR / IMPS / NEFT / Razorpay ref key
        var payKey = NormalizeAlnum(line.PaymentRef);
        if (payKey.Length >= 6)
        {
            var exact = pool.FirstOrDefault(b =>
                !usedIds.Contains(b.EntryId) &&
                SameSide(b, isStmtBookDebit) &&
                Math.Abs((isStmtBookDebit ? b.Debit : b.Credit) - stmtAmt) <= AmountTolerance &&
                (NormalizeAlnum(b.ReferenceNumber).Contains(payKey, StringComparison.OrdinalIgnoreCase) ||
                 NormalizeAlnum(b.Narration).Contains(payKey, StringComparison.OrdinalIgnoreCase)));
            if (exact is not null)
            {
                rule = $"Payment Ref / UTR ({line.PaymentRef})";
                return [exact];
            }
        }

        return [];
    }

    private static List<PartyLedgerBookEntry> FindFuzzyOrAmountMatches(
        ParsedStatementLine line,
        List<PartyLedgerBookEntry> pool,
        HashSet<string> usedIds,
        out string rule,
        out decimal roundingDelta)
    {
        rule = string.Empty;
        roundingDelta = 0m;
        var isStmtBookDebit = line.BookDebit > 0m;
        var stmtAmt = isStmtBookDebit ? line.BookDebit : line.BookCredit;
        if (stmtAmt <= 0m) return [];

        // Do not auto-fuzzy-match explicit non-GST commercial discounts/schemes/transfers against unrelated books items
        if (line.RefTag.Equals("PCC", StringComparison.OrdinalIgnoreCase) ||
            line.NormalizedClusterKey.Contains("SD_", StringComparison.OrdinalIgnoreCase) ||
            line.NormalizedClusterKey.Contains("TDS_", StringComparison.OrdinalIgnoreCase) ||
            line.NormalizedClusterKey.Contains("TOUR_SCHEME", StringComparison.OrdinalIgnoreCase) ||
            line.NormalizedClusterKey.Contains("PARKED_AC", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var cands = pool
            .Where(b => !usedIds.Contains(b.EntryId) && SameSide(b, isStmtBookDebit))
            .Select(b => (Entry: b, Amt: isStmtBookDebit ? b.Debit : b.Credit, DayDiff: Math.Abs((b.Date.Date - line.Date.Date).TotalDays)))
            .ToList();

        // 1. Exact amount within +-5 days
        var nearExact = cands
            .Where(x => Math.Abs(x.Amt - stmtAmt) <= AmountTolerance && x.DayDiff <= 5.0)
            .OrderBy(x => x.DayDiff)
            .FirstOrDefault();
        if (nearExact.Entry is not null)
        {
            rule = nearExact.DayDiff == 0 ? "Exact Date + Amount" : $"Exact Amount (±{nearExact.DayDiff:0}d)";
            return [nearExact.Entry];
        }

        // 2. Same-date (or +-2d) Many-to-One split entries summing to Statement amount
        var sameDaySplits = cands.Where(x => x.DayDiff <= 1.0 && x.Amt < stmtAmt).OrderBy(x => x.Amt).ToList();
        if (sameDaySplits.Count >= 2 && sameDaySplits.Count <= 6)
        {
            var sum = sameDaySplits.Sum(x => x.Amt);
            if (Math.Abs(sum - stmtAmt) <= AmountTolerance)
            {
                rule = $"Many→1 Exact Date Split ({sameDaySplits.Count} entries)";
                return sameDaySplits.Select(x => x.Entry).ToList();
            }
        }

        // 3. Date-shifted within 31 days (month/clearing timing difference) for same exact amount (if uniquely matched)
        var monthShift = cands.Where(x => Math.Abs(x.Amt - stmtAmt) <= AmountTolerance && x.DayDiff <= 31.0)
            .OrderBy(x => x.DayDiff)
            .ToList();
        if (monthShift.Count == 1)
        {
            rule = $"Month-Timing Exact Amount (±{monthShift[0].DayDiff:0}d)";
            return [monthShift[0].Entry];
        }

        return [];
    }

    private static CrossLedgerCandidateEntry? FindCrossLedgerHit(
        ParsedStatementLine line,
        List<CrossLedgerCandidateEntry> otherPool,
        string[] partyTokens)
    {
        if (otherPool.Count == 0) return null;
        var wantDebit = line.BookDebit > 0m;
        var amt = wantDebit ? line.BookDebit : line.BookCredit;
        if (amt <= 0m) return null;
        var payKey = NormalizeAlnum(line.PaymentRef);

        return otherPool
            .Where(c => Math.Abs((wantDebit ? c.Debit : c.Credit) - amt) <= AmountTolerance)
            .Where(c => Math.Abs((c.Date.Date - line.Date.Date).TotalDays) <= 5.0)
            .Where(c =>
                (payKey.Length >= 6 && NormalizeAlnum(c.ReferenceNumber + c.Narration).Contains(payKey, StringComparison.OrdinalIgnoreCase)) ||
                partyTokens.Any(tok => c.Narration.Contains(tok, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(c => Math.Abs((c.Date.Date - line.Date.Date).TotalDays))
            .FirstOrDefault();
    }

    private static (DiscrepancyBucketKind Bucket, DirectVoucherActionKind Action, string ContraLedger) ClassifyUnmatchedLine(
        ParsedStatementLine line,
        IReadOnlyList<PartyStatementNarrationRule> learnedRules,
        PartyBookLedgerSnapshot books)
    {
        var learned = learnedRules.FirstOrDefault(r =>
            r.NormalizedPattern.Equals(line.NormalizedClusterKey, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(r.StatementVoucherType) || r.StatementVoucherType.Equals(line.StatementType, StringComparison.OrdinalIgnoreCase)));
        if (learned is not null)
            return (learned.Bucket, learned.ActionKind, learned.TargetLedger);

        var k = line.NormalizedClusterKey;
        if (k.Contains("SD_INTEREST", StringComparison.OrdinalIgnoreCase))
            return (DiscrepancyBucketKind.SecurityDepositInterest, DirectVoucherActionKind.JournalVoucher, "Security Interest Received");
        if (k.Contains("TDS_", StringComparison.OrdinalIgnoreCase))
            return (DiscrepancyBucketKind.TdsDeduction, DirectVoucherActionKind.JournalVoucher, "TDS Receivable");
        if (k.Contains("SD_ADJUST_OR_TRF_OUT", StringComparison.OrdinalIgnoreCase) || k.Contains("SD_TRF_TO_DEPOSIT", StringComparison.OrdinalIgnoreCase))
            return (DiscrepancyBucketKind.SecurityDepositTransfer, DirectVoucherActionKind.JournalVoucher, books.SecurityDepositAssetLedgerName.Length > 0 ? books.SecurityDepositAssetLedgerName : "Security Deposit");
        if (k.Contains("PARKED_AC", StringComparison.OrdinalIgnoreCase))
            return (DiscrepancyBucketKind.ParkedGstHoldCarryover, DirectVoucherActionKind.JournalVoucher, "Discount Received");
        if (line.RefTag.Equals("PCC", StringComparison.OrdinalIgnoreCase) ||
            k.Contains("DISC", StringComparison.OrdinalIgnoreCase) ||
            k.Contains("RATE_DIFF", StringComparison.OrdinalIgnoreCase) ||
            k.Contains("REBATE", StringComparison.OrdinalIgnoreCase) ||
            k.Contains("TOUR_SCHEME", StringComparison.OrdinalIgnoreCase) ||
            k.Contains("TRF_TO_SSD", StringComparison.OrdinalIgnoreCase))
            return (DiscrepancyBucketKind.NonGstCommercialDiscount, DirectVoucherActionKind.JournalVoucher, "Discount Received");
        if (line.StatementType is "INV" or "INC")
            return (DiscrepancyBucketKind.MissingPurchaseOrSale, DirectVoucherActionKind.PurchaseOrDebitNote, "Purchase Accounts");
        if (line.StatementType is "BR" or "CR")
            return (DiscrepancyBucketKind.MissingPaymentOrReceipt, DirectVoucherActionKind.CashOrPaymentReceipt, "Cash");

        return (DiscrepancyBucketKind.OtherDifference, DirectVoucherActionKind.JournalVoucher, "Discount Received");
    }

    private static string BuildUnmatchedNote(DiscrepancyBucketKind bucket, ParsedStatementLine line) => bucket switch
    {
        DiscrepancyBucketKind.NonGstCommercialDiscount => $"Non-GST Commercial / {line.ClusterLabel} (not in GSTR-2B)",
        DiscrepancyBucketKind.ParkedGstHoldCarryover => "Prior-period / unresolved SPL GL Parked GST Hold release",
        DiscrepancyBucketKind.SecurityDepositTransfer => "Security Deposit ↔ Trading adjustment",
        DiscrepancyBucketKind.SecurityDepositInterest => "Security Deposit Interest credit",
        DiscrepancyBucketKind.TdsDeduction => "TDS deduction (194A / 194R) by party",
        DiscrepancyBucketKind.MissingPurchaseOrSale => "Missing invoice/tax document in AAH & Tally",
        DiscrepancyBucketKind.MissingPaymentOrReceipt => "Unrecorded payment/receipt",
        _ => "Unmatched statement entry"
    };

    private static List<DailyBalanceComparisonRow> BuildDailyComparison(ParsedPartyStatement stmt, PartyBookLedgerSnapshot books)
    {
        var allDates = stmt.Lines.Select(l => l.Date.Date)
            .Concat(books.AahEntries.Select(e => e.Date.Date))
            .Concat(books.TallyEntries.Select(t => t.Date.Date))
            .Distinct()
            .OrderBy(d => d)
            .ToList();

        var stmtByDate = stmt.Lines.ToLookup(l => l.Date.Date);
        var aahByDate = books.AahEntries.ToLookup(e => e.Date.Date);
        var tallyByDate = books.TallyEntries.ToLookup(t => t.Date.Date);

        var rows = new List<DailyBalanceComparisonRow>(allDates.Count + 1);
        decimal stmtRun = stmt.OpeningBalanceSigned;
        decimal aahRun = books.AahOpeningBalance;
        decimal tallyRun = books.TallyOpeningBalance;

        var obDate = stmt.PeriodFrom ?? (allDates.Count > 0 ? allDates[0] : DateTime.Today);
        rows.Add(new DailyBalanceComparisonRow
        {
            Date = obDate,
            StatementRunningBalance = stmtRun,
            AahRunningBalance = aahRun,
            TallyRunningBalance = tallyRun,
            Status = Math.Abs(stmtRun - aahRun) <= AmountTolerance && Math.Abs(aahRun - tallyRun) <= AmountTolerance
                ? LedgerMatchStatus.Matched3Way
                : LedgerMatchStatus.TallyAahMismatch,
            Note = "Opening Balance Brought Forward"
        });

        foreach (var d in allDates)
        {
            var sLines = stmtByDate[d].ToArray();
            var aLines = aahByDate[d].ToArray();
            var tLines = tallyByDate[d].ToArray();

            var sDr = sLines.Sum(x => x.BookDebit);
            var sCr = sLines.Sum(x => x.BookCredit);
            var aDr = aLines.Sum(x => x.Debit);
            var aCr = aLines.Sum(x => x.Credit);
            var tDr = tLines.Sum(x => x.Debit);
            var tCr = tLines.Sum(x => x.Credit);

            stmtRun = Math.Round(stmtRun + sDr - sCr, 2, MidpointRounding.AwayFromZero);
            aahRun = Math.Round(aahRun + aDr - aCr, 2, MidpointRounding.AwayFromZero);
            tallyRun = Math.Round(tallyRun + tDr - tCr, 2, MidpointRounding.AwayFromZero);

            var dayNetMatch = Math.Abs((sDr - sCr) - (aDr - aCr)) <= AmountTolerance &&
                              Math.Abs((tDr - tCr) - (aDr - aCr)) <= AmountTolerance;
            var tallyDiff = Math.Abs(tDr - aDr) > AmountTolerance || Math.Abs(tCr - aCr) > AmountTolerance;

            rows.Add(new DailyBalanceComparisonRow
            {
                Date = d,
                StatementDebit = sDr,
                StatementCredit = sCr,
                StatementRunningBalance = stmtRun,
                AahDebit = aDr,
                AahCredit = aCr,
                AahRunningBalance = aahRun,
                TallyDebit = tDr,
                TallyCredit = tCr,
                TallyRunningBalance = tallyRun,
                Status = dayNetMatch ? LedgerMatchStatus.Matched3Way : tallyDiff ? LedgerMatchStatus.TallyAahMismatch : LedgerMatchStatus.MissingInBooks,
                Note = dayNetMatch
                    ? "Daily Debit/Credit movement aligned 3-Way"
                    : tallyDiff
                        ? $"Daily AAH vs Tally differs by {LedgerBalanceTextFormatter.FormatSigned((tDr - tCr) - (aDr - aCr))}"
                        : string.Join("; ", sLines.Select(x => x.ClusterLabel).Distinct().Take(2))
            });
        }

        return rows;
    }

    private static List<MonthlyClosingVerificationRow> BuildMonthlyComparison(ParsedPartyStatement stmt, PartyBookLedgerSnapshot books)
    {
        var allMonths = stmt.Lines.Select(l => new DateTime(l.Date.Year, l.Date.Month, 1))
            .Concat(books.AahEntries.Select(e => new DateTime(e.Date.Year, e.Date.Month, 1)))
            .Concat(books.TallyEntries.Select(t => new DateTime(t.Date.Year, t.Date.Month, 1)))
            .Distinct()
            .OrderBy(d => d)
            .ToList();

        var rows = new List<MonthlyClosingVerificationRow>(allMonths.Count);
        decimal sOb = stmt.OpeningBalanceSigned;
        decimal aOb = books.AahOpeningBalance;
        decimal tOb = books.TallyOpeningBalance;

        foreach (var m in allMonths)
        {
            var sMonth = stmt.Lines.Where(l => l.Date.Year == m.Year && l.Date.Month == m.Month).ToArray();
            var aMonth = books.AahEntries.Where(e => e.Date.Year == m.Year && e.Date.Month == m.Month).ToArray();
            var tMonth = books.TallyEntries.Where(t => t.Date.Year == m.Year && t.Date.Month == m.Month).ToArray();

            var sDr = sMonth.Sum(x => x.BookDebit);
            var sCr = sMonth.Sum(x => x.BookCredit);
            var aDr = aMonth.Sum(x => x.Debit);
            var aCr = aMonth.Sum(x => x.Credit);
            var tDr = tMonth.Sum(x => x.Debit);
            var tCr = tMonth.Sum(x => x.Credit);

            var sClose = Math.Round(sOb + sDr - sCr, 2, MidpointRounding.AwayFromZero);
            var aClose = Math.Round(aOb + aDr - aCr, 2, MidpointRounding.AwayFromZero);
            var tClose = Math.Round(tOb + tDr - tCr, 2, MidpointRounding.AwayFromZero);

            var movementMatch = Math.Abs((sDr - sCr) - (aDr - aCr)) <= 2.00m; // allows minor monthly invoice rounding
            var closingMatch = Math.Abs(sClose - aClose) <= 2.00m;
            var tallyMatch = Math.Abs(tDr - aDr) <= AmountTolerance && Math.Abs(tCr - aCr) <= AmountTolerance;
            var datesDifferInsideMonth = movementMatch && sMonth.Length > 0 && aMonth.Length > 0 &&
                !sMonth.Select(x => x.Date.Date).OrderBy(x => x).SequenceEqual(aMonth.Select(x => x.Date.Date).OrderBy(x => x));

            var badge = movementMatch && closingMatch
                ? (datesDifferInsideMonth ? "Month Matched (Date Timing)" : "Month Matched (Green)")
                : movementMatch
                    ? "Month Movement Matched"
                    : !tallyMatch
                        ? $"AAH ≠ Tally ({LedgerBalanceTextFormatter.FormatSigned((tDr - tCr) - (aDr - aCr))})"
                        : $"Month Diff ({LedgerBalanceTextFormatter.FormatSigned((sDr - sCr) - (aDr - aCr))})";

            rows.Add(new MonthlyClosingVerificationRow
            {
                YearMonth = m.ToString("yyyy-MM"),
                MonthLabel = m.ToString("MMM-yyyy", CultureInfo.InvariantCulture),
                StatementOpening = sOb,
                StatementDebit = sDr,
                StatementCredit = sCr,
                StatementClosing = sClose,
                AahOpening = aOb,
                AahDebit = aDr,
                AahCredit = aCr,
                AahClosing = aClose,
                TallyOpening = tOb,
                TallyDebit = tDr,
                TallyCredit = tCr,
                TallyClosing = tClose,
                MovementMatchedBetweenStmtAndAah = movementMatch,
                ClosingMatchedBetweenStmtAndAah = closingMatch,
                DateVarianceOnly = datesDifferInsideMonth,
                TallyMatchesAah = tallyMatch,
                StatusBadge = badge,
                Note = movementMatch
                    ? "Monthly Debit/Credit totals verified cleanly"
                    : string.Join(", ", sMonth.Select(x => x.ClusterLabel).Distinct().Take(3))
            });

            sOb = sClose;
            aOb = aClose;
            tOb = tClose;
        }

        return rows;
    }

    private static List<PeriodEntryCluster> BuildPeriodEntryClusters(List<LedgerVerificationLineMatch> matches)
    {
        return matches
            .Where(m => m.Status is LedgerMatchStatus.MissingInBooks or LedgerMatchStatus.CrossLedgerAlert && m.StatementLine is not null)
            .GroupBy(m => $"{m.NormalizedClusterKey}|{m.Bucket}")
            .Select(g =>
            {
                var first = g.First();
                return new PeriodEntryCluster
                {
                    NormalizedKey = first.NormalizedClusterKey,
                    DisplayName = $"{first.ClusterLabel} ({g.Count()} entries across period)",
                    Bucket = first.Bucket,
                    SuggestedAction = first.SuggestedAction,
                    SuggestedContraLedger = first.SuggestedContraLedger,
                    RowKeys = g.Select(x => x.RowKey).ToList(),
                    TotalBookDebit = g.Sum(x => x.StatementLine?.BookDebit ?? 0m),
                    TotalBookCredit = g.Sum(x => x.StatementLine?.BookCredit ?? 0m),
                    SampleNarration = first.OriginalNarration
                };
            })
            .OrderByDescending(c => Math.Abs(c.NetSignedAmount))
            .ToList();
    }

    private static List<ReconciliationBridgeBucket> BuildBridgeBuckets(LedgerVerificationResult result)
    {
        var buckets = new List<ReconciliationBridgeBucket>();

        // 1. Invoice Rounding Bucket (sum of SignedDifference across MatchedRounding rows)
        var roundingRows = result.LineMatches.Where(m => m.Status == LedgerMatchStatus.MatchedRounding && Math.Abs(m.RoundingDelta) > 0m).ToArray();
        if (roundingRows.Length > 0)
        {
            var sumRnd = Math.Round(roundingRows.Sum(r => r.RoundingDelta), 2, MidpointRounding.AwayFromZero);
            if (Math.Abs(sumRnd) > 0m)
            {
                buckets.Add(new ReconciliationBridgeBucket
                {
                    BucketKey = "BRIDGE-ROUNDING",
                    Bucket = DiscrepancyBucketKind.InvoiceRounding,
                    Title = $"Whole-Rupee Invoice Rounding ({roundingRows.Length} matched invoices)",
                    EntryCount = roundingRows.Length,
                    SignedAdjustmentDelta = sumRnd,
                    SuggestedAction = DirectVoucherActionKind.JournalVoucher,
                    SuggestedContraLedger = "Discount Received",
                    RepresentativeDate = roundingRows.Last().Date,
                    OriginalNarration = $"Invoice rounding off across {roundingRows.Length} matched bills",
                    RowKeys = roundingRows.Select(r => r.RowKey).ToList()
                });
            }
        }

        // 2. Group remaining discrepancies cleanly by DiscrepancyBucketKind + Cluster
        var actionable = result.LineMatches
            .Where(m => m.Status is LedgerMatchStatus.CrossLedgerAlert or LedgerMatchStatus.MissingInBooks or LedgerMatchStatus.MissingInStatement)
            .GroupBy(m => m.Bucket == DiscrepancyBucketKind.CrossLedgerMisclassification
                ? $"CROSS|{m.RowKey}"
                : $"BUCKET|{m.Bucket}");

        foreach (var g in actionable)
        {
            var first = g.First();
            var netDelta = Math.Round(g.Sum(x => x.SignedDifference), 2, MidpointRounding.AwayFromZero);
            if (Math.Abs(netDelta) < 0.005m) continue;

            var grossDr = g.Sum(x => x.StatementLine?.BookDebit ?? 0m);
            var grossCr = g.Sum(x => x.StatementLine?.BookCredit ?? 0m);
            var title = first.Bucket switch
            {
                DiscrepancyBucketKind.CrossLedgerMisclassification =>
                    $"Misclassified Entry in '{first.CrossLedgerHit?.MappedLedgerName}' ({first.Date:dd-MM-yyyy} • {first.CrossLedgerHit?.ReferenceNumber})",
                DiscrepancyBucketKind.NonGstCommercialDiscount =>
                    $"Non-GST Commercial Discounts / Schemes ({g.Count()} items: Dr {grossDr:N2} / Cr {grossCr:N2})",
                DiscrepancyBucketKind.ParkedGstHoldCarryover =>
                    $"SPL GL Parked A/C (Circular 212/6/2024-GST) Carryover ({g.Count()} items)",
                DiscrepancyBucketKind.SecurityDepositTransfer =>
                    $"Security Deposit ↔ Trading Transfers ({g.Count()} items)",
                DiscrepancyBucketKind.SecurityDepositInterest =>
                    $"Security Deposit Interest Credits ({g.Count()} items)",
                DiscrepancyBucketKind.TdsDeduction =>
                    $"TDS Deductions u/s 194A / 194R ({g.Count()} items)",
                DiscrepancyBucketKind.MissingPurchaseOrSale =>
                    $"Unbooked Invoices / Notes ({g.Count()} items)",
                DiscrepancyBucketKind.MissingPaymentOrReceipt =>
                    $"Unbooked Payments / Receipts ({g.Count()} items)",
                _ => $"Other Statement vs Books Variance ({g.Count()} items)"
            };

            buckets.Add(new ReconciliationBridgeBucket
            {
                BucketKey = $"BRIDGE-{g.Key}",
                Bucket = first.Bucket,
                Title = title,
                NormalizedClusterKey = first.NormalizedClusterKey,
                EntryCount = g.Count(),
                SignedAdjustmentDelta = netDelta,
                GrossDebit = grossDr,
                GrossCredit = grossCr,
                SuggestedAction = first.SuggestedAction,
                SuggestedContraLedger = first.SuggestedContraLedger,
                RepresentativeDate = g.Max(x => x.Date),
                OriginalNarration = g.Count() == 1 ? first.OriginalNarration : $"{first.ClusterLabel} ({g.Count()} entries)",
                RowKeys = g.Select(x => x.RowKey).ToList(),
                CrossLedgerHit = first.CrossLedgerHit
            });
        }

        return buckets.OrderByDescending(b => Math.Abs(b.SignedAdjustmentDelta)).ToList();
    }

    private static string BuildCleanOriginalNarration(ParsedStatementLine line)
    {
        var docPart = !string.IsNullOrWhiteSpace(line.OdnOrTaxDocNo) ? line.OdnOrTaxDocNo
            : !string.IsNullOrWhiteSpace(line.DocNo) ? $"{line.StatementType} {line.DocNo}".Trim()
            : line.StatementType;
        var remarks = (line.Particulars ?? string.Empty).Trim();
        return remarks.Length > 0 && !remarks.Equals(docPart, StringComparison.OrdinalIgnoreCase)
            ? $"{remarks} ({docPart}, {line.Date:dd-MM-yyyy})"
            : $"{docPart} ({line.Date:dd-MM-yyyy})";
    }

    private static bool SameSide(PartyLedgerBookEntry entry, bool wantBookDebit) =>
        wantBookDebit ? entry.Debit > 0.005m : entry.Credit > 0.005m;

    private static string NormalizeAlnum(string? text) =>
        new((text ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    private static string[] ExtractVendorTokens(string partyName) =>
        (partyName ?? string.Empty)
            .Split([' ', '-', '_', '.', '&', '/'], StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length >= 3 && !w.Equals("LIMITED", StringComparison.OrdinalIgnoreCase) && !w.Equals("CEMENT", StringComparison.OrdinalIgnoreCase) && !w.Equals("LTD", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
}

internal static class CrossLedgerHitExtensions
{
    public static string AmountLabel(this CrossLedgerCandidateEntry hit) =>
        Math.Max(hit.Debit, hit.Credit).ToString("N2", CultureInfo.InvariantCulture);
}
