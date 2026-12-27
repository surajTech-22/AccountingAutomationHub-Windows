namespace AccountingAutomationHub.Infrastructure.Persistence;

/// <summary>
/// Bounded cleanup for application-owned, reproducible storage only.
/// Never touches accounting data, Document Vault, Automation Folder contents,
/// external Python/OCR runtime paths, or user files outside AAH-owned temp/log locations.
/// </summary>
public static class ApplicationStorageMaintenanceService
{
    private static readonly TimeSpan TempRetention = TimeSpan.FromHours(2);
    private static readonly TimeSpan PortalChromeRetention = TimeSpan.FromHours(24);
    private static readonly TimeSpan LogRetention = TimeSpan.FromDays(14);
    private const long LogSoftLimitBytes = 40L * 1024 * 1024;
    private const long LogTargetBytes = 25L * 1024 * 1024;
    private const long ActiveLogRotateBytes = 5L * 1024 * 1024;
    private const long FatalErrorRotateBytes = 2L * 1024 * 1024;
    private static readonly HashSet<string> ActiveLogNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "AutoImport.log",
        "fatal-error.log",
        "performance-trace.csv",
        "navigation-performance.log",
        "verified-backup.log",
        "storage-maintenance.log"
    };

    public static void RunSafeMaintenance()
    {
        try { PruneUpdateBackups(); } catch { }
        try { PruneRestoreBackups(); } catch { }
        try { PrunePreparedCaches(); } catch { }
        try { PruneDiagnostics(); } catch { }
        try { PruneLogs(); } catch { }
        try { PruneAutoUpdateCachesAndLogs(); } catch { }
        try { PruneInvoiceVisionCaches(); } catch { }
        try { PruneMobileLinkResidualArchives(); } catch { }
        try { PruneAahTemp(); } catch { }
        try { PruneStalePortalChromeProfiles(); } catch { }
        try { Finance.SqliteFinanceControlRepository.PruneExcessAuditEventsSafe(); } catch { }
    }

    private static void PruneStalePortalChromeProfiles()
    {
        var roots = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AccountingAutomationHub", "PortalChrome"),
            Path.Combine(ApplicationDataPaths.RootFolder, "PortalChrome")
        };
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
            PruneStalePortalChromeProfiles(root, PortalChromeRetention);
    }

    internal static int PruneStalePortalChromeProfiles(string rootFolder, TimeSpan maxAge)
    {
        if (string.IsNullOrWhiteSpace(rootFolder) || !Directory.Exists(rootFolder))
            return 0;

        var cutoffUtc = DateTime.UtcNow - maxAge;
        var deleted = 0;
        foreach (var dir in new DirectoryInfo(rootFolder).EnumerateDirectories("*", SearchOption.TopDirectoryOnly))
        {
            if (dir.LastWriteTimeUtc >= cutoffUtc)
                continue;
            TryDeleteDirectory(dir.FullName);
            if (!Directory.Exists(dir.FullName))
                deleted++;
        }
        return deleted;
    }

    private static void PruneUpdateBackups()
    {
        var root = Path.Combine(ApplicationDataPaths.RootFolder, "UpdateBackups");
        if (!Directory.Exists(root)) return;

        var backups = new DirectoryInfo(root)
            .EnumerateDirectories("*", SearchOption.TopDirectoryOnly)
            .OrderByDescending(item => item.LastWriteTimeUtc)
            .ToArray();

        foreach (var old in backups.Skip(2))
            TryDeleteDirectory(old.FullName);
    }

    private static void PruneRestoreBackups()
    {
        var root = Path.Combine(ApplicationDataPaths.RootFolder, "RestoreBackups");
        if (!Directory.Exists(root)) return;

        var backups = new DirectoryInfo(root)
            .EnumerateDirectories("*", SearchOption.TopDirectoryOnly)
            .OrderByDescending(item => item.LastWriteTimeUtc)
            .ToArray();

        foreach (var old in backups.Skip(2))
            TryDeleteDirectory(old.FullName);
    }

    private static void PruneAutoUpdateCachesAndLogs()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData)) return;
        var aahNoSpace = Path.Combine(localAppData, "AccountingAutomationHub");

        var updateStaging = Path.Combine(aahNoSpace, "UpdateStaging");
        if (Directory.Exists(updateStaging))
            PruneStaleTree(updateStaging, DateTime.UtcNow - TimeSpan.FromHours(24));

        var autoUpdateLogs = Path.Combine(aahNoSpace, "AutoUpdateLogs");
        if (Directory.Exists(autoUpdateLogs))
        {
            foreach (var file in EnumerateFilesSafe(autoUpdateLogs))
            {
                try
                {
                    if (file.Length > ActiveLogRotateBytes && file.Name.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
                    {
                        var archive = Path.Combine(autoUpdateLogs, $"{Path.GetFileNameWithoutExtension(file.Name)}-{DateTime.Now:yyyyMMdd-HHmmss}.log");
                        if (!File.Exists(archive)) File.Move(file.FullName, archive);
                    }
                    else if (file.LastWriteTimeUtc < DateTime.UtcNow - LogRetention && file.Name.Contains('-'))
                    {
                        file.Delete();
                    }
                }
                catch { }
            }
        }
    }

    private static void PruneInvoiceVisionCaches()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData)) return;
        var ivRoot = Path.Combine(localAppData, "InvoiceVisionChild");
        if (!Directory.Exists(ivRoot)) return;

        // Prune stale InvoiceVision AutoUpdate staging directories (>24h), keeping .lock and .log
        var ivAutoUpdate = Path.Combine(ivRoot, "AutoUpdate");
        if (Directory.Exists(ivAutoUpdate))
        {
            var stageCutoff = DateTime.UtcNow - TimeSpan.FromHours(24);
            foreach (var dir in new DirectoryInfo(ivAutoUpdate).EnumerateDirectories("*", SearchOption.TopDirectoryOnly))
            {
                if (dir.LastWriteTimeUtc < stageCutoff)
                    TryDeleteDirectory(dir.FullName);
            }
        }

        // LRU + 30-day eviction for reproducible OCR & region-box caches (500 MB combined cap)
        var cacheCutoff = DateTime.UtcNow - TimeSpan.FromDays(30);
        const long maxIvCacheBytes = 500L * 1024 * 1024;
        var cacheDirs = new[]
        {
            Path.Combine(ivRoot, "Cache", "ocr_cache"),
            Path.Combine(ivRoot, "Cache", "region_boxes")
        };
        var allCacheFiles = new List<FileInfo>();
        foreach (var cDir in cacheDirs)
        {
            if (!Directory.Exists(cDir)) continue;
            foreach (var file in EnumerateFilesSafe(cDir))
            {
                if (file.LastWriteTimeUtc < cacheCutoff)
                {
                    try { file.Delete(); } catch { }
                }
                else
                {
                    allCacheFiles.Add(file);
                }
            }
        }
        long totalBytes = allCacheFiles.Sum(SafeLength);
        if (totalBytes > maxIvCacheBytes)
        {
            foreach (var file in allCacheFiles.OrderBy(f => f.LastWriteTimeUtc))
            {
                if (totalBytes <= maxIvCacheBytes * 3 / 4) break;
                var len = SafeLength(file);
                try { file.Delete(); totalBytes = Math.Max(0, totalBytes - len); } catch { }
            }
        }
    }

    private static void PruneMobileLinkResidualArchives()
    {
        var mobileRoot = Path.Combine(ApplicationDataPaths.RootFolder, "MobileLink");
        if (!Directory.Exists(mobileRoot)) return;
        var loosePhotoCutoff = DateTime.UtcNow - TimeSpan.FromDays(30);
        var undoCutoff = DateTime.UtcNow - TimeSpan.FromDays(7);
        try
        {
            foreach (var clientDir in new DirectoryInfo(mobileRoot).EnumerateDirectories("*", SearchOption.TopDirectoryOnly))
            {
                foreach (var fyDir in clientDir.EnumerateDirectories("*", SearchOption.TopDirectoryOnly))
                {
                    // Prune crash-orphaned _UndoRejected folders older than 7 days
                    var undoDir = Path.Combine(fyDir.FullName, "_UndoRejected");
                    if (Directory.Exists(undoDir))
                    {
                        foreach (var sub in new DirectoryInfo(undoDir).EnumerateDirectories("*", SearchOption.TopDirectoryOnly))
                        {
                            if (sub.LastWriteTimeUtc < undoCutoff)
                                TryDeleteDirectory(sub.FullName);
                        }
                    }
                    // Prune archived loose _Imported photos older than 30 days (already imported into queue/DB)
                    var importedDir = Path.Combine(fyDir.FullName, "AutoImportInbox", "_Imported");
                    if (Directory.Exists(importedDir))
                    {
                        foreach (var file in new DirectoryInfo(importedDir).EnumerateFiles("*", SearchOption.TopDirectoryOnly))
                        {
                            if (file.LastWriteTimeUtc < loosePhotoCutoff)
                                try { file.Delete(); } catch { }
                        }
                    }
                }
            }
        }
        catch { }
    }

    private static void PrunePreparedCaches()
    {
        var cacheRoot = Path.Combine(ApplicationDataPaths.RootFolder, "Cache");
        var current = Path.Combine(cacheRoot, "WorkspaceStateV7");
        var frozen = Path.Combine(cacheRoot, "WorkspaceStateV7-Frozen");
        if (!Directory.Exists(cacheRoot)) return;

        foreach (var legacyRoot in new[]
                 {
                     Path.Combine(cacheRoot, "WorkspaceStateV6"),
                     Path.Combine(cacheRoot, "WorkspaceStateV6-Frozen"),
                     Path.Combine(cacheRoot, "WorkspaceStateV5"),
                     Path.Combine(cacheRoot, "WorkspaceStateV5-Frozen")
                 })
        {
            if (!Directory.Exists(legacyRoot)) continue;
            foreach (var file in EnumerateFilesSafe(legacyRoot).Where(file => file.Name.EndsWith(".json.gz", StringComparison.OrdinalIgnoreCase)))
            {
                var currentPath = Path.Combine(current, file.Name);
                var frozenPath = Path.Combine(frozen, file.Name);
                if (File.Exists(currentPath) || File.Exists(frozenPath))
                {
                    try { file.Delete(); } catch { }
                }
            }
            RemoveEmptyDirectories(legacyRoot);
        }

        if (!Directory.Exists(current)) return;

        // R43: the current V7 snapshot is the first restore authority. A same-name frozen
        // V7 file is therefore a reproducible duplicate; retain frozen only when current
        // is missing so inactive-client recovery remains available.
        if (Directory.Exists(frozen))
        {
            foreach (var frozenFile in EnumerateFilesSafe(frozen).Where(file => file.Name.EndsWith(".json.gz", StringComparison.OrdinalIgnoreCase)))
            {
                if (File.Exists(Path.Combine(current, frozenFile.Name)))
                {
                    try { frozenFile.Delete(); } catch { }
                }
            }
            RemoveEmptyDirectories(frozen);
        }

        var files = EnumerateFilesSafe(current).ToList();
        long total = files.Sum(SafeLength);
        const long soft = 256L * 1024 * 1024;
        const long target = 192L * 1024 * 1024;
        if (total <= soft) return;
        foreach (var file in files.Where(file => file.Name.EndsWith(".previous", StringComparison.OrdinalIgnoreCase)).OrderBy(file => file.LastWriteTimeUtc))
        {
            if (total <= target) break;
            var length = SafeLength(file);
            try { file.Delete(); total = Math.Max(0, total - length); } catch { }
        }
        // If active .json.gz snapshots still exceed soft cap, evict oldest cold snapshots via LRU.
        if (total > soft)
        {
            foreach (var file in files.Where(file => file.Name.EndsWith(".json.gz", StringComparison.OrdinalIgnoreCase)).OrderBy(file => file.LastWriteTimeUtc))
            {
                if (total <= target) break;
                var length = SafeLength(file);
                try { file.Delete(); total = Math.Max(0, total - length); } catch { }
            }
        }
    }

    private static void PruneDiagnostics()
    {
        var root = Path.Combine(ApplicationDataPaths.RootFolder, "Diagnostics");
        if (!Directory.Exists(root)) return;
        var cutoff = DateTime.UtcNow - TimeSpan.FromDays(90);
        foreach (var file in EnumerateFilesSafe(root))
        {
            try { if (file.LastWriteTimeUtc < cutoff) file.Delete(); } catch { }
        }
        var remaining = EnumerateFilesSafe(root).OrderBy(file => file.LastWriteTimeUtc).ToList();
        long total = remaining.Sum(SafeLength);
        const long soft = 80L * 1024 * 1024;
        const long target = 50L * 1024 * 1024;
        if (total > soft)
        {
            foreach (var file in remaining)
            {
                if (total <= target) break;
                var length = SafeLength(file);
                try { file.Delete(); total = Math.Max(0, total - length); } catch { }
            }
        }
        RemoveEmptyDirectories(root);
    }

    private static void PruneLogs()
    {
        var root = Path.Combine(ApplicationDataPaths.RootFolder, "Logs");
        if (!Directory.Exists(root)) return;

        var fatalLogPath = Path.Combine(root, "fatal-error.log");
        try
        {
            if (File.Exists(fatalLogPath) && new FileInfo(fatalLogPath).Length > FatalErrorRotateBytes)
            {
                var archive = Path.Combine(root, $"fatal-error-{DateTime.Now:yyyyMMdd-HHmmss}.log");
                if (!File.Exists(archive)) File.Move(fatalLogPath, archive);
            }
        }
        catch { }

        // Size-rotate all active operational logs (>5 MB) so ActiveLogNames never grow unboundedly.
        foreach (var activeName in ActiveLogNames)
        {
            if (activeName.Equals("fatal-error.log", StringComparison.OrdinalIgnoreCase) ||
                activeName.Equals("performance-trace.csv", StringComparison.OrdinalIgnoreCase))
                continue;
            var activePath = Path.Combine(root, activeName);
            try
            {
                if (File.Exists(activePath) && new FileInfo(activePath).Length > ActiveLogRotateBytes)
                {
                    var stem = Path.GetFileNameWithoutExtension(activeName);
                    var ext = Path.GetExtension(activeName);
                    var archive = Path.Combine(root, $"{stem}-{DateTime.Now:yyyyMMdd-HHmmss}{ext}");
                    if (!File.Exists(archive)) File.Move(activePath, archive);
                }
            }
            catch { }
        }

        var cutoff = DateTime.UtcNow - LogRetention;
        foreach (var file in EnumerateFilesSafe(root))
        {
            try
            {
                if (!ActiveLogNames.Contains(file.Name) && file.LastWriteTimeUtc < cutoff) file.Delete();
            }
            catch { }
        }

        var remaining = EnumerateFilesSafe(root)
            .OrderBy(item => ActiveLogNames.Contains(item.Name) ? 1 : 0)
            .ThenBy(item => item.LastWriteTimeUtc)
            .ToList();
        var total = remaining.Sum(item => SafeLength(item));
        if (total <= LogSoftLimitBytes) return;

        foreach (var file in remaining)
        {
            if (total <= LogTargetBytes) break;
            if (ActiveLogNames.Contains(file.Name)) continue;
            var length = SafeLength(file);
            try
            {
                file.Delete();
                total = Math.Max(0, total - length);
            }
            catch { }
        }

        RemoveEmptyDirectories(root);
    }

    private static void PruneAahTemp()
    {
        var temp = Path.GetTempPath();
        var cutoff = DateTime.UtcNow - TempRetention;

        // AAH's structured temp roots. Only stale children are removed so an update/import
        // running in another process is not disturbed.
        foreach (var root in new[]
                 {
                     Path.Combine(temp, "AccountingAutomationHub"),
                     Path.Combine(temp, "AccountingAutomationHub-LanUpdate")
                 })
        {
            if (!Directory.Exists(root)) continue;
            PruneStaleTree(root, cutoff);
        }

        // Remove stale AAH GitHub release extraction & InvoiceVision scratch directories in %TEMP%
        foreach (var dirPattern in new[] { "AAH-GitHub-Release-*", "iv_work_*", "aah_ivc2_*" })
        {
            IEnumerable<string> dirMatches;
            try { dirMatches = Directory.EnumerateDirectories(temp, dirPattern, SearchOption.TopDirectoryOnly).ToArray(); }
            catch { continue; }
            foreach (var dir in dirMatches)
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(dir) < cutoff)
                        TryDeleteDirectory(dir);
                }
                catch { }
            }
        }

        foreach (var pattern in new[]
                 {
                     "AAH_Bank_Recovery_*",
                     "AAH_Bank_*.xlsx",
                     "AAH_BankOCR_PROD_*",
                     "AAH_MT940_*",
                     "AAH_AutoClassify_*",
                     "AAH_PreExisting_*",
                     "AAH-LAN-RO-*.db",
                     "AAH-LAN-IDENTITY-*.db",
                     "AAH-LAN-BOOTSTRAP-*.db",
                     "AAH-LAN-Cleanup-*.cmd",
                     "AccountingAutomationHub_v4_0_0_*.log"
                 })
        {
            IEnumerable<string> matches;
            try { matches = Directory.EnumerateFiles(temp, pattern, SearchOption.TopDirectoryOnly).ToArray(); }
            catch { continue; }

            foreach (var path in matches)
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(path) < cutoff) File.Delete(path);
                }
                catch { }
            }
        }
    }

    private static void PruneStaleTree(string root, DateTime cutoff)
    {
        foreach (var file in EnumerateFilesSafe(root))
        {
            try
            {
                if (file.LastWriteTimeUtc < cutoff) file.Delete();
            }
            catch { }
        }
        RemoveEmptyDirectories(root);
    }

    private static IEnumerable<FileInfo> EnumerateFilesSafe(string root)
    {
        try
        {
            return new DirectoryInfo(root)
                .EnumerateFiles("*", SearchOption.AllDirectories)
                .Where(file => !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                .ToArray();
        }
        catch
        {
            return Array.Empty<FileInfo>();
        }
    }

    private static long SafeLength(FileInfo file)
    {
        try { return file.Length; }
        catch { return 0; }
    }

    private static void RemoveEmptyDirectories(string root)
    {
        if (!Directory.Exists(root)) return;
        string[] directories;
        try
        {
            directories = Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                .OrderByDescending(path => path.Length)
                .ToArray();
        }
        catch { return; }

        foreach (var directory in directories)
        {
            try { Directory.Delete(directory, recursive: false); } catch { }
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { Directory.Delete(path, recursive: true); } catch { }
    }
}
