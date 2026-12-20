using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AccountingAutomationHub.Application.Reconciliation;
using AccountingAutomationHub.Domain.Reconciliation;
using AccountingAutomationHub.Infrastructure.Spreadsheets;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace AccountingAutomationHub.Infrastructure.Reconciliation;

/// <summary>
/// Self-learning multi-format party statement analyzer & parser (PDF, Excel, CSV, OCR).
/// Infers table columns, X-coordinates, wrapped rows, sign conventions, vendor perspective,
/// and embedded SPL GL / Security Deposit sub-ledgers dynamically without hardcoding vendor layouts.
/// </summary>
public sealed partial class PartyStatementFormatAnalyzer(
    IOcrStatementTextExtractor? ocrFallback = null,
    ILedgerVerificationRepository? repository = null) : IPartyStatementParser
{
    private static readonly string[] SupportedDateFormats =
    [
        "dd.MM.yyyy", "d.M.yyyy",
        "dd-MM-yyyy", "d-M-yyyy",
        "dd/MM/yyyy", "d/M/yyyy",
        "yyyy-MM-dd", "yyyy/MM/dd",
        "dd-MMM-yyyy", "d-MMM-yyyy",
        "dd-MMM-yy", "d-MMM-yy",
        "dd MMM yyyy", "dd.MM.yy", "dd-MM-yy"
    ];

    private sealed record VisualToken(string Text, double Left, double Right, double Bottom, double Top, int PageNumber);
    private sealed record VisualLine(int PageNumber, double Bottom, List<VisualToken> Tokens)
    {
        public string JoinedText => string.Join(" ", Tokens.OrderBy(t => t.Left).Select(t => t.Text)).Trim();
    }

    private sealed class CapturedRowBlock
    {
        public int LineNumber { get; init; }
        public int PageNumber { get; init; }
        public DateTime Date { get; init; }
        public List<List<VisualToken>> TokenLines { get; } = [];
        public string RawJoined => string.Join("\n", TokenLines.Select(line => string.Join(" ", line.OrderBy(t => t.Left).Select(t => t.Text)).Trim()));
    }

    private sealed class NumericAnchorLayout
    {
        public double? QtyX { get; init; }
        public double? DebitX { get; init; }
        public double? CreditX { get; init; }
        public double? BalanceX { get; init; }
        public double Tolerance { get; init; } = 36.0;
    }

    public async Task<ParsedPartyStatement> ParseAsync(
        string filePath,
        PartyStatementFormatProfile? learnedProfile = null,
        StatementPerspective? perspectiveOverride = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (!File.Exists(filePath))
            throw new FileNotFoundException("Party statement file was not found.", filePath);

        var extension = Path.GetExtension(filePath).ToLowerInvariant();
        ParsedPartyStatement result;

        if (extension is ".xlsx" or ".xls" or ".xlsb" or ".xlsm" or ".csv" or ".txt" or ".tsv")
        {
            result = ParseSpreadsheet(filePath, learnedProfile, perspectiveOverride, cancellationToken);
        }
        else if (extension is ".pdf")
        {
            result = await ParsePdfAsync(filePath, learnedProfile, perspectiveOverride, cancellationToken).ConfigureAwait(false);
        }
        else if (extension is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp" or ".tif" or ".tiff")
        {
            result = await ParseViaOcrAsync(filePath, "Image", learnedProfile, perspectiveOverride, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // Fallback probe as delimited/workbook first, then PDF.
            try
            {
                result = ParseSpreadsheet(filePath, learnedProfile, perspectiveOverride, cancellationToken);
            }
            catch
            {
                result = await ParsePdfAsync(filePath, learnedProfile, perspectiveOverride, cancellationToken).ConfigureAwait(false);
            }
        }

        // Persist updated/learned profile cleanly when repository is attached.
        if (repository is not null && result.Lines.Count > 0 && !string.IsNullOrWhiteSpace(result.FormatProfile.LayoutSignature))
        {
            try
            {
                var existing = repository.FindBestFormatProfile(
                    result.FormatProfile.LayoutSignature,
                    result.FormatProfile.VendorNameKey,
                    result.FormatProfile.VendorGstin);
                if (existing is not null)
                {
                    result.FormatProfile.PersistentId = existing.PersistentId;
                    result.FormatProfile.ConfirmedUseCount = existing.ConfirmedUseCount + 1;
                    if (perspectiveOverride is null or StatementPerspective.Auto && existing.Perspective != StatementPerspective.Auto)
                    {
                        result.FormatProfile.Perspective = existing.Perspective;
                    }
                }
                else
                {
                    result.FormatProfile.ConfirmedUseCount = 1;
                }
                result.FormatProfile.UpdatedUtc = DateTime.UtcNow;
                repository.SaveFormatProfile(result.FormatProfile);
            }
            catch
            {
                // Format profile persistence is best-effort learning, never fatal to parsing.
            }
        }

        return result;
    }

    private async Task<ParsedPartyStatement> ParsePdfAsync(
        string filePath,
        PartyStatementFormatProfile? learnedProfile,
        StatementPerspective? perspectiveOverride,
        CancellationToken cancellationToken)
    {
        var visualLines = new List<VisualLine>();
        var totalWords = 0;

        using (var pdf = PdfDocument.Open(filePath))
        {
            for (var pageIdx = 1; pageIdx <= pdf.NumberOfPages; pageIdx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var page = pdf.GetPage(pageIdx);
                var words = page.GetWords()
                    .Where(w => !string.IsNullOrWhiteSpace(w.Text))
                    .Select(w => new VisualToken(
                        w.Text.Trim(),
                        w.BoundingBox.Left,
                        w.BoundingBox.Right,
                        w.BoundingBox.Bottom,
                        w.BoundingBox.Top,
                        pageIdx))
                    .ToList();
                totalWords += words.Count;
                visualLines.AddRange(GroupWordsIntoVisualLines(words, pageIdx));
            }
        }

        if (totalWords < 12)
        {
            if (ocrFallback is not null)
                return await ParseViaOcrAsync(filePath, "Scanned PDF (OCR)", learnedProfile, perspectiveOverride, cancellationToken).ConfigureAwait(false);
            throw new InvalidDataException("The PDF contains no selectable text layer (appears scanned), and no OCR fallback was supplied.");
        }

        return AnalyzeVisualLines(filePath, "PDF", visualLines, learnedProfile, perspectiveOverride, cancellationToken);
    }

    private async Task<ParsedPartyStatement> ParseViaOcrAsync(
        string filePath,
        string formatLabel,
        PartyStatementFormatProfile? learnedProfile,
        StatementPerspective? perspectiveOverride,
        CancellationToken cancellationToken)
    {
        if (ocrFallback is null)
            throw new InvalidOperationException("OCR extractor is required for scanned PDFs and images.");

        var pages = await ocrFallback.ExtractPagesTextAsync(filePath, cancellationToken).ConfigureAwait(false);
        var visualLines = new List<VisualLine>();
        var syntheticY = 10000.0;
        for (var p = 0; p < pages.Count; p++)
        {
            var rawLines = (pages[p] ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            foreach (var rawLine in rawLines)
            {
                var tokens = Regex.Matches(rawLine, @"\S+")
                    .Select(m => new VisualToken(m.Value, m.Index * 7.0, (m.Index + m.Length) * 7.0, syntheticY, syntheticY + 9.0, p + 1))
                    .ToList();
                if (tokens.Count > 0)
                {
                    visualLines.Add(new VisualLine(p + 1, syntheticY, tokens));
                    syntheticY -= 12.0;
                }
            }
        }

        return AnalyzeVisualLines(filePath, formatLabel, visualLines, learnedProfile, perspectiveOverride, cancellationToken);
    }

    private ParsedPartyStatement ParseSpreadsheet(
        string filePath,
        PartyStatementFormatProfile? learnedProfile,
        StatementPerspective? perspectiveOverride,
        CancellationToken cancellationToken)
    {
        var reader = new FlexibleWorkbookReader();
        var workbook = reader.Read(filePath, cancellationToken);
        var sheet = workbook.Worksheets.Values
            .OrderByDescending(w => w.MaxRow)
            .FirstOrDefault()
            ?? throw new InvalidDataException("The statement workbook does not contain any worksheet.");

        // Convert grid cells into synthetic VisualTokens with fixed column spacing (100pt per column)
        // so column discovery, header learning, sign detection, and perspective logic work identically!
        var visualLines = new List<VisualLine>(sheet.MaxRow);
        var syntheticY = sheet.MaxRow * 14.0 + 100.0;
        for (var r = 1; r <= sheet.MaxRow; r++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!sheet.Rows.TryGetValue(r, out var cols) || cols.Count == 0)
                continue;

            var rowTokens = new List<VisualToken>();
            foreach (var kvp in cols.OrderBy(c => c.Key))
            {
                var cell = (kvp.Value ?? string.Empty).Trim();
                if (cell.Length == 0) continue;
                var colStart = (kvp.Key - 1) * 140.0;
                // Preserve exact column separation cleanly
                rowTokens.Add(new VisualToken(cell, colStart, colStart + Math.Min(130.0, cell.Length * 6.5), syntheticY, syntheticY + 10.0, 1));
            }
            if (rowTokens.Count > 0)
            {
                visualLines.Add(new VisualLine(1, syntheticY, rowTokens));
                syntheticY -= 14.0;
            }
        }

        var ext = Path.GetExtension(filePath).TrimStart('.').ToUpperInvariant();
        return AnalyzeVisualLines(filePath, string.IsNullOrEmpty(ext) ? "Excel" : ext, visualLines, learnedProfile, perspectiveOverride, cancellationToken, isTabularGrid: true);
    }

    private ParsedPartyStatement AnalyzeVisualLines(
        string filePath,
        string sourceFormat,
        List<VisualLine> visualLines,
        PartyStatementFormatProfile? learnedProfile,
        StatementPerspective? perspectiveOverride,
        CancellationToken cancellationToken,
        bool isTabularGrid = false)
    {
        var statement = new ParsedPartyStatement
        {
            FilePath = filePath,
            FileName = Path.GetFileName(filePath),
            SourceFormat = sourceFormat
        };

        if (visualLines.Count == 0)
        {
            statement.Warnings.Add("No text or rows extracted from statement.");
            return statement;
        }

        // 1. Find table header band (line containing Date + Debit/Credit/Balance/Particulars)
        var headerIndex = FindMainHeaderLineIndex(visualLines);
        var metadataEndIndex = headerIndex >= 0 ? headerIndex : Math.Min(visualLines.Count, 28);
        ExtractStatementMetadata(visualLines.Take(metadataEndIndex).ToList(), statement);

        // Include page-top metadata before first date if Opening Balance appeared below header (JSW puts "Opening Balance B/F" below header!)
        var headerDefs = headerIndex >= 0
            ? ExtractHeaderColumns(visualLines, headerIndex, isTabularGrid)
            : new List<StatementColumnDefinition>();

        var startScanIdx = headerIndex >= 0 ? headerIndex + 1 : 0;
        // Advance past second line of 2-line wrapped header if present
        if (headerIndex >= 0 && headerIndex + 1 < visualLines.Count && IsContinuationHeaderLine(visualLines[headerIndex + 1]))
            startScanIdx = headerIndex + 2;

        // 2. Compute layout signature & consult learned profile if none passed explicitly
        var signature = ComputeLayoutSignature(headerDefs, visualLines.Skip(headerIndex >= 0 ? headerIndex : 0).Take(12).ToList(), sourceFormat);
        if (learnedProfile is null && repository is not null)
        {
            learnedProfile = repository.FindBestFormatProfile(
                signature,
                NormalizeVendorKey(statement.PartyName),
                statement.PartyGstin);
        }

        // 3. Separate main transaction blocks vs Opening/Closing/Totals vs Sub-Ledger appendices (SPL GL / Security Deposit)
        var capturedBlocks = new List<CapturedRowBlock>();
        CapturedRowBlock? activeBlock = null;
        ParsedStatementSubLedgerSection? activeSubSection = null;
        bool trailingMinusObserved = false;
        decimal? openingRaw = null;
        decimal? closingRaw = null;
        decimal? reportedTotalDr = null;
        decimal? reportedTotalCr = null;
        bool openingIncludedInTotals = false;

        for (var i = startScanIdx; i < visualLines.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = visualLines[i];
            var text = line.JoinedText;
            if (string.IsNullOrWhiteSpace(text)) continue;

            // Check for embedded SPL GL / Security Deposit appendix start
            if (IsSubLedgerAppendixHeader(text))
            {
                activeBlock = null;
                activeSubSection = new ParsedStatementSubLedgerSection { SectionTitle = text };
                statement.SubLedgerSections.Add(activeSubSection);
                continue;
            }

            // Inside Sub-Ledger appendix table
            if (activeSubSection is not null)
            {
                if (IsFooterDisclaimerLine(text))
                {
                    activeSubSection = null;
                    continue;
                }
                if (IsSubLedgerColumnHeader(text) || IsPageBannerLine(text))
                    continue;

                if (text.Contains("Opening Balance", StringComparison.OrdinalIgnoreCase))
                {
                    var ob = ExtractSignedMoneyTokens(line.Tokens, out var hasTrailingMinus).LastOrDefault();
                    if (hasTrailingMinus) trailingMinusObserved = true;
                    activeSubSection.OpeningBalance = ob;
                    if (activeSubSection.ClosingBalance == 0m)
                        activeSubSection.ClosingBalance = ob;
                    continue;
                }

                if (text.Contains("Security Balance", StringComparison.OrdinalIgnoreCase) ||
                    text.Contains("Closing Balance", StringComparison.OrdinalIgnoreCase))
                {
                    var cb = ExtractSignedMoneyTokens(line.Tokens, out var hasTrailingMinus).LastOrDefault();
                    if (hasTrailingMinus) trailingMinusObserved = true;
                    activeSubSection.ClosingBalance = cb;
                    continue;
                }

                if (TryExtractLeadingDate(line.Tokens, out var subDate, out _))
                {
                    var nums = ExtractSignedMoneyTokens(line.Tokens, out var hasTm);
                    if (hasTm) trailingMinusObserved = true;
                    var entry = new ParsedStatementSubLedgerEntry
                    {
                        Date = subDate,
                        DocumentNo = line.Tokens.Skip(1).FirstOrDefault()?.Text ?? string.Empty,
                        Narration = string.Join(" ", line.Tokens.Skip(2).Where(t => !IsMoneyLikeToken(t.Text)).Select(t => t.Text)),
                        OpeningBalance = nums.Count >= 3 ? nums[^3] : 0m,
                        Debit = 0m,
                        Credit = 0m,
                        ClosingBalance = nums.Count >= 1 ? nums[^1] : 0m
                    };
                    if (nums.Count >= 2)
                    {
                        var delta = entry.ClosingBalance - (nums.Count >= 3 ? entry.OpeningBalance : activeSubSection.Entries.LastOrDefault()?.ClosingBalance ?? activeSubSection.OpeningBalance);
                        if (delta < 0) entry.Credit = Math.Abs(nums[^2]);
                        else entry.Debit = Math.Abs(nums[^2]);
                    }
                    activeSubSection.Entries.Add(entry);
                    activeSubSection.ClosingBalance = entry.ClosingBalance;
                }
                else if (activeSubSection.Entries.Count > 0 && !IsFooterDisclaimerLine(text))
                {
                    var nums = ExtractSignedMoneyTokens(line.Tokens, out var hasTm);
                    if (hasTm) trailingMinusObserved = true;
                    var last = activeSubSection.Entries[^1];
                    var extraText = string.Join(" ", line.Tokens.Where(t => !IsMoneyLikeToken(t.Text)).Select(t => t.Text));
                    if (!string.IsNullOrWhiteSpace(extraText))
                        last.Narration = (last.Narration + " " + extraText).Trim();
                    if (nums.Count >= 2)
                    {
                        last.ClosingBalance = nums[^1];
                        if (nums.Count >= 3) last.OpeningBalance = nums[^3];
                        var prevBal = last.OpeningBalance != 0m ? last.OpeningBalance : (activeSubSection.Entries.Count >= 2 ? activeSubSection.Entries[^2].ClosingBalance : activeSubSection.OpeningBalance);
                        var delta = last.ClosingBalance - prevBal;
                        if (delta < 0) { last.Credit = Math.Abs(nums[^2]); last.Debit = 0m; }
                        else { last.Debit = Math.Abs(nums[^2]); last.Credit = 0m; }
                        activeSubSection.ClosingBalance = last.ClosingBalance;
                    }
                }
                continue;
            }

            // Skip repeating page headers & disclaimers
            if (IsPageBannerLine(text) || IsFooterDisclaimerLine(text) || IsRepeatedTableHeader(text, headerDefs))
                continue;

            // Opening balance row inside main table (JSW puts "Opening Balance B/F 990,556.10 990,556.10")
            if (Regex.IsMatch(text, @"\bOpening\s+Balance\b", RegexOptions.IgnoreCase))
            {
                var nums = ExtractSignedMoneyTokens(line.Tokens, out var tm);
                if (tm) trailingMinusObserved = true;
                if (nums.Count > 0)
                {
                    openingRaw = nums[^1];
                    if (text.Contains("(CR)", StringComparison.OrdinalIgnoreCase) && openingRaw > 0)
                        openingRaw = -openingRaw;
                }
                continue;
            }

            // Closing balance line / Totals row
            if (Regex.IsMatch(text, @"^(Grand\s+Total|Monthly\s+Total|Total|Closing\s+Balance)\b", RegexOptions.IgnoreCase))
            {
                activeBlock = null;
                var nums = ExtractSignedMoneyTokens(line.Tokens, out var tm);
                if (tm) trailingMinusObserved = true;

                if (text.StartsWith("Closing Balance", StringComparison.OrdinalIgnoreCase) && nums.Count > 0)
                {
                    closingRaw = nums[^1];
                }
                else if (text.StartsWith("Grand Total", StringComparison.OrdinalIgnoreCase) && nums.Count >= 3)
                {
                    reportedTotalDr = nums[^3];
                    reportedTotalCr = nums[^2];
                    closingRaw ??= nums[^1];
                    openingIncludedInTotals = true;
                }
                else if (text.StartsWith("Total", StringComparison.OrdinalIgnoreCase) && nums.Count >= 3)
                {
                    reportedTotalDr = nums[^3];
                    reportedTotalCr = nums[^2];
                    closingRaw ??= nums[^1];
                }
                continue;
            }

            // Transaction block start (line starts with a Date token)
            if (TryExtractLeadingDate(line.Tokens, out var parsedDate, out _))
            {
                activeBlock = new CapturedRowBlock
                {
                    LineNumber = capturedBlocks.Count + 1,
                    PageNumber = line.PageNumber,
                    Date = parsedDate
                };
                activeBlock.TokenLines.Add(line.Tokens);
                capturedBlocks.Add(activeBlock);
            }
            else if (activeBlock is not null)
            {
                // Multi-line wrapped row continuation (like Shree Cement!)
                activeBlock.TokenLines.Add(line.Tokens);
            }
        }

        // Also allow metadata Opening Balance from top header if not found in table
        if (openingRaw is null && statement.StatementRawOpeningBalance != 0m)
            openingRaw = statement.StatementRawOpeningBalance;

        // 4. Learn empirical Debit / Credit / Balance numeric X-column anchors from all monetary tokens
        var anchorLayout = LearnNumericAnchors(capturedBlocks, headerDefs, isTabularGrid);

        // 5. Parse each CapturedRowBlock with Running Balance Verification
        decimal running = openingRaw ?? 0m;
        var odnHeaderDef = headerDefs.FirstOrDefault(c => c.Role is StatementColumnRole.OdnOrTaxDocNo or StatementColumnRole.DocNo);
        var docHeaderDef = headerDefs.FirstOrDefault(c => c.Role == StatementColumnRole.DocNo);
        var partHeaderDef = headerDefs.FirstOrDefault(c => c.Role is StatementColumnRole.Particulars or StatementColumnRole.RefNo);

        foreach (var block in capturedBlocks)
        {
            var allTokens = block.TokenLines.SelectMany(l => l).ToList();
            var moneyCandidates = new List<(decimal SignedVal, bool TrailingMinus, double RightX, int TokenIdx)>();
            for (var tIdx = 0; tIdx < allTokens.Count; tIdx++)
            {
                var tok = allTokens[tIdx];
                if (!TryParseMoneyToken(tok.Text, out var val, out var tm, out var isThreeDecimalQty))
                    continue;
                if (isThreeDecimalQty)
                    continue; // e.g., JSW Quantity [MT] 10.000-
                if (tm) trailingMinusObserved = true;
                moneyCandidates.Add((val, tm, tok.Right, tIdx));
            }

            decimal rowBal = 0m;
            bool hasRowBal = false;
            decimal rowDr = 0m;
            decimal rowCr = 0m;

            if (moneyCandidates.Count > 0)
            {
                // Identify running balance token: either closest to BalanceX or rightmost candidate on block
                var balCandidateIdx = moneyCandidates.Count - 1;
                if (anchorLayout.BalanceX.HasValue)
                {
                    var nearestBal = moneyCandidates
                        .Select((c, idx) => (Idx: idx, Dist: Math.Abs(c.RightX - anchorLayout.BalanceX.Value)))
                        .OrderBy(x => x.Dist)
                        .First();
                    if (nearestBal.Dist <= anchorLayout.Tolerance * 1.4 || moneyCandidates.Count >= 2)
                        balCandidateIdx = nearestBal.Idx;
                }

                // If block only has 1 number and NO BalanceX match, treat as Debit/Credit instead of balance
                var hasMultipleNums = moneyCandidates.Count >= 2 ||
                    (anchorLayout.BalanceX.HasValue && Math.Abs(moneyCandidates[balCandidateIdx].RightX - anchorLayout.BalanceX.Value) <= anchorLayout.Tolerance * 1.4);

                if (hasMultipleNums)
                {
                    rowBal = moneyCandidates[balCandidateIdx].SignedVal;
                    hasRowBal = true;
                }

                var txNums = hasMultipleNums
                    ? moneyCandidates.Where((_, idx) => idx != balCandidateIdx).ToList()
                    : moneyCandidates;

                if (txNums.Count == 1)
                {
                    var txAmt = Math.Abs(txNums[0].SignedVal);
                    var resolvedByBalance = false;

                    // Mathematical self-proof via Running Balance continuity!
                    if (hasRowBal && (openingRaw.HasValue || block.LineNumber > 1))
                    {
                        var delta = rowBal - running;
                        if (Math.Abs(Math.Abs(delta) - txAmt) <= 0.05m)
                        {
                            if (delta >= 0m) rowDr = txAmt;
                            else rowCr = txAmt;
                            resolvedByBalance = true;
                        }
                    }

                    if (!resolvedByBalance)
                    {
                        var x = txNums[0].RightX;
                        if (anchorLayout.DebitX.HasValue && anchorLayout.CreditX.HasValue)
                        {
                            if (Math.Abs(x - anchorLayout.DebitX.Value) <= Math.Abs(x - anchorLayout.CreditX.Value))
                                rowDr = txAmt;
                            else
                                rowCr = txAmt;
                        }
                        else
                        {
                            // Single amount fallback via StatementType keyword
                            var rowText = block.RawJoined;
                            if (Regex.IsMatch(rowText, @"\b(INV|DN|DRN|DEBIT)\b", RegexOptions.IgnoreCase))
                                rowDr = txAmt;
                            else
                                rowCr = txAmt;
                        }
                    }
                }
                else if (txNums.Count >= 2)
                {
                    // Check if both Debit & Credit exist on row, or match by X distance
                    foreach (var n in txNums)
                    {
                        var txAmt = Math.Abs(n.SignedVal);
                        if (anchorLayout.DebitX.HasValue && anchorLayout.CreditX.HasValue)
                        {
                            if (Math.Abs(n.RightX - anchorLayout.DebitX.Value) <= Math.Abs(n.RightX - anchorLayout.CreditX.Value))
                                rowDr += txAmt;
                            else
                                rowCr += txAmt;
                        }
                    }
                }

                if (hasRowBal) running = rowBal;
                else running += rowDr - rowCr;
            }

            ExtractIdentifiersFromBlock(block, headerDefs, isTabularGrid, out var stmtType, out var docNo, out var odnNo, out var payRef, out var refTag, out var particulars, out var qty);

            var lineObj = new ParsedStatementLine
            {
                LineNumber = block.LineNumber,
                PageNumber = block.PageNumber,
                Date = block.Date,
                StatementType = stmtType,
                DocNo = docNo,
                OdnOrTaxDocNo = odnNo,
                PaymentRef = payRef,
                RefTag = refTag,
                Particulars = particulars,
                Quantity = qty,
                StatementDebit = rowDr,
                StatementCredit = rowCr,
                StatementRunningBalance = hasRowBal ? rowBal : running,
                RawText = block.RawJoined
            };

            lineObj.NormalizedClusterKey = PartyStatementClusterHelper.BuildClusterKey(lineObj.Particulars, lineObj.StatementType, lineObj.RefTag);
            lineObj.ClusterLabel = PartyStatementClusterHelper.BuildFriendlyClusterLabel(lineObj.Particulars, lineObj.StatementType, lineObj.RefTag);
            statement.Lines.Add(lineObj);
        }

        // 6. Resolve Perspective (VendorMirror vs DirectBooks) & normalize BookDebit/BookCredit/Signed OB & CB
        var resolvedPerspective = DeterminePerspective(statement, learnedProfile, perspectiveOverride, openingRaw, closingRaw, headerDefs);
        statement.Perspective = resolvedPerspective;
        statement.StatementRawOpeningBalance = openingRaw ?? 0m;
        statement.StatementRawClosingBalance = closingRaw ?? (statement.Lines.LastOrDefault()?.StatementRunningBalance ?? 0m);
        statement.ReportedTotalDebit = reportedTotalDr;
        statement.ReportedTotalCredit = reportedTotalCr;

        if (resolvedPerspective == StatementPerspective.VendorMirror)
        {
            // In Vendor statement: Vendor Debit (+bal) = Client Credit (Liability)
            statement.OpeningBalanceSigned = -(statement.StatementRawOpeningBalance);
            statement.ClosingBalanceSigned = -(statement.StatementRawClosingBalance);
            foreach (var l in statement.Lines)
            {
                l.BookDebit = l.StatementCredit;
                l.BookCredit = l.StatementDebit;
            }
        }
        else
        {
            statement.OpeningBalanceSigned = statement.StatementRawOpeningBalance;
            statement.ClosingBalanceSigned = statement.StatementRawClosingBalance;
            foreach (var l in statement.Lines)
            {
                l.BookDebit = l.StatementDebit;
                l.BookCredit = l.StatementCredit;
            }
        }

        if (statement.SecurityDepositAmount is null && statement.SubLedgerSections.Count > 0)
        {
            var secSub = statement.SubLedgerSections.FirstOrDefault(s =>
                s.SectionTitle.Contains("Sec", StringComparison.OrdinalIgnoreCase) ||
                s.SectionTitle.Contains("Deposit", StringComparison.OrdinalIgnoreCase) ||
                s.SectionTitle.Contains("SPL", StringComparison.OrdinalIgnoreCase));
            if (secSub is not null)
            {
                var sdAbs = Math.Abs(secSub.ClosingBalance != 0m ? secSub.ClosingBalance : secSub.OpeningBalance);
                if (sdAbs > 0m)
                {
                    statement.SecurityDepositAmount = sdAbs;
                    if (string.IsNullOrWhiteSpace(statement.SecurityDepositText))
                        statement.SecurityDepositText = sdAbs.ToString("N2", CultureInfo.InvariantCulture);
                }
            }
        }

        statement.FormatProfile = new PartyStatementFormatProfile
        {
            LayoutSignature = signature,
            VendorNameKey = NormalizeVendorKey(statement.PartyName),
            VendorGstin = statement.PartyGstin,
            DisplayName = string.IsNullOrWhiteSpace(statement.PartyName) ? statement.FileName : statement.PartyName,
            Perspective = resolvedPerspective,
            DateFormat = learnedProfile?.DateFormat ?? "dd.MM.yyyy",
            TrailingMinusMeansCredit = trailingMinusObserved,
            MultiLineWrappedRows = statement.Lines.Any(l => l.RawText.Contains('\n')),
            OpeningIncludedInTotalDebit = openingIncludedInTotals,
            Columns = headerDefs,
            SubLedgerSectionMarkers = statement.SubLedgerSections.Select(s => s.SectionTitle).ToList(),
            LastConfidence = statement.Lines.Count > 0 ? 0.96m : 0.40m,
            UpdatedUtc = DateTime.UtcNow
        };

        return statement;
    }

    private static List<VisualLine> GroupWordsIntoVisualLines(List<VisualToken> words, int pageNumber)
    {
        var lines = new List<VisualLine>();
        foreach (var word in words.OrderByDescending(w => w.Bottom).ThenBy(w => w.Left))
        {
            var match = lines.LastOrDefault(l => Math.Abs(l.Bottom - word.Bottom) <= 3.5);
            if (match is not null)
            {
                match.Tokens.Add(word);
            }
            else
            {
                lines.Add(new VisualLine(pageNumber, word.Bottom, [word]));
            }
        }
        foreach (var line in lines)
            line.Tokens.Sort((a, b) => a.Left.CompareTo(b.Left));
        return lines;
    }

    private static int FindMainHeaderLineIndex(List<VisualLine> lines)
    {
        for (var i = 0; i < Math.Min(lines.Count, 40); i++)
        {
            var text = lines[i].JoinedText;
            var hasDate = Regex.IsMatch(text, @"\b(Post(ing)?\s*Date|Date|Vch\.?\s*Date)\b", RegexOptions.IgnoreCase);
            var hasMoneyCol = Regex.IsMatch(text, @"\b(Debit|Credit|Balance)\b", RegexOptions.IgnoreCase);
            var hasDocOrPart = Regex.IsMatch(text, @"\b(Doc|Particulars|Remarks|Narration|Voucher)\b", RegexOptions.IgnoreCase);
            if (hasDate && (hasMoneyCol || hasDocOrPart))
                return i;
        }
        return -1;
    }

    private static bool IsContinuationHeaderLine(VisualLine nextLine)
    {
        var text = nextLine.JoinedText;
        if (TryExtractLeadingDate(nextLine.Tokens, out _, out _)) return false;
        return Regex.IsMatch(text, @"\b(ODN\s*No|Pay\.?\s*Ref|DRN/DI|Description|Date)\b", RegexOptions.IgnoreCase);
    }

    private static List<StatementColumnDefinition> ExtractHeaderColumns(
        List<VisualLine> lines,
        int headerIdx,
        bool isTabularGrid)
    {
        var cols = new List<StatementColumnDefinition>();
        var tokens = new List<VisualToken>(lines[headerIdx].Tokens);
        if (headerIdx + 1 < lines.Count && IsContinuationHeaderLine(lines[headerIdx + 1]))
            tokens.AddRange(lines[headerIdx + 1].Tokens);

        if (isTabularGrid)
        {
            for (var c = 0; c < lines[headerIdx].Tokens.Count; c++)
            {
                var tok = lines[headerIdx].Tokens[c];
                cols.Add(new StatementColumnDefinition
                {
                    Role = ClassifyHeaderRole(tok.Text),
                    HeaderText = tok.Text,
                    ColumnIndex = c,
                    LeftX = tok.Left,
                    RightX = tok.Right
                });
            }
            return cols;
        }

        // Merge horizontally adjacent header words (gap <= 14pt) into column headers
        var ordered = tokens.OrderBy(t => t.Left).ToList();
        var merged = new List<(string Text, double Left, double Right)>();
        foreach (var t in ordered)
        {
            // Check first row tokens primarily to prevent merging across distant rows
            if (merged.Count > 0 && Math.Abs(t.Left - merged[^1].Right) <= 10.0)
            {
                var prev = merged[^1];
                merged[^1] = ($"{prev.Text} {t.Text}", Math.Min(prev.Left, t.Left), Math.Max(prev.Right, t.Right));
            }
            else
            {
                merged.Add((t.Text, t.Left, t.Right));
            }
        }

        // Pair second-line header words into matching first-line header columns by X overlap
        var topTokens = lines[headerIdx].Tokens.OrderBy(t => t.Left).ToList();
        var primaryCols = new List<(string Text, double Left, double Right)>();
        foreach (var t in topTokens)
        {
            if (primaryCols.Count > 0 && t.Left - primaryCols[^1].Right <= 9.0)
            {
                var prev = primaryCols[^1];
                primaryCols[^1] = ($"{prev.Text} {t.Text}", prev.Left, Math.Max(prev.Right, t.Right));
            }
            else
            {
                primaryCols.Add((t.Text, t.Left, t.Right));
            }
        }

        for (var i = 0; i < primaryCols.Count; i++)
        {
            var c = primaryCols[i];
            var subTexts = headerIdx + 1 < lines.Count && IsContinuationHeaderLine(lines[headerIdx + 1])
                ? lines[headerIdx + 1].Tokens
                    .Where(st => st.Right >= c.Left - 12 && st.Left <= c.Right + 24)
                    .OrderBy(st => st.Left)
                    .Select(st => st.Text)
                : [];
            var combinedTitle = string.Join(" / ", new[] { c.Text, string.Join(" ", subTexts) }.Where(s => !string.IsNullOrWhiteSpace(s)));
            cols.Add(new StatementColumnDefinition
            {
                Role = ClassifyHeaderRole(combinedTitle),
                HeaderText = combinedTitle,
                ColumnIndex = i,
                LeftX = c.Left,
                RightX = c.Right
            });
        }
        return cols;
    }

    private static StatementColumnRole ClassifyHeaderRole(string headerText)
    {
        var h = (headerText ?? string.Empty).ToUpperInvariant();
        if (h.Contains("ODN") || h.Contains("EXCISE") || h.Contains("INV/CRN") || h.Contains("TAX INV")) return StatementColumnRole.OdnOrTaxDocNo;
        if (h.Contains("PAY. REF") || h.Contains("PAY REF") || h.Contains("UTR") || h.Contains("IMPS")) return StatementColumnRole.PaymentRef;
        if (h.Contains("DATE") && !h.Contains("UPD")) return StatementColumnRole.Date;
        if (h == "TYPE" || h.Contains("VCH TYPE") || h.Contains("VOUCHER TYPE")) return StatementColumnRole.VoucherType;
        if (h.Contains("DOC NO") || h.Contains("VCH NO") || h.Contains("VOUCHER NO")) return StatementColumnRole.DocNo;
        if (h.Contains("REF. NO") || h.Contains("REF NO") || h.Contains("SO NO")) return StatementColumnRole.RefNo;
        if (h.Contains("DEBIT") || h.StartsWith("DR")) return StatementColumnRole.Debit;
        if (h.Contains("CREDIT") || h.StartsWith("CR")) return StatementColumnRole.Credit;
        if (h.Contains("BAL")) return StatementColumnRole.Balance;
        if (h.Contains("QTY") || h.Contains("QUANTITY")) return StatementColumnRole.Quantity;
        if (h.Contains("PARTICULAR") || h.Contains("REMARK") || h.Contains("NARRATION") || h.Contains("MATERIAL") || h.Contains("DESCRIPTION"))
            return StatementColumnRole.Particulars;
        return StatementColumnRole.Unknown;
    }

    private static NumericAnchorLayout LearnNumericAnchors(
        List<CapturedRowBlock> blocks,
        List<StatementColumnDefinition> headerDefs,
        bool isTabularGrid)
    {
        if (isTabularGrid)
        {
            var drCol = headerDefs.FirstOrDefault(c => c.Role == StatementColumnRole.Debit);
            var crCol = headerDefs.FirstOrDefault(c => c.Role == StatementColumnRole.Credit);
            var balCol = headerDefs.FirstOrDefault(c => c.Role == StatementColumnRole.Balance);
            return new NumericAnchorLayout
            {
                DebitX = drCol is not null ? (drCol.LeftX + drCol.RightX) / 2.0 : null,
                CreditX = crCol is not null ? (crCol.LeftX + crCol.RightX) / 2.0 : null,
                BalanceX = balCol is not null ? (balCol.LeftX + balCol.RightX) / 2.0 : null,
                Tolerance = 68.0
            };
        }

        // Gather right-aligned X coordinates of every 2-decimal monetary value across the statement!
        var rightXs = new List<double>();
        foreach (var b in blocks)
        {
            foreach (var line in b.TokenLines)
            {
                foreach (var t in line)
                {
                    if (TryParseMoneyToken(t.Text, out _, out _, out var isQty) && !isQty)
                        rightXs.Add(t.Right);
                }
            }
        }

        // Cluster RightX positions cleanly into right-to-left peaks (Balance, Credit, Debit)
        var clusters = new List<(double Center, int Count)>();
        foreach (var x in rightXs.OrderBy(v => v))
        {
            var idx = clusters.FindIndex(c => Math.Abs(c.Center - x) <= 22.0);
            if (idx >= 0)
            {
                var c = clusters[idx];
                clusters[idx] = ((c.Center * c.Count + x) / (c.Count + 1), c.Count + 1);
            }
            else
            {
                clusters.Add((x, 1));
            }
        }

        var significant = clusters
            .Where(c => c.Count >= Math.Max(2, blocks.Count / 15))
            .OrderByDescending(c => c.Center)
            .ToList();

        double? balX = significant.Count >= 1 ? significant[0].Center : headerDefs.FirstOrDefault(c => c.Role == StatementColumnRole.Balance)?.RightX;
        double? crX = significant.Count >= 2 ? significant[1].Center : headerDefs.FirstOrDefault(c => c.Role == StatementColumnRole.Credit)?.RightX;
        double? drX = significant.Count >= 3 ? significant[2].Center : headerDefs.FirstOrDefault(c => c.Role == StatementColumnRole.Debit)?.RightX;

        // Cross-check against header X positions when only 2 clusters appeared (e.g. rarely used Credit or Debit)
        var hDr = headerDefs.FirstOrDefault(c => c.Role == StatementColumnRole.Debit);
        var hCr = headerDefs.FirstOrDefault(c => c.Role == StatementColumnRole.Credit);
        if (hDr is not null && hCr is not null && hDr.RightX < hCr.LeftX && significant.Count == 2)
        {
            var middleCluster = significant[1].Center;
            if (Math.Abs(middleCluster - hDr.RightX) < Math.Abs(middleCluster - hCr.RightX))
            {
                drX = middleCluster;
                crX = (hCr.LeftX + hCr.RightX) / 2.0;
            }
            else
            {
                crX = middleCluster;
                drX = (hDr.LeftX + hDr.RightX) / 2.0;
            }
        }

        return new NumericAnchorLayout { DebitX = drX, CreditX = crX, BalanceX = balX, Tolerance = 32.0 };
    }

    private static void ExtractIdentifiersFromBlock(
        CapturedRowBlock block,
        List<StatementColumnDefinition> headerDefs,
        bool isTabularGrid,
        out string stmtType,
        out string docNo,
        out string odnNo,
        out string payRef,
        out string refTag,
        out string particulars,
        out decimal qty)
    {
        stmtType = string.Empty;
        docNo = string.Empty;
        odnNo = string.Empty;
        payRef = string.Empty;
        refTag = string.Empty;
        particulars = string.Empty;
        qty = 0m;

        var allTokens = block.TokenLines.SelectMany(l => l).ToList();
        var rawJoined = block.RawJoined;

        // Column X bounds if available
        var docCol = headerDefs.FirstOrDefault(c => c.Role == StatementColumnRole.DocNo);
        var odnCol = headerDefs.FirstOrDefault(c => c.Role == StatementColumnRole.OdnOrTaxDocNo);
        var partCol = headerDefs.FirstOrDefault(c => c.Role == StatementColumnRole.Particulars);
        var refCol = headerDefs.FirstOrDefault(c => c.Role == StatementColumnRole.RefNo);

        var descTokens = new List<string>();
        var firstLine = block.TokenLines[0].OrderBy(t => t.Left).ToList();

        // Statement Type (INV / CN / DN / BR / CR / INC / SREF / CRN / DRN)
        foreach (var tok in allTokens)
        {
            var upper = tok.Text.Trim().ToUpperInvariant();
            if (upper is "INV" or "CN" or "DN" or "BR" or "CR" or "INC" or "SREF" or "CRN" or "DRN")
            {
                stmtType = upper;
                break;
            }
            if (upper.StartsWith("INV/", StringComparison.Ordinal)) { stmtType = "INV"; break; }
            if (upper.StartsWith("CRN", StringComparison.Ordinal)) { stmtType = "CN"; break; }
            if (upper.StartsWith("DRN", StringComparison.Ordinal)) { stmtType = "DN"; break; }
        }

        // Known scheme / ref tags (PCC, TRANSFER, IMPS, NEFT, RTGS)
        if (Regex.IsMatch(rawJoined, @"\bPCC\b", RegexOptions.IgnoreCase)) refTag = "PCC";
        else if (Regex.IsMatch(rawJoined, @"\bTRANSFER\b", RegexOptions.IgnoreCase)) refTag = "TRANSFER";
        else if (Regex.IsMatch(rawJoined, @"\b(IMPS|NEFT|RTGS|UPI)\b", RegexOptions.IgnoreCase))
            refTag = Regex.Match(rawJoined, @"\b(IMPS|NEFT|RTGS|UPI)\b", RegexOptions.IgnoreCase).Value.ToUpperInvariant();

        var previousTokenWasQty = false;
        foreach (var tok in allTokens)
        {
            var text = tok.Text.Trim();
            if (text.Length == 0) continue;

            // Skip Date and trailing Money columns
            if (TryParseDateToken(text, out _))
            {
                previousTokenWasQty = false;
                continue;
            }
            if (TryParseMoneyToken(text, out var mVal, out _, out var isQty3))
            {
                if (isQty3) qty = Math.Abs(mVal);
                previousTokenWasQty = isQty3;
                continue;
            }

            // Skip unit quantities (e.g. "35.000 TO" or "10.000 MT") only immediately following a 3-decimal quantity token
            var wasQty = previousTokenWasQty;
            previousTokenWasQty = false;
            if (wasQty && text.ToUpperInvariant() is "TO" or "MT" or "KG" or "NOS" or "BAGS")
                continue;

            var inParticularsBand = partCol is not null && !isTabularGrid && tok.Left >= partCol.LeftX - 18 && tok.Right <= (refCol?.RightX ?? partCol.RightX) + 85;

            // Payment Ref detection (pay_..., IDFB..., 12+ digit IMPS/UTR, NEFT)
            if (payRef.Length == 0 && IsPaymentReferenceToken(text))
            {
                payRef = text.TrimEnd('-', ',', '.');
            }

            // Doc No detection (exact grid column match OR 9-12 digit ERP document ID)
            if (docNo.Length == 0 &&
                ((isTabularGrid && docCol is not null && Math.Abs(tok.Left - docCol.LeftX) <= 10.0) ||
                 Regex.IsMatch(text, @"^\d{9,12}$")))
            {
                if (!inParticularsBand || isTabularGrid || (docCol is not null && tok.Left <= docCol.RightX + 45))
                {
                    docNo = text;
                    continue;
                }
            }

            // Tax / ODN / Invoice No (strictly from ODN / Doc column, NEVER from Remarks text like "CD Aug 25 -KA2502085141")
            var isTabularOdnCell = isTabularGrid && odnCol is not null && Math.Abs(tok.Left - odnCol.LeftX) <= 10.0;
            var isPdfOdnColCell = !isTabularGrid && !inParticularsBand && odnCol is not null &&
                tok.Left >= odnCol.LeftX - 12 && tok.Right <= odnCol.RightX + 32 &&
                Regex.IsMatch(text, @"^(?=.*\d)[A-Z0-9][A-Z0-9/\-]{3,22}$", RegexOptions.IgnoreCase);
            var isGstStateOdn = !inParticularsBand &&
                Regex.IsMatch(text, @"^(KA|KR|MH|TN|AP|TS|GJ|RJ|DL|UP|WB|HR|MP|BR|OR|KL|GA)[A-Z0-9/\-]{7,18}$", RegexOptions.IgnoreCase) &&
                (odnCol is null || tok.Left <= odnCol.RightX + 55 || isTabularGrid || (docCol is not null && tok.Left <= docCol.RightX + 95));

            if (odnNo.Length == 0 && (isTabularOdnCell || isPdfOdnColCell || isGstStateOdn))
            {
                odnNo = text.ToUpperInvariant();
                continue;
            }

            // Skip depot codes (3002, 3C34) and raw type words from narrative if already captured
            if (text.Equals(stmtType, StringComparison.OrdinalIgnoreCase)) continue;
            descTokens.Add(text);
        }

        // Remove duplicate UTR if repeated verbatim right beside itself (e.g., pay_QoAbq7E2G9Piz8 - pay_...)
        particulars = Regex.Replace(string.Join(" ", descTokens), @"\s{2,}", " ").Trim();
        if (stmtType.Length == 0)
        {
            stmtType = particulars.Contains("INV", StringComparison.OrdinalIgnoreCase) ? "INV"
                : particulars.Contains("TDS", StringComparison.OrdinalIgnoreCase) ? "DN"
                : refTag is "IMPS" or "NEFT" or "RTGS" or "UPI" ? "BR"
                : "TXN";
        }
    }

    private static StatementPerspective DeterminePerspective(
        ParsedPartyStatement statement,
        PartyStatementFormatProfile? learnedProfile,
        StatementPerspective? perspectiveOverride,
        decimal? openingRaw,
        decimal? closingRaw,
        List<StatementColumnDefinition> headerDefs)
    {
        if (perspectiveOverride is StatementPerspective.VendorMirror or StatementPerspective.DirectBooks)
            return perspectiveOverride.Value;
        if (learnedProfile is { Perspective: StatementPerspective.VendorMirror or StatementPerspective.DirectBooks })
            return learnedProfile.Perspective;

        // Mathematical check: In Customer/Vendor Statement, "Opening Balance(s): 95608.77 (DR)" or Customer Code/Header
        // or Invoices (INV) on Debit column + Payments (BR/IMPS) on Credit column => VendorMirror!
        var invoiceOnDebit = statement.Lines.Count(l => l.StatementType is "INV" or "RE" && l.StatementDebit > 0);
        var paymentOnCredit = statement.Lines.Count(l => l.StatementType is "BR" or "CR" or "DZ" && l.StatementCredit > 0);
        if (invoiceOnDebit > 0 || paymentOnCredit > 0)
            return StatementPerspective.VendorMirror;

        var invoiceOnCredit = statement.Lines.Count(l => l.StatementType is "INV" or "RE" or "PURCHASE" && l.StatementCredit > 0);
        var paymentOnDebit = statement.Lines.Count(l => l.StatementType is "PAYMENT" or "PMT" or "BR" && l.StatementDebit > 0);
        if (invoiceOnCredit > 0 && paymentOnDebit > 0)
            return StatementPerspective.DirectBooks;

        var hasCustomerCue = !string.IsNullOrWhiteSpace(statement.CustomerOrPartyCode) ||
                             statement.Warnings.Any(w => w.Contains("CUSTOMER ACCOUNT", StringComparison.OrdinalIgnoreCase));
        if (hasCustomerCue) return StatementPerspective.VendorMirror;

        return StatementPerspective.VendorMirror;
    }

    private static void ExtractStatementMetadata(List<VisualLine> topLines, ParsedPartyStatement statement)
    {
        var allTopText = string.Join("\n", topLines.Select(l => l.JoinedText));
        var gstins = Regex.Matches(allTopText, @"\b([0-9]{2}[A-Z]{5}[0-9]{4}[A-Z][1-9A-Z]Z[0-9A-Z])\b")
            .Select(m => m.Value.ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (gstins.Count > 0) statement.ClientGstin = gstins[0];

        var panMatch = Regex.Match(allTopText, @"\bPAN\s*(?:No\.?)?\s*:?\s*([A-Z]{5}[0-9]{4}[A-Z])\b", RegexOptions.IgnoreCase);
        if (panMatch.Success) statement.ClientPan = panMatch.Groups[1].Value.ToUpperInvariant();

        var compMatch = Regex.Match(allTopText, @"Company\s+Name\s+([^\r\n]+?)(?=\s+Period\b|$)", RegexOptions.IgnoreCase);
        if (compMatch.Success)
        {
            statement.PartyName = compMatch.Groups[1].Value.Trim();
        }
        else
        {
            var ltdLine = topLines
                .Select(l => l.JoinedText)
                .FirstOrDefault(t => Regex.IsMatch(t, @"\b(Limited|Ltd\.?|Pvt\.?\s*Ltd\.?|LLP|Industries|Cements?)\b", RegexOptions.IgnoreCase) &&
                                     !t.Contains("CUSTOMER ACCOUNT", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(ltdLine))
                statement.PartyName = ltdLine.Trim();
        }

        var codeMatch = Regex.Match(allTopText, @"(?:Customer\s+Code|Cust\s+No\.?)\s*:?\s*([A-Z0-9]{5,15})", RegexOptions.IgnoreCase);
        if (codeMatch.Success) statement.CustomerOrPartyCode = codeMatch.Groups[1].Value.Trim();

        var periodMatch = Regex.Match(allTopText, @"(\d{2}[./-]\d{2}[./-]\d{4})\s+To\s+(\d{2}[./-]\d{2}[./-]\d{4})", RegexOptions.IgnoreCase);
        if (periodMatch.Success &&
            TryParseDateToken(periodMatch.Groups[1].Value, out var fromDt) &&
            TryParseDateToken(periodMatch.Groups[2].Value, out var toDt))
        {
            statement.PeriodFrom = fromDt;
            statement.PeriodTo = toDt;
        }

        var sdMatch = Regex.Match(allTopText, @"Security\s+(?:Deposit|Amt)\s*:?\s*([^\r\n]+)", RegexOptions.IgnoreCase);
        if (sdMatch.Success)
        {
            statement.SecurityDepositText = sdMatch.Groups[1].Value.Trim();
            var sdTextWithoutDates = Regex.Replace(statement.SecurityDepositText, @"\b\d{1,2}[./-]\d{1,2}[./-]\d{2,4}\b", " ");
            var sdNum = Regex.Match(sdTextWithoutDates, @"(\d[\d,]*(?:\.\d{1,2})?)");
            if (sdNum.Success && decimal.TryParse(sdNum.Groups[1].Value.Replace(",", ""), NumberStyles.Any, CultureInfo.InvariantCulture, out var sdVal))
                statement.SecurityDepositAmount = sdVal;
        }

        var obMatch = Regex.Match(allTopText, @"Opening\s+Balance(?:s|\(s\))?\s*:?\s*(-?[0-9,]+\.\d{2}-?)\s*(?:\(?(DR|CR)\)?)?", RegexOptions.IgnoreCase);
        if (obMatch.Success)
        {
            var rawTok = obMatch.Groups[1].Value;
            var hasNeg = rawTok.StartsWith('-') || rawTok.EndsWith('-');
            var cleanNum = rawTok.Trim('-', ' ');
            if (decimal.TryParse(cleanNum.Replace(",", ""), NumberStyles.Any, CultureInfo.InvariantCulture, out var obVal))
            {
                if (hasNeg || obMatch.Groups[2].Value.Equals("CR", StringComparison.OrdinalIgnoreCase))
                    obVal = -Math.Abs(obVal);
                statement.StatementRawOpeningBalance = obVal;
            }
        }
    }

    private static string ComputeLayoutSignature(
        List<StatementColumnDefinition> columns,
        List<VisualLine> sampleLines,
        string sourceFormat)
    {
        var sigInput = string.Join("|",
            new[] { sourceFormat }
            .Concat(columns.Select(c => $"{c.Role}:{c.HeaderText.ToUpperInvariant()}")));
        if (sigInput.Length <= sourceFormat.Length + 1 && sampleLines.Count > 0)
            sigInput = sourceFormat + "|" + string.Join("|", sampleLines.Take(3).Select(l => l.JoinedText));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sigInput));
        return $"{sourceFormat.ToUpperInvariant()}-{Convert.ToHexString(hash)[..12]}";
    }

    private static string NormalizeVendorKey(string? name) =>
        new((name ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    private static bool IsSubLedgerAppendixHeader(string text) =>
        Regex.IsMatch(text, @"(For\s+(Security\s+Balance|SPL\s+GL\s+Balance)\s+Details|^SPL\s+GL\b|^Security\s+(?:Deposit|Balance)\s+(?:Details|Summary)\b)", RegexOptions.IgnoreCase);

    private static bool IsSubLedgerColumnHeader(string text) =>
        Regex.IsMatch(text, @"\bPosting\s+Date\b.*\bOpen\s+Balance\b.*\bClosing\s+Bal", RegexOptions.IgnoreCase) ||
        text.TrimStart().StartsWith("Sales Office", StringComparison.OrdinalIgnoreCase);

    private static bool IsPageBannerLine(string text) =>
        Regex.IsMatch(text, @"^(Page\s+\d+\s+of\s+\d+|CIN\s+No\.|CUSTOMER\s+ACCOUNT\s+STATEMENT)", RegexOptions.IgnoreCase);

    private static bool IsFooterDisclaimerLine(string text) =>
        Regex.IsMatch(text, @"^(Seal\s+and\s+Signature|Document\s+Abbrevation|Dump\s+Abbrevation|BR\s*-|CR\s*-|3002\s*-|NOTE:-|Failing\s+which|\*\*\s*This\s+is\s+computer|\*\s*SCL\s+is\s+issuing|You\s+are\s+requested\s+to|discrepancy\s+or\s+objection|communication\s+to\s+email|Balance\s+Confirmed|Date\s*:)", RegexOptions.IgnoreCase);

    private static bool IsRepeatedTableHeader(string text, List<StatementColumnDefinition> headerDefs)
    {
        if (Regex.IsMatch(text, @"^(Post(\s+Date|ing)|ODN\s+No\.|Date\s+Pay\.\s*Ref)", RegexOptions.IgnoreCase) &&
            !TryParseDateToken(text.Split(' ').FirstOrDefault() ?? "", out _))
            return true;
        return headerDefs.Count >= 3 &&
               text.Contains("Debit", StringComparison.OrdinalIgnoreCase) &&
               text.Contains("Balance", StringComparison.OrdinalIgnoreCase) &&
               !TryParseDateToken(text.Split(' ').FirstOrDefault() ?? "", out _);
    }

    private static bool TryExtractLeadingDate(List<VisualToken> tokens, out DateTime date, out int nextIndex)
    {
        date = default;
        nextIndex = 0;
        if (tokens.Count == 0) return false;
        var first = tokens[0].Text.Trim();
        if (TryParseDateToken(first, out date))
        {
            nextIndex = 1;
            return true;
        }
        return false;
    }

    private static bool TryParseDateToken(string text, out DateTime date)
    {
        date = default;
        var clean = (text ?? string.Empty).Trim();
        if (clean.Length < 8 || clean.Length > 15) return false;
        return DateTime.TryParseExact(clean, SupportedDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    private static bool IsMoneyLikeToken(string text) =>
        TryParseMoneyToken(text, out _, out _, out _);

    private static bool TryParseMoneyToken(string raw, out decimal value, out bool hasTrailingMinus, out bool isThreeDecimalQuantity)
    {
        value = 0m;
        hasTrailingMinus = false;
        isThreeDecimalQuantity = false;
        var t = (raw ?? string.Empty).Trim();
        if (t.Length == 0) return false;

        if (t.EndsWith('-'))
        {
            hasTrailingMinus = true;
            t = t[..^1];
        }
        else if (t.StartsWith('(') && t.EndsWith(')') && t.Length > 2)
        {
            hasTrailingMinus = true;
            t = t[1..^1];
        }

        // Distinguish 3-decimal weights (10.000-) from money (69,998.00)
        if (Regex.IsMatch(t, @"^\d[\d,]*\.\d{3}$"))
        {
            isThreeDecimalQuantity = true;
            _ = decimal.TryParse(t.Replace(",", ""), NumberStyles.Any, CultureInfo.InvariantCulture, out value);
            if (hasTrailingMinus) value = -value;
            return true;
        }

        if (!Regex.IsMatch(t, @"^-?\d[\d,]*\.\d{2}$"))
            return false;

        if (!decimal.TryParse(t.Replace(",", ""), NumberStyles.Any, CultureInfo.InvariantCulture, out value))
            return false;

        if (hasTrailingMinus && value > 0m) value = -value;
        return true;
    }

    private static List<decimal> ExtractSignedMoneyTokens(List<VisualToken> tokens, out bool sawTrailingMinus)
    {
        sawTrailingMinus = false;
        var list = new List<decimal>();
        foreach (var t in tokens)
        {
            if (TryParseMoneyToken(t.Text, out var val, out var tm, out var isQty) && !isQty)
            {
                if (tm) sawTrailingMinus = true;
                list.Add(val);
            }
        }
        return list;
    }

    private static bool IsPaymentReferenceToken(string text)
    {
        if (text.StartsWith("pay_", StringComparison.OrdinalIgnoreCase)) return true;
        if (text.StartsWith("IDFB", StringComparison.OrdinalIgnoreCase) && text.Length >= 10) return true;
        if (text.StartsWith("UTIB", StringComparison.OrdinalIgnoreCase) && text.Length >= 10) return true;
        if (text.StartsWith("HDFC", StringComparison.OrdinalIgnoreCase) && text.Length >= 10) return true;
        if (text.StartsWith("ICIC", StringComparison.OrdinalIgnoreCase) && text.Length >= 10) return true;
        if (text.StartsWith("SBIN", StringComparison.OrdinalIgnoreCase) && text.Length >= 10) return true;
        if (Regex.IsMatch(text, @"^\d{11,16}$")) return true; // IMPS/UPI 12-digit UTR (511813251571)
        if (Regex.IsMatch(text, @"^(OPM|MOB)/[A-Za-z0-9]+", RegexOptions.IgnoreCase)) return true;
        return false;
    }
}

/// <summary>
/// Normalizes narration/remarks across a full financial period so mapping one entry
/// discovers every similar entry across all months cleanly.
/// </summary>
public static class PartyStatementClusterHelper
{
    public static string BuildClusterKey(string? remarks, string? statementType, string? refTag)
    {
        var r = (remarks ?? string.Empty).ToUpperInvariant();
        if (r.Length == 0)
            return $"{(statementType ?? "TXN").ToUpperInvariant()}|EMPTY";

        // Canonical known scheme families (self-learning baseline + preserved custom text normalization)
        if (r.Contains("PARKED A/C") && (r.Contains("TRANSFER TO") || r.Contains("HOLD"))) return $"{statementType}|PARKED_AC_HOLD";
        if (r.Contains("PARKED A/C") && (r.Contains("TRANSFER FROM") || r.Contains("RELEASE"))) return $"{statementType}|PARKED_AC_RELEASE";
        if (r.Contains("SSD TO TRADING") || r.Contains("SSD TRADING TRF") || r.Contains("TRF FROM SSD") || r.Contains("SECURITY DEPOSITE ADJUSTED")) return $"{statementType}|SD_ADJUST_OR_TRF_OUT";
        if (r.Contains("AMT TRF TO SECURITY") || r.Contains("AMOUNT TRANS TO SECURITY")) return $"{statementType}|SD_TRF_TO_DEPOSIT";
        if (r.Contains("SD INT") || r.Contains("SECURITY INTEREST")) return $"{statementType}|SD_INTEREST";
        if (r.Contains("TDS") && r.Contains("194R")) return $"{statementType}|TDS_194R";
        if (r.Contains("TDS ON SD") || r.Contains("TDS U/S 194A")) return $"{statementType}|TDS_ON_SD";
        if (r.Contains("TRF.TO S") || r.Contains("TRF TO SSD") || r.Contains("TRF. TO SSD") || r.Contains("TRF SSD")) return $"{statementType}|TRF_TO_SSD";
        if (r.Contains("QUANTITY DISC")) return $"{statementType}|QUANTITY_DISC";
        if (r.Contains("RATE DIFF") || r.Contains("RD POST SALES")) return $"{statementType}|RATE_DIFF_POST_SALES";
        if (r.Contains("FREIGHT RBT") || r.Contains("FAC DISP FREIGHT")) return $"{statementType}|FREIGHT_REBATE";
        if (r.Contains("PLANT DIRECT DISP") || r.Contains("PLANT DISP DISC")) return $"{statementType}|PLANT_DISP_DISC";
        if (r.Contains("MOU DISC")) return $"{statementType}|MOU_DISC";
        if (r.Contains("TOUR SCHEME")) return $"{statementType}|TOUR_SCHEME";
        if (r.Contains("KIND SCHEME") || r.Contains("DLR SPOUSE")) return $"{statementType}|PERQUISITE_194R_SCHEME";

        // Generic period-stripping normalizer so any unseen format also clusters across months!
        var cleaned = Regex.Replace(r, @"\b(JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|SEPT|OCT|NOV|DEC)('?\d{2,4})?\b", " ");
        cleaned = Regex.Replace(cleaned, @"\bFY\s*\d{2,4}[-/]\d{2,4}\b", " ");
        cleaned = Regex.Replace(cleaned, @"\(\d{1,2}[-/]\d{1,2}\)", " ");
        cleaned = Regex.Replace(cleaned, @"\b[A-Z]{2}\d{8,14}\b", " ");
        cleaned = Regex.Replace(cleaned, @"\b\d+\b", " ");
        cleaned = Regex.Replace(cleaned, @"[^A-Z\s]+", " ");
        cleaned = Regex.Replace(cleaned, @"\s{2,}", " ").Trim();
        if (cleaned.Length > 42) cleaned = cleaned[..42].Trim();
        return $"{(statementType ?? "TXN").ToUpperInvariant()}|{(refTag ?? string.Empty).ToUpperInvariant()}|{cleaned}";
    }

    public static string BuildFriendlyClusterLabel(string? remarks, string? statementType, string? refTag)
    {
        var key = BuildClusterKey(remarks, statementType, refTag);
        var part = key.Split('|').LastOrDefault() ?? key;
        return part switch
        {
            "PARKED_AC_HOLD" => "GST Hold Parked A/C (To)",
            "PARKED_AC_RELEASE" => "GST Hold Parked A/C (From/Release)",
            "SD_ADJUST_OR_TRF_OUT" => "Security Deposit → Trading Transfer / Adj",
            "SD_TRF_TO_DEPOSIT" => "Transfer to Security Deposit",
            "SD_INTEREST" => "Security Deposit Interest",
            "TDS_194R" => "TDS u/s 194R",
            "TDS_ON_SD" => "TDS on Security Deposit Interest",
            "TRF_TO_SSD" => "Discount Transfer to SSD",
            "QUANTITY_DISC" => "Quantity Discount (PCC)",
            "RATE_DIFF_POST_SALES" => "Rate Difference Post Sales (PCC)",
            "FREIGHT_REBATE" => "Dispatch Freight Rebate (PCC)",
            "PLANT_DISP_DISC" => "Plant Direct Dispatch Discount (PCC)",
            "MOU_DISC" => "MOU Discount (PCC)",
            "TOUR_SCHEME" => "Tour Scheme Credit Note",
            "PERQUISITE_194R_SCHEME" => "194R Perquisite Scheme Pair",
            _ => string.IsNullOrWhiteSpace(part) ? "Other Transaction" : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(part.ToLowerInvariant().Replace('_', ' '))
        };
    }
}
