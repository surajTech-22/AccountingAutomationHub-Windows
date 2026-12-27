using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AccountingAutomationHub.Desktop.Services;

/// <summary>
/// Event-driven GitHub auto-updater for InvoiceVision-Child (including Suraj's local RTX GPU worker).
/// Runs safely alongside AAH without interrupting active OCR: checks once at startup and listens on
/// the lightweight release SSE stream, verifying SHA-256 + protocol manifest while preserving Runtime\.
/// </summary>
internal static class InvoiceVisionAutoUpdateService
{
    internal const string ReleaseApi =
        "https://api.github.com/repos/surajTech-22/InvoiceVision-Child/releases/latest";
    internal const string ProtocolAssetName = "InvoiceVisionChild_AutoUpdate.json";
    internal const string Protocol = "AAH-INVOICEVISION-AUTOUPDATE-v1";
    internal const string ReleaseSignalReplayUrl =
        "https://ntfy.sh/aah-surajtech22-invoicevision-release-signal-v1/sse?since=latest";
    internal const string DefaultInstallRoot = @"C:\AccountingAutomationHub\InvoiceVisionChild";
    internal const string LocalGpuHealthUrl = "http://127.0.0.1:8081/health";

    private static readonly TimeSpan ReleaseStreamIdleTimeout = TimeSpan.FromMinutes(3);
    internal static readonly TimeSpan PeriodicGitHubCheckInterval = TimeSpan.FromMinutes(15);
    private static readonly HttpClient Client = CreateClient();
    private static readonly HttpClient LocalHealthClient = new() { Timeout = TimeSpan.FromMilliseconds(1500) };
    private static readonly SemaphoreSlim CheckGate = new(1, 1);
    private static readonly object EtagSync = new();
    private static string? _lastUpToDateEtag;
    private static string? _lastUpToDateTag;
    private static volatile bool _gpuHostPreferenceEnabled;
    private static int _started;

    internal static void Start(string? installRoot = null, bool gpuHostPreferenceEnabled = false)
    {
        if (gpuHostPreferenceEnabled)
            _gpuHostPreferenceEnabled = true;
        var root = string.IsNullOrWhiteSpace(installRoot) ? DefaultInstallRoot : installRoot.Trim();
        var hasApp = File.Exists(Path.Combine(root, "InvoiceVisionChild.exe"));
        var hasWorker = File.Exists(Path.Combine(root, "gpu_worker", "gpu_worker_server.py"));
        if (!hasApp && !hasWorker)
            return;
        if (Interlocked.Exchange(ref _started, 1) != 0)
            return;
        _ = Task.Run(() => CheckLoopAsync(root));
        _ = Task.Run(() => PeriodicGitHubFallbackLoopAsync(root));
    }

    /// <summary>
    /// v4.0.0.763: Ensures the local InvoiceVision unified GPU worker (port 8081) is running on machines
    /// configured as a GPU host (startup shortcut present OR AAH GPU Share Host enabled in preferences).
    /// Recovers automatically if a previous LAN AAH update terminated the old child-tree worker.
    /// </summary>
    internal static async Task<bool> EnsureLocalGpuWorkerRunningIfConfiguredAsync(
        string? installRoot = null,
        bool gpuHostPreferenceEnabled = false)
    {
        try
        {
            if (gpuHostPreferenceEnabled)
                _gpuHostPreferenceEnabled = true;
            var root = string.IsNullOrWhiteSpace(installRoot) ? DefaultInstallRoot : installRoot.Trim();
            var workerPy = Path.Combine(root, "gpu_worker", "gpu_worker_server.py");
            var pythonW = Path.Combine(root, "Runtime", "venv", "Scripts", "pythonw.exe");
            if (!File.Exists(workerPy) || !File.Exists(pythonW))
                return false;

            var startupShortcut = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Startup),
                "InvoiceVision GPU Service.lnk");
            var configured = _gpuHostPreferenceEnabled || gpuHostPreferenceEnabled || File.Exists(startupShortcut);
            if (!configured)
                return false;

            var probe = await ProbeLocalGpuWorkerAsync().ConfigureAwait(false);
            if (probe.Running)
                return true;

            Log("local InvoiceVision GPU worker (:8081) is not running on configured GPU host; starting detached worker...");
            StartLocalGpuWorker(pythonW, workerPy);

            for (var i = 0; i < 8; i++)
            {
                await Task.Delay(500).ConfigureAwait(false);
                var recheck = await ProbeLocalGpuWorkerAsync().ConfigureAwait(false);
                if (recheck.Running)
                {
                    Log($"PASS: local InvoiceVision GPU worker (:8081) ready (version={recheck.WorkerVersion})");
                    return true;
                }
            }
            return false;
        }
        catch (Exception ex)
        {
            Log("EnsureLocalGpuWorkerRunningIfConfiguredAsync failed: " + ex.Message);
            return false;
        }
    }

    internal static bool ShouldSendConditionalEtag(
        string? cachedEtag,
        string? cachedTag,
        string installedVersion,
        bool workerRunning,
        string workerVersion)
    {
        if (string.IsNullOrWhiteSpace(cachedEtag) || string.IsNullOrWhiteSpace(cachedTag))
            return false;
        if (IsNewer(cachedTag, installedVersion))
            return false;
        if (workerRunning && (string.IsNullOrWhiteSpace(workerVersion) || IsNewer(cachedTag, workerVersion)))
            return false;
        return true;
    }

    internal static Version? ParseNormalizedVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var clean = raw.Trim();
        var plusIdx = clean.IndexOf('+');
        if (plusIdx > 0) clean = clean[..plusIdx];
        if (!Regex.IsMatch(clean, @"^v?[0-9]+\.[0-9]+\.[0-9]+(?:\.[0-9]+)?$", RegexOptions.CultureInvariant))
            return null;
        if (!Version.TryParse(clean.TrimStart('v', 'V'), out var v))
            return null;
        return new Version(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));
    }

    internal static bool IsNewer(string? remoteTagOrVersion, string? installedVersion)
    {
        var remote = ParseNormalizedVersion(remoteTagOrVersion);
        if (remote is null) return false;
        var installed = ParseNormalizedVersion(installedVersion);
        return installed is null || remote > installed;
    }

    internal static bool IsTrustedAssetUrl(string? value, string tag, string assetName)
    {
        if (string.IsNullOrWhiteSpace(value) || string.IsNullOrWhiteSpace(tag) || string.IsNullOrWhiteSpace(assetName))
            return false;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return false;
        return uri.AbsolutePath.Equals(
            "/surajTech-22/InvoiceVision-Child/releases/download/" +
            Uri.EscapeDataString(tag) + "/" + Uri.EscapeDataString(assetName),
            StringComparison.Ordinal);
    }

    internal static bool IsProtocolAccepted(string json, string tag, out string assetName, out string expectedSha256)
    {
        assetName = string.Empty;
        expectedSha256 = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("protocol", out var p) || p.GetString() != Protocol) return false;
            if (!root.TryGetProperty("repository", out var repo) || repo.GetString() != "surajTech-22/InvoiceVision-Child") return false;
            if (!root.TryGetProperty("verification", out var verif) || verif.GetString() != "github-release-sha256-v1") return false;
            if (!root.TryGetProperty("release", out var rel) || rel.GetString() != tag) return false;
            if (!root.TryGetProperty("automatic_install_allowed", out var allowed) || allowed.ValueKind != JsonValueKind.True) return false;

            var a = root.TryGetProperty("asset", out var aEl) ? (aEl.GetString() ?? string.Empty).Trim() : string.Empty;
            var sha = root.TryGetProperty("sha256", out var hEl) ? (hEl.GetString() ?? string.Empty).Trim() : string.Empty;
            if (string.IsNullOrWhiteSpace(a) || !Regex.IsMatch(sha, @"\A[a-fA-F0-9]{64}\z", RegexOptions.CultureInvariant))
                return false;

            assetName = a;
            expectedSha256 = sha.ToLowerInvariant();
            return true;
        }
        catch (JsonException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AAH-InvoiceVision-AutoUpdate/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private static async Task PeriodicGitHubFallbackLoopAsync(string installRoot)
    {
        while (true)
        {
            await Task.Delay(PeriodicGitHubCheckInterval).ConfigureAwait(false);
            try { await EnsureLocalGpuWorkerRunningIfConfiguredAsync(installRoot).ConfigureAwait(false); }
            catch (Exception ex) { Log("periodic GPU worker health check failed: " + ex.Message); }
            try { await CheckOnceAsync(installRoot).ConfigureAwait(false); }
            catch (Exception ex) { Log("periodic GitHub fallback check failed: " + ex.Message); }
        }
    }

    private static async Task CheckLoopAsync(string installRoot)
    {
        try { await EnsureLocalGpuWorkerRunningIfConfiguredAsync(installRoot).ConfigureAwait(false); }
        catch (Exception ex) { Log("startup GPU worker check failed: " + ex.Message); }
        try { await CheckOnceAsync(installRoot).ConfigureAwait(false); }
        catch (Exception ex) { Log("startup check failed: " + ex.Message); }

        var consecutiveFailures = 0;
        while (true)
        {
            var connected = false;
            TimeSpan? retryAfter = null;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, ReleaseSignalReplayUrl);
                using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                if ((int)response.StatusCode == 429)
                {
                    retryAfter = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(2);
                    throw new HttpRequestException("ntfy.sh returned HTTP 429 Too Many Requests.");
                }
                response.EnsureSuccessStatusCode();
                connected = true;
                consecutiveFailures = 0;
                Log("release SSE stream connected");
                try { await CheckOnceAsync(installRoot).ConfigureAwait(false); }
                catch (Exception ex) { Log("SSE catch-up check failed: " + ex.Message); }

                await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                while (true)
                {
                    using var idle = new CancellationTokenSource(ReleaseStreamIdleTimeout);
                    string? line;
                    try { line = await reader.ReadLineAsync(idle.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (idle.IsCancellationRequested)
                    {
                        Log("release SSE idle reconnect");
                        break;
                    }
                    if (line is null) break;
                    if (!TryParseReleaseTagFromSse(line, out var hintTag)) continue;
                    Log("release event hint received: " + hintTag);
                    await CheckOnceAsync(installRoot, hintTag).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                if (!connected) Log("release SSE unavailable: " + ex.Message);
            }
            if (!connected) consecutiveFailures = Math.Min(consecutiveFailures + 1, 5);
            var baseSec = connected ? 30 : Math.Min(300, 30 * (1 << Math.Min(consecutiveFailures - 1, 3)));
            var wait = retryAfter.HasValue && retryAfter.Value > TimeSpan.FromSeconds(baseSec)
                ? retryAfter.Value
                : TimeSpan.FromSeconds(baseSec) + TimeSpan.FromMilliseconds(Random.Shared.Next(500, 4000));
            await Task.Delay(wait).ConfigureAwait(false);
        }
    }

    private static bool TryParseReleaseTagFromSse(string line, out string tag)
    {
        tag = string.Empty;
        if (!line.StartsWith("data:", StringComparison.Ordinal)) return false;
        try
        {
            using var notice = JsonDocument.Parse(line[5..].TrimStart());
            var payload = notice.RootElement;
            if (!payload.TryGetProperty("event", out var kind) || kind.GetString() != "message") return false;
            if (!payload.TryGetProperty("message", out var msg)) return false;
            var candidate = (msg.GetString() ?? string.Empty).Trim();
            if (ParseNormalizedVersion(candidate) is null) return false;
            tag = candidate.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? candidate : "v" + candidate;
            return true;
        }
        catch { return false; }
    }

    private static async Task CheckOnceAsync(string installRoot, string? expectedTag = null)
    {
        if (!await CheckGate.WaitAsync(0).ConfigureAwait(false)) return;
        try { await CheckOnceCoreAsync(installRoot, expectedTag).ConfigureAwait(false); }
        finally { CheckGate.Release(); }
    }

    internal sealed record InvoiceVisionStatusSnapshot(
        bool Installed,
        string InstalledVersion,
        bool LocalWorkerRunning,
        string LocalWorkerVersion,
        string LocalGpuName,
        int LocalVramFreeMb,
        int LocalVramTotalMb,
        int BusyRequests);

    internal sealed record InvoiceVisionManualCheckResult(
        bool Success,
        bool Updated,
        string InstalledVersion,
        string LatestVersion,
        string Message);

    internal static async Task<InvoiceVisionStatusSnapshot> GetStatusSnapshotAsync(string? installRoot = null)
    {
        var root = string.IsNullOrWhiteSpace(installRoot) ? DefaultInstallRoot : installRoot.Trim();
        var installed = File.Exists(Path.Combine(root, "InvoiceVisionChild.exe")) ||
                        File.Exists(Path.Combine(root, "gpu_worker", "gpu_worker_server.py"));
        var installedVer = installed ? ReadInstalledVersion(root) : "Not installed";
        var worker = await ProbeLocalGpuWorkerDetailedAsync().ConfigureAwait(false);
        return new InvoiceVisionStatusSnapshot(
            installed,
            installedVer,
            worker.Running,
            worker.WorkerVersion,
            worker.GpuName,
            worker.VramFreeMb,
            worker.VramTotalMb,
            worker.BusyRequests);
    }

    internal static async Task<InvoiceVisionManualCheckResult> CheckNowManualAsync(string? installRoot = null)
    {
        var root = string.IsNullOrWhiteSpace(installRoot) ? DefaultInstallRoot : installRoot.Trim();
        var hasApp = File.Exists(Path.Combine(root, "InvoiceVisionChild.exe"));
        var hasWorker = File.Exists(Path.Combine(root, "gpu_worker", "gpu_worker_server.py"));
        if (!hasApp && !hasWorker)
        {
            return new InvoiceVisionManualCheckResult(
                false, false, "Not installed", "",
                $"InvoiceVision Child is not installed in {root}.");
        }

        // Force fresh GitHub query (bypass conditional ETag cache) so manual Check Now always sees latest releases
        lock (EtagSync)
        {
            _lastUpToDateEtag = null;
            _lastUpToDateTag = null;
        }

        var beforeVer = ReadInstalledVersion(root);
        var beforeWorker = await ProbeLocalGpuWorkerAsync().ConfigureAwait(false);

        if (!await CheckGate.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false))
        {
            return new InvoiceVisionManualCheckResult(
                true, false, beforeVer, beforeVer,
                "An InvoiceVision update check/download is already in progress. Check again in a moment.");
        }
        try
        {
            await CheckOnceCoreAsync(root).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new InvoiceVisionManualCheckResult(
                false, false, beforeVer, "",
                "InvoiceVision update check failed: " + ex.Message);
        }
        finally
        {
            CheckGate.Release();
        }

        await Task.Delay(800).ConfigureAwait(false);
        var afterVer = ReadInstalledVersion(root);
        var afterWorker = await ProbeLocalGpuWorkerAsync().ConfigureAwait(false);
        string latestTag;
        lock (EtagSync) { latestTag = _lastUpToDateTag ?? string.Empty; }
        var latestClean = ParseNormalizedVersion(latestTag)?.ToString() ?? afterVer;

        var appChanged = IsNewer(afterVer, beforeVer);
        var workerChanged = afterWorker.Running && !string.IsNullOrWhiteSpace(afterWorker.WorkerVersion) &&
            (string.IsNullOrWhiteSpace(beforeWorker.WorkerVersion) || IsNewer(afterWorker.WorkerVersion, beforeWorker.WorkerVersion));
        if (appChanged || workerChanged)
        {
            var workerSuffix = afterWorker.Running ? $" · Local GPU Worker v{afterWorker.WorkerVersion} online" : string.Empty;
            return new InvoiceVisionManualCheckResult(
                true, true, afterVer, latestClean,
                $"Updated InvoiceVision Child to v{afterVer}{workerSuffix}.");
        }

        if (IsNewer(latestClean, afterVer) ||
            (afterWorker.Running && IsNewer(latestClean, afterWorker.WorkerVersion)))
        {
            return new InvoiceVisionManualCheckResult(
                true, false, afterVer, latestClean,
                $"Release v{latestClean} detected, but update was deferred because InvoiceVisionChild or GPU OCR is currently busy.");
        }

        var wNote = afterWorker.Running ? $" · Local GPU Worker v{afterWorker.WorkerVersion}" : string.Empty;
        return new InvoiceVisionManualCheckResult(
            true, false, afterVer, latestClean,
            $"InvoiceVision Child is up to date (v{afterVer}{wNote}).");
    }

    private static async Task<(bool Running, string WorkerVersion, string GpuName, int VramFreeMb, int VramTotalMb, int BusyRequests)> ProbeLocalGpuWorkerDetailedAsync()
    {
        try
        {
            using var resp = await LocalHealthClient.GetAsync(LocalGpuHealthUrl).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (false, string.Empty, string.Empty, 0, 0, 0);
            var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            string Str(string p) => root.TryGetProperty(p, out var el) && el.ValueKind == JsonValueKind.String ? (el.GetString() ?? "").Trim() : "";
            int Int(string p) => root.TryGetProperty(p, out var el) && el.TryGetInt32(out var v) ? v : 0;
            return (true, Str("workerVersion"), Str("gpuName"), Int("vramFreeMb"), Int("vramTotalMb"), Int("busyRequests"));
        }
        catch
        {
            return (false, string.Empty, string.Empty, 0, 0, 0);
        }
    }

    private static async Task<(bool Running, string WorkerVersion, int BusyRequests)> ProbeLocalGpuWorkerAsync()
    {
        try
        {
            using var resp = await LocalHealthClient.GetAsync(LocalGpuHealthUrl).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (false, string.Empty, 0);
            var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var wv = root.TryGetProperty("workerVersion", out var wvEl) && wvEl.ValueKind == JsonValueKind.String
                ? (wvEl.GetString() ?? string.Empty).Trim()
                : string.Empty;
            var busy = root.TryGetProperty("busyRequests", out var bEl) && bEl.TryGetInt32(out var bVal) ? bVal : 0;
            return (true, wv, busy);
        }
        catch
        {
            return (false, string.Empty, 0);
        }
    }

    private static string ReadInstalledVersion(string installRoot)
    {
        try
        {
            var versionTxt = Path.Combine(installRoot, "VERSION.txt");
            if (File.Exists(versionTxt))
            {
                var txt = File.ReadAllText(versionTxt, Encoding.UTF8).Trim();
                if (ParseNormalizedVersion(txt) is not null) return txt;
            }
            var exe = Path.Combine(installRoot, "InvoiceVisionChild.exe");
            if (File.Exists(exe))
            {
                var fv = FileVersionInfo.GetVersionInfo(exe).FileVersion;
                if (!string.IsNullOrWhiteSpace(fv)) return fv.Trim();
            }
        }
        catch { }
        return "0.0.0.0";
    }

    private static async Task CheckOnceCoreAsync(string installRoot, string? expectedTag = null)
    {
        var installedVersion = ReadInstalledVersion(installRoot);
        var workerStatus = await ProbeLocalGpuWorkerAsync().ConfigureAwait(false);

        var hintRequiresUpdate = !string.IsNullOrWhiteSpace(expectedTag) &&
            (IsNewer(expectedTag, installedVersion) ||
             (workerStatus.Running && (string.IsNullOrWhiteSpace(workerStatus.WorkerVersion) || IsNewer(expectedTag, workerStatus.WorkerVersion))));

        string? conditionalEtag = null;
        if (!hintRequiresUpdate)
        {
            lock (EtagSync)
            {
                if (ShouldSendConditionalEtag(_lastUpToDateEtag, _lastUpToDateTag, installedVersion, workerStatus.Running, workerStatus.WorkerVersion))
                    conditionalEtag = _lastUpToDateEtag;
            }
        }

        string? raw = null;
        string? responseEtag = null;
        using (var relReq = new HttpRequestMessage(HttpMethod.Get, ReleaseApi))
        {
            if (!string.IsNullOrWhiteSpace(conditionalEtag))
                relReq.Headers.TryAddWithoutValidation("If-None-Match", conditionalEtag);

            using var relResp = await Client.SendAsync(relReq).ConfigureAwait(false);
            if (relResp.StatusCode == HttpStatusCode.NotModified || relResp.StatusCode == HttpStatusCode.NotFound)
            {
                if (!hintRequiresUpdate) return;
            }
            else if (relResp.StatusCode == HttpStatusCode.Forbidden || (int)relResp.StatusCode == 429)
            {
                Log($"GitHub release check deferred (HTTP {(int)relResp.StatusCode})");
                return;
            }
            else
            {
                relResp.EnsureSuccessStatusCode();
                responseEtag = relResp.Headers.ETag?.Tag;
                raw = await relResp.Content.ReadAsStringAsync().ConfigureAwait(false);
            }
        }

        if (hintRequiresUpdate && !string.IsNullOrWhiteSpace(expectedTag))
        {
            var latestTag = string.Empty;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                try
                {
                    using var probe = JsonDocument.Parse(raw);
                    latestTag = probe.RootElement.TryGetProperty("tag_name", out var lt) ? (lt.GetString() ?? string.Empty) : string.Empty;
                }
                catch { }
            }
            if (string.IsNullOrWhiteSpace(latestTag) || IsNewer(expectedTag, latestTag))
            {
                var tagUrl = $"https://api.github.com/repos/surajTech-22/InvoiceVision-Child/releases/tags/{Uri.EscapeDataString(expectedTag)}";
                Log($"GitHub /releases/latest returned '{latestTag}' while SSE announced {expectedTag}; checking pinned tag endpoint.");
                using var tagResp = await Client.GetAsync(tagUrl).ConfigureAwait(false);
                if (tagResp.IsSuccessStatusCode)
                {
                    raw = await tagResp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    responseEtag = null;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(raw)) return;
        using var relDoc = JsonDocument.Parse(raw);
        var rel = relDoc.RootElement;
        if (rel.GetProperty("draft").GetBoolean() || rel.GetProperty("prerelease").GetBoolean()) return;

        var tag = rel.GetProperty("tag_name").GetString() ?? string.Empty;
        if (ParseNormalizedVersion(tag) is null) return;

        var appNeedsUpdate = IsNewer(tag, installedVersion);
        var workerNeedsUpdate = workerStatus.Running &&
            (string.IsNullOrWhiteSpace(workerStatus.WorkerVersion) || IsNewer(tag, workerStatus.WorkerVersion));

        if (!appNeedsUpdate && !workerNeedsUpdate)
        {
            lock (EtagSync)
            {
                _lastUpToDateEtag = responseEtag;
                _lastUpToDateTag = tag;
            }
            return;
        }

        lock (EtagSync)
        {
            _lastUpToDateEtag = null;
            _lastUpToDateTag = null;
        }

        if (!rel.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            return;

        string? FindAsset(string name)
        {
            foreach (var asset in assets.EnumerateArray())
                if (string.Equals(asset.GetProperty("name").GetString(), name, StringComparison.Ordinal))
                    return asset.GetProperty("browser_download_url").GetString();
            return null;
        }

        var protocolUrl = FindAsset(ProtocolAssetName);
        if (!IsTrustedAssetUrl(protocolUrl, tag, ProtocolAssetName))
        {
            Log($"release {tag} missing trusted protocol asset URL");
            return;
        }

        var protocolJson = await Client.GetStringAsync(protocolUrl!).ConfigureAwait(false);
        if (!IsProtocolAccepted(protocolJson, tag, out var assetName, out var expectedSha256))
        {
            Log($"release {tag} failed protocol validation");
            return;
        }

        var zipUrl = FindAsset(assetName);
        if (!IsTrustedAssetUrl(zipUrl, tag, assetName))
        {
            Log($"release {tag} asset URL untrusted: {assetName}");
            return;
        }

        var stateRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "InvoiceVisionChild", "AutoUpdate");
        Directory.CreateDirectory(stateRoot);
        using var stagingLock = TryAcquireFileLock(Path.Combine(stateRoot, ".iv-update.lock"));
        if (stagingLock is null)
        {
            Log($"another process holds InvoiceVision auto-update lock for {tag}");
            return;
        }

        var attemptDir = Path.Combine(stateRoot, $"{tag}-{Guid.NewGuid():N}");
        var zipPath = Path.Combine(attemptDir, assetName);
        var extractDir = Path.Combine(attemptDir, "extracted");
        // v4.0.0.762: Pause new Child dispatches BEFORE downloading the verified release so startup
        // client-resume OCR never races ahead during the 20s download and deadlocks Child updates.
        InvoiceOcrChildBridge.BeginChildUpdatePause();
        try
        {
            Directory.CreateDirectory(attemptDir);
            Log($"downloading {assetName} ({tag}) from verified release...");
            using (var dlDeadline = new CancellationTokenSource(TimeSpan.FromMinutes(10)))
            using (var resp = await Client.GetAsync(zipUrl!, HttpCompletionOption.ResponseHeadersRead, dlDeadline.Token).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                await using var src = await resp.Content.ReadAsStreamAsync(dlDeadline.Token).ConfigureAwait(false);
                await using var dst = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None);
                await src.CopyToAsync(dst, dlDeadline.Token).ConfigureAwait(false);
            }

            string actualSha;
            await using (var shaStream = File.OpenRead(zipPath))
            {
                actualSha = Convert.ToHexString(await SHA256.HashDataAsync(shaStream).ConfigureAwait(false)).ToLowerInvariant();
            }
            if (!actualSha.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                Log($"SHA-256 mismatch for {assetName}: expected {expectedSha256}, got {actualSha}");
                return;
            }

            ExtractSafeSkippingRuntime(zipPath, extractDir);

            // v4.0.0.757/762: Wait up to 5 minutes for in-flight workers to drain while new dispatches remain paused.
            var cleanVer = ParseNormalizedVersion(tag)?.ToString() ?? tag.TrimStart('v', 'V');
            var wasWorkerRunning = false;
            var waitUntil = DateTime.UtcNow.AddMinutes(5);
            while (DateTime.UtcNow < waitUntil)
            {
                var busy = Process.GetProcessesByName("InvoiceVisionChild").Length > 0
                    || InvoiceOcrChildBridge.RemoteGpuExtractionGate.InFlight > 0
                    || InvoiceOcrChildBridge.HasActiveLocalExtraction;
                if (!busy && workerStatus.Running)
                {
                    var probe = await ProbeLocalGpuWorkerAsync().ConfigureAwait(false);
                    if (probe.Running && probe.BusyRequests > 0) busy = true;
                }
                if (!busy) break;
                await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }

            if (Process.GetProcessesByName("InvoiceVisionChild").Length > 0
                || InvoiceOcrChildBridge.RemoteGpuExtractionGate.InFlight > 0
                || InvoiceOcrChildBridge.HasActiveLocalExtraction)
            {
                Log($"deferring InvoiceVision {tag} update because InvoiceVisionChild or background OCR is busy");
                return;
            }
            var finalProbe = await ProbeLocalGpuWorkerAsync().ConfigureAwait(false);
            if (finalProbe.Running && finalProbe.BusyRequests > 0)
            {
                Log($"deferring InvoiceVision {tag} update because GPU worker has {finalProbe.BusyRequests} busy request(s)");
                return;
            }

            wasWorkerRunning = workerStatus.Running || finalProbe.Running;
            if (wasWorkerRunning)
            {
                StopLocalGpuWorker();
                await Task.Delay(1500).ConfigureAwait(false);
            }
            StopLocalWarmDaemons();

            CopyDirectoryOverwrite(extractDir, installRoot);
            TryDeletePycache(Path.Combine(installRoot, "Engine", "__pycache__"));
            TryDeletePycache(Path.Combine(installRoot, "gpu_worker", "__pycache__"));
            File.WriteAllText(Path.Combine(installRoot, "VERSION.txt"), cleanVer + Environment.NewLine, new UTF8Encoding(false));

            var workerPy = Path.Combine(installRoot, "gpu_worker", "gpu_worker_server.py");
            var pythonW = Path.Combine(installRoot, "Runtime", "venv", "Scripts", "pythonw.exe");
            var startupShortcut = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Startup),
                "InvoiceVision GPU Service.lnk");
            if (File.Exists(workerPy) && File.Exists(pythonW) && (wasWorkerRunning || File.Exists(startupShortcut)))
            {
                StartLocalGpuWorker(pythonW, workerPy);
            }

            Log($"PASS: InvoiceVision-Child updated to {cleanVer} (workerRestarted={wasWorkerRunning})");
            lock (EtagSync)
            {
                _lastUpToDateEtag = responseEtag;
                _lastUpToDateTag = tag;
            }
        }
        finally
        {
            InvoiceOcrChildBridge.EndChildUpdatePause();
            try { if (Directory.Exists(attemptDir)) Directory.Delete(attemptDir, true); } catch { }
        }
    }

    private static FileStream? TryAcquireFileLock(string path)
    {
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch { return null; }
    }

    private static void ExtractSafeSkippingRuntime(string zipPath, string destination)
    {
        Directory.CreateDirectory(destination);
        var root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            var rel = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (rel.StartsWith("Runtime/", StringComparison.OrdinalIgnoreCase) ||
                rel.Equals("Runtime", StringComparison.OrdinalIgnoreCase))
                continue;
            var outPath = Path.GetFullPath(Path.Combine(destination, entry.FullName));
            if (!outPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Unsafe path in InvoiceVision release archive: {entry.FullName}");
            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(outPath);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            entry.ExtractToFile(outPath, true);
        }
    }

    private static void CopyDirectoryOverwrite(string sourceDir, string targetDir)
    {
        foreach (var srcFile in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourceDir, srcFile);
            if (rel.StartsWith("Runtime" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                continue;
            var dstFile = Path.Combine(targetDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dstFile)!);
            File.Copy(srcFile, dstFile, true);
        }
    }

    private static void TryDeletePycache(string pycacheDir)
    {
        try { if (Directory.Exists(pycacheDir)) Directory.Delete(pycacheDir, true); } catch { }
    }

    internal static void StopLocalWarmDaemons(string? warmDaemonJsonPath = null)
    {
        var isDefaultPath = string.IsNullOrWhiteSpace(warmDaemonJsonPath);
        var stateFile = isDefaultPath
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "InvoiceVisionChild", "Cache", "warm_daemon.json")
            : warmDaemonJsonPath!;

        try
        {
            if (File.Exists(stateFile))
            {
                var raw = File.ReadAllText(stateFile, Encoding.UTF8);
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("pid", out var pidEl) &&
                    pidEl.TryGetInt32(out var pid) &&
                    pid > 0)
                {
                    try
                    {
                        using var proc = Process.GetProcessById(pid);
                        var pname = (proc.ProcessName ?? string.Empty).Trim();
                        if (pname.Equals("python", StringComparison.OrdinalIgnoreCase) ||
                            pname.Equals("pythonw", StringComparison.OrdinalIgnoreCase))
                        {
                            proc.Kill(entireProcessTree: true);
                            proc.WaitForExit(3000);
                            Log($"recycled stale InvoiceVision warm daemon (pid={pid})");
                        }
                    }
                    catch { /* Process already exited or inaccessible. */ }
                }
                try { File.Delete(stateFile); } catch { }
            }
        }
        catch { }

        if (!isDefaultPath) return;

        try
        {
            var psi = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(
                "Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | " +
                "Where-Object { ($_.CommandLine -match 'extract_worker\\.py.*--daemon') -or ($_.Name -ieq 'llama-server.exe' -and $_.CommandLine -match 'InvoiceVisionChild') } | " +
                "ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }");
            using var p = Process.Start(psi);
            p?.WaitForExit(5000);
        }
        catch { }
    }

    private static void StopLocalGpuWorker()
    {
        try
        {
            var psi = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(
                "Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | " +
                "Where-Object { $_.CommandLine -match 'gpu_worker_server\\.py' } | " +
                "ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }; " +
                "Get-Process -Name 'llama-server' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue");
            using var p = Process.Start(psi);
            p?.WaitForExit(8000);
        }
        catch { }
    }

    private static void StartLocalGpuWorker(string pythonW, string workerPy)
    {
        try
        {
            var workerDir = Path.GetDirectoryName(workerPy)!;
            var args = $"-u \"{workerPy}\" --host 0.0.0.0 --port 8081 --idle-unload-sec 180";
            // v4.0.0.763: Spawn detached via WMI Win32_Process.Create so the GPU worker runs outside
            // AAH's process tree and survives LAN AAH updates (which may invoke taskkill /T on AAH).
            try
            {
                var wmiPsi = new ProcessStartInfo("powershell.exe")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                wmiPsi.Environment["IV_GPU_CMD"] = $"\"{pythonW}\" {args}";
                wmiPsi.Environment["IV_GPU_CWD"] = workerDir;
                wmiPsi.ArgumentList.Add("-NoProfile");
                wmiPsi.ArgumentList.Add("-NonInteractive");
                wmiPsi.ArgumentList.Add("-Command");
                wmiPsi.ArgumentList.Add(
                    "$r = Invoke-CimMethod -ClassName Win32_Process -MethodName Create " +
                    "-Arguments @{ CommandLine = $env:IV_GPU_CMD; CurrentDirectory = $env:IV_GPU_CWD }; " +
                    "if (-not $r -or $r.ReturnValue -ne 0) { exit 1 }");
                using var wp = Process.Start(wmiPsi);
                if (wp is not null && wp.WaitForExit(8000) && wp.ExitCode == 0)
                    return;
            }
            catch { /* Fall back to direct Process.Start below. */ }

            var psi = new ProcessStartInfo(pythonW)
            {
                Arguments = args,
                WorkingDirectory = workerDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            Log("failed to restart GPU worker: " + ex.Message);
        }
    }

    private static void Log(string line)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "InvoiceVisionChild", "AutoUpdate");
            Directory.CreateDirectory(dir);
            File.AppendAllText(
                Path.Combine(dir, "InvoiceVision-AutoUpdate.log"),
                DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture) + " " + line + Environment.NewLine,
                Encoding.UTF8);
        }
        catch { }
    }
}
