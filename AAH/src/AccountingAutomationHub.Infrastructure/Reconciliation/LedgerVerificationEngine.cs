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
    private static readonly CultureInfo InCulture = CultureInfo.GetCultureInfo("en-IN");
    private const decimal ExactAmountTolerance = 0.005m;
    private const decimal AmountTolerance = 0.05m;
    private const decimal RoundingTolerance = 1.50m;

    private sealed class MatchedLinePair
    {
        public List<PartyLedgerBookEntry> Aah { get; init; } = [];
        public List<PartyLedgerBookEntry> Tally { get; init; } = [];
        public string Rule { get; set; } = string.Empty;
        public decimal AahRoundDelta { get; set; }
        public decimal TallyRoundDelta { get; set; }
        public bool IsManualLink { get; set; }
        public long ManualLinkId { get; set; }
        public string ManualRemark { get; set; } = string.Empty;
    }

    public static string BuildStatementLineKey(ParsedStatementLine line, int occurrenceIndex = 1)
    {
        var doc = NormalizeAlnum(line.BestDocumentKey);
        var datePart = line.Date == default ? "00000000" : line.Date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var dr = Math.Round(line.BookDebit, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);
        var cr = Math.Round(line.BookCredit, 2, MidpointRounding.AwayFromZero).ToString("0.00", CultureInfo.InvariantCulture);
        return $"{datePart}|{doc}|{dr}|{cr}|{Math.Max(1, occurrenceIndex)}";
    }

    public async Task<LedgerVerificationResult> VerifyAsync(
        long clientId,
        string financialYear,
        string partyLedgerName,
        string statementFilePath,
        PartyStatementFormatProfile? profileOverride = null,
        StatementPerspective? perspectiveOverride = null,
        CancellationToken cancellationToken = default,
        LedgerVerificationCompareMode compareMode = LedgerVerificationCompareMode.ThreeWay)
    {
        var statement = await parser.ParseAsync(statementFilePath, profileOverride, perspectiveOverride, cancellationToken)
            .ConfigureAwait(false);
        var books = bookSource.LoadPartyBookSnapshot(clientId, financialYear, partyLedgerName);
        var result = Reconcile(statement, books, compareMode);
        try { repository.SaveVerificationSnapshot(result); } catch { /* best-effort snapshot cache */ }
        return result;
    }

    public Task<ParsedPartyStatement> ParseStatementAsync(
        long clientId,
        string statementFilePath,
        PartyStatementFormatProfile? profileOverride = null,
        StatementPerspective? perspectiveOverride = null,
        CancellationToken cancellationToken = default) =>
        parser.ParseAsync(statementFilePath, profileOverride, perspectiveOverride, cancellationToken);

    public string BuildNormalizedClusterKey(string? remarks, string? statementType, string? refTag) =>
        PartyStatementClusterHelper.BuildClusterKey(remarks, statementType, refTag);

    public LedgerVerificationResult Reconcile(
        ParsedPartyStatement statement,
        PartyBookLedgerSnapshot books,
        LedgerVerificationCompareMode compareMode = LedgerVerificationCompareMode.ThreeWay)
    {
        var twoWayTally = compareMode == LedgerVerificationCompareMode.StatementVsTally;
        var result = new LedgerVerificationResult
        {
            ClientId = books.ClientId,
            FinancialYear = books.FinancialYear,
            PartyLedgerName = books.PartyLedgerName,
            PartyGroup = books.PartyGroup,
            LinkedTallyCompany = books.LinkedTallyCompany,
            VerifiedUtc = DateTime.UtcNow,
            CompareMode = compareMode,
            Statement = statement,
            AahOpeningBalance = books.AahOpeningBalance,
            AahClosingBalance = books.AahClosingBalance,
            TallyOpeningBalance = books.TallyOpeningBalance,
            TallyClosingBalance = books.TallyClosingBalance,
            StatementOpeningBalance = statement.OpeningBalanceSigned,
            StatementClosingBalance = statement.ClosingBalanceSigned,
            SecurityDepositBooksBalance = books.SecurityDepositAssetBalance,
            SecurityDepositBooksLedger = books.SecurityDepositAssetLedgerName,
            TallyLastSyncUtc = books.TallyLastSyncUtc,
            IsTallyLiveConnected = books.IsTallyLiveConnected,
            TallyLiveStatusSummary = books.TallyLiveStatusSummary
        };

        var learnedRules = LoadPrioritizedLearnedRules(books, statement);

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

        // Compute deterministic StatementLineKey per statement line (stable across live refreshes)
        var stmtKeyByLineNumber = new Dictionary<int, string>(stmtLines.Count);
        var stmtKeyCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var sl in stmtLines)
        {
            var baseKey = BuildStatementLineKey(sl, 1);
            var occ = stmtKeyCounts.GetValueOrDefault(baseKey, 0) + 1;
            stmtKeyCounts[baseKey] = occ;
            stmtKeyByLineNumber[sl.LineNumber] = BuildStatementLineKey(sl, occ);
        }

        // =========================================================================
        // STAGE 1B: Multi-Key 3-Way Match (Statement <-> AAH Books <-> Tally XML)
        // =========================================================================
        var availableAah = books.AahEntries.ToList();
        var availableTally = books.TallyEntries.ToList();
        var usedAah = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedTally = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lineMatches = new List<LedgerVerificationLineMatch>(stmtLines.Count + 16);

        // Pass 0: Persisted User Manual Links (honored before automatic passes so manual pairings never get lost)
        var pass1Map = new Dictionary<int, MatchedLinePair>();
        IReadOnlyList<PartyLedgerManualLink> manualLinks = [];
        try { manualLinks = repository.GetManualLinks(books.ClientId, books.FinancialYear, books.PartyLedgerName); } catch { /* best-effort */ }
        if (manualLinks.Count > 0)
        {
            var linksByStmtKey = manualLinks
                .GroupBy(l => (l.StatementKey ?? string.Empty).Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            foreach (var line in stmtLines)
            {
                if (contraPairs.ContainsKey(line.LineNumber)) continue;
                if (!stmtKeyByLineNumber.TryGetValue(line.LineNumber, out var stmtKey)) continue;
                if (!linksByStmtKey.TryGetValue(stmtKey, out var linksForLine) || linksForLine.Count == 0) continue;

                var linkedAah = new List<PartyLedgerBookEntry>();
                var linkedTally = new List<PartyLedgerBookEntry>();
                foreach (var ml in linksForLine)
                {
                    var key = (ml.TargetEntryKey ?? string.Empty).Trim();
                    if (key.Length == 0) continue;
                    if (ml.TargetSystem.Equals("Tally", StringComparison.OrdinalIgnoreCase))
                    {
                        var tMatch = availableTally.FirstOrDefault(t =>
                            !usedTally.Contains(t.EntryId) &&
                            (t.MasterId.Equals(key, StringComparison.OrdinalIgnoreCase) ||
                             t.EntryId.Equals(key, StringComparison.OrdinalIgnoreCase)));
                        if (tMatch is not null)
                        {
                            usedTally.Add(tMatch.EntryId);
                            linkedTally.Add(tMatch);
                        }
                    }
                    else
                    {
                        var aMatch = availableAah.FirstOrDefault(a =>
                            !usedAah.Contains(a.EntryId) &&
                            (a.EntryId.Equals(key, StringComparison.OrdinalIgnoreCase) ||
                             a.SourceKey.Equals(key, StringComparison.OrdinalIgnoreCase) ||
                             (a.PersistentRecordId > 0 && $"{a.CleanModuleName}:{a.PersistentRecordId}".Equals(key, StringComparison.OrdinalIgnoreCase))));
                        if (aMatch is not null)
                        {
                            usedAah.Add(aMatch.EntryId);
                            linkedAah.Add(aMatch);
                        }
                    }
                }

                if (linkedAah.Count > 0 || linkedTally.Count > 0)
                {
                    var stmtSigned = line.BookDebit - line.BookCredit;
                    var aahSigned = linkedAah.Sum(e => e.Debit - e.Credit);
                    var tallySigned = linkedTally.Sum(e => e.Debit - e.Credit);
                    var aahDiff = linkedAah.Count > 0 ? Math.Round(stmtSigned - aahSigned, 2, MidpointRounding.AwayFromZero) : 0m;
                    var tallyDiff = linkedTally.Count > 0 ? Math.Round(stmtSigned - tallySigned, 2, MidpointRounding.AwayFromZero) : 0m;
                    var remark = linksForLine.Select(x => x.Remark).FirstOrDefault(r => !string.IsNullOrWhiteSpace(r)) ?? string.Empty;

                    pass1Map[line.LineNumber] = new MatchedLinePair
                    {
                        Aah = linkedAah,
                        Tally = linkedTally,
                        Rule = "Manual Pair",
                        AahRoundDelta = aahDiff,
                        TallyRoundDelta = tallyDiff,
                        IsManualLink = true,
                        ManualLinkId = linksForLine[0].PersistentId,
                        ManualRemark = remark
                    };
                }
            }
        }

        // Pass 1: Strong ID Matches (GST ODN / Tax Doc No, DocNo, UTR / Pay Ref)
        foreach (var line in stmtLines)
        {
            if (contraPairs.ContainsKey(line.LineNumber)) continue;
            if (pass1Map.ContainsKey(line.LineNumber)) continue;

            var matchedAah = FindStrongKeyMatches(line, availableAah, usedAah, out var aahRule, out var aahRound);
            var matchedTally = FindStrongKeyMatches(line, availableTally, usedTally, out var tallyRule, out var tallyRound);

            if (matchedAah.Count > 0 || matchedTally.Count > 0)
            {
                foreach (var a in matchedAah) usedAah.Add(a.EntryId);
                foreach (var t in matchedTally) usedTally.Add(t.EntryId);
                pass1Map[line.LineNumber] = new MatchedLinePair
                {
                    Aah = matchedAah,
                    Tally = matchedTally,
                    Rule = aahRule.Length > 0 ? aahRule : tallyRule,
                    AahRoundDelta = aahRound,
                    TallyRoundDelta = tallyRound
                };
            }
        }

        // Pass 2: Date + Exact Amount (<= 5d), Subset Many->1, or Same-Month/31d Exact Amount Timing Match
        foreach (var line in stmtLines)
        {
            if (contraPairs.ContainsKey(line.LineNumber)) continue;
            if (pass1Map.TryGetValue(line.LineNumber, out var existing))
            {
                // Fill missing side if only one book matched in Pass 1!
                if (existing.Aah.Count == 0)
                {
                    var moreAah = FindFuzzyOrAmountMatches(line, availableAah, usedAah, out var r1, out var rd1);
                    if (moreAah.Count > 0)
                    {
                        foreach (var a in moreAah) usedAah.Add(a.EntryId);
                        existing.Aah.AddRange(moreAah);
                        existing.AahRoundDelta = rd1;
                        if (string.IsNullOrWhiteSpace(existing.Rule) && r1.Length > 0)
                            existing.Rule = r1;
                    }
                }
                if (existing.Tally.Count == 0)
                {
                    var moreTally = FindFuzzyOrAmountMatches(line, availableTally, usedTally, out var r2, out var rd2);
                    if (moreTally.Count > 0)
                    {
                        foreach (var t in moreTally) usedTally.Add(t.EntryId);
                        existing.Tally.AddRange(moreTally);
                        existing.TallyRoundDelta = rd2;
                        if (string.IsNullOrWhiteSpace(existing.Rule) && r2.Length > 0)
                            existing.Rule = r2;
                    }
                }
                continue;
            }

            var mAah = FindFuzzyOrAmountMatches(line, availableAah, usedAah, out var ruleA, out var rndA);
            var mTally = FindFuzzyOrAmountMatches(line, availableTally, usedTally, out var ruleT, out var rndT);
            if (mAah.Count > 0 || mTally.Count > 0)
            {
                foreach (var a in mAah) usedAah.Add(a.EntryId);
                foreach (var t in mTally) usedTally.Add(t.EntryId);
                pass1Map[line.LineNumber] = new MatchedLinePair
                {
                    Aah = mAah,
                    Tally = mTally,
                    Rule = ruleA.Length > 0 ? ruleA : ruleT,
                    AahRoundDelta = rndA,
                    TallyRoundDelta = rndT
                };
            }
        }

        var partyKeywords = ExtractVendorTokens(books.PartyLedgerName);
        var usedCrossKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Materialize every Statement line's 3-way alignment
        foreach (var line in stmtLines)
        {
            var rowKey = $"STMT-{line.LineNumber}";
            var stmtLineKey = stmtKeyByLineNumber.GetValueOrDefault(line.LineNumber, string.Empty);
            if (contraPairs.TryGetValue(line.LineNumber, out var contraPairId))
            {
                lineMatches.Add(new LedgerVerificationLineMatch
                {
                    RowKey = rowKey,
                    StatementLineKey = stmtLineKey,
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
                var firstTally = m.Tally.FirstOrDefault();

                if (twoWayTally)
                {
                    var tallyRoundDelta = hasTally ? m.TallyRoundDelta : 0m;
                    var hasTallyRounding = Math.Abs(tallyRoundDelta) > ExactAmountTolerance;
                    var crossHit2W = !hasTally ? FindCrossLedgerHit(line, books.OtherLedgerPaymentsAndReceipts, partyKeywords, usedCrossKeys) : null;
                    var (fallbackBucket, fallbackAction, fallbackContra) = !hasTally && crossHit2W is null
                        ? ClassifyUnmatchedLine(line, learnedRules, books)
                        : (DiscrepancyBucketKind.Matched, DirectVoucherActionKind.None, string.Empty);

                    var status2W = hasTally
                        ? (hasTallyRounding ? LedgerMatchStatus.MatchedRounding : LedgerMatchStatus.Matched3Way)
                        : crossHit2W is not null ? LedgerMatchStatus.CrossLedgerAlert
                        : hasAah ? LedgerMatchStatus.MissingInTally
                        : LedgerMatchStatus.MissingInBooks;
                    var bucket2W = hasTally
                        ? (hasTallyRounding ? DiscrepancyBucketKind.InvoiceRounding : DiscrepancyBucketKind.Matched)
                        : crossHit2W is not null ? DiscrepancyBucketKind.CrossLedgerMisclassification
                        : hasAah ? DiscrepancyBucketKind.TallyAahSyncDrift
                        : fallbackBucket;
                    var diff2W = !hasTally ? (line.BookDebit - line.BookCredit) : tallyRoundDelta;
                    var suggestedAct2W = hasTally ? DirectVoucherActionKind.None
                        : crossHit2W is not null ? DirectVoucherActionKind.BankLedgerRemap
                        : hasAah ? DirectVoucherActionKind.SyncToTally
                        : fallbackAction;
                    var suggestedCon2W = hasTally ? string.Empty
                        : crossHit2W is not null ? books.PartyLedgerName
                        : hasAah ? string.Empty
                        : fallbackContra;
                    var note2W = crossHit2W is not null
                        ? $"Matched in other AAH ledger '{crossHit2W.MappedLedgerName}' ({crossHit2W.AmountLabel()}); missing in Tally '{books.PartyLedgerName}'"
                        : hasTally && hasTallyRounding
                            ? (m.IsManualLink
                                ? $"Manually paired Stmt ↔ Tally (diff {tallyRoundDelta:+0.00;-0.00}){(string.IsNullOrWhiteSpace(m.ManualRemark) ? "" : $" · {m.ManualRemark}")}"
                                : $"Matched Stmt ↔ Tally within ±₹1 rounding ({tallyRoundDelta:+0.00;-0.00})")
                            : hasTally
                                ? (m.IsManualLink && !string.IsNullOrWhiteSpace(m.ManualRemark)
                                    ? $"Manually paired Stmt ↔ Tally · {m.ManualRemark}"
                                    : m.Rule)
                                : hasAah
                                    ? "Missing in Tally XML (present in AAH — Sync to Tally)"
                                    : BuildUnmatchedNote(fallbackBucket, line, twoWayTally: true);

                    lineMatches.Add(new LedgerVerificationLineMatch
                    {
                        RowKey = rowKey,
                        StatementLineKey = stmtLineKey,
                        Date = line.Date,
                        StatementLine = line,
                        AahEntries = m.Aah,
                        TallyEntries = m.Tally,
                        CrossLedgerHit = crossHit2W,
                        Status = status2W,
                        Bucket = bucket2W,
                        MatchRule = hasTally ? m.Rule : (hasAah ? "AAH Not Yet Synced to Tally" : "Missing in Tally XML"),
                        RoundingDelta = tallyRoundDelta,
                        SignedDifference = diff2W,
                        NormalizedClusterKey = line.NormalizedClusterKey,
                        ClusterLabel = line.ClusterLabel,
                        SuggestedAction = suggestedAct2W,
                        SuggestedContraLedger = suggestedCon2W,
                        OriginalNarration = BuildCleanOriginalNarration(line),
                        Note = note2W,
                        IsManualLink = m.IsManualLink,
                        ManualLinkId = m.ManualLinkId
                    });
                    continue;
                }

                var crossHit = !hasAah ? FindCrossLedgerHit(line, books.OtherLedgerPaymentsAndReceipts, partyKeywords, usedCrossKeys) : null;
                var aahRoundDelta = hasAah ? m.AahRoundDelta : 0m;
                var tallyRoundDelta3 = hasTally ? m.TallyRoundDelta : 0m;
                var hasAahRounding = Math.Abs(aahRoundDelta) > ExactAmountTolerance;
                var hasTallyRounding3 = Math.Abs(tallyRoundDelta3) > ExactAmountTolerance;
                var isTallyLinked = !string.IsNullOrWhiteSpace(books.LinkedTallyCompany);

                var status = hasAah && hasTally
                    ? (hasAahRounding
                        ? LedgerMatchStatus.MatchedRounding
                        : hasTallyRounding3
                            ? LedgerMatchStatus.TallyAahMismatch
                            : LedgerMatchStatus.Matched3Way)
                    : crossHit is not null ? LedgerMatchStatus.CrossLedgerAlert
                    : hasTally && !hasAah ? LedgerMatchStatus.TallyAahMismatch
                    : hasAah && !hasTally && isTallyLinked ? LedgerMatchStatus.MissingInTally
                    : hasAah ? (hasAahRounding ? LedgerMatchStatus.MatchedRounding : LedgerMatchStatus.Matched3Way)
                    : LedgerMatchStatus.MissingInBooks;

                var bucket = crossHit is not null ? DiscrepancyBucketKind.CrossLedgerMisclassification
                    : (hasTally && !hasAah) || (hasAah && !hasTally && isTallyLinked) || (hasAah && hasTally && !hasAahRounding && hasTallyRounding3)
                        ? DiscrepancyBucketKind.TallyAahSyncDrift
                    : hasAahRounding ? DiscrepancyBucketKind.InvoiceRounding
                    : DiscrepancyBucketKind.Matched;

                // Note: If Statement & Tally matched 13,000 but AAH was in Drawings, keep CrossLedgerMisclassification bridge!
                var signedDiffVsAah = !hasAah
                    ? (line.BookDebit - line.BookCredit)
                    : aahRoundDelta;

                var tallyContraLedger = (firstTally?.OtherLedgers ?? string.Empty)
                    .Split([',', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? string.Empty;
                var tallyDocLabel = firstTally is not null && !string.IsNullOrWhiteSpace(firstTally.DisplayDoc)
                    ? firstTally.DisplayDoc
                    : (firstTally?.VoucherNumber ?? string.Empty).Trim();

                var matchedSuggestedAction = crossHit is not null ? DirectVoucherActionKind.BankLedgerRemap
                    : hasTally && !hasAah ? InferActionFromTallyVoucherType(firstTally?.VoucherType)
                    : hasAah && !hasTally && isTallyLinked ? DirectVoucherActionKind.SyncToTally
                    : hasAah && hasTally && !hasAahRounding && hasTallyRounding3 ? DirectVoucherActionKind.InspectTallyVoucher
                    : DirectVoucherActionKind.None;
                var matchedSuggestedContra = crossHit is not null ? books.PartyLedgerName
                    : hasTally && !hasAah ? tallyContraLedger
                    : string.Empty;

                var note = crossHit is not null
                    ? $"Matched in Tally ({firstTally?.DisplayDoc}); AAH has {crossHit.AmountLabel()} mapped to '{crossHit.MappedLedgerName}'"
                    : hasTally && !hasAah
                        ? $"Matched in Tally ({tallyDocLabel}); missing in AAH Books"
                        : hasAah && !hasTally && isTallyLinked
                            ? "Matched in AAH Books; not yet synced/exported to Tally"
                            : hasAah && hasTally && !hasAahRounding && hasTallyRounding3
                                ? $"Matched in AAH; Tally differs by ±₹1 rounding ({tallyRoundDelta3:+0.00;-0.00})"
                                : hasAahRounding
                                    ? (m.IsManualLink
                                        ? $"Manually paired (diff {aahRoundDelta:+0.00;-0.00}){(string.IsNullOrWhiteSpace(m.ManualRemark) ? "" : $" · {m.ManualRemark}")}"
                                        : $"Matched within ±₹1 rounding ({aahRoundDelta:+0.00;-0.00})")
                                    : (m.IsManualLink && !string.IsNullOrWhiteSpace(m.ManualRemark)
                                        ? $"Manually paired · {m.ManualRemark}"
                                        : m.Rule);

                var matchRow = new LedgerVerificationLineMatch
                {
                    RowKey = rowKey,
                    StatementLineKey = stmtLineKey,
                    Date = line.Date,
                    StatementLine = line,
                    AahEntries = m.Aah,
                    TallyEntries = m.Tally,
                    CrossLedgerHit = crossHit,
                    Status = status,
                    Bucket = bucket,
                    MatchRule = m.Rule,
                    RoundingDelta = aahRoundDelta,
                    SignedDifference = signedDiffVsAah,
                    NormalizedClusterKey = line.NormalizedClusterKey,
                    ClusterLabel = line.ClusterLabel,
                    SuggestedAction = matchedSuggestedAction,
                    SuggestedContraLedger = matchedSuggestedContra,
                    OriginalNarration = BuildCleanOriginalNarration(line),
                    Note = note,
                    IsManualLink = m.IsManualLink,
                    ManualLinkId = m.ManualLinkId
                };
                lineMatches.Add(matchRow);
                continue;
            }

            // Unmatched Statement row -> check Cross-Ledger first, then classify by Learned Rules / Scheme Patterns!
            var cross = FindCrossLedgerHit(line, books.OtherLedgerPaymentsAndReceipts, partyKeywords, usedCrossKeys);
            if (cross is not null)
            {
                lineMatches.Add(new LedgerVerificationLineMatch
                {
                    RowKey = rowKey,
                    StatementLineKey = stmtLineKey,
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
                StatementLineKey = stmtLineKey,
                Date = line.Date,
                StatementLine = line,
                Status = LedgerMatchStatus.MissingInBooks,
                Bucket = bucketKind,
                MatchRule = twoWayTally ? "Unmatched in Tally XML" : "Unmatched in Books & Tally",
                SignedDifference = line.BookDebit - line.BookCredit,
                NormalizedClusterKey = line.NormalizedClusterKey,
                ClusterLabel = line.ClusterLabel,
                SuggestedAction = actionKind,
                SuggestedContraLedger = suggestedContra,
                OriginalNarration = BuildCleanOriginalNarration(line),
                Note = BuildUnmatchedNote(bucketKind, line, twoWayTally)
            });
        }

        // Remaining Books-only (AAH & Tally entries not matched to any Statement line)
        var unmatchedAah = availableAah.Where(a => !usedAah.Contains(a.EntryId)).ToList();
        var unmatchedTally = availableTally.Where(t => !usedTally.Contains(t.EntryId)).ToList();
        if (twoWayTally)
        {
            foreach (var t in unmatchedTally)
            {
                lineMatches.Add(new LedgerVerificationLineMatch
                {
                    RowKey = $"TALLY-{t.EntryId}",
                    Date = t.Date,
                    TallyEntries = [t],
                    Status = LedgerMatchStatus.MissingInStatement,
                    Bucket = DiscrepancyBucketKind.OtherDifference,
                    MatchRule = "In Tally XML Only (Not on Statement)",
                    SignedDifference = -(t.Debit - t.Credit),
                    SuggestedAction = DirectVoucherActionKind.InspectTallyVoucher,
                    OriginalNarration = t.Narration,
                    Note = $"{t.DisplayDoc} (MasterId {t.MasterId}) not reflected on Party Statement"
                });
            }
        }
        else
        {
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
        }

        result.LineMatches = lineMatches.OrderBy(m => m.Date).ThenBy(m => m.RowKey).ToList();

        // Apply persisted row resolutions (survives live heartbeat refreshes & re-verifications!)
        try
        {
            var resolutions = repository.GetRowResolutions(books.ClientId, books.FinancialYear, books.PartyLedgerName);
            if (resolutions.Count > 0)
            {
                var resByKey = resolutions.ToDictionary(r => r.RowKey, StringComparer.OrdinalIgnoreCase);
                foreach (var row in result.LineMatches)
                {
                    var keyHit = !string.IsNullOrWhiteSpace(row.StatementLineKey) && resByKey.TryGetValue(row.StatementLineKey, out var byStmt)
                        ? byStmt
                        : resByKey.GetValueOrDefault(row.RowKey);
                    if (keyHit is not null)
                    {
                        row.IsResolved = true;
                        row.ResolutionKind = keyHit.ResolutionKind;
                        row.ResolutionRemark = keyHit.Remark;
                        var badge = string.IsNullOrWhiteSpace(keyHit.Remark)
                            ? $"[{keyHit.ResolutionKind}]"
                            : $"[{keyHit.ResolutionKind}: {keyHit.Remark}]";
                        row.Note = string.IsNullOrWhiteSpace(row.Note) ? badge : $"{row.Note} {badge}";
                    }
                }
            }
        }
        catch
        {
            // Non-fatal if resolution lookup fails
        }

        // =========================================================================
        // STAGE 1C & 1D: Daily Running Balance + Monthly Closing Verification (Apr->Mar)
        // =========================================================================
        result.DailyRows = BuildDailyComparison(statement, books, result.LineMatches, compareMode);
        result.MonthlyRows = BuildMonthlyComparison(statement, books, result.LineMatches, compareMode);

        // =========================================================================
        // STAGE 2: Clusters, Reconciliation Waterfall Bridge & Summary Metrics
        // =========================================================================
        result.SimilarClusters = BuildPeriodEntryClusters(result.LineMatches);
        result.BridgeBuckets = BuildBridgeBuckets(result);
        var resolvedRowSet = result.LineMatches
            .Where(m => m.IsResolved && !string.IsNullOrWhiteSpace(m.RowKey))
            .Select(m => m.RowKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (resolvedRowSet.Count > 0)
        {
            foreach (var bucket in result.BridgeBuckets)
            {
                if (bucket.RowKeys.Count > 0 && bucket.RowKeys.All(k => resolvedRowSet.Contains(k)))
                    bucket.IsResolved = true;
            }
        }

        result.Matched3WayCount = result.LineMatches.Count(m => m.Status == LedgerMatchStatus.Matched3Way);
        result.MatchedRoundingCount = result.LineMatches.Count(m => m.Status == LedgerMatchStatus.MatchedRounding);
        result.ContraLoopCount = result.LineMatches.Count(m => m.Status == LedgerMatchStatus.ContraLoop);
        result.CrossLedgerAlertCount = result.LineMatches.Count(m => m.Status == LedgerMatchStatus.CrossLedgerAlert);
        result.TallyAahMismatchCount = result.LineMatches.Count(m => m.Status == LedgerMatchStatus.TallyAahMismatch);
        result.ActionRequiredCount = result.LineMatches.Count(m =>
            !m.IsResolved &&
            m.Status is LedgerMatchStatus.MissingInBooks
                or LedgerMatchStatus.CrossLedgerAlert
                or LedgerMatchStatus.MissingInStatement
                or LedgerMatchStatus.TallyAahMismatch
                or LedgerMatchStatus.MissingInTally);

        result.ExplainedBridgeTotal = Math.Round(result.BridgeBuckets.Sum(b => b.SignedAdjustmentDelta), 2, MidpointRounding.AwayFromZero);
        var activeBookClosing = twoWayTally ? result.TallyClosingBalance : result.AahClosingBalance;
        result.UnexplainedDifference = Math.Round(
            (activeBookClosing + result.ExplainedBridgeTotal) - result.StatementClosingBalance,
            2,
            MidpointRounding.AwayFromZero);

        return result;
    }

    private IReadOnlyList<PartyStatementNarrationRule> LoadPrioritizedLearnedRules(
        PartyBookLedgerSnapshot books,
        ParsedPartyStatement statement)
    {
        var priorityByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var orderedKeys = new List<string>();
        void AddKey(string? raw, int priority)
        {
            var key = (raw ?? string.Empty).Trim();
            if (key.Length == 0 || priorityByKey.ContainsKey(key)) return;
            priorityByKey[key] = priority;
            orderedKeys.Add(key);
        }

        AddKey(books.PartyGstin, 0);
        AddKey(statement.PartyGstin, 1);
        AddKey(statement.FormatProfile?.VendorNameKey, 2);
        AddKey(books.PartyLedgerName, 3);

        var collected = new List<PartyStatementNarrationRule>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (orderedKeys.Count == 0)
        {
            return repository.GetNarrationRules(string.Empty);
        }

        foreach (var key in orderedKeys)
        {
            foreach (var rule in repository.GetNarrationRules(key))
            {
                var dedupeKey = rule.PersistentId > 0
                    ? $"ID:{rule.PersistentId}"
                    : $"{(rule.VendorGstinOrKey ?? string.Empty).Trim()}|{(rule.NormalizedPattern ?? string.Empty).Trim()}|{(rule.StatementVoucherType ?? string.Empty).Trim()}";
                if (seen.Add(dedupeKey))
                    collected.Add(rule);
            }
        }

        return collected
            .OrderBy(r =>
            {
                var rk = (r.VendorGstinOrKey ?? string.Empty).Trim();
                if (rk.Length == 0) return 100;
                return priorityByKey.TryGetValue(rk, out var p) ? p : 50;
            })
            .ThenByDescending(r => r.IsUserConfirmed)
            .ThenByDescending(r => r.HitCount)
            .ToArray();
    }

    private static DirectVoucherActionKind InferActionFromTallyVoucherType(string? voucherType)
    {
        var vt = (voucherType ?? string.Empty).Trim().ToUpperInvariant();
        if (vt.Contains("PURCHASE") || vt.Contains("DEBIT NOTE") || vt == "DEBITNOTE")
            return DirectVoucherActionKind.PurchaseOrDebitNote;
        if (vt.Contains("SALES") || vt.Contains("SALE") || vt.Contains("CREDIT NOTE") || vt == "CREDITNOTE")
            return DirectVoucherActionKind.SalesOrCreditNote;
        if (vt.Contains("PAYMENT") || vt.Contains("RECEIPT"))
            return DirectVoucherActionKind.CashOrPaymentReceipt;
        return DirectVoucherActionKind.JournalVoucher;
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
                if (paired.ContainsKey(a.LineNumber)) continue;
                var amtA = a.BookDebit > 0 ? a.BookDebit : a.BookCredit;
                var b = listB.FirstOrDefault(x =>
                    x.LineNumber != a.LineNumber &&
                    !usedB.Contains(x.LineNumber) &&
                    !paired.ContainsKey(x.LineNumber) &&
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
            if (paired.ContainsKey(crn.LineNumber)) continue;
            var drn = perq.FirstOrDefault(x =>
                x.LineNumber != crn.LineNumber &&
                !paired.ContainsKey(x.LineNumber) &&
                x.BookCredit > 0 &&
                Math.Abs(x.BookCredit - crn.BookDebit) <= AmountTolerance);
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
                                        (NormalizeAlnum(b.DocumentKey).Equals(odnKey, StringComparison.OrdinalIgnoreCase) ||
                                         NormalizeAlnum(b.VoucherNumber).Equals(odnKey, StringComparison.OrdinalIgnoreCase) ||
                                         NormalizeAlnum(b.ReferenceNumber).Equals(odnKey, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(b => Math.Abs((isStmtBookDebit ? b.Debit : b.Credit) - stmtAmt))
                .ThenBy(b => Math.Abs((b.Date.Date - line.Date.Date).TotalDays))
                .ToList();

            var exact = cands.FirstOrDefault(b => Math.Abs((isStmtBookDebit ? b.Debit : b.Credit) - stmtAmt) <= ExactAmountTolerance);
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

        // 1b. Statement DocNo strong-key matching (e.g. SAP / ERP DocNo vs Tally/AAH Ref, VoucherNo, or Narration)
        var docNoKey = NormalizeAlnum(line.DocNo);
        if (docNoKey.Length >= 5 && !docNoKey.Equals(odnKey, StringComparison.OrdinalIgnoreCase))
        {
            var docCands = pool.Where(b => !usedIds.Contains(b.EntryId) && SameSide(b, isStmtBookDebit) &&
                                           (NormalizeAlnum(b.DocumentKey).Equals(docNoKey, StringComparison.OrdinalIgnoreCase) ||
                                            NormalizeAlnum(b.VoucherNumber).Equals(docNoKey, StringComparison.OrdinalIgnoreCase) ||
                                            NormalizeAlnum(b.ReferenceNumber).Equals(docNoKey, StringComparison.OrdinalIgnoreCase) ||
                                            (docNoKey.Length >= 8 &&
                                             (NormalizeAlnum(b.ReferenceNumber).Contains(docNoKey, StringComparison.OrdinalIgnoreCase) ||
                                              NormalizeAlnum(b.Narration).Contains(docNoKey, StringComparison.OrdinalIgnoreCase)))))
                .OrderBy(b => Math.Abs((isStmtBookDebit ? b.Debit : b.Credit) - stmtAmt))
                .ThenBy(b => Math.Abs((b.Date.Date - line.Date.Date).TotalDays))
                .ToList();

            var exact = docCands.FirstOrDefault(b => Math.Abs((isStmtBookDebit ? b.Debit : b.Credit) - stmtAmt) <= ExactAmountTolerance);
            if (exact is not null)
            {
                rule = $"DocNo Exact ({line.DocNo})";
                return [exact];
            }

            var rounded = docCands.FirstOrDefault(b => Math.Abs((isStmtBookDebit ? b.Debit : b.Credit) - stmtAmt) <= RoundingTolerance);
            if (rounded is not null)
            {
                var bookAmt = isStmtBookDebit ? rounded.Debit : rounded.Credit;
                roundingDelta = Math.Round((isStmtBookDebit ? stmtAmt - bookAmt : bookAmt - stmtAmt), 2, MidpointRounding.AwayFromZero);
                rule = $"DocNo ±₹1 Rounding ({line.DocNo})";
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
                Math.Abs((isStmtBookDebit ? b.Debit : b.Credit) - stmtAmt) <= ExactAmountTolerance &&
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

        // Strict adjustment-voucher matching for explicit non-GST commercial discounts/schemes/transfers:
        // allow matching ONLY against Journal / Credit Note / Debit Note within exact amount & +-2 days.
        var isAdjustmentLine =
            line.RefTag.Equals("PCC", StringComparison.OrdinalIgnoreCase) ||
            line.NormalizedClusterKey.Contains("SD_", StringComparison.OrdinalIgnoreCase) ||
            line.NormalizedClusterKey.Contains("TRF_TO_SSD", StringComparison.OrdinalIgnoreCase) ||
            line.NormalizedClusterKey.Contains("TDS_", StringComparison.OrdinalIgnoreCase) ||
            line.NormalizedClusterKey.Contains("TOUR_SCHEME", StringComparison.OrdinalIgnoreCase) ||
            line.NormalizedClusterKey.Contains("PARKED_AC", StringComparison.OrdinalIgnoreCase);

        if (isAdjustmentLine)
        {
            var adjMatch = pool
                .Where(b => !usedIds.Contains(b.EntryId) &&
                            SameSide(b, isStmtBookDebit) &&
                            ((b.VoucherType ?? string.Empty).Trim().Equals("Journal", StringComparison.OrdinalIgnoreCase) ||
                             (b.VoucherType ?? string.Empty).Trim().Equals("Credit Note", StringComparison.OrdinalIgnoreCase) ||
                             (b.VoucherType ?? string.Empty).Trim().Equals("Debit Note", StringComparison.OrdinalIgnoreCase)) &&
                            Math.Abs((isStmtBookDebit ? b.Debit : b.Credit) - stmtAmt) <= ExactAmountTolerance &&
                            Math.Abs((b.Date.Date - line.Date.Date).TotalDays) <= 2.0)
                .OrderBy(b => Math.Abs((b.Date.Date - line.Date.Date).TotalDays))
                .FirstOrDefault();
            if (adjMatch is not null)
            {
                var dayDiff = Math.Abs((adjMatch.Date.Date - line.Date.Date).TotalDays);
                rule = dayDiff == 0
                    ? $"Adjustment {adjMatch.VoucherType} Exact Date + Amount"
                    : $"Adjustment {adjMatch.VoucherType} (±{dayDiff:0}d)";
                return [adjMatch];
            }
            return [];
        }

        var cands = pool
            .Where(b => !usedIds.Contains(b.EntryId) && SameSide(b, isStmtBookDebit))
            .Select(b => (Entry: b, Amt: isStmtBookDebit ? b.Debit : b.Credit, DayDiff: Math.Abs((b.Date.Date - line.Date.Date).TotalDays)))
            .ToList();

        // 1. Exact amount within +-5 days
        var nearExact = cands
            .Where(x => Math.Abs(x.Amt - stmtAmt) <= ExactAmountTolerance && x.DayDiff <= 5.0)
            .OrderBy(x => x.DayDiff)
            .FirstOrDefault();
        if (nearExact.Entry is not null)
        {
            rule = nearExact.DayDiff == 0 ? "Exact Date + Amount" : $"Exact Amount (±{nearExact.DayDiff:0}d)";
            return [nearExact.Entry];
        }

        // 2. Same-date (or +-1d) Many-to-One split entries summing to Statement amount
        var sameDaySplits = cands.Where(x => x.DayDiff <= 1.0 && x.Amt < stmtAmt).OrderBy(x => x.Amt).ToList();
        if (sameDaySplits.Count >= 2 && sameDaySplits.Count <= 6)
        {
            var sum = sameDaySplits.Sum(x => x.Amt);
            if (Math.Abs(sum - stmtAmt) <= ExactAmountTolerance)
            {
                rule = $"Many→1 Exact Date Split ({sameDaySplits.Count} entries)";
                return sameDaySplits.Select(x => x.Entry).ToList();
            }
        }

        // 3. Date-shifted within 31 days (month/clearing timing difference) for same exact amount (if uniquely matched)
        var monthShift = cands.Where(x => Math.Abs(x.Amt - stmtAmt) <= ExactAmountTolerance && x.DayDiff <= 31.0)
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
        string[] partyTokens,
        HashSet<string> usedCrossKeys)
    {
        if (otherPool.Count == 0) return null;
        var wantDebit = line.BookDebit > 0m;
        var amt = wantDebit ? line.BookDebit : line.BookCredit;
        if (amt <= 0m) return null;
        var payKey = NormalizeAlnum(line.PaymentRef);

        static string CrossKey(CrossLedgerCandidateEntry c) =>
            c.RecordId > 0
                ? $"{c.SourceModule}:{c.RecordId}"
                : $"{c.SourceModule}:0:{c.Date:yyyyMMdd}:{c.Debit:0.00}:{c.Credit:0.00}:{c.ReferenceNumber}";

        var hit = otherPool
            .Where(c => !usedCrossKeys.Contains(CrossKey(c)))
            .Where(c => Math.Abs((wantDebit ? c.Debit : c.Credit) - amt) <= AmountTolerance)
            .Where(c => Math.Abs((c.Date.Date - line.Date.Date).TotalDays) <= 5.0)
            .Where(c =>
                (payKey.Length >= 6 && NormalizeAlnum(c.ReferenceNumber + c.Narration).Contains(payKey, StringComparison.OrdinalIgnoreCase)) ||
                partyTokens.Any(tok => c.Narration.Contains(tok, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(c => Math.Abs((c.Date.Date - line.Date.Date).TotalDays))
            .FirstOrDefault();

        if (hit is not null)
            usedCrossKeys.Add(CrossKey(hit));
        return hit;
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
        var sdLedger = !string.IsNullOrWhiteSpace(books.SecurityDepositAssetLedgerName)
            ? books.SecurityDepositAssetLedgerName.Trim()
            : "Security Deposit";

        if (k.Contains("TDS_", StringComparison.OrdinalIgnoreCase))
            return (DiscrepancyBucketKind.TdsDeduction, DirectVoucherActionKind.JournalVoucher, "TDS Receivable");
        if (k.Contains("SD_INTEREST", StringComparison.OrdinalIgnoreCase))
            return (DiscrepancyBucketKind.SecurityDepositInterest, DirectVoucherActionKind.JournalVoucher, "Security Interest Received");
        if (k.Contains("SD_ADJUST_OR_TRF_OUT", StringComparison.OrdinalIgnoreCase) ||
            k.Contains("SD_TRF_TO_DEPOSIT", StringComparison.OrdinalIgnoreCase) ||
            k.Contains("TRF_TO_SSD", StringComparison.OrdinalIgnoreCase))
            return (DiscrepancyBucketKind.SecurityDepositTransfer, DirectVoucherActionKind.JournalVoucher, sdLedger);
        if (k.Contains("PARKED_AC", StringComparison.OrdinalIgnoreCase))
            return (DiscrepancyBucketKind.ParkedGstHoldCarryover, DirectVoucherActionKind.JournalVoucher, "Discount Received");
        if (line.RefTag.Equals("PCC", StringComparison.OrdinalIgnoreCase) ||
            k.Contains("DISC", StringComparison.OrdinalIgnoreCase) ||
            k.Contains("RATE_DIFF", StringComparison.OrdinalIgnoreCase) ||
            k.Contains("REBATE", StringComparison.OrdinalIgnoreCase) ||
            k.Contains("TOUR_SCHEME", StringComparison.OrdinalIgnoreCase))
            return (DiscrepancyBucketKind.NonGstCommercialDiscount, DirectVoucherActionKind.JournalVoucher, "Discount Received");

        var st = (line.StatementType ?? string.Empty).Trim().ToUpperInvariant();
        if (st is "INV" or "INC")
        {
            var isDebtor = (books.PartyGroup ?? string.Empty).Contains("Debtor", StringComparison.OrdinalIgnoreCase);
            return isDebtor
                ? (DiscrepancyBucketKind.MissingPurchaseOrSale, DirectVoucherActionKind.SalesOrCreditNote, "Sales Accounts")
                : (DiscrepancyBucketKind.MissingPurchaseOrSale, DirectVoucherActionKind.PurchaseOrDebitNote, "Purchase Accounts");
        }
        if (st is "BR" or "CR")
            return (DiscrepancyBucketKind.MissingPaymentOrReceipt, DirectVoucherActionKind.CashOrPaymentReceipt, "Cash");

        return (DiscrepancyBucketKind.OtherDifference, DirectVoucherActionKind.JournalVoucher, "Discount Received");
    }

    private static string BuildUnmatchedNote(DiscrepancyBucketKind bucket, ParsedStatementLine line, bool twoWayTally = false) => bucket switch
    {
        DiscrepancyBucketKind.NonGstCommercialDiscount => $"Non-GST Commercial / {line.ClusterLabel} (not in GSTR-2B)",
        DiscrepancyBucketKind.ParkedGstHoldCarryover => "Prior-period / unresolved SPL GL Parked GST Hold release",
        DiscrepancyBucketKind.SecurityDepositTransfer => "Security Deposit ↔ Trading adjustment",
        DiscrepancyBucketKind.SecurityDepositInterest => "Security Deposit Interest credit",
        DiscrepancyBucketKind.TdsDeduction => "TDS deduction (194A / 194R) by party",
        DiscrepancyBucketKind.MissingPurchaseOrSale => twoWayTally
            ? "Missing invoice/tax document in Tally XML"
            : "Missing invoice/tax document in AAH & Tally",
        DiscrepancyBucketKind.MissingPaymentOrReceipt => twoWayTally
            ? "Unrecorded payment/receipt in Tally XML"
            : "Unrecorded payment/receipt",
        _ => twoWayTally ? "Unmatched statement entry (missing in Tally XML)" : "Unmatched statement entry"
    };

    private static List<DailyBalanceComparisonRow> BuildDailyComparison(
        ParsedPartyStatement stmt,
        PartyBookLedgerSnapshot books,
        List<LedgerVerificationLineMatch> lineMatches,
        LedgerVerificationCompareMode compareMode)
    {
        var twoWayTally = compareMode == LedgerVerificationCompareMode.StatementVsTally;
        var allDates = stmt.Lines.Select(l => l.Date.Date)
            .Concat(twoWayTally ? [] : books.AahEntries.Select(e => e.Date.Date))
            .Concat(books.TallyEntries.Select(t => t.Date.Date))
            .Distinct()
            .OrderBy(d => d)
            .ToList();

        var stmtByDate = stmt.Lines.ToLookup(l => l.Date.Date);
        var aahByDate = books.AahEntries.ToLookup(e => e.Date.Date);
        var tallyByDate = books.TallyEntries.ToLookup(t => t.Date.Date);
        var matchesByDate = lineMatches.ToLookup(m => m.Date.Date);
        var isTallyLinked = !string.IsNullOrWhiteSpace(books.LinkedTallyCompany);

        var rows = new List<DailyBalanceComparisonRow>(allDates.Count + 1);
        decimal stmtRun = stmt.OpeningBalanceSigned;
        decimal aahRun = books.AahOpeningBalance;
        decimal tallyRun = books.TallyOpeningBalance;

        var obDate = stmt.PeriodFrom ?? (allDates.Count > 0 ? allDates[0] : DateTime.Today);
        var stmtAahObMatch = Math.Abs(stmtRun - aahRun) <= AmountTolerance;
        var stmtTallyObMatch = Math.Abs(stmtRun - tallyRun) <= AmountTolerance;
        var aahTallyObMatch = !isTallyLinked || Math.Abs(aahRun - tallyRun) <= AmountTolerance;
        rows.Add(new DailyBalanceComparisonRow
        {
            Date = obDate,
            StatementRunningBalance = stmtRun,
            AahRunningBalance = aahRun,
            TallyRunningBalance = tallyRun,
            Status = twoWayTally
                ? (stmtTallyObMatch ? LedgerMatchStatus.Matched3Way : LedgerMatchStatus.MissingInBooks)
                : (stmtAahObMatch && aahTallyObMatch
                    ? LedgerMatchStatus.Matched3Way
                    : !stmtAahObMatch
                        ? LedgerMatchStatus.MissingInBooks
                        : LedgerMatchStatus.TallyAahMismatch),
            Note = twoWayTally
                ? (stmtTallyObMatch ? "Opening Balance Brought Forward" : "Opening Balance Variance (Stmt vs Tally)")
                : (Math.Abs(stmtRun - aahRun) > AmountTolerance
                    ? "Opening Balance Variance (Stmt vs AAH)"
                    : "Opening Balance Brought Forward")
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

            var stmtAahNetMatch = Math.Abs((sDr - sCr) - (aDr - aCr)) <= AmountTolerance;
            var stmtTallyNetMatch = Math.Abs((sDr - sCr) - (tDr - tCr)) <= AmountTolerance;
            var tallyDiff = isTallyLinked && (Math.Abs(tDr - aDr) > AmountTolerance || Math.Abs(tCr - aCr) > AmountTolerance);
            var dayNetMatch = twoWayTally ? stmtTallyNetMatch : (stmtAahNetMatch && !tallyDiff);

            string dayNote;
            if (dayNetMatch)
            {
                dayNote = twoWayTally
                    ? "Daily Debit/Credit movement aligned (Stmt ↔ Tally)"
                    : "Daily Debit/Credit movement aligned 3-Way";
            }
            else if (!twoWayTally && tallyDiff)
            {
                dayNote = $"Daily AAH vs Tally differs by {LedgerBalanceTextFormatter.FormatSigned((tDr - tCr) - (aDr - aCr))}";
            }
            else
            {
                var discrepantLabels = matchesByDate[d]
                    .Where(m => m.Status is not (LedgerMatchStatus.Matched3Way or LedgerMatchStatus.MatchedRounding or LedgerMatchStatus.ContraLoop))
                    .Select(m => m.StatementLine is not null
                        ? (!string.IsNullOrWhiteSpace(m.ClusterLabel) ? m.ClusterLabel : m.StatementLine.ClusterLabel)
                        : twoWayTally
                            ? (!string.IsNullOrWhiteSpace(m.PrimaryTallyEntry?.DisplayDoc) ? m.PrimaryTallyEntry!.DisplayDoc : m.Note)
                            : (!string.IsNullOrWhiteSpace(m.PrimaryAahEntry?.DisplayDoc) ? m.PrimaryAahEntry!.DisplayDoc : m.Note))
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(2)
                    .ToArray();

                dayNote = discrepantLabels.Length > 0
                    ? string.Join("; ", discrepantLabels)
                    : string.Join("; ", sLines.Select(x => x.ClusterLabel).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).Take(2));
                if (string.IsNullOrWhiteSpace(dayNote))
                    dayNote = twoWayTally ? "Date-timing difference vs Tally" : "Date-timing difference vs statement/books";
            }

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
                Status = dayNetMatch ? LedgerMatchStatus.Matched3Way : (!twoWayTally && tallyDiff) ? LedgerMatchStatus.TallyAahMismatch : LedgerMatchStatus.MissingInBooks,
                Note = dayNote
            });
        }

        return rows;
    }

    private static List<MonthlyClosingVerificationRow> BuildMonthlyComparison(
        ParsedPartyStatement stmt,
        PartyBookLedgerSnapshot books,
        List<LedgerVerificationLineMatch> lineMatches,
        LedgerVerificationCompareMode compareMode)
    {
        var twoWayTally = compareMode == LedgerVerificationCompareMode.StatementVsTally;
        var allMonths = stmt.Lines.Select(l => new DateTime(l.Date.Year, l.Date.Month, 1))
            .Concat(twoWayTally ? [] : books.AahEntries.Select(e => new DateTime(e.Date.Year, e.Date.Month, 1)))
            .Concat(books.TallyEntries.Select(t => new DateTime(t.Date.Year, t.Date.Month, 1)))
            .Distinct()
            .OrderBy(d => d)
            .ToList();

        var isTallyLinked = !string.IsNullOrWhiteSpace(books.LinkedTallyCompany);
        var matchesByMonth = lineMatches.ToLookup(m => new DateTime(m.Date.Year, m.Date.Month, 1));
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
            var stmtTallyMovementMatch = Math.Abs((sDr - sCr) - (tDr - tCr)) <= 2.00m;
            var stmtTallyClosingMatch = Math.Abs(sClose - tClose) <= 2.00m;
            var tallyMovementMatch = !isTallyLinked || (Math.Abs(tDr - aDr) <= AmountTolerance && Math.Abs(tCr - aCr) <= AmountTolerance);
            var tallyClosingMatch = !isTallyLinked || Math.Abs(tClose - aClose) <= AmountTolerance;
            var tallyMatch = tallyMovementMatch && tallyClosingMatch;
            var datesDifferInsideMonth = movementMatch && sMonth.Length > 0 && aMonth.Length > 0 &&
                !sMonth.Select(x => x.Date.Date).OrderBy(x => x).SequenceEqual(aMonth.Select(x => x.Date.Date).OrderBy(x => x));
            var datesDifferStmtTally = stmtTallyMovementMatch && sMonth.Length > 0 && tMonth.Length > 0 &&
                !sMonth.Select(x => x.Date.Date).OrderBy(x => x).SequenceEqual(tMonth.Select(x => x.Date.Date).OrderBy(x => x));

            var badge = twoWayTally
                ? (stmtTallyMovementMatch && stmtTallyClosingMatch
                    ? (datesDifferStmtTally ? "Month Matched (Date Timing)" : "Month Matched (Green)")
                    : stmtTallyMovementMatch
                        ? "Month Movement Matched"
                        : $"Month Diff ({LedgerBalanceTextFormatter.FormatSigned((sDr - sCr) - (tDr - tCr))})")
                : (movementMatch && closingMatch && tallyMatch
                    ? (datesDifferInsideMonth ? "Month Matched (Date Timing)" : "Month Matched (Green)")
                    : !tallyMatch
                        ? (Math.Abs((tDr - tCr) - (aDr - aCr)) > AmountTolerance
                            ? $"AAH ≠ Tally ({LedgerBalanceTextFormatter.FormatSigned((tDr - tCr) - (aDr - aCr))})"
                            : $"AAH ≠ Tally Closing ({LedgerBalanceTextFormatter.FormatSigned(tClose - aClose)})")
                        : movementMatch
                            ? "Month Movement Matched"
                            : $"Month Diff ({LedgerBalanceTextFormatter.FormatSigned((sDr - sCr) - (aDr - aCr))})");

            var discrepantLabels = matchesByMonth[m]
                .Where(x => x.StatementLine is not null &&
                            x.Status is not (LedgerMatchStatus.Matched3Way or LedgerMatchStatus.MatchedRounding or LedgerMatchStatus.ContraLoop))
                .Select(x => !string.IsNullOrWhiteSpace(x.ClusterLabel) ? x.ClusterLabel : x.StatementLine!.ClusterLabel)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(3)
                .ToArray();

            string monthNote;
            if (twoWayTally)
            {
                if (stmtTallyMovementMatch && stmtTallyClosingMatch)
                    monthNote = "Monthly Stmt ↔ Tally Debit/Credit totals verified cleanly";
                else if (discrepantLabels.Length > 0)
                    monthNote = string.Join(", ", discrepantLabels);
                else if (stmtTallyMovementMatch)
                    monthNote = "Monthly movement verified; closing carries prior variance";
                else
                {
                    var fallback = sMonth
                        .Select(x => x.ClusterLabel)
                        .Where(s => !string.IsNullOrWhiteSpace(s))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Take(3)
                        .ToArray();
                    monthNote = fallback.Length > 0
                        ? string.Join(", ", fallback)
                        : "Tally/Statement month-cutoff variance";
                }
            }
            else if (movementMatch && closingMatch && tallyMatch)
            {
                monthNote = "Monthly Debit/Credit totals verified cleanly";
            }
            else if (!tallyMatch)
            {
                monthNote = discrepantLabels.Length > 0
                    ? $"Tally drift; {string.Join(", ", discrepantLabels)}"
                    : $"AAH vs Tally differs by {LedgerBalanceTextFormatter.FormatSigned(tClose - aClose)}";
            }
            else if (discrepantLabels.Length > 0)
            {
                monthNote = string.Join(", ", discrepantLabels);
            }
            else if (movementMatch)
            {
                monthNote = "Monthly movement verified; closing carries prior variance";
            }
            else
            {
                var fallback = sMonth
                    .Select(x => x.ClusterLabel)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(3)
                    .ToArray();
                monthNote = fallback.Length > 0
                    ? string.Join(", ", fallback)
                    : "Books/Statement month-cutoff variance";
            }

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
                MovementMatchedBetweenStmtAndTally = stmtTallyMovementMatch,
                ClosingMatchedBetweenStmtAndTally = stmtTallyClosingMatch,
                DateVarianceBetweenStmtAndTallyOnly = datesDifferStmtTally,
                TallyMatchesAah = tallyMatch,
                StatusBadge = badge,
                Note = monthNote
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
            .Where(m => m.Status is LedgerMatchStatus.MissingInBooks or LedgerMatchStatus.CrossLedgerAlert or LedgerMatchStatus.TallyAahMismatch && m.StatementLine is not null)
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
        var twoWayTally = result.CompareMode == LedgerVerificationCompareMode.StatementVsTally;
        var buckets = new List<ReconciliationBridgeBucket>();

        // 1. Invoice Rounding Bucket (sum of RoundingDelta across MatchedRounding / MissingInTally rows with rounding)
        var roundingRows = result.LineMatches
            .Where(m => Math.Abs(m.RoundingDelta) > ExactAmountTolerance &&
                        m.Status is LedgerMatchStatus.MatchedRounding or LedgerMatchStatus.MissingInTally)
            .ToArray();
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
                    SuggestedContraLedger = "Rounding Off",
                    RepresentativeDate = roundingRows.Last().Date,
                    OriginalNarration = $"Invoice rounding off across {roundingRows.Length} matched bills",
                    RowKeys = roundingRows.Select(r => r.RowKey).ToList()
                });
            }
        }

        // 2. Group remaining discrepancies cleanly by (Bucket, Direction), separating CrossLedger & MissingInStatement (BOOKS_ONLY)
        var groupedActionable = result.LineMatches
            .Where(m => m.Status is LedgerMatchStatus.CrossLedgerAlert
                or LedgerMatchStatus.MissingInBooks
                or LedgerMatchStatus.MissingInStatement
                || (m.Status == LedgerMatchStatus.TallyAahMismatch && Math.Abs(m.SignedDifference) > ExactAmountTolerance)
                || (twoWayTally && m.Status == LedgerMatchStatus.MissingInTally && Math.Abs(m.SignedDifference) > ExactAmountTolerance))
            .GroupBy(m => m.Bucket == DiscrepancyBucketKind.CrossLedgerMisclassification
                ? $"CROSS|{m.RowKey}"
                : m.Status == LedgerMatchStatus.MissingInStatement
                    ? $"BOOKS_ONLY|{(m.SignedDifference >= 0m ? "DR" : "CR")}"
                    : $"BUCKET|{m.Bucket}|{(m.SignedDifference >= 0m ? "DR" : "CR")}")
            .ToList();

        var splitBucketKinds = groupedActionable
            .Where(g => g.First().Status != LedgerMatchStatus.MissingInStatement &&
                        g.First().Bucket != DiscrepancyBucketKind.CrossLedgerMisclassification)
            .GroupBy(g => g.First().Bucket)
            .Where(x => x.Count() > 1)
            .Select(x => x.Key)
            .ToHashSet();

        foreach (var g in groupedActionable)
        {
            var first = g.First();
            var netDelta = Math.Round(g.Sum(x => x.SignedDifference), 2, MidpointRounding.AwayFromZero);
            if (Math.Abs(netDelta) < ExactAmountTolerance) continue;

            var grossDr = g.Sum(x => x.StatementLine is not null ? x.StatementLine.BookDebit : (twoWayTally ? x.TallyDebitTotal : x.AahDebitTotal));
            var grossCr = g.Sum(x => x.StatementLine is not null ? x.StatementLine.BookCredit : (twoWayTally ? x.TallyCreditTotal : x.AahCreditTotal));
            var dirSuffix = splitBucketKinds.Contains(first.Bucket)
                ? (netDelta >= 0m ? " (Dr)" : " (Cr)")
                : string.Empty;

            var title = first.Status == LedgerMatchStatus.MissingInStatement
                ? (twoWayTally
                    ? $"In Tally XML Only — Not on Statement ({g.Count()} items • {(netDelta >= 0m ? "Dr Adj" : "Cr Adj")})"
                    : $"In AAH Books Only — Not on Statement ({g.Count()} items • {(netDelta >= 0m ? "Dr Adj" : "Cr Adj")})")
                : first.Bucket switch
                {
                    DiscrepancyBucketKind.CrossLedgerMisclassification =>
                        $"Misclassified Entry in '{first.CrossLedgerHit?.MappedLedgerName}' ({first.Date:dd-MM-yyyy} • {first.CrossLedgerHit?.ReferenceNumber})",
                    DiscrepancyBucketKind.TallyAahSyncDrift =>
                        twoWayTally
                            ? $"In AAH Books — Missing in Tally XML ({g.Count()} items){dirSuffix}"
                            : $"In Tally & Statement (Missing in AAH Books: {g.Count()} items){dirSuffix}",
                    DiscrepancyBucketKind.NonGstCommercialDiscount =>
                        $"Non-GST Commercial Discounts / Schemes ({g.Count()} items: Dr {grossDr.ToString("N2", InCulture)} / Cr {grossCr.ToString("N2", InCulture)}){dirSuffix}",
                    DiscrepancyBucketKind.ParkedGstHoldCarryover =>
                        $"SPL GL Parked A/C (Circular 212/6/2024-GST) Carryover ({g.Count()} items){dirSuffix}",
                    DiscrepancyBucketKind.SecurityDepositTransfer =>
                        $"Security Deposit ↔ Trading Transfers ({g.Count()} items){dirSuffix}",
                    DiscrepancyBucketKind.SecurityDepositInterest =>
                        $"Security Deposit Interest Credits ({g.Count()} items){dirSuffix}",
                    DiscrepancyBucketKind.TdsDeduction =>
                        $"TDS Deductions u/s 194A / 194R ({g.Count()} items){dirSuffix}",
                    DiscrepancyBucketKind.MissingPurchaseOrSale =>
                        $"Unbooked Invoices / Notes ({g.Count()} items){dirSuffix}",
                    DiscrepancyBucketKind.MissingPaymentOrReceipt =>
                        $"Unbooked Payments / Receipts ({g.Count()} items){dirSuffix}",
                    _ => $"Other Statement vs Books Variance ({g.Count()} items){dirSuffix}"
                };

            var distinctClusterKeys = g
                .Select(x => (x.NormalizedClusterKey ?? string.Empty).Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var sharedClusterKey = distinctClusterKeys.Length == 1 && distinctClusterKeys[0].Length > 0
                ? distinctClusterKeys[0]
                : string.Empty;

            var suggestedContra = !string.IsNullOrWhiteSpace(first.SuggestedContraLedger)
                ? first.SuggestedContraLedger
                : g.Select(x => x.SuggestedContraLedger).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? string.Empty;

            buckets.Add(new ReconciliationBridgeBucket
            {
                BucketKey = $"BRIDGE-{g.Key}",
                Bucket = first.Bucket,
                Title = title,
                NormalizedClusterKey = sharedClusterKey,
                EntryCount = g.Count(),
                SignedAdjustmentDelta = netDelta,
                GrossDebit = grossDr,
                GrossCredit = grossCr,
                SuggestedAction = first.SuggestedAction,
                SuggestedContraLedger = suggestedContra,
                RepresentativeDate = g.Max(x => x.Date),
                OriginalNarration = g.Count() == 1
                    ? first.OriginalNarration
                    : sharedClusterKey.Length > 0
                        ? $"{first.ClusterLabel} ({g.Count()} entries)"
                        : title,
                RowKeys = g.Select(x => x.RowKey).ToList(),
                CrossLedgerHit = first.CrossLedgerHit
            });
        }

        return buckets.OrderByDescending(b => Math.Abs(b.SignedAdjustmentDelta)).ToList();
    }

    private static string BuildCleanOriginalNarration(ParsedStatementLine line)
    {
        var remarks = (line.Particulars ?? string.Empty).Trim();
        if (remarks.Length > 0)
            return remarks;

        var docPart = !string.IsNullOrWhiteSpace(line.OdnOrTaxDocNo) ? line.OdnOrTaxDocNo.Trim()
            : !string.IsNullOrWhiteSpace(line.DocNo) ? $"{line.StatementType} {line.DocNo}".Trim()
            : (line.StatementType ?? string.Empty).Trim();
        return docPart;
    }

    private static bool SameSide(PartyLedgerBookEntry entry, bool wantBookDebit) =>
        wantBookDebit ? entry.Debit > ExactAmountTolerance : entry.Credit > ExactAmountTolerance;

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
        Math.Max(hit.Debit, hit.Credit).ToString("N2", CultureInfo.GetCultureInfo("en-IN"));
}
