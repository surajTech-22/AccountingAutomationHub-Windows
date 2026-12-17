using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace AccountingAutomationHub.Desktop.Services;

/// <summary>
/// Resolves GST evidence source files (including moved Downloads -> Automation Folder recovery)
/// and opens GSTR-3B PDFs directly or opens Electronic Cash / Credit Ledger Excel/CSV files
/// scrolled straight to the exact source cell via Microsoft Excel COM automation.
/// </summary>
public static class GstEvidenceLauncherService
{
    public sealed record LaunchResult(bool Success, string Message);

    /// <summary>
    /// Resolves one or more existing file paths from semicolon-delimited stored paths,
    /// falling back to GstPortalSourceState paths and client Automation/E-returns folders
    /// when a file was moved after initial import (e.g. from Downloads into GST\GSTR-3B).
    /// </summary>
    public static IReadOnlyList<string> ResolveExistingFilePaths(
        string? storedSourcePath,
        IEnumerable<string>? portalStatePaths = null,
        IEnumerable<string>? searchFolders = null,
        string? expectedGstin = null,
        string? expectedPeriodMmYyyy = null)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static void AddIfExists(string? candidate, List<string> target, HashSet<string> dedup)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            var trimmed = candidate.Trim();
            try
            {
                if (File.Exists(trimmed))
                {
                    var full = Path.GetFullPath(trimmed);
                    if (dedup.Add(full)) target.Add(full);
                }
            }
            catch
            {
                // Ignore invalid path characters.
            }
        }

        var missingFileNames = new List<string>();
        if (!string.IsNullOrWhiteSpace(storedSourcePath))
        {
            foreach (var raw in storedSourcePath.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (File.Exists(raw))
                {
                    AddIfExists(raw, results, seen);
                }
                else
                {
                    var fileName = Path.GetFileName(raw);
                    if (!string.IsNullOrWhiteSpace(fileName))
                        missingFileNames.Add(fileName);
                }
            }
        }

        // If every stored path was already found, return immediately.
        if (results.Count > 0 && missingFileNames.Count == 0)
            return results;

        // 2. Fallback to recorded GstPortalSourceState paths (e.g. moved "Duplicate" in Automation Folder).
        if (portalStatePaths is not null)
        {
            foreach (var path in portalStatePaths)
            {
                AddIfExists(path, results, seen);
            }
        }

        if (results.Count > 0)
            return results;

        // 3. Last-resort bounded scan of client Automation Folders / E-returns root for matching filename.
        if (searchFolders is not null)
        {
            var normalizedGstin = (expectedGstin ?? string.Empty).Trim().ToUpperInvariant();
            var normalizedPeriod = (expectedPeriodMmYyyy ?? string.Empty).Trim();

            foreach (var root in searchFolders
                         .Where(dir => !string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                foreach (var missingName in missingFileNames)
                {
                    var match = SafeFindFirstFile(root, missingName);
                    if (match is not null) AddIfExists(match, results, seen);
                }

                if (results.Count == 0 && normalizedGstin.Length == 15 && normalizedPeriod.Length == 6)
                {
                    var pattern = $"*{normalizedGstin}*{normalizedPeriod}*.pdf";
                    var match = SafeFindFirstFile(root, pattern);
                    if (match is not null) AddIfExists(match, results, seen);
                }

                if (results.Count > 0) break;
            }
        }

        return results;
    }

    public static LaunchResult OpenFileWithDefaultApp(string filePath, string? friendlyLabel = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return new LaunchResult(false, $"Source file not found: {filePath}");

        try
        {
            Process.Start(new ProcessStartInfo(filePath)
            {
                UseShellExecute = true
            });
            var name = Path.GetFileName(filePath);
            return new LaunchResult(true, string.IsNullOrWhiteSpace(friendlyLabel)
                ? $"Opened {name}."
                : $"Opened {friendlyLabel}: {name}.");
        }
        catch (Exception ex)
        {
            return new LaunchResult(false, $"Could not open {Path.GetFileName(filePath)}: {ex.Message}");
        }
    }

    /// <summary>
    /// Opens an Excel/CSV workbook in Microsoft Excel (reusing an existing running Excel instance
    /// and workbook if already open), activates the target worksheet, and scrolls/selects the exact cell/range.
    /// Falls back cleanly to default shell open if Excel COM is unavailable.
    /// </summary>
    public static Task<LaunchResult> OpenExcelAtCellAsync(
        string filePath,
        string? sheetName,
        string cellAddress,
        string? highlightRange = null,
        string? noteSuffix = null)
    {
        var tcs = new TaskCompletionSource<LaunchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try
            {
                tcs.SetResult(OpenExcelAtCellCore(filePath, sheetName, cellAddress, highlightRange, noteSuffix));
            }
            catch (Exception ex)
            {
                tcs.SetResult(new LaunchResult(false, $"Failed to open Excel: {ex.Message}"));
            }
        })
        {
            IsBackground = true,
            Name = "AAH-ExcelCellJump"
        };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return tcs.Task;
    }

    private static LaunchResult OpenExcelAtCellCore(
        string filePath,
        string? sheetName,
        string cellAddress,
        string? highlightRange,
        string? noteSuffix)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return new LaunchResult(false, $"Ledger file not found: {filePath}");

        var fullPath = Path.GetFullPath(filePath);
        var fileName = Path.GetFileName(fullPath);
        var targetAddress = string.IsNullOrWhiteSpace(highlightRange) ? cellAddress : highlightRange;
        var displayAddress = string.IsNullOrWhiteSpace(sheetName)
            ? targetAddress
            : $"{sheetName}!{targetAddress}";
        var suffix = string.IsNullOrWhiteSpace(noteSuffix) ? string.Empty : $" ({noteSuffix})";

        try
        {
            var excelType = Type.GetTypeFromProgID("Excel.Application");
            if (excelType is null)
            {
                var fallback = OpenFileWithDefaultApp(fullPath);
                return new LaunchResult(
                    fallback.Success,
                    fallback.Success
                        ? $"Opened {fileName} (Excel COM unavailable — navigate to {displayAddress}{suffix})."
                        : fallback.Message);
            }

            dynamic? excel = TryGetRunningExcel();
            var createdNew = false;
            if (excel is null)
            {
                excel = Activator.CreateInstance(excelType);
                createdNew = true;
            }

            if (excel is null)
            {
                var fallback = OpenFileWithDefaultApp(fullPath);
                return new LaunchResult(
                    fallback.Success,
                    fallback.Success
                        ? $"Opened {fileName} (navigate to {displayAddress}{suffix})."
                        : fallback.Message);
            }

            excel.Visible = true;
            if (createdNew)
            {
                try { excel.UserControl = true; } catch { }
            }

            dynamic? workbook = FindOpenWorkbook(excel, fullPath);
            if (workbook is null)
            {
                try
                {
                    workbook = excel.Workbooks.Open(fullPath);
                }
                catch
                {
                    // Retry ReadOnly if file is locked by another process.
                    workbook = excel.Workbooks.Open(fullPath, Type.Missing, true);
                }
            }

            if (workbook is null)
            {
                var fallback = OpenFileWithDefaultApp(fullPath);
                return new LaunchResult(
                    fallback.Success,
                    fallback.Success
                        ? $"Opened {fileName} (navigate to {displayAddress}{suffix})."
                        : fallback.Message);
            }

            workbook.Activate();

            dynamic? worksheet = null;
            if (!string.IsNullOrWhiteSpace(sheetName))
            {
                try
                {
                    foreach (dynamic candidateSheet in workbook.Worksheets)
                    {
                        string candidateName = Convert.ToString(candidateSheet.Name) ?? string.Empty;
                        if (candidateName.Equals(sheetName, StringComparison.OrdinalIgnoreCase))
                        {
                            worksheet = candidateSheet;
                            break;
                        }
                    }
                }
                catch
                {
                    // Fall back to ActiveSheet below.
                }
            }

            worksheet ??= workbook.ActiveSheet;
            worksheet.Activate();

            dynamic range = worksheet.Range[targetAddress];
            try
            {
                // Reference:=range, Scroll:=true scrolls straight to the cell (essential for Cash Ledger col AL..BD!)
                excel.Goto(range, true);
            }
            catch
            {
                range.Select();
            }

            // Restore if minimized and bring Excel to foreground.
            try
            {
                const int xlMinimized = -4140;
                const int xlNormal = -4143;
                if ((int)excel.WindowState == xlMinimized)
                    excel.WindowState = xlNormal;
                var hwnd = new nint((int)excel.Hwnd);
                if (hwnd != nint.Zero)
                    SetForegroundWindow(hwnd);
            }
            catch
            {
                // Foreground focus is best-effort.
            }

            return new LaunchResult(true, $"Opened {fileName} at {displayAddress}{suffix}.");
        }
        catch (Exception)
        {
            // Fallback to shell open if Excel is busy in a modal dialog or COM rejects the call.
            var fallback = OpenFileWithDefaultApp(fullPath);
            return new LaunchResult(
                fallback.Success,
                fallback.Success
                    ? $"Opened {fileName} (go to {displayAddress}{suffix})."
                    : fallback.Message);
        }
    }

    private static dynamic? FindOpenWorkbook(dynamic excel, string fullPath)
    {
        try
        {
            foreach (dynamic wb in excel.Workbooks)
            {
                try
                {
                    string wbFullName = Convert.ToString(wb.FullName) ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(wbFullName) &&
                        string.Equals(Path.GetFullPath(wbFullName), fullPath, StringComparison.OrdinalIgnoreCase))
                    {
                        return wb;
                    }
                }
                catch
                {
                    // Continue inspecting other open workbooks.
                }
            }
        }
        catch
        {
            // Ignore enumeration failure when Excel is initializing.
        }
        return null;
    }

    private static dynamic? TryGetRunningExcel()
    {
        try
        {
            if (CLSIDFromProgID("Excel.Application", out var clsid) != 0)
                return null;
            if (GetActiveObject(ref clsid, nint.Zero, out var running) == 0 && running is not null)
                return running;
        }
        catch
        {
            // No running Excel instance.
        }
        return null;
    }

    private static string? SafeFindFirstFile(string root, string searchPattern)
    {
        try
        {
            return Directory.EnumerateFiles(
                root,
                searchPattern,
                new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    MatchCasing = MatchCasing.CaseInsensitive,
                    MaxRecursionDepth = 6
                }).FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    [DllImport("ole32.dll", CharSet = CharSet.Unicode)]
    private static extern int CLSIDFromProgID([MarshalAs(UnmanagedType.LPWStr)] string lpszProgID, out Guid pclsid);

    [DllImport("oleaut32.dll")]
    private static extern int GetActiveObject(ref Guid rclsid, nint pvReserved, [MarshalAs(UnmanagedType.IUnknown)] out object? ppunk);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);
}
