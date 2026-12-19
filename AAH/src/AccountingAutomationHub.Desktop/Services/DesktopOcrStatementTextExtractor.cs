using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;
using Windows.Storage.Streams;
using AccountingAutomationHub.Application.Reconciliation;

namespace AccountingAutomationHub.Desktop.Services;

/// <summary>
/// Windows OCR extractor for scanned party ledger PDFs and images.
/// Preserves horizontal column offsets on each visual line so PartyStatementFormatAnalyzer
/// can infer tabular Debit/Credit/Balance geometry accurately without external OCR runtimes.
/// </summary>
public sealed class DesktopOcrStatementTextExtractor : IOcrStatementTextExtractor
{
    public async Task<IReadOnlyList<string>> ExtractPagesTextAsync(string filePath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (!File.Exists(filePath) || !OperatingSystem.IsWindows())
            return [];

        var engine = OcrEngine.TryCreateFromUserProfileLanguages()
            ?? OcrEngine.AvailableRecognizerLanguages.Select(OcrEngine.TryCreateFromLanguage).FirstOrDefault(e => e is not null);
        if (engine is null)
            return [];

        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (ext == ".pdf")
            return await ExtractPdfPagesViaWindowsOcrAsync(filePath, engine, cancellationToken).ConfigureAwait(false);

        return await ExtractSingleImageViaWindowsOcrAsync(filePath, engine, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<string>> ExtractPdfPagesViaWindowsOcrAsync(
        string pdfPath,
        OcrEngine engine,
        CancellationToken cancellationToken)
    {
        var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(pdfPath));
        var pdf = await PdfDocument.LoadFromFileAsync(file);
        var results = new List<string>((int)pdf.PageCount);

        for (uint i = 0; i < pdf.PageCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var page = pdf.GetPage(i);
            using var stream = new InMemoryRandomAccessStream();

            var maxEdge = Math.Max(page.Size.Width, page.Size.Height);
            var targetScale = maxEdge > 0 ? Math.Min(2.4, Math.Max(1.0, 2200.0 / maxEdge)) : 2.0;
            var destWidth = (uint)Math.Max(1, Math.Min(OcrEngine.MaxImageDimension - 16, Math.Round(page.Size.Width * targetScale)));
            var destHeight = (uint)Math.Max(1, Math.Min(OcrEngine.MaxImageDimension - 16, Math.Round(page.Size.Height * targetScale)));

            await page.RenderToStreamAsync(stream, new PdfPageRenderOptions
            {
                DestinationWidth = destWidth,
                DestinationHeight = destHeight
            });

            stream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            var ocr = await engine.RecognizeAsync(bitmap);
            results.Add(ReconstructSpatialPageText(ocr, (double)decoder.PixelWidth));
        }

        return results;
    }

    private static async Task<IReadOnlyList<string>> ExtractSingleImageViaWindowsOcrAsync(
        string imagePath,
        OcrEngine engine,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(imagePath));
        using var stream = await file.OpenReadAsync();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        var ocr = await engine.RecognizeAsync(bitmap);
        return [ReconstructSpatialPageText(ocr, (double)decoder.PixelWidth)];
    }

    private static string ReconstructSpatialPageText(OcrResult ocr, double pageWidth)
    {
        var words = ocr.Lines
            .SelectMany(l => l.Words)
            .Where(w => !string.IsNullOrWhiteSpace(w.Text))
            .Select(w => (
                Text: w.Text.Trim(),
                X: w.BoundingRect.X,
                CenterY: w.BoundingRect.Y + w.BoundingRect.Height * 0.5,
                Height: Math.Max(6.0, w.BoundingRect.Height)))
            .OrderBy(w => w.CenterY)
            .ThenBy(w => w.X)
            .ToList();

        if (words.Count == 0)
            return string.Empty;

        var avgH = words.Average(w => w.Height);
        var yTolerance = Math.Max(6.0, avgH * 0.55);
        var rows = new List<List<(string Text, double X, double CenterY)>>();

        foreach (var w in words)
        {
            var lastRow = rows.Count > 0 ? rows[^1] : null;
            if (lastRow is not null && Math.Abs(lastRow[0].CenterY - w.CenterY) <= yTolerance)
            {
                lastRow.Add((w.Text, w.X, w.CenterY));
            }
            else
            {
                rows.Add([(w.Text, w.X, w.CenterY)]);
            }
        }

        const int canvasCols = 140;
        var safeWidth = Math.Max(400.0, pageWidth);
        var sb = new StringBuilder();
        foreach (var row in rows)
        {
            var sorted = row.OrderBy(w => w.X).ToList();
            var lineBuilder = new StringBuilder();
            foreach (var token in sorted)
            {
                var targetCol = (int)Math.Round(token.X / safeWidth * canvasCols);
                if (lineBuilder.Length > 0 && targetCol <= lineBuilder.Length)
                    targetCol = lineBuilder.Length + 1;
                if (targetCol > lineBuilder.Length)
                    lineBuilder.Append(' ', targetCol - lineBuilder.Length);
                lineBuilder.Append(token.Text);
            }
            sb.AppendLine(lineBuilder.ToString().TrimEnd());
        }

        return sb.ToString();
    }
}
