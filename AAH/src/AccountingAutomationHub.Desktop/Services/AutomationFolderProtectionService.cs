using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using AccountingAutomationHub.Domain.Automation;
using AccountingAutomationHub.Domain.Governance;
using AccountingAutomationHub.Infrastructure.Governance;
using AccountingAutomationHub.Infrastructure.Imports;
using AccountingAutomationHub.Infrastructure.Persistence;

namespace AccountingAutomationHub.Desktop.Services;

/// <summary>
/// Protects linked Automation Folders (e.g. XYZ) against external zip/copy exfiltration:
/// 1) Option 1 — Active Exclusive OS Lock: holds a FileShare.None lock on a visible guard file
///    (AAH_AUTOMATION_PROTECTED.lock) inside every active linked Automation Folder while AAH runs,
///    blocking Windows Explorer "Compress to ZIP" and Copy/Paste on XYZ or its parent folder.
/// 2) Option 2 — Verified Auto-Vault Intake: after a source file finishes importing cleanly,
///    atomically copies + SHA-256 verifies it into AAH's internal Protected Document Vault,
///    registers it in DocumentVault, rebases any Sales/Purchase source-cache path, and removes
///    the original from XYZ so no imported client files remain to zip or copy (even with 7-Zip/WinRAR
///    or when AAH is closed).
/// 3) Option 3 (Opt-in) — NTFS Write-Only Drop-Box ACL: removes Read/List permissions for
///    non-admin staff accounts (BUILTIN\Users / Authenticated Users / Everyone) on NTFS while
///    preserving FullControl for the current AAH user, Administrators, and SYSTEM.
/// </summary>
internal sealed class AutomationFolderProtectionService : IDisposable
{
    public const string LockFileName = "AAH_AUTOMATION_PROTECTED.lock";
    public const string ProtectedVaultSubfolderName = "ProtectedAutoImport";

    private static readonly string LockFileNotice =
        "Accounting Automation Hub — Protected Automation Folder\r\n" +
        "This Automation Folder is actively locked and protected by Accounting Automation Hub.\r\n" +
        "Zipping or copying this folder to send externally is blocked while AAH is running.\r\n" +
        "Imported client files are safeguarded inside AAH's internal Protected Document Vault.\r\n";

    private static readonly string[] ControlFileNames =
    [
        LockFileName,
        ".aah-folder",
        ".aah-branch",
        PortalCredentialFileService.PromptShortcutName,
        PortalCredentialFileService.FileName,
        "AAH_TALLY_LIVE_CURRENT.xml",
        "AAH_TALLY_LIVE_CURRENT_STATUS.txt"
    ];

    private readonly ConcurrentDictionary<string, FolderLockLease> _locks = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _disposed;

    public int LockedFolderCount => _locks.Count;

    public static bool IsProtectionGuardFile(string? path) =>
        !string.IsNullOrWhiteSpace(path) &&
        Path.GetFileName(path).Equals(LockFileName, StringComparison.OrdinalIgnoreCase);

    public static bool IsProtectedControlPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        var fileName = Path.GetFileName(path);
        foreach (var control in ControlFileNames)
        {
            if (fileName.Equals(control, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        var reportSeg = Path.DirectorySeparatorChar + "AAH_TALLY_REPORTS" + Path.DirectorySeparatorChar;
        var altReportSeg = Path.AltDirectorySeparatorChar + "AAH_TALLY_REPORTS" + Path.AltDirectorySeparatorChar;
        return path.Contains(reportSeg, StringComparison.OrdinalIgnoreCase) ||
               path.Contains(altReportSeg, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsPathInsideFolder(string? filePath, string? folderPath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(folderPath))
            return false;
        try
        {
            var fullFile = Path.GetFullPath(filePath);
            var fullFolder = Path.GetFullPath(folderPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return fullFile.StartsWith(fullFolder, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsVaultEligibleFile(
        AutomationFolderRegistration? folder,
        string? filePath,
        string? fileType)
    {
        if (folder is null || string.IsNullOrWhiteSpace(folder.FolderPath)) return false;
        if (folder.FolderId.StartsWith("SYSTEM-DUMP-", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.IsNullOrWhiteSpace(filePath)) return false;
        if (!IsPathInsideFolder(filePath, folder.FolderPath)) return false;
        if (IsProtectedControlPath(filePath)) return false;

        var fileName = Path.GetFileName(filePath);
        if (string.IsNullOrWhiteSpace(fileName) || fileName.StartsWith("~$", StringComparison.OrdinalIgnoreCase))
            return false;
        if (ClientDiagnosticExportService.IsHubGeneratedExportPath(filePath))
            return false;
        if (!string.IsNullOrWhiteSpace(fileType) &&
            fileType.Equals("Bank Suspense Mapping", StringComparison.OrdinalIgnoreCase))
            return false;

        return true;
    }

    public static string GetProtectedVaultDirectory(long clientId, string financialYear)
    {
        var safeFy = new string((financialYear ?? string.Empty).Where(char.IsLetterOrDigit).ToArray());
        if (safeFy.Length == 0) safeFy = "FY";
        return Path.Combine(
            ApplicationDataPaths.DocumentVaultFolder,
            clientId.ToString(CultureInfo.InvariantCulture),
            safeFy,
            ProtectedVaultSubfolderName);
    }

    public bool IsFolderLocked(string folderId) =>
        !string.IsNullOrWhiteSpace(folderId) && _locks.ContainsKey(folderId);

    public bool EnsureFolderLock(AutomationFolderRegistration? folder)
    {
        if (_disposed || folder is null || folder.IsPaused) return false;
        if (folder.FolderId.StartsWith("SYSTEM-DUMP-", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.IsNullOrWhiteSpace(folder.FolderPath) || !Directory.Exists(folder.FolderPath)) return false;

        string lockPath;
        try
        {
            lockPath = Path.Combine(Path.GetFullPath(folder.FolderPath), LockFileName);
        }
        catch
        {
            return false;
        }

        if (_locks.TryGetValue(folder.FolderId, out var existing))
        {
            if (existing.LockPath.Equals(lockPath, StringComparison.OrdinalIgnoreCase) && !existing.IsDisposed)
                return true;
            ReleaseFolderLock(folder.FolderId, deleteGuardFile: false);
        }

        try
        {
            // Clear ReadOnly if left over from an external attribute change so exclusive open succeeds.
            if (File.Exists(lockPath))
            {
                try
                {
                    var attrs = File.GetAttributes(lockPath);
                    if ((attrs & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System)) != 0)
                        File.SetAttributes(lockPath, FileAttributes.Normal);
                }
                catch { }
            }

            // Visible (non-hidden) file opened with FileShare.None:
            // Windows Explorer "Compress to ZIP" and Copy/Paste fail immediately with a sharing violation.
            var stream = new FileStream(
                lockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.None);
            try
            {
                var bytes = Encoding.UTF8.GetBytes(LockFileNotice);
                stream.SetLength(0);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: false);
            }
            catch
            {
                stream.Dispose();
                throw;
            }

            var lease = new FolderLockLease(lockPath, stream);
            if (!_locks.TryAdd(folder.FolderId, lease))
            {
                lease.Dispose();
                return _locks.ContainsKey(folder.FolderId);
            }

            AutomationDiagnosticLog.Write(
                "FOLDER-LOCK",
                $"Exclusive anti-zip/copy lock active on Automation Folder ({LockFileName}).",
                folder.FolderPath);
            return true;
        }
        catch (Exception ex)
        {
            AutomationDiagnosticLog.Write(
                "FOLDER-LOCK-SKIP",
                $"Could not acquire exclusive folder lock (folder may be read-only or unavailable): {ex.Message}",
                folder.FolderPath);
            return false;
        }
    }

    public void ReleaseFolderLock(string folderId, bool deleteGuardFile = false)
    {
        if (string.IsNullOrWhiteSpace(folderId)) return;
        if (!_locks.TryRemove(folderId, out var lease)) return;
        lease.Dispose();
        if (deleteGuardFile)
            TryDeleteQuietly(lease.LockPath);
    }

    public void ReleaseAllLocks(bool deleteGuardFiles = false)
    {
        foreach (var key in _locks.Keys.ToArray())
            ReleaseFolderLock(key, deleteGuardFiles);
    }

    /// <summary>
    /// Atomically copies an imported source file into AAH's internal Protected Document Vault,
    /// verifies exact byte length + SHA-256 hash, registers it in DocumentVault, rebases any
    /// Sales/Purchase source-cache path, and ONLY THEN deletes the source file from XYZ.
    /// </summary>
    public static bool TryMoveImportedFileToProtectedVault(
        AutomationFolderRegistration folder,
        string sourcePath,
        string? knownSha256,
        string fileType,
        SqliteGovernanceRepository? governanceRepository,
        out string vaultPath,
        out string detail)
    {
        vaultPath = string.Empty;
        detail = string.Empty;

        if (!IsVaultEligibleFile(folder, sourcePath, fileType))
            return false;

        string fullSource;
        try { fullSource = Path.GetFullPath(sourcePath); }
        catch { return false; }

        if (!File.Exists(fullSource))
            return false;

        string stagingPath = string.Empty;
        try
        {
            var sourceInfo = new FileInfo(fullSource);
            var sourceLength = sourceInfo.Length;
            var sourceHash = ComputeSha256Hex(fullSource);
            if (string.IsNullOrWhiteSpace(sourceHash))
                return false;

            var vaultDir = GetProtectedVaultDirectory(folder.ClientId, folder.FinancialYear);
            Directory.CreateDirectory(vaultDir);

            var fileName = Path.GetFileName(fullSource);
            var shortHash = sourceHash.Length >= 8 ? sourceHash[..8].ToLowerInvariant() : Guid.NewGuid().ToString("N")[..8];
            var candidatePath = Path.Combine(vaultDir, $"{shortHash}_{fileName}");

            // If an identical hash copy already exists in Vault with matching bytes, reuse it safely.
            var reuseExisting = false;
            if (File.Exists(candidatePath))
            {
                try
                {
                    var existingInfo = new FileInfo(candidatePath);
                    if (existingInfo.Length == sourceLength &&
                        ComputeSha256Hex(candidatePath).Equals(sourceHash, StringComparison.OrdinalIgnoreCase))
                    {
                        reuseExisting = true;
                        vaultPath = candidatePath;
                    }
                }
                catch { }
            }

            if (!reuseExisting)
            {
                if (File.Exists(candidatePath))
                {
                    var stem = Path.GetFileNameWithoutExtension(fileName);
                    var ext = Path.GetExtension(fileName);
                    candidatePath = Path.Combine(vaultDir, $"{DateTime.UtcNow:yyyyMMdd_HHmmss}_{shortHash}_{stem}{ext}");
                }

                stagingPath = candidatePath + $".{Guid.NewGuid():N}.aahstaging";
                File.Copy(fullSource, stagingPath, overwrite: true);

                var stagedInfo = new FileInfo(stagingPath);
                if (!stagedInfo.Exists || stagedInfo.Length != sourceLength)
                {
                    TryDeleteQuietly(stagingPath);
                    detail = "Vault staging size mismatch; original kept in Automation Folder.";
                    return false;
                }

                var stagedHash = ComputeSha256Hex(stagingPath);
                if (!stagedHash.Equals(sourceHash, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteQuietly(stagingPath);
                    detail = "Vault staging SHA-256 verification failed; original kept in Automation Folder.";
                    return false;
                }

                File.Move(stagingPath, candidatePath, overwrite: true);
                stagingPath = string.Empty;
                vaultPath = candidatePath;
            }

            try
            {
                governanceRepository?.AddDocument(new DocumentVaultRecord
                {
                    ClientId = folder.ClientId,
                    FinancialYear = folder.FinancialYear,
                    RunId = "AUTO-VAULT",
                    JobId = string.Empty,
                    Module = string.IsNullOrWhiteSpace(fileType) ? "Auto Import" : fileType.Trim(),
                    FileName = fileName,
                    OriginalPath = fullSource,
                    VaultPath = vaultPath,
                    FileHash = sourceHash,
                    FileSize = sourceLength,
                    MimeHint = Path.GetExtension(fileName),
                    AddedUtc = DateTime.UtcNow
                });
            }
            catch (Exception docEx)
            {
                AutomationDiagnosticLog.Write("VAULT-RECORD", $"DocumentVault DB record deferred: {docEx.Message}", vaultPath);
            }

            try
            {
                SalesPurchaseSourceCache.RebaseFilePath(fullSource, vaultPath);
            }
            catch { }

            if (!TryDeleteFileWithRetry(fullSource, attempts: 3, delayMs: 120))
            {
                detail = $"Copied to AAH Protected Vault ({vaultPath}), but source file is currently open/locked in another app.";
                AutomationDiagnosticLog.Write("VAULT-MOVE-DEFER", detail, fullSource);
                return false;
            }

            // Also sweep any companion PDF confirmation helper files created next to an imported PDF.
            foreach (var companion in GetCompanionPdfArtifactPaths(fullSource))
            {
                try
                {
                    var compName = Path.GetFileName(companion);
                    var compDest = Path.Combine(vaultDir, $"{shortHash}_{compName}");
                    if (!File.Exists(compDest))
                        File.Copy(companion, compDest, overwrite: true);
                    TryDeleteFileWithRetry(companion, attempts: 2, delayMs: 80);
                }
                catch { }
            }

            detail = $"Moved imported file to AAH Protected Vault ({Path.GetFileName(vaultPath)}).";
            AutomationDiagnosticLog.Write("VAULT-MOVE", $"Original removed from Automation Folder after SHA-256 verified Vault copy -> {vaultPath}", fullSource);
            return true;
        }
        catch (Exception ex)
        {
            if (stagingPath.Length > 0) TryDeleteQuietly(stagingPath);
            detail = $"Could not move file to Protected Vault (original preserved): {ex.Message}";
            AutomationDiagnosticLog.Write("VAULT-MOVE-ERROR", detail, fullSource);
            return false;
        }
    }

    public static IReadOnlyList<string> GetCompanionPdfArtifactPaths(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) ||
            !Path.GetExtension(sourcePath).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            return Array.Empty<string>();

        var dir = Path.GetDirectoryName(sourcePath);
        var stem = Path.GetFileNameWithoutExtension(sourcePath);
        if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(stem) || !Directory.Exists(dir))
            return Array.Empty<string>();

        var suffixes = new[] { "__CONFIRMED_LINED.pdf", "_CONFIRMED_LINED.pdf", "__CONFIRMED_LINE.pdf", "_CONFIRMED_LINE.pdf", "__CONFIRMED.pdf", "_CONFIRMED.pdf" };
        var matches = new List<string>();
        foreach (var suffix in suffixes)
        {
            var candidate = Path.Combine(dir, stem + suffix);
            if (File.Exists(candidate))
                matches.Add(candidate);
        }
        return matches;
    }

    /// <summary>
    /// Option 3 (Opt-in): Applies a safe NTFS Write-Only Drop-Box ACL on an NTFS Automation Folder.
    /// Removes Read/List access for non-admin staff (BUILTIN\Users, Authenticated Users, Everyone)
    /// WITHOUT using Deny ACEs (preventing accidental self-lockout when the current user is in
    /// BUILTIN\Users or Authenticated Users), while explicitly preserving FullControl for the
    /// current AAH user, Administrators, and SYSTEM.
    /// </summary>
    public static (bool Success, string Message) ApplyNonAdminDropBoxAcl(string folderPath)
    {
        if (!OperatingSystem.IsWindows())
            return (false, "NTFS Drop-Box permissions are supported only on Windows.");
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            return (false, "Automation Folder does not exist.");

        try
        {
            var fullPath = Path.GetFullPath(folderPath);
            var root = Path.GetPathRoot(fullPath);
            if (!string.IsNullOrWhiteSpace(root))
            {
                var drive = new DriveInfo(root);
                if (!drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
                    return (false, $"Drive {root} uses {drive.DriveFormat}; NTFS is required for Drop-Box permissions.");
            }

            var currentUser = WindowsIdentity.GetCurrent().User
                ?? throw new InvalidOperationException("Current Windows user SID could not be resolved.");
            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var adminsSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var usersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            var authUsersSid = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
            var everyoneSid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);

            var dirInfo = new DirectoryInfo(fullPath);
            var security = dirInfo.GetAccessControl();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);

            // Ensure current AAH user, SYSTEM, and Administrators always retain FullControl.
            const InheritanceFlags inheritAll = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            security.AddAccessRule(new FileSystemAccessRule(currentUser, FileSystemRights.FullControl, inheritAll, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(systemSid, FileSystemRights.FullControl, inheritAll, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(adminsSid, FileSystemRights.FullControl, inheritAll, PropagationFlags.None, AccessControlType.Allow));

            // Remove broad Allow rules so non-admin staff accounts cannot list, read, copy, or zip files out.
            security.PurgeAccessRules(usersSid);
            security.PurgeAccessRules(authUsersSid);
            security.PurgeAccessRules(everyoneSid);

            // Grant write-only blind drop permission to BUILTIN\Users (paste files in, cannot read/copy/zip out).
            var dropRights = FileSystemRights.CreateFiles | FileSystemRights.AppendData | FileSystemRights.Traverse | FileSystemRights.Synchronize;
            security.AddAccessRule(new FileSystemAccessRule(usersSid, dropRights, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));

            dirInfo.SetAccessControl(security);
            AutomationDiagnosticLog.Write("FOLDER-ACL-APPLY", "Applied NTFS Write-Only Drop-Box ACL (non-admin staff cannot read/copy/zip).", fullPath);
            return (true, $"NTFS Drop-Box permissions applied to {fullPath}. Non-admin staff can drop files in but cannot read, copy, or zip them out.");
        }
        catch (Exception ex)
        {
            return (false, $"Could not apply NTFS Drop-Box permissions to {folderPath}: {ex.Message}");
        }
    }

    public static (bool Success, string Message) RestoreStandardNtfsAcl(string folderPath)
    {
        if (!OperatingSystem.IsWindows())
            return (false, "NTFS permissions are supported only on Windows.");
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            return (false, "Automation Folder does not exist.");

        try
        {
            var fullPath = Path.GetFullPath(folderPath);
            var dirInfo = new DirectoryInfo(fullPath);
            var security = dirInfo.GetAccessControl();
            security.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
            var rules = security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier));
            foreach (FileSystemAccessRule rule in rules)
                security.RemoveAccessRuleSpecific(rule);
            dirInfo.SetAccessControl(security);
            AutomationDiagnosticLog.Write("FOLDER-ACL-RESTORE", "Restored inherited standard NTFS permissions on Automation Folder.", fullPath);
            return (true, $"Restored standard inherited NTFS permissions on {fullPath}.");
        }
        catch (Exception ex)
        {
            return (false, $"Could not restore NTFS permissions on {folderPath}: {ex.Message}");
        }
    }

    private static string ComputeSha256Hex(string filePath)
    {
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var hash = SHA256.HashData(stream);
            return Convert.ToHexString(hash);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool TryDeleteFileWithRetry(string path, int attempts, int delayMs)
    {
        for (var i = 0; i < attempts; i++)
        {
            try
            {
                if (!File.Exists(path)) return true;
                var attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
                File.Delete(path);
                return !File.Exists(path);
            }
            catch
            {
                if (i + 1 < attempts)
                    Thread.Sleep(delayMs);
            }
        }
        return !File.Exists(path);
    }

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
            File.Delete(path);
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseAllLocks(deleteGuardFiles: false);
    }

    private sealed class FolderLockLease : IDisposable
    {
        private readonly FileStream _stream;
        private int _disposed;

        public FolderLockLease(string lockPath, FileStream stream)
        {
            LockPath = lockPath;
            _stream = stream;
        }

        public string LockPath { get; }
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { _stream.Dispose(); } catch { }
        }
    }
}
