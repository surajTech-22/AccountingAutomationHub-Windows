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
        "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm:ss",
        "yyyy-MM-dd HH:mm:ss.fff", "yyyy-MM-ddTHH:mm:ss.fff",
        "yyyy-MM-dd HH:mm", "yyyy-MM-ddTHH:mm",
        "dd-MM-yyyy HH:mm:ss", "dd/MM/yyyy HH:mm:ss",
        "dd-MMM-yyyy", "d-MMM-yyyy",
        "dd-MMM-yy", "d-MMM-yy",
        "dd MMM yyyy", "d MMM yyyy",
        "dd MMM yy", "d MMM yy",
        "dd.MM.yy", "d.M.yy",
        "dd-MM-yy", "d-M-yy",
        "dd/MM/yy", "d/M/yy"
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
        public int LeadingDateTokenCount { get; init; } = 1;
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
        // Never overwrite result.FormatProfile.Perspective after AnalyzeVisualLines has already converted line signs!
        if (repository is not null && result.Lines.Count > 0 && !string.IsNullOrWhiteSpace(result.FormatProfile.LayoutSignature))
        {
            try
            {
                var existing = repository.FindBestFormatProfile(
                    result.FormatProfile.LayoutSignature,
                    result.FormatProfile.VendorNameKey,
                    result.FormatProfile.VendorGstin);
                if (existing is not null &&
                    existing.LayoutSignature.Equals(result.FormatProfile.LayoutSignature, StringComparison.OrdinalIgnoreCase))
                {
                    result.FormatProfile.PersistentId = existing.PersistentId;
                    result.FormatProfile.ConfirmedUseCount = existing.ConfirmedUseCount + 1;
                }
                else
                {
                    result.FormatProfile.ConfirmedUseCount = 1;
                }
                result.FormatProfile.Perspective = result.Perspective;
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
        var visibleSheets = workbook.Worksheets.Values
            .Where(w => string.IsNullOrWhiteSpace(w.State) || w.State.Equals("visible", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var candidateSheets = visibleSheets.Count > 0 ? visibleSheets : workbook.Worksheets.Values.ToList();
        var sheet = candidateSheets
            .OrderByDescending(w => w.MaxRow)
            .FirstOrDefault()
            ?? throw new InvalidDataException("The statement workbook does not contain any worksheet.");

        // Convert grid cells into synthetic VisualTokens with fixed column spacing (140pt per column, fixed 130pt cell width)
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
                // Fixed right-edge prevents wide numbers from spilling across fixed column centers
                rowTokens.Add(new VisualToken(cell, colStart, colStart + 130.0, syntheticY, syntheticY + 10.0, 1));
            }
            if (rowTokens.Count > 0)
            {
                visualLines.Add(new VisualLine(1, syntheticY, rowTokens));
                syntheticY -= 14.0;
            }
        }

        var ext = Path.GetExtension(filePath).TrimStart('.').ToUpperInvariant();
        return AnalyzeVisualLines(
            filePath,
            string.IsNullOrEmpty(ext) ? "Excel" : ext,
            visualLines,
            learnedProfile,
            perspectiveOverride,
            cancellationToken,
            isTabularGrid: true,
            uses1904DateSystem: workbook.Uses1904DateSystem);
    }

    private ParsedPartyStatement AnalyzeVisualLines(
        string filePath,
        string sourceFormat,
        List<VisualLine> visualLines,
        PartyStatementFormatProfile? learnedProfile,
        StatementPerspective? perspectiveOverride,
        CancellationToken cancellationToken,
        bool isTabularGrid = false,
        bool uses1904DateSystem = false)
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
        if (headerIndex >= 0 && headerIndex + 1 < visualLines.Count && IsContinuationHeaderLine(visualLines[headerIndex + 1], isTabularGrid, uses1904DateSystem))
            startScanIdx = headerIndex + 2;

        var dateHeaderCol = headerDefs.FirstOrDefault(c => c.Role == StatementColumnRole.Date);
        var hasHeaderDrAndCr = headerDefs.Any(c => c.Role == StatementColumnRole.Debit) &&
                               headerDefs.Any(c => c.Role == StatementColumnRole.Credit);
        var hasHeaderBalance = headerDefs.Any(c => c.Role == StatementColumnRole.Balance);
        var headerExplicitlyLacksBalance = hasHeaderDrAndCr && !hasHeaderBalance;

        // 2. Compute layout signature & consult learned profile if none passed explicitly
        var hasExplicitProfileOverride = learnedProfile is not null;
        var vendorNameKey = NormalizeVendorKey(statement.PartyName);
        var signature = ComputeLayoutSignature(headerDefs, visualLines.Skip(headerIndex >= 0 ? headerIndex : 0).Take(12).ToList(), sourceFormat);
        if (learnedProfile is null && repository is not null)
        {
            learnedProfile = repository.FindBestFormatProfile(
                signature,
                vendorNameKey,
                statement.PartyGstin);
        }

        var canInheritPerspective = learnedProfile is not null &&
            (hasExplicitProfileOverride || IsSameVendorProfile(learnedProfile, vendorNameKey, statement.PartyGstin));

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
                    var nums = ExtractSignedMoneyTokens(line.Tokens, out var hasTrailingMinus, isTabularGrid);
                    if (hasTrailingMinus) trailingMinusObserved = true;
                    if (nums.Count > 0)
                    {
                        var ob = nums[^1];
                        if (HasTrailingCreditIndicator(text) && ob > 0m)
                            ob = -ob;
                        activeSubSection.OpeningBalance = ob;
                        if (activeSubSection.ClosingBalance == 0m)
                            activeSubSection.ClosingBalance = ob;
                    }
                    continue;
                }

                if (text.Contains("Security Balance", StringComparison.OrdinalIgnoreCase) ||
                    text.Contains("Closing Balance", StringComparison.OrdinalIgnoreCase))
                {
                    var nums = ExtractSignedMoneyTokens(line.Tokens, out var hasTrailingMinus, isTabularGrid);
                    if (hasTrailingMinus) trailingMinusObserved = true;
                    if (nums.Count > 0)
                    {
                        var cb = nums[^1];
                        if (HasTrailingCreditIndicator(text) && cb > 0m)
                            cb = -cb;
                        activeSubSection.ClosingBalance = cb;
                    }
                    continue;
                }

                if (TryExtractLeadingDate(line.Tokens, out var subDate, out var subDateNextIdx, allowExcelSerialDate: isTabularGrid, uses1904DateSystem: uses1904DateSystem))
                {
                    var nums = ExtractSignedMoneyTokens(line.Tokens, out var hasTm, isTabularGrid);
                    if (hasTm) trailingMinusObserved = true;
                    var entry = new ParsedStatementSubLedgerEntry
                    {
                        Date = subDate,
                        DocumentNo = line.Tokens.Skip(subDateNextIdx).FirstOrDefault()?.Text ?? string.Empty,
                        Narration = string.Join(" ", line.Tokens.Skip(subDateNextIdx + 1).Where(t => !IsMoneyLikeToken(t.Text, isTabularGrid)).Select(t => t.Text))
                    };
                    if (nums.Count >= 4)
                    {
                        entry.OpeningBalance = nums[^4];
                        entry.Debit = Math.Abs(nums[^3]);
                        entry.Credit = Math.Abs(nums[^2]);
                        entry.ClosingBalance = nums[^1];
                    }
                    else
                    {
                        entry.OpeningBalance = nums.Count >= 3 ? nums[^3] : 0m;
                        entry.ClosingBalance = nums.Count >= 1 ? nums[^1] : 0m;
                        if (nums.Count >= 2)
                        {
                            var delta = entry.ClosingBalance - (nums.Count >= 3 ? entry.OpeningBalance : activeSubSection.Entries.LastOrDefault()?.ClosingBalance ?? activeSubSection.OpeningBalance);
                            if (delta < 0) entry.Credit = Math.Abs(nums[^2]);
                            else entry.Debit = Math.Abs(nums[^2]);
                        }
                    }
                    if (nums.Count >= 1 && HasTrailingCreditIndicator(text) && entry.ClosingBalance > 0m)
                        entry.ClosingBalance = -entry.ClosingBalance;
                    activeSubSection.Entries.Add(entry);
                    activeSubSection.ClosingBalance = entry.ClosingBalance;
                }
                else if (activeSubSection.Entries.Count > 0 && !IsFooterDisclaimerLine(text))
                {
                    var nums = ExtractSignedMoneyTokens(line.Tokens, out var hasTm, isTabularGrid);
                    if (hasTm) trailingMinusObserved = true;
                    var last = activeSubSection.Entries[^1];
                    var extraText = string.Join(" ", line.Tokens.Where(t => !IsMoneyLikeToken(t.Text, isTabularGrid)).Select(t => t.Text));
                    if (!string.IsNullOrWhiteSpace(extraText))
                        last.Narration = (last.Narration + " " + extraText).Trim();
                    if (nums.Count >= 4)
                    {
                        last.OpeningBalance = nums[^4];
                        last.Debit = Math.Abs(nums[^3]);
                        last.Credit = Math.Abs(nums[^2]);
                        last.ClosingBalance = nums[^1];
                        if (HasTrailingCreditIndicator(text) && last.ClosingBalance > 0m)
                            last.ClosingBalance = -last.ClosingBalance;
                        activeSubSection.ClosingBalance = last.ClosingBalance;
                    }
                    else if (nums.Count >= 2)
                    {
                        last.ClosingBalance = nums[^1];
                        if (HasTrailingCreditIndicator(text) && last.ClosingBalance > 0m)
                            last.ClosingBalance = -last.ClosingBalance;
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

            var startsWithLeadingDate = TryExtractLeadingDate(
                line.Tokens,
                out var parsedDate,
                out var leadingDateTokenCount,
                allowExcelSerialDate: isTabularGrid,
                uses1904DateSystem: uses1904DateSystem,
                expectedDateColLeftX: isTabularGrid ? dateHeaderCol?.LeftX : null);

            // Opening balance row inside main table (JSW puts "Opening Balance B/F 990,556.10 990,556.10")
            // Set openingRaw ONLY before transactions start so page-2 B/F or narration never overwrites Opening Balance!
            if (!startsWithLeadingDate && Regex.IsMatch(text, @"\bOpening\s+Balance\b", RegexOptions.IgnoreCase))
            {
                activeBlock = null;
                if (capturedBlocks.Count == 0 && !openingRaw.HasValue)
                {
                    var nums = ExtractSignedMoneyTokens(line.Tokens, out var tm, isTabularGrid);
                    if (tm) trailingMinusObserved = true;
                    if (nums.Count > 0)
                    {
                        var ob = nums[^1];
                        if (HasTrailingCreditIndicator(text) && ob > 0m)
                            ob = -ob;
                        openingRaw = ob;
                    }
                }
                continue;
            }

            // Closing balance line / Totals row
            if (!startsWithLeadingDate && Regex.IsMatch(text, @"^(Grand\s+Total|Monthly\s+Total|Sub\s*-?\s*Total|Page\s+Total|Total|Closing\s+Balance)\b", RegexOptions.IgnoreCase))
            {
                activeBlock = null;
                var nums = ExtractSignedMoneyTokens(line.Tokens, out var tm, isTabularGrid);
                if (tm) trailingMinusObserved = true;

                var isExplicitClosing = text.StartsWith("Closing Balance", StringComparison.OrdinalIgnoreCase) ||
                                        Regex.IsMatch(text, @"\bClosing\s+Balance\b", RegexOptions.IgnoreCase);
                var isGrandTotal = text.StartsWith("Grand Total", StringComparison.OrdinalIgnoreCase);
                var isSubOrMonthlyTotal = text.StartsWith("Monthly Total", StringComparison.OrdinalIgnoreCase) ||
                                          text.StartsWith("Sub Total", StringComparison.OrdinalIgnoreCase) ||
                                          text.StartsWith("Sub-Total", StringComparison.OrdinalIgnoreCase) ||
                                          text.StartsWith("Subtotal", StringComparison.OrdinalIgnoreCase) ||
                                          text.StartsWith("Page Total", StringComparison.OrdinalIgnoreCase);

                if (isExplicitClosing && nums.Count > 0)
                {
                    var cb = nums[^1];
                    if (HasTrailingCreditIndicator(text) && cb > 0m)
                        cb = -cb;
                    closingRaw = cb;
                    if (nums.Count >= 3 && text.StartsWith("Total", StringComparison.OrdinalIgnoreCase))
                    {
                        reportedTotalDr = nums[^3];
                        reportedTotalCr = nums[^2];
                    }
                }
                else if (isGrandTotal)
                {
                    if (nums.Count >= 3 && !headerExplicitlyLacksBalance)
                    {
                        reportedTotalDr = nums[^3];
                        reportedTotalCr = nums[^2];
                        var cb = nums[^1];
                        if (HasTrailingCreditIndicator(text) && cb > 0m)
                            cb = -cb;
                        closingRaw = cb;
                        openingIncludedInTotals = true;
                    }
                    else if (nums.Count >= 2 && headerExplicitlyLacksBalance)
                    {
                        reportedTotalDr = nums[^2];
                        reportedTotalCr = nums[^1];
                        openingIncludedInTotals = true;
                    }
                }
                else if (!isSubOrMonthlyTotal && text.StartsWith("Total", StringComparison.OrdinalIgnoreCase))
                {
                    if (nums.Count >= 3 && !headerExplicitlyLacksBalance)
                    {
                        reportedTotalDr = nums[^3];
                        reportedTotalCr = nums[^2];
                        var cb = nums[^1];
                        if (HasTrailingCreditIndicator(text) && cb > 0m)
                            cb = -cb;
                        closingRaw = cb;
                    }
                    else if (nums.Count >= 2 && headerExplicitlyLacksBalance)
                    {
                        reportedTotalDr = nums[^2];
                        reportedTotalCr = nums[^1];
                    }
                }
                continue;
            }

            // Transaction block start (line starts with a Date token)
            if (startsWithLeadingDate)
            {
                activeBlock = new CapturedRowBlock
                {
                    LineNumber = capturedBlocks.Count + 1,
                    PageNumber = line.PageNumber,
                    Date = parsedDate,
                    LeadingDateTokenCount = leadingDateTokenCount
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
        var anchorLayout = LearnNumericAnchors(capturedBlocks, headerDefs, isTabularGrid, headerExplicitlyLacksBalance);

        // 5. Parse each CapturedRowBlock with Running Balance Verification
        decimal running = openingRaw ?? 0m;
        var useStrictTabularColumns = isTabularGrid &&
            (anchorLayout.DebitX.HasValue || anchorLayout.CreditX.HasValue || anchorLayout.BalanceX.HasValue);

        foreach (var block in capturedBlocks)
        {
            var allTokens = block.TokenLines.SelectMany(l => l).ToList();
            decimal rowBal = 0m;
            bool hasRowBal = false;
            decimal rowDr = 0m;
            decimal rowCr = 0m;

            if (useStrictTabularColumns)
            {
                for (var tIdx = 0; tIdx < allTokens.Count; tIdx++)
                {
                    var tok = allTokens[tIdx];
                    var isDrCell = anchorLayout.DebitX.HasValue && Math.Abs(tok.Left - anchorLayout.DebitX.Value) <= anchorLayout.Tolerance;
                    var isCrCell = anchorLayout.CreditX.HasValue && Math.Abs(tok.Left - anchorLayout.CreditX.Value) <= anchorLayout.Tolerance;
                    var isBalCell = anchorLayout.BalanceX.HasValue && Math.Abs(tok.Left - anchorLayout.BalanceX.Value) <= anchorLayout.Tolerance;
                    if (!isDrCell && !isCrCell && !isBalCell)
                        continue;

                    if (!TryParseMoneyToken(tok.Text, out var val, out var tm, out _, allowRelaxedSpreadsheet: true))
                        continue;
                    if (tm) trailingMinusObserved = true;

                    if (isDrCell)
                    {
                        rowDr += Math.Abs(val);
                    }
                    else if (isCrCell)
                    {
                        rowCr += Math.Abs(val);
                    }
                    else if (isBalCell)
                    {
                        rowBal = val;
                        hasRowBal = true;
                        // Honor an adjacent standalone Dr/Cr indicator column immediately after Balance
                        if (tIdx + 1 < allTokens.Count)
                        {
                            var nextTok = allTokens[tIdx + 1];
                            var nextInNumeric = (anchorLayout.DebitX.HasValue && Math.Abs(nextTok.Left - anchorLayout.DebitX.Value) <= anchorLayout.Tolerance) ||
                                                (anchorLayout.CreditX.HasValue && Math.Abs(nextTok.Left - anchorLayout.CreditX.Value) <= anchorLayout.Tolerance);
                            if (!nextInNumeric && IsStandaloneCreditToken(nextTok.Text) && rowBal > 0m)
                                rowBal = -rowBal;
                        }
                    }
                }

                if (hasRowBal) running = rowBal;
                else running += rowDr - rowCr;
            }
            else
            {
                var moneyCandidates = new List<(decimal SignedVal, bool TrailingMinus, double RightX, int TokenIdx)>();
                for (var tIdx = 0; tIdx < allTokens.Count; tIdx++)
                {
                    var tok = allTokens[tIdx];
                    if (!TryParseMoneyToken(tok.Text, out var val, out var tm, out var isThreeDecimalQty, allowRelaxedSpreadsheet: isTabularGrid))
                        continue;
                    if (isThreeDecimalQty)
                        continue; // e.g., JSW Quantity [MT] 10.000-
                    if (tm) trailingMinusObserved = true;
                    if (val > 0m && tIdx + 1 < allTokens.Count &&
                        Math.Abs(allTokens[tIdx + 1].Bottom - tok.Bottom) <= 3.5 &&
                        Math.Abs(allTokens[tIdx + 1].Left - tok.Right) <= 28.0 &&
                        IsStandaloneCreditToken(allTokens[tIdx + 1].Text))
                    {
                        val = -val;
                    }
                    moneyCandidates.Add((val, tm, tok.Right, tIdx));
                }

                if (moneyCandidates.Count > 0)
                {
                    // Identify running balance token ONLY when header does not explicitly omit Balance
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

                    // If header has Debit & Credit with NO Balance column, NEVER steal Credit as a running balance!
                    var canExtractBalance = !headerExplicitlyLacksBalance &&
                        (moneyCandidates.Count >= 2 ||
                         (anchorLayout.BalanceX.HasValue && Math.Abs(moneyCandidates[balCandidateIdx].RightX - anchorLayout.BalanceX.Value) <= anchorLayout.Tolerance * 1.4));

                    if (canExtractBalance)
                    {
                        rowBal = moneyCandidates[balCandidateIdx].SignedVal;
                        hasRowBal = true;
                    }

                    var txNums = canExtractBalance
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
        var resolvedPerspective = DeterminePerspective(statement, canInheritPerspective ? learnedProfile : null, perspectiveOverride, openingRaw, closingRaw, headerDefs);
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

    private static bool IsContinuationHeaderLine(VisualLine nextLine, bool isTabularGrid = false, bool uses1904DateSystem = false)
    {
        var text = nextLine.JoinedText;
        if (TryExtractLeadingDate(nextLine.Tokens, out _, out _, allowExcelSerialDate: isTabularGrid, uses1904DateSystem: uses1904DateSystem)) return false;
        return Regex.IsMatch(text, @"\b(ODN\s*No|Pay\.?\s*Ref|DRN/DI|Description|Date)\b", RegexOptions.IgnoreCase);
    }

    private static List<StatementColumnDefinition> ExtractHeaderColumns(
        List<VisualLine> lines,
        int headerIdx,
        bool isTabularGrid)
    {
        var cols = new List<StatementColumnDefinition>();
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

        var tokens = new List<VisualToken>(lines[headerIdx].Tokens);
        if (headerIdx + 1 < lines.Count && IsContinuationHeaderLine(lines[headerIdx + 1]))
            tokens.AddRange(lines[headerIdx + 1].Tokens);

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
        if (h is "DR/CR" or "CR/DR" or "DR / CR" or "CR / DR" or "DC") return StatementColumnRole.Unknown;
        if (h.Contains("DEBIT") || h == "DR" || h.StartsWith("DR ", StringComparison.Ordinal) || h.StartsWith("DR.", StringComparison.Ordinal) || h.StartsWith("DR(", StringComparison.Ordinal)) return StatementColumnRole.Debit;
        if (h.Contains("CREDIT") || h == "CR" || h.StartsWith("CR ", StringComparison.Ordinal) || h.StartsWith("CR.", StringComparison.Ordinal) || h.StartsWith("CR(", StringComparison.Ordinal)) return StatementColumnRole.Credit;
        if (h.Contains("BAL")) return StatementColumnRole.Balance;
        if (h.Contains("QTY") || h.Contains("QUANTITY")) return StatementColumnRole.Quantity;
        if (h.Contains("PARTICULAR") || h.Contains("REMARK") || h.Contains("NARRATION") || h.Contains("MATERIAL") || h.Contains("DESCRIPTION"))
            return StatementColumnRole.Particulars;
        return StatementColumnRole.Unknown;
    }

    private static NumericAnchorLayout LearnNumericAnchors(
        List<CapturedRowBlock> blocks,
        List<StatementColumnDefinition> headerDefs,
        bool isTabularGrid,
        bool headerExplicitlyLacksBalance)
    {
        if (isTabularGrid)
        {
            var drCol = headerDefs.FirstOrDefault(c => c.Role == StatementColumnRole.Debit);
            var crCol = headerDefs.FirstOrDefault(c => c.Role == StatementColumnRole.Credit);
            var balCol = headerDefs.FirstOrDefault(c => c.Role == StatementColumnRole.Balance);
            return new NumericAnchorLayout
            {
                DebitX = drCol?.LeftX,
                CreditX = crCol?.LeftX,
                BalanceX = balCol?.LeftX,
                Tolerance = 10.0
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

        var hDr = headerDefs.FirstOrDefault(c => c.Role == StatementColumnRole.Debit);
        var hCr = headerDefs.FirstOrDefault(c => c.Role == StatementColumnRole.Credit);

        // When header explicitly defines Debit & Credit with NO Balance column, never steal Credit as Balance!
        if (headerExplicitlyLacksBalance)
        {
            double? noBalCrX = significant.Count >= 1 ? significant[0].Center : hCr?.RightX;
            double? noBalDrX = significant.Count >= 2 ? significant[1].Center : hDr?.RightX;
            if (hDr is not null && hCr is not null && hDr.RightX < hCr.LeftX && significant.Count == 1)
            {
                var onlyCluster = significant[0].Center;
                if (Math.Abs(onlyCluster - hDr.RightX) < Math.Abs(onlyCluster - hCr.RightX))
                {
                    noBalDrX = onlyCluster;
                    noBalCrX = (hCr.LeftX + hCr.RightX) / 2.0;
                }
                else
                {
                    noBalCrX = onlyCluster;
                    noBalDrX = (hDr.LeftX + hDr.RightX) / 2.0;
                }
            }
            return new NumericAnchorLayout { DebitX = noBalDrX, CreditX = noBalCrX, BalanceX = null, Tolerance = 32.0 };
        }

        double? balX = significant.Count >= 1 ? significant[0].Center : headerDefs.FirstOrDefault(c => c.Role == StatementColumnRole.Balance)?.RightX;
        double? crX = significant.Count >= 2 ? significant[1].Center : hCr?.RightX;
        double? drX = significant.Count >= 3 ? significant[2].Center : hDr?.RightX;

        // Cross-check against header X positions when only 2 clusters appeared (e.g. rarely used Credit or Debit)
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
        var typeCol = headerDefs.FirstOrDefault(c => c.Role == StatementColumnRole.VoucherType);
        var docCol = headerDefs.FirstOrDefault(c => c.Role == StatementColumnRole.DocNo);
        var odnCol = headerDefs.FirstOrDefault(c => c.Role == StatementColumnRole.OdnOrTaxDocNo);
        var partCol = headerDefs.FirstOrDefault(c => c.Role == StatementColumnRole.Particulars);
        var refCol = headerDefs.FirstOrDefault(c => c.Role == StatementColumnRole.RefNo);
        var firstMoneyHeaderLeftX = headerDefs
            .Where(c => c.Role is StatementColumnRole.Debit or StatementColumnRole.Credit or StatementColumnRole.Balance)
            .Select(c => (double?)c.LeftX)
            .Min();

        var descTokens = new List<string>();

        bool IsTrailingDrCrIndicator(int tokenIdx)
        {
            var u = allTokens[tokenIdx].Text.Trim().Trim('(', ')', '.', ',').ToUpperInvariant();
            if (u is not ("CR" or "DR")) return false;
            if (tokenIdx > 0 && TryParseMoneyToken(allTokens[tokenIdx - 1].Text, out _, out _, out var prevQty, allowRelaxedSpreadsheet: isTabularGrid) && !prevQty)
                return true;
            if (tokenIdx == allTokens.Count - 1)
                return true;
            if (firstMoneyHeaderLeftX.HasValue && allTokens[tokenIdx].Left >= firstMoneyHeaderLeftX.Value - 15.0)
                return true;
            if (typeCol is not null && (allTokens[tokenIdx].Right < typeCol.LeftX - 20.0 || allTokens[tokenIdx].Left > typeCol.RightX + 35.0))
                return true;
            return false;
        }

        // Statement Type (INV / CN / DN / BR / CR / INC / SREF / CRN / DRN)
        // Prefer exact VoucherType column in tabular spreadsheets first
        if (isTabularGrid && typeCol is not null)
        {
            var typeTok = allTokens.FirstOrDefault(t => Math.Abs(t.Left - typeCol.LeftX) <= 10.0);
            if (typeTok is not null)
                stmtType = NormalizeStatementTypeToken(typeTok.Text);
        }

        if (stmtType.Length == 0)
        {
            for (var tIdx = block.LeadingDateTokenCount; tIdx < allTokens.Count; tIdx++)
            {
                var tok = allTokens[tIdx];
                if (isTabularGrid)
                {
                    var col = headerDefs.FirstOrDefault(c => Math.Abs(tok.Left - c.LeftX) <= 10.0);
                    if (col is { Role: StatementColumnRole.Debit or StatementColumnRole.Credit or StatementColumnRole.Balance or StatementColumnRole.Date })
                        continue;
                }
                if (IsTrailingDrCrIndicator(tIdx))
                    continue;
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
        }

        // Known scheme / ref tags (PCC, TRANSFER, IMPS, NEFT, RTGS)
        if (Regex.IsMatch(rawJoined, @"\bPCC\b", RegexOptions.IgnoreCase)) refTag = "PCC";
        else if (Regex.IsMatch(rawJoined, @"\bTRANSFER\b", RegexOptions.IgnoreCase)) refTag = "TRANSFER";
        else if (Regex.IsMatch(rawJoined, @"\b(IMPS|NEFT|RTGS|UPI)\b", RegexOptions.IgnoreCase))
            refTag = Regex.Match(rawJoined, @"\b(IMPS|NEFT|RTGS|UPI)\b", RegexOptions.IgnoreCase).Value.ToUpperInvariant();

        var previousTokenWasQty = false;
        var previousTokenWasMoney = false;
        for (var tIdx = 0; tIdx < allTokens.Count; tIdx++)
        {
            if (tIdx < block.LeadingDateTokenCount)
            {
                previousTokenWasQty = false;
                previousTokenWasMoney = false;
                continue;
            }

            var tok = allTokens[tIdx];
            var text = tok.Text.Trim();
            if (text.Length == 0) continue;

            if (isTabularGrid && headerDefs.Count > 0)
            {
                var colDef = headerDefs.FirstOrDefault(c => Math.Abs(tok.Left - c.LeftX) <= 10.0);
                if (colDef is not null)
                {
                    switch (colDef.Role)
                    {
                        case StatementColumnRole.Date:
                        case StatementColumnRole.Debit:
                        case StatementColumnRole.Credit:
                        case StatementColumnRole.Balance:
                            previousTokenWasQty = false;
                            previousTokenWasMoney = colDef.Role is StatementColumnRole.Debit or StatementColumnRole.Credit or StatementColumnRole.Balance;
                            continue;
                        case StatementColumnRole.Quantity:
                            if (TryParseMoneyToken(text, out var qVal, out _, out _, allowRelaxedSpreadsheet: true))
                                qty = Math.Abs(qVal);
                            previousTokenWasQty = true;
                            previousTokenWasMoney = false;
                            continue;
                        case StatementColumnRole.VoucherType:
                            previousTokenWasQty = false;
                            previousTokenWasMoney = false;
                            if (stmtType.Length == 0) stmtType = NormalizeStatementTypeToken(text);
                            continue;
                        case StatementColumnRole.DocNo:
                            previousTokenWasQty = false;
                            previousTokenWasMoney = false;
                            if (docNo.Length == 0) docNo = text;
                            continue;
                        case StatementColumnRole.OdnOrTaxDocNo:
                            previousTokenWasQty = false;
                            previousTokenWasMoney = false;
                            if (odnNo.Length == 0) odnNo = text.ToUpperInvariant();
                            continue;
                        case StatementColumnRole.PaymentRef:
                            previousTokenWasQty = false;
                            previousTokenWasMoney = false;
                            if (payRef.Length == 0) payRef = text.TrimEnd('-', ',', '.');
                            continue;
                        case StatementColumnRole.RefNo:
                            previousTokenWasQty = false;
                            previousTokenWasMoney = false;
                            if (payRef.Length == 0 && IsPaymentReferenceToken(text))
                                payRef = text.TrimEnd('-', ',', '.');
                            if (docNo.Length == 0)
                                docNo = text;
                            descTokens.Add(text);
                            continue;
                        case StatementColumnRole.Particulars:
                            previousTokenWasQty = false;
                            previousTokenWasMoney = false;
                            if (payRef.Length == 0 && IsPaymentReferenceToken(text))
                                payRef = text.TrimEnd('-', ',', '.');
                            descTokens.Add(text);
                            continue;
                    }
                }
            }

            // Skip Date and trailing Money columns
            if (TryParseDateToken(text, out _))
            {
                previousTokenWasQty = false;
                previousTokenWasMoney = false;
                continue;
            }
            if (TryParseMoneyToken(text, out var mVal, out _, out var isQty3, allowRelaxedSpreadsheet: isTabularGrid))
            {
                if (isQty3) qty = Math.Abs(mVal);
                previousTokenWasQty = isQty3;
                previousTokenWasMoney = !isQty3;
                continue;
            }

            // Skip standalone Dr/Cr balance indicator tokens immediately following a money token
            if (previousTokenWasMoney && IsStandaloneDrOrCrToken(text))
            {
                previousTokenWasMoney = false;
                continue;
            }
            previousTokenWasMoney = false;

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

        // Collapse consecutive duplicated halves / repeated UTR/payment ref prefixes cleanly
        particulars = CollapseDuplicateParticulars(string.Join(" ", descTokens), payRef);
        if (stmtType.Length == 0)
        {
            stmtType = particulars.Contains("INV", StringComparison.OrdinalIgnoreCase) ? "INV"
                : particulars.Contains("TDS", StringComparison.OrdinalIgnoreCase) ? "DN"
                : refTag is "IMPS" or "NEFT" or "RTGS" or "UPI" ? "BR"
                : "TXN";
        }
    }

    private static string NormalizeStatementTypeToken(string raw)
    {
        var upper = (raw ?? string.Empty).Trim().ToUpperInvariant();
        if (upper.Length == 0) return string.Empty;
        if (upper is "INV" or "CN" or "DN" or "BR" or "CR" or "INC" or "SREF" or "CRN" or "DRN" or "PMT" or "PAYMENT" or "PURCHASE" or "JV")
            return upper;
        if (upper.StartsWith("INV/", StringComparison.Ordinal) || upper is "INVOICE" or "TAX INVOICE" or "SALES" or "SALE")
            return "INV";
        if (upper.StartsWith("CRN", StringComparison.Ordinal) || upper is "CREDIT NOTE" or "CREDITNOTE")
            return "CN";
        if (upper.StartsWith("DRN", StringComparison.Ordinal) || upper is "DEBIT NOTE" or "DEBITNOTE")
            return "DN";
        if (upper is "BANK RECEIPT" or "RECEIPT" or "BANK PAYMENT")
            return "BR";
        if (upper is "CASH RECEIPT" or "CASH PAYMENT")
            return "CR";
        if (upper == "JOURNAL")
            return "JV";
        return string.Empty;
    }

    internal static string CollapseDuplicateParticulars(string text, string? payRef = null)
    {
        var s = Regex.Replace(text ?? string.Empty, @"\s{2,}", " ").Trim();
        if (s.Length == 0) return s;

        // 1. Collapse repeated payment-ref / UTR with truncated prefix or suffix:
        //    e.g. "pay_QoAbq7E2G9Piz8 - pay_ pay_QoAbq7E2G9Piz8" -> "pay_QoAbq7E2G9Piz8"
        //         "IDFB535456850530 - IDFB53 IDFB535456850530" -> "IDFB535456850530"
        //         "511813250487 - 5118132504 511813250487" -> "511813250487"
        //         "IDFBR52025081200352215 - R52025081200352215" -> "IDFBR52025081200352215"
        s = Regex.Replace(
            s,
            @"\b([A-Za-z0-9_]{8,})\s*-\s*([A-Za-z0-9_]{3,})(?:\s+\1)?\b",
            m =>
            {
                var full = m.Groups[1].Value;
                var fragment = m.Groups[2].Value;
                if (full.StartsWith(fragment, StringComparison.OrdinalIgnoreCase) ||
                    full.EndsWith(fragment, StringComparison.OrdinalIgnoreCase))
                    return full;
                return m.Value;
            },
            RegexOptions.IgnoreCase);

        // 2. Collapse immediately repeated identical identifier token (e.g. "IDFB535456850530 IDFB535456850530")
        s = Regex.Replace(s, @"\b([A-Za-z0-9_/-]{4,})\s+\1\b", "$1", RegexOptions.IgnoreCase);

        // 3. Collapse exact consecutive duplicated phrase halves:
        //    e.g. "SD INT. - FY 25-26 SD INT. - FY 25-26" -> "SD INT. - FY 25-26"
        //         "TDS ON SD-FY 25-26 TDS ON SD-FY 25-26" -> "TDS ON SD-FY 25-26"
        s = CollapseRepeatedHalf(s);

        // 4. Remove redundant trailing repeat of payRef if already present earlier
        if (!string.IsNullOrWhiteSpace(payRef) && payRef.Length >= 8)
        {
            var firstIdx = s.IndexOf(payRef, StringComparison.OrdinalIgnoreCase);
            var lastIdx = s.LastIndexOf(payRef, StringComparison.OrdinalIgnoreCase);
            if (firstIdx >= 0 && lastIdx > firstIdx)
            {
                var before = s[..lastIdx].TrimEnd(' ', '-', ',');
                var after = s[(lastIdx + payRef.Length)..].TrimStart();
                s = string.IsNullOrEmpty(after) ? before : $"{before} {after}";
            }
        }

        return Regex.Replace(s, @"\s{2,}", " ").Trim();
    }

    private static string CollapseRepeatedHalf(string s)
    {
        var tokens = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length >= 2 && tokens.Length % 2 == 0)
        {
            var half = tokens.Length / 2;
            var allEqual = true;
            for (var i = 0; i < half; i++)
            {
                if (!tokens[i].Equals(tokens[i + half], StringComparison.OrdinalIgnoreCase))
                {
                    allEqual = false;
                    break;
                }
            }
            if (allEqual)
                return string.Join(" ", tokens.Take(half));
        }
        if (tokens.Length >= 3 && tokens.Length % 2 == 1 && tokens[tokens.Length / 2] is "-" or "/" or "|")
        {
            var half = tokens.Length / 2;
            var allEqual = true;
            for (var i = 0; i < half; i++)
            {
                if (!tokens[i].Equals(tokens[i + half + 1], StringComparison.OrdinalIgnoreCase))
                {
                    allEqual = false;
                    break;
                }
            }
            if (allEqual)
                return string.Join(" ", tokens.Take(half));
        }
        return s;
    }

    private static bool IsSameVendorProfile(PartyStatementFormatProfile existing, string vendorNameKey, string vendorGstin)
    {
        if (!string.IsNullOrWhiteSpace(vendorGstin) &&
            !string.IsNullOrWhiteSpace(existing.VendorGstin) &&
            existing.VendorGstin.Equals(vendorGstin, StringComparison.OrdinalIgnoreCase))
            return true;

        if (!string.IsNullOrWhiteSpace(vendorNameKey) &&
            !string.IsNullOrWhiteSpace(existing.VendorNameKey) &&
            existing.VendorNameKey.Equals(vendorNameKey, StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private static bool IsStandaloneCreditToken(string text)
    {
        var clean = (text ?? string.Empty).Trim().Trim('(', ')', '.', ',');
        return clean.Equals("CR", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsStandaloneDrOrCrToken(string text)
    {
        var clean = (text ?? string.Empty).Trim().Trim('(', ')', '.', ',');
        return clean.Equals("CR", StringComparison.OrdinalIgnoreCase) ||
               clean.Equals("DR", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasTrailingCreditIndicator(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (Regex.IsMatch(text, @"(?:\(\s*DR\.?\s*\)|\bDR\.?)\s*$", RegexOptions.IgnoreCase))
            return false;
        return Regex.IsMatch(text, @"(?:\(\s*CR\.?\s*\)|\bCR\.?)\s*$", RegexOptions.IgnoreCase) ||
               Regex.IsMatch(text, @"\d\s*(?:\(\s*CR\.?\s*\)|CR\.?(?:\b|$))", RegexOptions.IgnoreCase) ||
               Regex.IsMatch(text, @"\(\s*CR\.?\s*\)", RegexOptions.IgnoreCase);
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
        const string GstinPattern = @"([0-9]{2}[A-Z]{5}[0-9]{4}[A-Z][1-9A-Z]Z[0-9A-Z])";
        var allTopText = string.Join("\n", topLines.Select(l => l.JoinedText));

        var panMatch = Regex.Match(allTopText, @"\bPAN\s*(?:No\.?)?\s*:?\s*([A-Z]{5}[0-9]{4}[A-Z])\b", RegexOptions.IgnoreCase);
        if (panMatch.Success) statement.ClientPan = panMatch.Groups[1].Value.ToUpperInvariant();

        var gstins = Regex.Matches(allTopText, $@"\b{GstinPattern}\b", RegexOptions.IgnoreCase)
            .Select(m => m.Value.ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var labeledPartyGstin = Regex.Match(
            allTopText,
            $@"\b(?:(?:Company|Supplier|Vendor|Seller|Issuer)[ \t]+(?:GSTIN|GSTN|GST[ \t]*(?:No\.?|Number)?)|(?:GSTIN|GSTN)[ \t]*(?:\((?:Company|Supplier|Vendor|Seller)\)|of[ \t]+(?:Company|Supplier|Vendor|Seller)))[ \t]*[:\-]?[ \t]*\r?\n?[ \t]*{GstinPattern}\b",
            RegexOptions.IgnoreCase);
        var labeledClientGstin = Regex.Match(
            allTopText,
            $@"\b(?:(?:Customer|Client|Buyer|Dealer|Recipient)[ \t]+(?:GSTIN|GSTN|GST[ \t]*(?:No\.?|Number)?)|(?:GSTIN|GSTN)[ \t]*(?:\((?:Customer|Client|Buyer|Dealer)\)|of[ \t]+(?:Customer|Client|Buyer|Dealer)))[ \t]*[:\-]?[ \t]*\r?\n?[ \t]*{GstinPattern}\b",
            RegexOptions.IgnoreCase);

        if (labeledPartyGstin.Success)
            statement.PartyGstin = labeledPartyGstin.Groups[1].Value.ToUpperInvariant();
        if (labeledClientGstin.Success)
            statement.ClientGstin = labeledClientGstin.Groups[1].Value.ToUpperInvariant();

        if (gstins.Count >= 2)
        {
            if (string.IsNullOrWhiteSpace(statement.PartyGstin) && string.IsNullOrWhiteSpace(statement.ClientGstin))
            {
                var panMatchedClient = !string.IsNullOrWhiteSpace(statement.ClientPan)
                    ? gstins.FirstOrDefault(g => g.Length == 15 && g.Substring(2, 10).Equals(statement.ClientPan, StringComparison.OrdinalIgnoreCase))
                    : null;
                if (panMatchedClient is not null)
                {
                    statement.ClientGstin = panMatchedClient;
                    statement.PartyGstin = gstins.First(g => !g.Equals(panMatchedClient, StringComparison.OrdinalIgnoreCase));
                }
                else
                {
                    statement.PartyGstin = gstins[0];
                    statement.ClientGstin = gstins[1];
                }
            }
            else if (string.IsNullOrWhiteSpace(statement.PartyGstin))
            {
                statement.PartyGstin = gstins.FirstOrDefault(g => !g.Equals(statement.ClientGstin, StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
            }
            else if (string.IsNullOrWhiteSpace(statement.ClientGstin))
            {
                statement.ClientGstin = gstins.FirstOrDefault(g => !g.Equals(statement.PartyGstin, StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
            }
        }
        else if (gstins.Count == 1 && string.IsNullOrWhiteSpace(statement.PartyGstin) && string.IsNullOrWhiteSpace(statement.ClientGstin))
        {
            statement.ClientGstin = gstins[0];
        }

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

        var obMatch = Regex.Match(
            allTopText,
            @"Opening\s+Balance(?:s|\(s\))?\s*:?\s*(?:₹|Rs\.?\s*|INR\s*)?(\(?-?[0-9,]+(?:\.\d{1,2})?-?\)?)(?!\.\d)\s*(?:\(\s*(DR|CR)\.?\s*\)|\b(DR|CR)\.?\b)?",
            RegexOptions.IgnoreCase);
        if (obMatch.Success)
        {
            var rawTok = obMatch.Groups[1].Value.Trim();
            var hasParens = rawTok.StartsWith('(') && rawTok.EndsWith(')');
            if (hasParens) rawTok = rawTok[1..^1].Trim();
            var hasNeg = hasParens || rawTok.StartsWith('-') || rawTok.EndsWith('-');
            var cleanNum = rawTok.Trim('-', ' ');
            var sideTok = obMatch.Groups[2].Success ? obMatch.Groups[2].Value : obMatch.Groups[3].Value;
            if (decimal.TryParse(cleanNum.Replace(",", ""), NumberStyles.Any, CultureInfo.InvariantCulture, out var obVal))
            {
                if (hasNeg || sideTok.Equals("CR", StringComparison.OrdinalIgnoreCase))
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
        Regex.IsMatch(text, @"^(Seal\s+and\s+Signature|Document\s+Abbrevation|Dump\s+Abbrevation|BR\s*-|CR\s*-|3002\s*-|NOTE:-|Failing\s+which|\*\*\s*This\s+is\s+computer|\*\s*SCL\s+is\s+issuing|You\s+are\s+requested\s+to|discrepancy\s+or\s+objection|communication\s+to\s+email|Balance\s+Confirmed)", RegexOptions.IgnoreCase);

    private static bool IsRepeatedTableHeader(string text, List<StatementColumnDefinition> headerDefs)
    {
        if (Regex.IsMatch(text, @"^(Post(\s+Date|ing)|ODN\s+No\.|Date\s+Pay\.\s*Ref)", RegexOptions.IgnoreCase) &&
            !TryParseDateToken(text.Split(' ').FirstOrDefault() ?? "", out _))
            return true;
        return headerDefs.Count >= 3 &&
               text.Contains("Debit", StringComparison.OrdinalIgnoreCase) &&
               (text.Contains("Balance", StringComparison.OrdinalIgnoreCase) || text.Contains("Credit", StringComparison.OrdinalIgnoreCase)) &&
               !TryParseDateToken(text.Split(' ').FirstOrDefault() ?? "", out _);
    }

    private static bool TryExtractLeadingDate(
        List<VisualToken> tokens,
        out DateTime date,
        out int nextIndex,
        bool allowExcelSerialDate = false,
        bool uses1904DateSystem = false,
        double? expectedDateColLeftX = null)
    {
        date = default;
        nextIndex = 0;
        if (tokens.Count == 0) return false;
        var first = tokens[0].Text.Trim();
        var canTrySerial = allowExcelSerialDate &&
                           (!expectedDateColLeftX.HasValue || Math.Abs(tokens[0].Left - expectedDateColLeftX.Value) <= 10.0);
        if (TryParseDateToken(first, out date, canTrySerial, uses1904DateSystem))
        {
            nextIndex = 1;
            return true;
        }
        if (tokens.Count >= 3 && !allowExcelSerialDate)
        {
            var candidate = $"{tokens[0].Text.Trim()} {tokens[1].Text.Trim()} {tokens[2].Text.Trim()}";
            if (TryParseDateToken(candidate, out date, allowExcelSerialDate: false, uses1904DateSystem: false))
            {
                nextIndex = 3;
                return true;
            }
        }
        return false;
    }

    private static bool TryParseDateToken(
        string text,
        out DateTime date,
        bool allowExcelSerialDate = false,
        bool uses1904DateSystem = false)
    {
        date = default;
        var clean = (text ?? string.Empty).Trim();
        if (clean.Length == 0 || clean.Length > 32) return false;

        if (allowExcelSerialDate &&
            Regex.IsMatch(clean, @"^\d{5}(?:\.\d+)?$") &&
            double.TryParse(clean, NumberStyles.Float, CultureInfo.InvariantCulture, out var serial) &&
            serial >= 20000d && serial <= 70000d)
        {
            try
            {
                date = (uses1904DateSystem
                    ? new DateTime(1904, 1, 1).AddDays(serial)
                    : DateTime.FromOADate(serial)).Date;
                return true;
            }
            catch
            {
                return false;
            }
        }

        if (clean.Length < 6) return false;

        var normalized = clean.EndsWith("Z", StringComparison.OrdinalIgnoreCase) && clean.Contains('T')
            ? clean[..^1]
            : clean;
        normalized = Regex.Replace(normalized, @"\s+", " ");

        if (DateTime.TryParseExact(normalized, SupportedDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            date = parsed.Date;
            return true;
        }
        return false;
    }

    private static bool IsMoneyLikeToken(string text, bool allowRelaxedSpreadsheet = false) =>
        TryParseMoneyToken(text, out _, out _, out _, allowRelaxedSpreadsheet);

    private static bool TryParseMoneyToken(
        string raw,
        out decimal value,
        out bool hasTrailingMinus,
        out bool isThreeDecimalQuantity,
        bool allowRelaxedSpreadsheet = false)
    {
        value = 0m;
        hasTrailingMinus = false;
        isThreeDecimalQuantity = false;
        var t = (raw ?? string.Empty).Trim();
        if (t.Length == 0) return false;

        var hasCreditIndicator = false;
        if (allowRelaxedSpreadsheet)
        {
            var sideMatch = Regex.Match(t, @"(?<=[\d\)\.\-\s])\(?(CR|DR)\.?\s*\)?$", RegexOptions.IgnoreCase);
            if (sideMatch.Success && sideMatch.Index > 0)
            {
                hasCreditIndicator = sideMatch.Groups[1].Value.Equals("CR", StringComparison.OrdinalIgnoreCase);
                t = t[..sideMatch.Index].Trim();
                if (t.Length == 0) return false;
            }
        }

        if (t.EndsWith('-'))
        {
            hasTrailingMinus = true;
            t = t[..^1].Trim();
        }
        else if (t.StartsWith('(') && t.EndsWith(')') && t.Length > 2)
        {
            hasTrailingMinus = true;
            t = t[1..^1].Trim();
        }

        var hasLeadingMinus = false;
        if (allowRelaxedSpreadsheet)
        {
            if (t.StartsWith('-'))
            {
                hasLeadingMinus = true;
                t = t[1..].Trim();
            }
            t = Regex.Replace(t, @"^(?:₹|INR\.?|RS\.?)\s*", string.Empty, RegexOptions.IgnoreCase).Trim();
            if (!hasLeadingMinus && t.StartsWith('-'))
            {
                hasLeadingMinus = true;
                t = t[1..].Trim();
            }
        }

        // Distinguish 3-decimal weights (10.000-) from money (69,998.00)
        if (Regex.IsMatch(t, @"^\d[\d,]*\.\d{3}$"))
        {
            isThreeDecimalQuantity = true;
            if (!decimal.TryParse(t.Replace(",", ""), NumberStyles.Any, CultureInfo.InvariantCulture, out value))
                return false;
            if ((hasTrailingMinus || hasLeadingMinus || hasCreditIndicator) && value > 0m) value = -value;
            return true;
        }

        var validPattern = allowRelaxedSpreadsheet
            ? @"^-?\d[\d,]*(?:\.\d+)?$"
            : @"^-?\d[\d,]*\.\d{2}$";
        if (!Regex.IsMatch(t, validPattern))
            return false;

        if (!decimal.TryParse(t.Replace(",", ""), NumberStyles.Any, CultureInfo.InvariantCulture, out value))
            return false;

        if (allowRelaxedSpreadsheet)
            value = Math.Round(value, 2, MidpointRounding.AwayFromZero);

        if ((hasTrailingMinus || hasLeadingMinus || hasCreditIndicator) && value > 0m) value = -value;
        return true;
    }

    private static List<decimal> ExtractSignedMoneyTokens(
        List<VisualToken> tokens,
        out bool sawTrailingMinus,
        bool allowRelaxedSpreadsheet = false)
    {
        sawTrailingMinus = false;
        var list = new List<decimal>();
        foreach (var t in tokens)
        {
            if (TryParseMoneyToken(t.Text, out var val, out var tm, out var isQty, allowRelaxedSpreadsheet) && !isQty)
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
        var st = string.IsNullOrWhiteSpace(statementType) ? "TXN" : statementType.Trim().ToUpperInvariant();
        var r = (remarks ?? string.Empty).ToUpperInvariant();
        var tag = (refTag ?? string.Empty).Trim().ToUpperInvariant();
        if (r.Length == 0)
        {
            if (st is "INV" or "INC") return $"{st}|TAX_INVOICE";
            if (st is "BR" or "CR") return $"{st}|BANK_PAYMENT";
            return $"{st}|EMPTY";
        }

        // Canonical known scheme families (self-learning baseline + preserved custom text normalization)
        if (r.Contains("PARKED A/C") && (r.Contains("TRANSFER TO") || r.Contains("HOLD"))) return $"{st}|PARKED_AC_HOLD";
        if (r.Contains("PARKED A/C") && (r.Contains("TRANSFER FROM") || r.Contains("RELEASE"))) return $"{st}|PARKED_AC_RELEASE";
        if (r.Contains("SSD TO TRADING") || r.Contains("SSD TRADING TRF") || r.Contains("TRF FROM SSD") ||
            r.Contains("SECURITY DEPOSITE ADJUSTED") || r.Contains("SECURITY DEPOSIT ADJUSTED"))
            return $"{st}|SD_ADJUST_OR_TRF_OUT";
        // CRITICAL: SD_TRF_TO_DEPOSIT MUST come BEFORE TRF_TO_SSD so Shree Cement's "AMT TRF TO SECURITY" contra-loop stays SD_TRF_TO_DEPOSIT!
        if (r.Contains("AMT TRF TO SECURITY") || r.Contains("AMOUNT TRANS TO SECURITY")) return $"{st}|SD_TRF_TO_DEPOSIT";

        // CRITICAL: Evaluate TDS BEFORE SD_INTEREST so "TDS ON SD INT" never misclassifies as SD_INTEREST!
        if (r.Contains("TDS") && r.Contains("194R")) return $"{st}|TDS_194R";
        if (r.Contains("TDS ON SD") || r.Contains("TDS U/S 194A") || (r.Contains("TDS") && (r.Contains("SECURITY") || r.Contains("SD INT"))))
            return $"{st}|TDS_ON_SD";
        if (Regex.IsMatch(r, @"\bTDS\b")) return $"{st}|TDS_DEDUCTION";

        if (r.Contains("SD INT") || r.Contains("SECURITY INTEREST")) return $"{st}|SD_INTEREST";
        if (r.Contains("TRF.TO S") || r.Contains("TRF TO SSD") || r.Contains("TRF. TO SSD") || r.Contains("TRF SSD") ||
            (r.Contains("TRF.T") && (st == "DN" || tag == "TRANSFER" || r.Contains("TRANSFER"))))
            return $"{st}|TRF_TO_SSD";
        if (r.Contains("QUANTITY DISC")) return $"{st}|QUANTITY_DISC";
        if (r.Contains("RATE DIFF") || r.Contains("RD POST SALES")) return $"{st}|RATE_DIFF_POST_SALES";
        if (r.Contains("FREIGHT RBT") || r.Contains("FAC DISP FREIGHT")) return $"{st}|FREIGHT_REBATE";
        if (r.Contains("PLANT DIRECT DISP") || r.Contains("PLANT DISP DISC")) return $"{st}|PLANT_DISP_DISC";
        if (r.Contains("MOU DISC")) return $"{st}|MOU_DISC";
        if (r.Contains("TOUR SCHEME")) return $"{st}|TOUR_SCHEME";
        if (r.Contains("KIND SCHEME") || r.Contains("DLR SPOUSE")) return $"{st}|PERQUISITE_194R_SCHEME";
        if (r.Contains("CASH DISC") ||
            ((st is "CN" or "DN" or "DG" || (tag == "PCC" && st is not ("INV" or "INC" or "BR" or "CR"))) &&
             Regex.IsMatch(r, @"\bCD\b")))
            return $"{st}|CASH_DISC";

        // Standard tax invoices & bank/cash receipts/payments so MonthlyRows/SimilarClusters never show garbled vehicle/UTR text
        if (st is "INV" or "INC") return $"{st}|TAX_INVOICE";
        if (st is "BR" or "CR") return $"{st}|BANK_PAYMENT";

        // Generic period-stripping normalizer so any unseen format also clusters across months!
        var cleaned = Regex.Replace(r, @"\b(JAN|FEB|MAR|APR|MAY|JUN|JUL|AUG|SEP|SEPT|OCT|NOV|DEC)('?\d{2,4})?\b", " ");
        cleaned = Regex.Replace(cleaned, @"\bFY\s*\d{2,4}[-/]\d{2,4}\b", " ");
        cleaned = Regex.Replace(cleaned, @"\(\d{1,2}[-/]\d{1,2}\)", " ");
        cleaned = Regex.Replace(cleaned, @"\b[A-Z]{2}\d{8,14}\b", " ");
        cleaned = Regex.Replace(cleaned, @"\b\d+\b", " ");
        cleaned = Regex.Replace(cleaned, @"[^A-Z\s]+", " ");
        cleaned = Regex.Replace(cleaned, @"\s{2,}", " ").Trim();
        if (cleaned.Length > 42) cleaned = cleaned[..42].Trim();
        return $"{st}|{tag}|{cleaned}";
    }

    public static string BuildFriendlyClusterLabel(string? remarks, string? statementType, string? refTag)
    {
        var key = BuildClusterKey(remarks, statementType, refTag);
        var segments = key.Split('|');
        var st = segments.Length > 0 ? segments[0] : string.Empty;
        var part = segments.LastOrDefault() ?? key;
        return part switch
        {
            "PARKED_AC_HOLD" => "GST Hold Parked A/C (To)",
            "PARKED_AC_RELEASE" => "GST Hold Parked A/C (From/Release)",
            "SD_ADJUST_OR_TRF_OUT" => "Security Deposit → Trading Transfer / Adj",
            "SD_TRF_TO_DEPOSIT" => "Transfer to Security Deposit",
            "SD_INTEREST" => "Security Deposit Interest",
            "TDS_194R" => "TDS u/s 194R",
            "TDS_ON_SD" => "TDS on Security Deposit Interest",
            "TDS_DEDUCTION" => "TDS Deduction",
            "TRF_TO_SSD" => "Discount Transfer to SSD",
            "QUANTITY_DISC" => "Quantity Discount (PCC)",
            "RATE_DIFF_POST_SALES" => "Rate Difference Post Sales (PCC)",
            "FREIGHT_REBATE" => "Dispatch Freight Rebate (PCC)",
            "PLANT_DISP_DISC" => "Plant Direct Dispatch Discount (PCC)",
            "MOU_DISC" => "MOU Discount (PCC)",
            "TOUR_SCHEME" => "Tour Scheme Credit Note",
            "PERQUISITE_194R_SCHEME" => "194R Perquisite Scheme Pair",
            "CASH_DISC" => "Cash Discount",
            "TAX_INVOICE" => "Tax Invoice",
            "BANK_PAYMENT" => st.Equals("CR", StringComparison.OrdinalIgnoreCase)
                ? "Cash Receipt / Payment"
                : "Bank Receipt / Payment",
            _ => string.IsNullOrWhiteSpace(part) ? "Other Transaction" : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(part.ToLowerInvariant().Replace('_', ' '))
        };
    }
}
