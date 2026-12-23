using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AccountingAutomationHub.Domain.Clients;
using AccountingAutomationHub.Domain.Common;
using AccountingAutomationHub.Domain.Masters;
using AccountingAutomationHub.Infrastructure.Masters;
using Microsoft.Win32;

namespace AccountingAutomationHub.Desktop.Services;

/// <summary>
/// Linked Phone Link / Universal Dump bridge to InvoiceVisionChild v2
/// (LightOnOCR-2-1B primary + Qwen3-VL-4B math-gated escalation).
/// AAH creates requests and keeps all database / Tally authority inside AAH.
/// </summary>
internal static class InvoiceOcrChildBridge
{
    public const bool IsLinked = true;
    public const string InstalledExe = @"C:\AccountingAutomationHub\InvoiceVisionChild\InvoiceVisionChild.exe";

    // Local CPU single-invoice extraction gate so CPU RapidOCR / local GGUF never thrash RAM across concurrent scans.
    private static readonly SemaphoreSlim ExtractionQueue = new(1, 1);
    internal static bool HasActiveLocalExtraction => ExtractionQueue.CurrentCount == 0;
    // v4.0.0.757: Pause new Child dispatches briefly when InvoiceVisionAutoUpdateService has a verified update staged
    // so long 100+ photo queues drain and install the new Child version cleanly instead of deferring indefinitely.
    private static readonly object ChildUpdatePauseLock = new();
    private static TaskCompletionSource<bool>? _childUpdateResumeTcs;

    internal static bool IsChildUpdatePaused
    {
        get
        {
            lock (ChildUpdatePauseLock)
            {
                return _childUpdateResumeTcs is { Task.IsCompleted: false };
            }
        }
    }

    internal static void BeginChildUpdatePause()
    {
        lock (ChildUpdatePauseLock)
        {
            if (_childUpdateResumeTcs is null || _childUpdateResumeTcs.Task.IsCompleted)
                _childUpdateResumeTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    internal static void EndChildUpdatePause()
    {
        TaskCompletionSource<bool>? toRelease;
        lock (ChildUpdatePauseLock)
        {
            toRelease = _childUpdateResumeTcs;
            _childUpdateResumeTcs = null;
        }
        toRelease?.TrySetResult(true);
    }

    private static async Task WaitWhileChildUpdatePausedAsync(CancellationToken ct)
    {
        Task? waitTask;
        lock (ChildUpdatePauseLock)
        {
            waitTask = _childUpdateResumeTcs?.Task;
        }
        if (waitTask is not null)
        {
            using var reg = ct.Register(() => { });
            var delay = Task.Delay(TimeSpan.FromMinutes(6), ct);
            await Task.WhenAny(waitTask, delay).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
    }
    // Remote GPU dynamic multi-slot gate: scales automatically to (ocrParallelSlots + 1) when remote CUDA GPU worker is healthy.
    internal static readonly DynamicExtractionSlotGate RemoteGpuExtractionGate = new();
    private static readonly TimeSpan ExtractionInactivityTimeout = TimeSpan.FromMinutes(8);

    internal static string NormalizeInvoiceDateForAah(string? isoOrRaw)
    {
        var clean = (isoOrRaw ?? string.Empty).Trim();
        if (clean.Length == 0) return string.Empty;
        string[] formats =
        [
            "yyyy-MM-dd", "yyyy/MM/dd",
            "dd-MM-yyyy", "d-M-yyyy", "dd-M-yyyy", "d-MM-yyyy",
            "dd/MM/yyyy", "d/M/yyyy", "dd/M/yyyy", "d/MM/yyyy",
            "dd.MM.yyyy", "d.M.yyyy", "dd.M.yyyy", "d.MM.yyyy",
            "dd-MMM-yyyy", "d-MMM-yyyy", "dd/MMM/yyyy", "d/MMM/yyyy",
            "dd-MM-yy", "d-M-yy", "dd/MM/yy", "d/M/yy",
            "dd-MMM-yy", "d-MMM-yy"
        ];
        if (DateTime.TryParseExact(clean, formats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var parsed))
            return parsed.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture);
        if (DateTime.TryParse(clean, CultureInfo.GetCultureInfo("en-IN"), DateTimeStyles.AllowWhiteSpaces, out var fallback))
            return fallback.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture);
        return clean;
    }

    internal sealed class DynamicExtractionSlotGate
    {
        private readonly object _sync = new();
        private readonly Queue<TaskCompletionSource<bool>> _waiters = new();
        private int _inFlight;
        private int _limit = 2;

        public int CurrentLimit { get { lock (_sync) return _limit; } }
        public int InFlight { get { lock (_sync) return _inFlight; } }

        public void SetLimit(int limit)
        {
            var eff = Math.Clamp(limit, 1, 8);
            lock (_sync)
            {
                _limit = eff;
                while (_inFlight < _limit && _waiters.Count > 0)
                {
                    var cand = _waiters.Dequeue();
                    if (cand.TrySetResult(true))
                        _inFlight++;
                }
            }
        }

        public async Task WaitAsync(int desiredLimit, CancellationToken ct)
        {
            TaskCompletionSource<bool>? waiter = null;
            lock (_sync)
            {
                _limit = Math.Clamp(desiredLimit, 1, 8);
                if (_inFlight < _limit)
                {
                    _inFlight++;
                    return;
                }
                waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Enqueue(waiter);
            }

            using var reg = ct.Register(static state => ((TaskCompletionSource<bool>)state!).TrySetCanceled(), waiter);
            await waiter.Task.ConfigureAwait(false);
        }

        public void Release()
        {
            lock (_sync)
            {
                _inFlight = Math.Max(0, _inFlight - 1);
                while (_inFlight < _limit && _waiters.Count > 0)
                {
                    var cand = _waiters.Dequeue();
                    if (cand.TrySetResult(true))
                    {
                        _inFlight++;
                        break;
                    }
                }
            }
        }
    }

    internal static int ResolveEffectiveExtractionConcurrency(ComputeSystemStatus? status)
    {
        if (status is null || !status.IsRemoteGpu)
            return 1;
        var gpuSlots = Math.Clamp(status.OcrParallelSlots <= 0 ? 1 : status.OcrParallelSlots, 1, 8);
        // +1 overlap slot keeps this PC's CPU Prep/startup overlapped with all remote GPU decode slots.
        return Math.Clamp(gpuSlots + 1, 2, 8);
    }

    internal sealed class Status
    {
        public bool Stage1Succeeded { get; init; }
        public string Message { get; init; } = "";
        public string Stage1Archive { get; init; } = "";
        public string RequestId { get; init; } = "";
    }

    public static string? ResolveExecutable()
    {
        var candidates = new[]
        {
            InstalledExe,
            Path.Combine(AppContext.BaseDirectory, "InvoiceVisionChild", "InvoiceVisionChild.exe")
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    public static bool IsChildInstalled() => ResolveExecutable() is not null;

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public static bool OpenReview(
        IReadOnlyList<string> paths,
        long clientId,
        string financialYear,
        string scanId,
        string resultJsonPath,
        string evidenceFolder,
        string? clientGstin = null,
        string? clientName = null)
    {
        var exe = ResolveExecutable()
            ?? throw new FileNotFoundException("InvoiceVision Child v2 is not installed", InstalledExe);
        if (paths.Count == 0 || !File.Exists(paths[0]))
            throw new FileNotFoundException("Original phone invoice image is missing.");

        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(exe)!
        };
        foreach (var path in paths.Where(File.Exists))
        {
            start.ArgumentList.Add("--source");
            start.ArgumentList.Add(Path.GetFullPath(path));
        }
        start.ArgumentList.Add("--client-id");
        start.ArgumentList.Add(clientId.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add("--fy");
        start.ArgumentList.Add(financialYear);
        if (!string.IsNullOrWhiteSpace(clientGstin))
        {
            start.ArgumentList.Add("--client-gstin");
            start.ArgumentList.Add(clientGstin);
        }
        if (!string.IsNullOrWhiteSpace(clientName))
        {
            start.ArgumentList.Add("--client-name");
            start.ArgumentList.Add(clientName);
        }
        start.ArgumentList.Add("--scan-id");
        start.ArgumentList.Add(scanId);

        var effectiveResultPath = (!string.IsNullOrWhiteSpace(resultJsonPath) && File.Exists(resultJsonPath))
            ? resultJsonPath
            : (!string.IsNullOrWhiteSpace(evidenceFolder)
                ? Path.Combine(evidenceFolder, "ChildHandoff", "result.json")
                : resultJsonPath);
        if (!string.IsNullOrWhiteSpace(effectiveResultPath))
        {
            start.ArgumentList.Add("--result");
            start.ArgumentList.Add(Path.GetFullPath(effectiveResultPath));
        }
        if (Process.Start(start) is null)
            throw new IOException("InvoiceVision Child v2 process failed to start.");
        return !string.IsNullOrWhiteSpace(effectiveResultPath) && File.Exists(effectiveResultPath);
    }

    public static async Task<(Status ChildStatus, MobileInvoiceDocumentOcrResult? DocumentResult)> ExtractForPhoneLinkAsync(
        IReadOnlyList<string> paths,
        ClientProfile client,
        string scanId,
        string evidenceFolder,
        string originalPayloadJson,
        string phoneRawOcr,
        Action<string>? progress,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? cachedPageOcrTexts = null,
        bool forceFreshOcr = false,
        bool forceDeepRerun = false)
    {
        var exe = ResolveExecutable();
        if (exe is null)
        {
            return (new Status { Message = "InvoiceVision Child v2 not found; using AAH ONNX OCR fallback." }, null);
        }

        var usablePaths = paths.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToArray();
        if (usablePaths.Length == 0)
        {
            return (new Status { Message = "Original Phone Link photo is missing; InvoiceVision skipped." }, null);
        }

        var acquiredLocalQueue = false;
        var acquiredRemoteGate = false;
        try
        {
            await WaitWhileChildUpdatePausedAsync(cancellationToken).ConfigureAwait(false);
            ComputeSystemStatus? computeStatus = null;
            try
            {
                computeStatus = await GetComputeSystemStatusAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                computeStatus = null;
            }

            var targetConcurrency = ResolveEffectiveExtractionConcurrency(computeStatus);
            // v4.0.0.765: Re-check IsChildUpdatePaused AFTER acquiring the extraction gate so tasks that were
            // already parked inside RemoteGpuExtractionGate before BeginChildUpdatePause() immediately yield
            // their slot instead of spawning new InvoiceVisionChild processes and starving Child auto-updates.
            while (true)
            {
                await WaitWhileChildUpdatePausedAsync(cancellationToken).ConfigureAwait(false);
                if (targetConcurrency > 1)
                {
                    await RemoteGpuExtractionGate.WaitAsync(targetConcurrency, cancellationToken).ConfigureAwait(false);
                    acquiredRemoteGate = true;
                }
                else
                {
                    await ExtractionQueue.WaitAsync(cancellationToken).ConfigureAwait(false);
                    acquiredLocalQueue = true;
                }
                if (!IsChildUpdatePaused)
                    break;
                if (acquiredRemoteGate)
                {
                    RemoteGpuExtractionGate.Release();
                    acquiredRemoteGate = false;
                }
                if (acquiredLocalQueue)
                {
                    ExtractionQueue.Release();
                    acquiredLocalQueue = false;
                }
            }
            var runDir = Path.Combine(evidenceFolder, "ChildHandoff");
            Directory.CreateDirectory(runDir);
            var requestId = Guid.NewGuid().ToString("N");
            var requestPath = Path.Combine(runDir, "request.json");
            var resultPath = Path.Combine(runDir, "result.json");
            var workDir = Path.Combine(runDir, "Work", requestId);
            Directory.CreateDirectory(workDir);

            var preHashes = usablePaths.Select(p => new { Path = Path.GetFullPath(p), Sha256 = HashFile(p) }).ToArray();
            var request = new
            {
                schema = "AAH-INVOICEVISION-REQUEST-V1",
                requestId,
                clientId = client.Id,
                clientCode = client.ClientCode ?? string.Empty,
                clientName = client.ClientName ?? string.Empty,
                clientGstin = client.Gstin ?? string.Empty,
                clientAdditionalGstins = (client.AdditionalGstins ?? []).Where(g => !string.IsNullOrWhiteSpace(g)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                financialYear = client.FinancialYear,
                directionHint = "Auto",
                sourceFiles = preHashes.Select(x => x.Path).ToArray(),
                outputPath = resultPath,
                scanId,
                workDirectory = workDir,
                mode = "hybrid",
                memoryDbPath = MobileSupplierMemoryStore.DatabasePath,
                forceFreshOcr = forceFreshOcr || forceDeepRerun,
                forceDeepRerun,
                cachedPageOcrTexts = (!forceFreshOcr && !forceDeepRerun && cachedPageOcrTexts is not null && cachedPageOcrTexts.Count == usablePaths.Length)
                    ? cachedPageOcrTexts.ToArray()
                    : Array.Empty<string>()
            };

            var tempReq = requestPath + ".tmp";
            await File.WriteAllTextAsync(tempReq, JsonSerializer.Serialize(request, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
            File.Move(tempReq, requestPath, overwrite: true);
            if (File.Exists(resultPath)) File.Delete(resultPath);

            if (acquiredRemoteGate && computeStatus is { IsRemoteGpu: true })
            {
                var gpuSlots = Math.Max(1, computeStatus.OcrParallelSlots);
                progress?.Invoke($"InvoiceVision v2 · Remote GPU ({computeStatus.ActiveHostName}, {gpuSlots} GPU slot(s) · {targetConcurrency} in-flight)...");
            }
            else
            {
                progress?.Invoke("InvoiceVision v2 • Queued local LightOnOCR-2-1B / Qwen3-VL-4B extraction...");
            }

            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(exe)!
            };
            psi.ArgumentList.Add("--extract");
            psi.ArgumentList.Add(requestPath);

            using var proc = new Process { StartInfo = psi };
            if (!proc.Start())
            {
                return (new Status { RequestId = requestId, Message = "Could not start InvoiceVision Child v2." }, null);
            }

            var maxWall = TimeSpan.FromMinutes(Math.Clamp(usablePaths.Length * 10, 45, 90));
            using var hardCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            hardCts.CancelAfter(maxWall);
            using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(hardCts.Token);
            idleCts.CancelAfter(ExtractionInactivityTimeout);

            var errTask = proc.StandardError.ReadToEndAsync(idleCts.Token);
            var outTask = Task.Run(async () =>
            {
                string? line;
                while ((line = await proc.StandardOutput.ReadLineAsync(idleCts.Token).ConfigureAwait(false)) is not null)
                {
                    try { idleCts.CancelAfter(ExtractionInactivityTimeout); } catch { }
                    if (line.StartsWith("PROGRESS|", StringComparison.Ordinal))
                    {
                        var parts = line.Split('|', 3);
                        if (parts.Length == 3 && !string.IsNullOrWhiteSpace(parts[2]))
                            progress?.Invoke("InvoiceVision v2 · " + parts[2]);
                    }
                }
            }, idleCts.Token);

            try
            {
                await Task.WhenAll(outTask, errTask, proc.WaitForExitAsync(idleCts.Token)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                if (cancellationToken.IsCancellationRequested) throw;
                var reason = hardCts.IsCancellationRequested
                    ? $"InvoiceVision Child v2 exceeded max wall clock ({maxWall.TotalMinutes:0}m); using AAH ONNX OCR fallback."
                    : $"InvoiceVision Child v2 stalled ({ExtractionInactivityTimeout.TotalMinutes:0}m without heartbeat); using AAH ONNX OCR fallback.";
                return (new Status { RequestId = requestId, Message = reason }, null);
            }

            var stderr = await errTask.ConfigureAwait(false);
            if (proc.ExitCode != 0 || !File.Exists(resultPath))
            {
                var detail = stderr.Trim();
                if (detail.Length > 280) detail = detail[^280..];
                return (new Status { RequestId = requestId, Message = $"InvoiceVision Child v2 failed (exit {proc.ExitCode}): {detail}" }, null);
            }

            // Re-verify immutable source photograph SHA-256 hashes after extraction
            foreach (var src in preHashes)
            {
                if (!HashFile(src.Path).Equals(src.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Source photograph changed during InvoiceVision extraction.");
            }

            var resultJson = await File.ReadAllTextAsync(resultPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            var converted = ConvertResultJsonToMobileOcrResult(resultJson, client, originalPayloadJson, preHashes.Select(x => x.Sha256).ToArray(), resultPath);

            var status = new Status
            {
                Stage1Succeeded = true,
                Stage1Archive = resultPath,
                RequestId = requestId,
                Message = converted.Authority
            };
            return (status, converted);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (new Status { Message = "InvoiceVision Child v2 error: " + ex.Message + "; fallback active." }, null);
        }
        finally
        {
            if (acquiredLocalQueue) ExtractionQueue.Release();
            if (acquiredRemoteGate) RemoteGpuExtractionGate.Release();
        }
    }

    internal static MobileInvoiceDocumentOcrResult ConvertResultJsonToMobileOcrResult(
        string resultJson,
        ClientProfile client,
        string originalPayloadJson,
        IReadOnlyList<string> sourceSha256List,
        string resultPath)
    {
        var primarySourceSha256 = sourceSha256List.FirstOrDefault() ?? string.Empty;
        using var doc = JsonDocument.Parse(resultJson);
        var src = doc.RootElement;
        if (src.TryGetProperty("status", out var st) && string.Equals(st.GetString(), "Failed", StringComparison.OrdinalIgnoreCase))
        {
            var note = src.TryGetProperty("diagnosticsNote", out var dn) ? dn.GetString() ?? "Extraction failed" : "Extraction failed";
            return MobileInvoiceDocumentOcrResult.Failed(note);
        }

        static string S(JsonElement obj, string prop, string fallback = "") =>
            obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var v) && v.ValueKind != JsonValueKind.Null
                ? (v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : v.ToString()).Trim()
                : fallback;
        static decimal D(JsonElement obj, string prop)
        {
            if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out var v)) return 0m;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var dec)) return dec;
            if (v.ValueKind == JsonValueKind.String && decimal.TryParse(v.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out dec)) return dec;
            return 0m;
        }
        static string Money(decimal value) => Math.Abs(value).ToString("0.00", CultureInfo.InvariantCulture);
        static string SignedMoney(decimal value) => value.ToString("0.00;-0.00;0.00", CultureInfo.InvariantCulture);
        static string NormalizeDateForAah(string isoOrRaw) => NormalizeInvoiceDateForAah(isoOrRaw);

        var sellerEl = src.TryGetProperty("seller", out var se) ? se : default;
        var buyerEl = src.TryGetProperty("buyer", out var be) ? be : default;
        var sellerName = S(sellerEl, "name");
        var sellerGstin = MobileInvoicePartyIdentityResolver.NormalizeGstin(S(sellerEl, "gstin"));
        var sellerAddress = S(sellerEl, "address");
        var sellerPincode = S(sellerEl, "pincode");
        var sellerState = S(sellerEl, "stateName");
        var sellerPan = MobileInvoicePartyIdentityResolver.ValidGstin(sellerGstin)
            ? MobileInvoicePartyIdentityResolver.PanFromGstin(sellerGstin)
            : S(sellerEl, "pan").ToUpperInvariant();

        var buyerName = S(buyerEl, "name");
        var buyerGstin = MobileInvoicePartyIdentityResolver.NormalizeGstin(S(buyerEl, "gstin"));
        var buyerAddress = S(buyerEl, "address");
        var buyerPincode = S(buyerEl, "pincode");
        var buyerState = S(buyerEl, "stateName");
        var rawBuyerPan = S(buyerEl, "pan").ToUpperInvariant();
        var buyerPan = MobileInvoicePartyIdentityResolver.ValidGstin(buyerGstin)
            ? MobileInvoicePartyIdentityResolver.PanFromGstin(buyerGstin)
            : (!string.IsNullOrEmpty(sellerPan) && string.IsNullOrEmpty(buyerGstin) && rawBuyerPan == sellerPan ? string.Empty : rawBuyerPan);

        var clientGstin = MobileInvoicePartyIdentityResolver.NormalizeGstin(client.Gstin ?? string.Empty);
        var allClientGstins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (clientGstin.Length == 15) allClientGstins.Add(clientGstin);
        foreach (var branchGstin in client.AdditionalGstins ?? [])
        {
            var normalizedBranch = MobileInvoicePartyIdentityResolver.NormalizeGstin(branchGstin);
            if (normalizedBranch.Length == 15) allClientGstins.Add(normalizedBranch);
        }

        var memoryApplied = src.TryGetProperty("supplierMemory", out var memEl) && memEl.ValueKind == JsonValueKind.Object &&
                            memEl.TryGetProperty("profileFound", out var pfEl) && pfEl.ValueKind == JsonValueKind.True;
        var preferredModeFromMemory = memEl.ValueKind == JsonValueKind.Object ? S(memEl, "preferredRecognitionMode") : string.Empty;
        var preferredDirFromMemory = memEl.ValueKind == JsonValueKind.Object ? S(memEl, "preferredDirection") : string.Empty;
        var confirmedCountFromMemory = memEl.ValueKind == JsonValueKind.Object &&
            memEl.TryGetProperty("confirmedCount", out var ccEl) && ccEl.TryGetInt32(out var ccVal) ? ccVal : 0;

        var identity = MobileInvoicePartyIdentityResolver.Select(clientGstin, client.AdditionalGstins, sellerName, sellerGstin, buyerName, buyerGstin, S(src, "direction"));
        var direction = identity.Direction;
        var counterpartyName = identity.CounterpartyName;
        var counterpartyGstin = identity.CounterpartyGstin;
        var cpIsBuyer = direction.Equals("Sales", StringComparison.OrdinalIgnoreCase);
        var counterpartyPan = !string.IsNullOrWhiteSpace(identity.CounterpartyPan)
            ? identity.CounterpartyPan
            : (cpIsBuyer ? buyerPan : sellerPan);
        var counterpartyAddress = cpIsBuyer ? buyerAddress : sellerAddress;
        var counterpartyPincode = cpIsBuyer ? buyerPincode : sellerPincode;
        var counterpartyState = cpIsBuyer ? buyerState : sellerState;

        var urpInferredFromMemory = false;
        var urpInfoNote = string.Empty;
        var clientIsSellerPre = MobileInvoicePartyIdentityResolver.ValidGstin(sellerGstin) && allClientGstins.Contains(sellerGstin);
        var clientIsBuyerPre = MobileInvoicePartyIdentityResolver.ValidGstin(buyerGstin) && allClientGstins.Contains(buyerGstin);
        if (!clientIsSellerPre && !clientIsBuyerPre &&
            string.IsNullOrEmpty(buyerGstin) &&
            MobileInvoicePartyIdentityResolver.ValidGstin(sellerGstin) &&
            !allClientGstins.Contains(sellerGstin))
        {
            if (!memoryApplied || confirmedCountFromMemory <= 0 ||
                (!preferredDirFromMemory.Equals("Purchase", StringComparison.OrdinalIgnoreCase) &&
                 !preferredDirFromMemory.Equals("Sales", StringComparison.OrdinalIgnoreCase)))
            {
                var memFallback = MobileSupplierMemoryStore.GetSupplierSummary(sellerGstin);
                if (memFallback.Found && memFallback.ConfirmedCount > 0 &&
                    (memFallback.PreferredDirection.Equals("Purchase", StringComparison.OrdinalIgnoreCase) ||
                     memFallback.PreferredDirection.Equals("Sales", StringComparison.OrdinalIgnoreCase)))
                {
                    memoryApplied = true;
                    confirmedCountFromMemory = memFallback.ConfirmedCount;
                    preferredDirFromMemory = memFallback.PreferredDirection;
                }
            }
            if (confirmedCountFromMemory > 0 &&
                (preferredDirFromMemory.Equals("Purchase", StringComparison.OrdinalIgnoreCase) ||
                 preferredDirFromMemory.Equals("Sales", StringComparison.OrdinalIgnoreCase)))
            {
                direction = preferredDirFromMemory.Equals("Sales", StringComparison.OrdinalIgnoreCase) ? "Sales" : "Purchase";
                counterpartyName = sellerName;
                counterpartyGstin = sellerGstin;
                counterpartyPan = sellerPan;
                counterpartyAddress = sellerAddress;
                counterpartyPincode = sellerPincode;
                counterpartyState = sellerState;
                urpInferredFromMemory = true;
                urpInfoNote = $"Direction inferred as {direction} from confirmed supplier memory ({confirmedCountFromMemory} confirmed bill(s); Buyer GSTIN URP/unregistered).";
            }
        }

        var invoiceNumber = S(src, "invoiceNumber");
        var invoiceDate = NormalizeDateForAah(S(src, "invoiceDate"));
        var documentType = S(src, "documentType", "Tax Invoice");
        var placeOfSupply = S(src, "placeOfSupply");
        var qrEl = src.TryGetProperty("qrEvidence", out var qe) && qe.ValueKind == JsonValueKind.Object ? qe : default;
        var irn = S(src, "irn");
        if (irn.Length == 0 && qrEl.ValueKind == JsonValueKind.Object) irn = S(qrEl, "irn");
        var ackNo = S(src, "ackNo");
        if (ackNo.Length == 0 && qrEl.ValueKind == JsonValueKind.Object) ackNo = S(qrEl, "ackNo");
        var ackDateRaw = S(src, "ackDate");
        if (ackDateRaw.Length == 0 && qrEl.ValueKind == JsonValueKind.Object) ackDateRaw = S(qrEl, "ackDate");
        var ackDate = ackDateRaw.Length > 0 ? NormalizeDateForAah(ackDateRaw) : string.Empty;
        var taxableTotal = D(src, "taxableTotal");
        var discountTotal = D(src, "discountTotal");
        var discountMode = S(src, "discountMode");
        var postTaxDiscountTotal = Math.Abs(D(src, "postTaxDiscountTotal"));
        if (postTaxDiscountTotal <= 0m && discountMode.Equals("PostTax", StringComparison.OrdinalIgnoreCase))
        {
            var invDisc = Math.Abs(D(src, "invoiceDiscount"));
            postTaxDiscountTotal = invDisc > 0m ? invDisc : Math.Abs(discountTotal);
        }
        var cgstTotal = D(src, "cgstTotal");
        var sgstTotal = D(src, "sgstTotal");
        var igstTotal = D(src, "igstTotal");
        var cessTotal = D(src, "cessTotal");
        var creditNoteTotal = Math.Abs(D(src, "creditNoteTotal"));
        var combinedDeductionTotal = creditNoteTotal > 0m && postTaxDiscountTotal > 0m &&
            Math.Abs(creditNoteTotal - postTaxDiscountTotal) > 0.01m
            ? creditNoteTotal + postTaxDiscountTotal
            : Math.Max(creditNoteTotal, postTaxDiscountTotal);
        var roundOff = D(src, "roundOff");
        var invoiceTotal = D(src, "invoiceTotal");
        if ((cgstTotal + sgstTotal + igstTotal) > 0m &&
            (string.IsNullOrWhiteSpace(documentType) ||
             documentType.Equals("Bill of Supply", StringComparison.OrdinalIgnoreCase) ||
             documentType.Equals("Invoice", StringComparison.OrdinalIgnoreCase) ||
             documentType.Equals("Tax Invoice / Bill of Supply", StringComparison.OrdinalIgnoreCase)))
        {
            documentType = "Tax Invoice";
        }
        var engineUsed = S(src, "engineUsed", "LightOnOCR-2-1B");
        var elapsed = src.TryGetProperty("elapsedSeconds", out var elSec) && elSec.TryGetDouble(out var eVal) ? eVal : 0.0;

        JsonObject root;
        try { root = (JsonNode.Parse(originalPayloadJson) as JsonObject)?.DeepClone().AsObject() ?? new JsonObject(); }
        catch (JsonException) { root = new JsonObject(); }

        root["clientId"] = client.Id;
        root["financialYear"] = client.FinancialYear;
        root["direction"] = direction;
        root["directionConfidence"] = identity.ClientIdentityMatched ? 100 : (urpInferredFromMemory ? 85 : 50);
        root["seller"] = new JsonObject
        {
            ["name"] = sellerName,
            ["gstin"] = sellerGstin,
            ["pan"] = sellerPan,
            ["address"] = sellerAddress,
            ["pincode"] = sellerPincode,
            ["state"] = sellerState
        };
        root["buyer"] = new JsonObject
        {
            ["name"] = buyerName,
            ["gstin"] = buyerGstin,
            ["pan"] = buyerPan,
            ["address"] = buyerAddress,
            ["pincode"] = buyerPincode,
            ["state"] = buyerState
        };
        root["counterparty"] = new JsonObject
        {
            ["name"] = counterpartyName,
            ["gstin"] = counterpartyGstin,
            ["pan"] = counterpartyPan,
            ["address"] = counterpartyAddress,
            ["pincode"] = counterpartyPincode,
            ["state"] = counterpartyState
        };
        root["documentType"] = documentType;
        root["invoiceNumber"] = invoiceNumber;
        root["invoiceDate"] = invoiceDate;
        root["placeOfSupply"] = placeOfSupply;
        root["irn"] = irn;
        root["ackNo"] = ackNo;
        root["ackDate"] = ackDate;
        root["taxableTotal"] = Money(taxableTotal);
        root["discountTotal"] = discountTotal > 0m ? Money(discountTotal) : string.Empty;
        if (discountMode.Length > 0) root["discountMode"] = discountMode;
        root["cgstTotal"] = Money(cgstTotal);
        root["sgstTotal"] = Money(sgstTotal);
        root["igstTotal"] = Money(igstTotal);
        root["cessTotal"] = cessTotal > 0m ? Money(cessTotal) : string.Empty;
        root["otherCharges"] = string.Empty;
        root["roundOff"] = SignedMoney(roundOff);
        root["creditNoteTotal"] = combinedDeductionTotal > 0m ? Money(combinedDeductionTotal) : string.Empty;
        root["invoiceTotal"] = Money(invoiceTotal);
        root["summaryLayoutAuthority"] = true;
        root["documentOcrAuthority"] = $"InvoiceVision v2 ({engineUsed}) · {elapsed:0.0}s" + (sourceSha256List.Count > 1 ? $" · {sourceSha256List.Count} pages" : "");
        root["ocrEngine"] = "AAH-INVOICEVISION-V2";
        root["ocrSourceSha256"] = primarySourceSha256;
        root["ocrSourceSha256List"] = new JsonArray(sourceSha256List.Select(h => (JsonNode?)JsonValue.Create(h)).ToArray());
        root["ocrSourcePageCount"] = sourceSha256List.Count;
        root["invoiceVisionResultPath"] = resultPath;
        if (memEl.ValueKind == JsonValueKind.Object)
        {
            try { root["supplierMemory"] = JsonNode.Parse(memEl.GetRawText()); } catch { }
        }
        var currentMode = root["recognitionMode"]?.ToString().Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(currentMode) && !string.IsNullOrWhiteSpace(preferredModeFromMemory))
            root["recognitionMode"] = preferredModeFromMemory;

        var rows = new JsonArray();
        if (src.TryGetProperty("rows", out var rowsEl) && rowsEl.ValueKind == JsonValueKind.Array)
        {
            var itemAliasMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var unitAliasMap = new Dictionary<(string Item, string Unit), string>();
            if (client.Id > 0 && !string.IsNullOrWhiteSpace(client.FinancialYear))
            {
                try
                {
                    var stockRepo = new SqliteStockMasterRepository();
                    stockRepo.Initialize();
                    foreach (var alias in stockRepo.GetItemAliases(client.Id, client.FinancialYear))
                    {
                        var aliasKey = AccountingText.CleanWhitespace(alias.ImportedAlias);
                        var itemVal = (alias.StockItemName ?? string.Empty).Trim();
                        if (aliasKey.Length > 0 && itemVal.Length > 0)
                            itemAliasMap[aliasKey] = itemVal;
                    }
                    foreach (var umap in stockRepo.GetUnitMappings(client.Id, client.FinancialYear))
                    {
                        var itemKey = AccountingText.CleanWhitespace(umap.StockItemName);
                        var impUnit = (umap.ImportedUnit ?? string.Empty).Trim();
                        var finUnit = (umap.FinalUnit ?? string.Empty).Trim();
                        if (impUnit.Length > 0 && finUnit.Length > 0)
                            unitAliasMap[(itemKey.ToUpperInvariant(), impUnit.ToUpperInvariant())] = finUnit;
                    }
                }
                catch { /* Best-effort Stock alias auto-resolve must never block extraction. */ }
            }

            foreach (var r in rowsEl.EnumerateArray())
            {
                var qty = D(r, "quantity");
                var rate = D(r, "rate");
                var disc = D(r, "discount");
                var tx = D(r, "taxable");
                var gstRate = D(r, "gstRate");
                var cg = D(r, "cgst");
                var sg = D(r, "sgst");
                var ig = D(r, "igst");
                var cs = D(r, "cess");
                var lt = D(r, "lineTotal");
                var rawDesc = S(r, "description");
                var cleanDesc = AccountingText.CleanWhitespace(rawDesc);
                var rawUnit = S(r, "unit").Trim();
                var resolvedStockItem = cleanDesc.Length > 0 && itemAliasMap.TryGetValue(cleanDesc, out var mappedItem)
                    ? mappedItem
                    : string.Empty;
                var effectiveUnitItemKey = AccountingText.CleanWhitespace(resolvedStockItem.Length > 0 ? resolvedStockItem : rawDesc).ToUpperInvariant();
                var rawUnitUpper = rawUnit.ToUpperInvariant();
                var resolvedUnit = rawUnit;
                if (rawUnitUpper.Length > 0)
                {
                    if (effectiveUnitItemKey.Length > 0 && unitAliasMap.TryGetValue((effectiveUnitItemKey, rawUnitUpper), out var itemUnit))
                        resolvedUnit = itemUnit;
                    else if (unitAliasMap.TryGetValue((string.Empty, rawUnitUpper), out var globalUnit))
                        resolvedUnit = globalUnit;
                }
                rows.Add(new JsonObject
                {
                    ["description"] = rawDesc,
                    ["hsnSac"] = S(r, "hsnSac"),
                    ["quantity"] = qty > 0m ? qty.ToString("0.###", CultureInfo.InvariantCulture) : string.Empty,
                    ["unit"] = resolvedUnit,
                    ["sourceUnit"] = rawUnit,
                    ["rate"] = rate > 0m ? Money(rate) : string.Empty,
                    ["discount"] = disc > 0m ? Money(disc) : string.Empty,
                    ["taxable"] = Money(tx),
                    ["gstRate"] = gstRate.ToString("0.##", CultureInfo.InvariantCulture),
                    ["cgst"] = Money(cg),
                    ["sgst"] = Money(sg),
                    ["igst"] = Money(ig),
                    ["cess"] = cs > 0m ? Money(cs) : string.Empty,
                    ["lineTotal"] = Money(lt),
                    ["stockItem"] = resolvedStockItem,
                    ["ledger"] = string.Empty,
                    ["sourceText"] = rawDesc,
                    ["derivation"] = "InvoiceVision v2 (" + engineUsed + ")"
                });
            }
        }
        root["rows"] = rows;

        var rates = new JsonArray();
        var slabs = new JsonArray();
        if (src.TryGetProperty("gstSlabs", out var slabsEl) && slabsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in slabsEl.EnumerateArray())
            {
                var rateVal = D(s, "gstRate");
                var slabTx = D(s, "taxable");
                if (rateVal < 0m || slabTx <= 0m) continue;
                var rateStr = rateVal.ToString("0.##", CultureInfo.InvariantCulture);
                rates.Add(JsonValue.Create(rateStr));
                slabs.Add(new JsonObject
                {
                    ["gstRate"] = rateStr,
                    ["taxable"] = Money(slabTx),
                    ["cgst"] = Money(D(s, "cgst")),
                    ["sgst"] = Money(D(s, "sgst")),
                    ["igst"] = Money(D(s, "igst"))
                });
            }
        }
        root["gstSlabRates"] = rates;
        root["gstSlabs"] = slabs;

        var blockingFlags = new List<string>();
        var clientIsSeller = MobileInvoicePartyIdentityResolver.ValidGstin(sellerGstin) && allClientGstins.Contains(sellerGstin);
        var clientIsBuyer = MobileInvoicePartyIdentityResolver.ValidGstin(buyerGstin) && allClientGstins.Contains(buyerGstin);
        if (clientIsSeller == clientIsBuyer && !urpInferredFromMemory)
            blockingFlags.Add("CLIENT_GSTIN_DIRECTION_REQUIRES_MANUAL_VERIFICATION");
        var netReconOk = Math.Abs(invoiceTotal - (taxableTotal + cgstTotal + sgstTotal + igstTotal + cessTotal + roundOff - combinedDeductionTotal)) <= 0.25m;
        if (combinedDeductionTotal > 0m && !netReconOk)
            blockingFlags.Add($"CREDIT_NOTE_DEDUCTION_{combinedDeductionTotal:0.00}_REVIEW_REQUIRED");

        MobileSupplierMemoryStore.ApplyClientSupplierRules(root, clientGstin, counterpartyGstin);

        try
        {
            var ocrCp = root["counterparty"] as JsonObject;
            var ocrCpName = ocrCp?["name"]?.ToString().Trim() ?? counterpartyName;
            var ocrCpGstin = MobileInvoicePartyIdentityResolver.NormalizeGstin(ocrCp?["gstin"]?.ToString() ?? counterpartyGstin);
            var partyModule = (root["direction"]?.ToString() ?? direction).Equals("Sales", StringComparison.OrdinalIgnoreCase)
                ? GstAccountLedgerModules.Sales
                : GstAccountLedgerModules.Purchase;
            var mappedLedger = MobileSupplierMemoryStore.LookupMappedName(
                client.Id, client.FinancialYear, partyModule, ocrCpName, ocrCpGstin);
            if (string.IsNullOrWhiteSpace(mappedLedger) && client.Id > 0 && !string.IsNullOrWhiteSpace(client.FinancialYear))
            {
                var autoResolved = new SqlitePartyLedgerMappingRepository().ResolveAutoPartyLedgerName(
                    client.Id, client.FinancialYear, partyModule, ocrCpName, ocrCpGstin);
                if (!string.IsNullOrWhiteSpace(autoResolved) &&
                    !string.Equals(autoResolved, ocrCpName, StringComparison.Ordinal))
                {
                    mappedLedger = autoResolved;
                }
            }
            if (!string.IsNullOrWhiteSpace(mappedLedger) && ocrCp is not null)
            {
                ocrCp["mappedTallyLedgerName"] = mappedLedger;
            }
        }
        catch { /* Best-effort party ledger lookup must never block OCR extraction handoff. */ }

        if (src.TryGetProperty("verification", out var verEl))
        {
            if (verEl.TryGetProperty("errors", out var errArr) && errArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in errArr.EnumerateArray())
                    if (!string.IsNullOrWhiteSpace(e.GetString())) blockingFlags.Add(e.GetString()!);
            }
            if (verEl.TryGetProperty("warnings", out var warnArr) && warnArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var w in warnArr.EnumerateArray())
                {
                    var wt = w.GetString()?.Trim() ?? string.Empty;
                    if (IsCriticalVerificationWarning(wt))
                        blockingFlags.Add(wt);
                }
            }
        }
        var extractionStatus = S(src, "status");
        if (extractionStatus.Equals("ActionRequired", StringComparison.OrdinalIgnoreCase) && blockingFlags.Count == 0)
        {
            blockingFlags.Add("INVOICEVISION_ACTION_REQUIRED_REVIEW_NEEDED");
        }

        var separateInvoicesDetected = src.TryGetProperty("separateInvoicesDetected", out var sepEl) && sepEl.ValueKind == JsonValueKind.True;
        var separateInvoiceSummary = S(src, "separateInvoiceSummary");
        if (separateInvoicesDetected)
        {
            root["separateInvoicesDetected"] = true;
            if (separateInvoiceSummary.Length > 0) root["separateInvoiceSummary"] = separateInvoiceSummary;
            var sepFlag = separateInvoiceSummary.Length > 0
                ? $"SEPARATE_INVOICES_MERGED: {separateInvoiceSummary} are separate invoices — unlink/split required."
                : "SEPARATE_INVOICES_MERGED: Multiple separate invoices detected in one scan — unlink/split required.";
            blockingFlags.Insert(0, sepFlag);
        }

        var distinctBlockingFlags = blockingFlags.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        root["ocrBlockingFlags"] = new JsonArray(distinctBlockingFlags.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
        root["ocrRequiresExplicitReconciliation"] = distinctBlockingFlags.Length > 0;
        root["ocrValidatedImportAllowed"] = false;

        var rawDisplay = new StringBuilder();
        rawDisplay.AppendLine($"INVOICEVISION V2 EXTRACTION ({engineUsed} · {elapsed:0.0}s · {sourceSha256List.Count} page(s))");
        rawDisplay.AppendLine("Source SHA-256: " + primarySourceSha256);
        if (sourceSha256List.Count > 1)
        {
            for (var pIdx = 0; pIdx < sourceSha256List.Count; pIdx++)
                rawDisplay.AppendLine($"  Page {pIdx + 1} SHA-256: {sourceSha256List[pIdx]}");
        }
        rawDisplay.AppendLine("Seller: " + sellerName + " / " + sellerGstin);
        rawDisplay.AppendLine("Buyer: " + buyerName + " / " + buyerGstin);
        rawDisplay.AppendLine($"Invoice: {invoiceNumber} / {invoiceDate} / Total {invoiceTotal:N2}");
        if (irn.Length > 0)
            rawDisplay.AppendLine($"e-Invoice IRN: {irn}" +
                (ackNo.Length > 0 ? $" | Ack No: {ackNo}" : string.Empty) +
                (ackDate.Length > 0 ? $" | Ack Date: {ackDate}" : string.Empty));
        if (blockingFlags.Count > 0)
            rawDisplay.AppendLine("Review notes: " + string.Join("; ", blockingFlags.Distinct()));
        if (!string.IsNullOrEmpty(urpInfoNote))
            rawDisplay.AppendLine("Info: " + urpInfoNote);
        rawDisplay.AppendLine();
        rawDisplay.AppendLine(S(src, "rawOcrText"));

        return new MobileInvoiceDocumentOcrResult
        {
            WasSuccessful = true,
            PayloadJson = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
            RawOcrText = rawDisplay.ToString(),
            CandidatesJson = "{}",
            CounterpartyName = counterpartyName,
            CounterpartyGstin = counterpartyGstin,
            InvoiceNumber = invoiceNumber,
            InvoiceDate = invoiceDate,
            Direction = direction,
            RecognitionMode = root["recognitionMode"]?.ToString() ?? "Accounting Invoice",
            InvoiceTotal = Money(invoiceTotal),
            TableCount = slabs.Count > 0 ? 2 : 1,
            ItemRowCount = rows.Count,
            SummarySlabCount = slabs.Count,
            BlockingFlagCount = distinctBlockingFlags.Length,
            SeparateInvoicesDetected = separateInvoicesDetected,
            SeparateInvoiceSummary = separateInvoiceSummary,
            ElapsedSeconds = elapsed,
            Authority = $"InvoiceVision v2 ({engineUsed} · {elapsed:0.0}s · {(sourceSha256List.Count > 1 ? sourceSha256List.Count + " pages · " : "")}{rows.Count} row(s), {(distinctBlockingFlags.Length == 0 ? "math balanced" : distinctBlockingFlags.Length + " review note(s)")}{(memoryApplied ? " · AI memory" : "")})"
        };
    }

    internal static bool IsCriticalVerificationWarning(string? warning)
    {
        if (string.IsNullOrWhiteSpace(warning)) return false;
        var w = warning.Trim();
        return w.Contains("mismatch", StringComparison.OrdinalIgnoreCase)
            || w.Contains("do not reconcile", StringComparison.OrdinalIgnoreCase)
            || w.Contains("does not reconcile", StringComparison.OrdinalIgnoreCase)
            || w.Contains("does not match", StringComparison.OrdinalIgnoreCase)
            || w.Contains("does not equal", StringComparison.OrdinalIgnoreCase)
            || w.Contains("!=", StringComparison.Ordinal)
            || w.Contains("zero-tax", StringComparison.OrdinalIgnoreCase)
            || w.Contains("0% rate", StringComparison.OrdinalIgnoreCase)
            || w.Contains("no line items", StringComparison.OrdinalIgnoreCase)
            || w.Contains("missing invoice date", StringComparison.OrdinalIgnoreCase)
            || w.Contains("missing invoice number", StringComparison.OrdinalIgnoreCase)
            || w.Contains("unreadable", StringComparison.OrdinalIgnoreCase)
            || w.Contains("action required", StringComparison.OrdinalIgnoreCase)
            || w.Contains("cgst", StringComparison.OrdinalIgnoreCase) && w.Contains("sgst", StringComparison.OrdinalIgnoreCase) && w.Contains("differ", StringComparison.OrdinalIgnoreCase)
            || w.Contains("qr", StringComparison.OrdinalIgnoreCase) && (w.Contains("differ", StringComparison.OrdinalIgnoreCase) || w.Contains("disagree", StringComparison.OrdinalIgnoreCase) || w.Contains("conflict", StringComparison.OrdinalIgnoreCase));
    }

    internal sealed record ComputeSystemStatus(
        bool IsRemoteGpu,
        string ActiveHostName,
        string ModeLabel,
        string GpuName,
        double VramGb,
        string CpuName,
        double RamGb,
        string EndpointUrl,
        string BadgeText,
        string SpecsText,
        int OcrParallelSlots = 1);

    private static readonly HttpClient HealthHttpClient = new() { Timeout = TimeSpan.FromSeconds(5.0) };
    private static readonly SemaphoreSlim ComputeStatusProbeGate = new(1, 1);
    private static ComputeSystemStatus? _cachedComputeStatus;
    private static DateTime _cachedComputeStatusUtc = DateTime.MinValue;

    internal static void InvalidateComputeSystemStatusCache()
    {
        _cachedComputeStatus = null;
        _cachedComputeStatusUtc = DateTime.MinValue;
    }

    private static readonly ConcurrentDictionary<string, DateTime> LanGpuAutoHealCooldownUtc = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim LanGpuAutoHealGate = new(1, 1);

    internal static string DefaultRemoteGpuConfigPath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(localAppData)
            ? Path.Combine(Path.GetDirectoryName(ResolveExecutable() ?? InstalledExe) ?? @"C:\AccountingAutomationHub\InvoiceVisionChild", "remote_gpu.json")
            : Path.Combine(localAppData, "InvoiceVisionChild", "remote_gpu.json");
    }

    internal static async Task<string?> ResolveIpv4ForHostAsync(string? host, CancellationToken ct = default)
    {
        var h = (host ?? string.Empty).Trim().Trim('[', ']');
        if (h.Length == 0) return null;
        if (IPAddress.TryParse(h, out var parsed))
            return parsed.AddressFamily == AddressFamily.InterNetwork ? parsed.ToString() : null;
        try
        {
            var addrs = await Dns.GetHostAddressesAsync(h, ct).ConfigureAwait(false);
            var ipv4s = addrs.Where(a => a.AddressFamily == AddressFamily.InterNetwork).Select(a => a.ToString()).ToArray();
            var nonLoop = ipv4s.FirstOrDefault(ip => !ip.StartsWith("127.", StringComparison.Ordinal));
            return nonLoop ?? ipv4s.FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    internal static string BuildIpv4UrlForHost(string baseUrl, string ipv4)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
            return $"http://{ipv4}:8081";
        var scheme = string.IsNullOrWhiteSpace(uri.Scheme) ? "http" : uri.Scheme;
        return uri.IsDefaultPort ? $"{scheme}://{ipv4}" : $"{scheme}://{ipv4}:{uri.Port}";
    }

    internal static bool TryPersistRemoteGpuEndpoint(string? cfgPath, string newUrl, string? hostName)
    {
        if (string.IsNullOrWhiteSpace(cfgPath) || string.IsNullOrWhiteSpace(newUrl)) return false;
        try
        {
            JsonObject obj;
            if (File.Exists(cfgPath))
            {
                var parsed = JsonNode.Parse(File.ReadAllText(cfgPath)) as JsonObject;
                obj = parsed ?? new JsonObject();
            }
            else
            {
                obj = new JsonObject
                {
                    ["enabled"] = true,
                    ["healthTimeoutSec"] = 1.5,
                    ["fallbackToLocalCpu"] = true
                };
            }
            var cleanUrl = newUrl.Trim().TrimEnd('/');
            var cleanHost = (hostName ?? string.Empty).Trim();
            var curUrl = (obj["url"]?.GetValue<string>() ?? string.Empty).Trim().TrimEnd('/');
            var curHost = (obj["hostName"]?.GetValue<string>() ?? string.Empty).Trim();
            var changed = false;
            if (!string.Equals(curUrl, cleanUrl, StringComparison.OrdinalIgnoreCase))
            {
                obj["url"] = cleanUrl;
                changed = true;
            }
            if (cleanHost.Length > 0 && !string.Equals(curHost, cleanHost, StringComparison.OrdinalIgnoreCase))
            {
                obj["hostName"] = cleanHost;
                changed = true;
            }
            if (!changed) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(cfgPath)!);
            var tmp = cfgPath + ".tmp";
            File.WriteAllText(tmp, obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            File.Move(tmp, cfgPath, true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// v4.0.0.761: When an enrolled Windows LAN PC (e.g. Suraj) heartbeats from a new DHCP IPv4 address,
    /// probe its GPU worker port (:8081 or configured port) and auto-heal remote_gpu.json automatically.
    /// </summary>
    internal static async Task<bool> TryAutoHealRemoteGpuFromLanPeerAsync(
        string? deviceName,
        string? remoteIpAddress,
        string? overrideConfigPath = null,
        Func<string, string, CancellationToken, Task<(bool Ok, string HostName)>>? probeOverride = null,
        CancellationToken ct = default)
    {
        var ipRaw = (remoteIpAddress ?? string.Empty).Trim();
        if (ipRaw.StartsWith("::ffff:", StringComparison.OrdinalIgnoreCase))
            ipRaw = ipRaw[7..];
        if (!IPAddress.TryParse(ipRaw, out var ipObj) ||
            ipObj.AddressFamily != AddressFamily.InterNetwork ||
            IPAddress.IsLoopback(ipObj))
        {
            return false;
        }
        var ipv4 = ipObj.ToString();
        var cfgPath = string.IsNullOrWhiteSpace(overrideConfigPath) ? DefaultRemoteGpuConfigPath() : overrideConfigPath;
        if (!File.Exists(cfgPath)) return false;

        var enabled = false;
        var currentUrl = string.Empty;
        var savedHost = string.Empty;
        var apiKey = string.Empty;
        try
        {
            using var cfgDoc = JsonDocument.Parse(await File.ReadAllTextAsync(cfgPath, ct).ConfigureAwait(false));
            var root = cfgDoc.RootElement;
            enabled = root.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.True;
            if (root.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String)
                currentUrl = (u.GetString() ?? string.Empty).Trim().TrimEnd('/');
            if (root.TryGetProperty("hostName", out var h) && h.ValueKind == JsonValueKind.String)
                savedHost = (h.GetString() ?? string.Empty).Trim();
            if (root.TryGetProperty("apiKey", out var k) && k.ValueKind == JsonValueKind.String)
                apiKey = (k.GetString() ?? string.Empty).Trim();
        }
        catch { return false; }

        if (!enabled || string.IsNullOrWhiteSpace(currentUrl)) return false;
        var candidateUrl = BuildIpv4UrlForHost(currentUrl, ipv4);
        if (string.Equals(candidateUrl, currentUrl, StringComparison.OrdinalIgnoreCase))
            return false;

        if (probeOverride is null &&
            LanGpuAutoHealCooldownUtc.TryGetValue(ipv4, out var nextAllowed) &&
            DateTime.UtcNow < nextAllowed)
        {
            return false;
        }

        if (!await LanGpuAutoHealGate.WaitAsync(0, ct).ConfigureAwait(false))
            return false;
        try
        {
            LanGpuAutoHealCooldownUtc[ipv4] = DateTime.UtcNow.AddSeconds(60);
            var nameMatches = !string.IsNullOrWhiteSpace(savedHost) &&
                              !string.IsNullOrWhiteSpace(deviceName) &&
                              savedHost.Equals(deviceName.Trim(), StringComparison.OrdinalIgnoreCase);

            // If device name doesn't match savedHost, only probe when current configured URL is unreachable
            if (!nameMatches)
            {
                var currentAlive = false;
                if (probeOverride is not null)
                {
                    var curProbe = await probeOverride(currentUrl, apiKey, ct).ConfigureAwait(false);
                    currentAlive = curProbe.Ok;
                }
                else
                {
                    try
                    {
                        using var curReq = new HttpRequestMessage(HttpMethod.Get, currentUrl + "/health");
                        if (apiKey.Length > 0) curReq.Headers.TryAddWithoutValidation("X-API-Key", apiKey);
                        using var curResp = await HealthHttpClient.SendAsync(curReq, ct).ConfigureAwait(false);
                        currentAlive = curResp.IsSuccessStatusCode;
                    }
                    catch { currentAlive = false; }
                }
                if (currentAlive) return false;
            }

            bool ok;
            string reportedHost;
            if (probeOverride is not null)
            {
                (ok, reportedHost) = await probeOverride(candidateUrl, apiKey, ct).ConfigureAwait(false);
            }
            else
            {
                ok = false;
                reportedHost = string.Empty;
                try
                {
                    using var candReq = new HttpRequestMessage(HttpMethod.Get, candidateUrl + "/health");
                    if (apiKey.Length > 0) candReq.Headers.TryAddWithoutValidation("X-API-Key", apiKey);
                    using var candResp = await HealthHttpClient.SendAsync(candReq, ct).ConfigureAwait(false);
                    if (candResp.IsSuccessStatusCode)
                    {
                        ok = true;
                        var body = await candResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("hostName", out var hn) && hn.ValueKind == JsonValueKind.String)
                            reportedHost = (hn.GetString() ?? string.Empty).Trim();
                    }
                }
                catch { ok = false; }
            }

            if (!ok) return false;
            var finalHost = !string.IsNullOrWhiteSpace(reportedHost)
                ? reportedHost
                : (!string.IsNullOrWhiteSpace(deviceName) ? deviceName.Trim() : savedHost);
            if (TryPersistRemoteGpuEndpoint(cfgPath, candidateUrl, finalHost))
            {
                InvalidateComputeSystemStatusCache();
                return true;
            }
            return false;
        }
        finally
        {
            LanGpuAutoHealGate.Release();
        }
    }

    internal static async Task<ComputeSystemStatus> GetComputeSystemStatusAsync(CancellationToken ct = default)
    {
        if (_cachedComputeStatus is { } cached && (DateTime.UtcNow - _cachedComputeStatusUtc).TotalSeconds < 10)
            return cached;

        // v4.0.0.758: Single-flight coalescing so restoring/activating 100+ pending scans fires
        // only 1 remote GPU health probe instead of 100+ concurrent timeout loops.
        await ComputeStatusProbeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_cachedComputeStatus is { } cachedAfterWait && (DateTime.UtcNow - _cachedComputeStatusUtc).TotalSeconds < 10)
                return cachedAfterWait;

        var exeDir = Path.GetDirectoryName(ResolveExecutable() ?? InstalledExe) ?? @"C:\AccountingAutomationHub\InvoiceVisionChild";
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var remoteEnabled = false;
        var remoteUrl = string.Empty;
        var remoteApiKey = string.Empty;
        var savedHostName = string.Empty;
        var loadedCfgPath = string.Empty;

        var envUrl = (Environment.GetEnvironmentVariable("AAH_REMOTE_GPU_URL") ?? string.Empty).Trim();
        if (envUrl.Length > 0)
        {
            remoteEnabled = true;
            remoteUrl = envUrl.TrimEnd('/');
            remoteApiKey = (Environment.GetEnvironmentVariable("AAH_REMOTE_GPU_KEY") ?? string.Empty).Trim();
        }
        else
        {
            var candidates = new[]
            {
                string.IsNullOrWhiteSpace(localAppData) ? string.Empty : Path.Combine(localAppData, "InvoiceVisionChild", "remote_gpu.json"),
                Path.Combine(exeDir, "remote_gpu.json"),
                Path.Combine(exeDir, "Runtime", "remote_gpu.json")
            };
            foreach (var cfgPath in candidates)
            {
                if (string.IsNullOrWhiteSpace(cfgPath) || !File.Exists(cfgPath)) continue;
                try
                {
                    using var cfgDoc = JsonDocument.Parse(await File.ReadAllTextAsync(cfgPath, ct).ConfigureAwait(false));
                    var root = cfgDoc.RootElement;
                    remoteEnabled = root.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.True;
                    if (root.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String)
                        remoteUrl = (u.GetString() ?? string.Empty).Trim().TrimEnd('/');
                    if (root.TryGetProperty("apiKey", out var k) && k.ValueKind == JsonValueKind.String)
                        remoteApiKey = (k.GetString() ?? string.Empty).Trim();
                    if (root.TryGetProperty("hostName", out var hn) && hn.ValueKind == JsonValueKind.String)
                        savedHostName = (hn.GetString() ?? string.Empty).Trim();
                    if (remoteEnabled && remoteUrl.Length > 0)
                    {
                        loadedCfgPath = cfgPath;
                        break;
                    }
                }
                catch { /* try next remote_gpu.json candidate */ }
            }
        }

        if (remoteEnabled && !string.IsNullOrWhiteSpace(remoteUrl))
        {
            var probeUrls = new List<string>();
            var primaryUrl = remoteUrl;
            var origUriHost = Uri.TryCreate(remoteUrl, UriKind.Absolute, out var origUri) ? origUri.Host : string.Empty;
            if (!string.IsNullOrWhiteSpace(origUriHost) && !IPAddress.TryParse(origUriHost, out _))
            {
                var v4Orig = await ResolveIpv4ForHostAsync(origUriHost, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(v4Orig))
                    primaryUrl = BuildIpv4UrlForHost(remoteUrl, v4Orig);
            }
            probeUrls.Add(primaryUrl);

            // v4.0.0.761: If primary IP times out (DHCP lease change), also try IPv4 resolved from saved hostName
            if (!string.IsNullOrWhiteSpace(savedHostName))
            {
                var v4Saved = await ResolveIpv4ForHostAsync(savedHostName, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(v4Saved))
                {
                    var healedUrl = BuildIpv4UrlForHost(remoteUrl, v4Saved);
                    if (!probeUrls.Contains(healedUrl, StringComparer.OrdinalIgnoreCase))
                        probeUrls.Add(healedUrl);
                }
            }

            foreach (var targetBaseUrl in probeUrls)
            {
                var healthUrl = targetBaseUrl + "/health";
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        using var req = new HttpRequestMessage(HttpMethod.Get, healthUrl);
                        if (remoteApiKey.Length > 0)
                            req.Headers.TryAddWithoutValidation("X-API-Key", remoteApiKey);
                        using var resp = await HealthHttpClient.SendAsync(req, ct).ConfigureAwait(false);
                        if (resp.IsSuccessStatusCode)
                        {
                            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                            using var doc = JsonDocument.Parse(body);
                            var r = doc.RootElement;
                            static string RS(JsonElement el, string prop) =>
                                el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? string.Empty).Trim() : string.Empty;
                            static double RD(JsonElement el, string prop) =>
                                el.TryGetProperty(prop, out var v) && v.TryGetDouble(out var d) ? d : 0.0;
                            static int RI(JsonElement el, string prop, int fallback) =>
                                el.TryGetProperty(prop, out var v) && v.TryGetInt32(out var i) ? i : fallback;
                            static bool RB(JsonElement el, string prop) =>
                                el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.True;

                            var hostName = RS(r, "hostName");
                            if (hostName.Length == 0 && !string.IsNullOrWhiteSpace(savedHostName))
                                hostName = savedHostName;
                            if (hostName.Length == 0 && Uri.TryCreate(targetBaseUrl, UriKind.Absolute, out var uri))
                                hostName = uri.Host;
                            if (hostName.Length == 0) hostName = "Remote GPU";

                            if (!string.IsNullOrWhiteSpace(loadedCfgPath))
                                TryPersistRemoteGpuEndpoint(loadedCfgPath, targetBaseUrl, RS(r, "hostName").Length > 0 ? RS(r, "hostName") : savedHostName);

                            var gpuName = RS(r, "gpuName");
                            var vramGb = RD(r, "vramGb");
                            var cpuName = RS(r, "cpuName");
                            var ramGb = RD(r, "ramGb");
                            var ocrParallelSlots = Math.Clamp(RI(r, "ocrParallelSlots", 1), 1, 16);
                            var ocrReady = RB(r, "ocrModelReady");
                            var qwenReady = RB(r, "qwenModelReady");
                            var swapping = RB(r, "swapping");
                            var targetRole = RS(r, "targetRole");

                            var specParts = new List<string>();
                            if (gpuName.Length > 0)
                                specParts.Add(vramGb > 0 ? $"{gpuName} ({vramGb:0.#} GB VRAM)" : gpuName);
                            if (ocrParallelSlots > 1)
                                specParts.Add($"{ocrParallelSlots} parallel OCR slots");
                            if (cpuName.Length > 0) specParts.Add(cpuName);
                            if (ramGb > 0) specParts.Add($"{ramGb:0.#} GB RAM");
                            if (swapping && targetRole.Length > 0)
                                specParts.Add($"switching to {targetRole}");

                            string fallbackModelStatus = (ocrReady, qwenReady) switch
                            {
                                (true, true) => "OCR + Qwen models ready",
                                (true, false) => "OCR model ready",
                                (false, true) => "Qwen model ready",
                                _ => "worker healthy"
                            };
                            var specsText = specParts.Count > 0
                                ? string.Join(" · ", specParts)
                                : $"CUDA GPU Worker online at {targetBaseUrl} · {fallbackModelStatus} (restart worker to show GPU/CPU/RAM specs)";

                            var remoteStatus = new ComputeSystemStatus(
                                true,
                                hostName,
                                "Remote CUDA GPU",
                                gpuName,
                                vramGb,
                                cpuName,
                                ramGb,
                                targetBaseUrl,
                                $"Remote GPU Active · {hostName}",
                                specsText,
                                ocrParallelSlots);
                            _cachedComputeStatus = remoteStatus;
                            _cachedComputeStatusUtc = DateTime.UtcNow;
                            return remoteStatus;
                        }
                    }
                    catch { /* Retry once on transient timeout/swap jitter before trying DHCP-healed IPv4 */ }
                    if (attempt == 0)
                    {
                        try { await Task.Delay(350, ct).ConfigureAwait(false); } catch { break; }
                    }
                }
            }
        }

        var localHost = Environment.MachineName;
        var localCpu = string.Empty;
        var localGpu = string.Empty;
        var localRamGb = Math.Round(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024.0 * 1024.0 * 1024.0), 1);

        try
        {
            using var cpuKey = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            var rawCpu = cpuKey?.GetValue("ProcessorNameString")?.ToString() ?? string.Empty;
            localCpu = System.Text.RegularExpressions.Regex.Replace(rawCpu, @"\s+", " ").Trim();
        }
        catch { }

        try
        {
            using var dispClass = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (dispClass is not null)
            {
                foreach (var sub in new[] { "0000", "0001", "0002" })
                {
                    using var adapter = dispClass.OpenSubKey(sub);
                    var desc = adapter?.GetValue("DriverDesc")?.ToString()?.Trim() ?? string.Empty;
                    if (desc.Length == 0 || desc.Contains("Basic Display", StringComparison.OrdinalIgnoreCase)) continue;
                    localGpu = desc;
                    break;
                }
            }
        }
        catch { }

        var localSpecParts = new List<string>();
        if (localCpu.Length > 0) localSpecParts.Add(localCpu);
        if (localRamGb > 0) localSpecParts.Add($"{localRamGb:0.#} GB RAM");
        if (localGpu.Length > 0) localSpecParts.Add($"Display: {localGpu}");
        var localSpecsText = localSpecParts.Count > 0 ? string.Join(" · ", localSpecParts) : "Local CPU fallback";

        var localStatus = new ComputeSystemStatus(
            false,
            localHost,
            "Local CPU",
            localGpu,
            0.0,
            localCpu,
            localRamGb,
            remoteUrl,
            remoteEnabled && remoteUrl.Length > 0
                ? $"Local CPU Fallback · {localHost} (Remote GPU offline)"
                : $"Local CPU · {localHost}",
            localSpecsText);
        _cachedComputeStatus = localStatus;
        _cachedComputeStatusUtc = DateTime.UtcNow;
        return localStatus;
        }
        finally
        {
            ComputeStatusProbeGate.Release();
        }
    }

    internal sealed class MobileInvoiceAiAnalysisResult
    {
        public string Verdict { get; init; } = string.Empty;
        public string Summary { get; init; } = string.Empty;
        public string PostingPreview { get; init; } = string.Empty;
        public string SupplierMemoryStatus { get; init; } = string.Empty;
        public List<string> Findings { get; init; } = [];
        public List<string> Recommendations { get; init; } = [];
        public string LlmExplanation { get; init; } = string.Empty;
        public string LlmEngineUsed { get; init; } = string.Empty;
        public double ElapsedSec { get; init; }
    }

    public static async Task<MobileInvoiceAiAnalysisResult> AnalyzeForPhoneLinkAsync(
        MobileInvoiceQueueItem scan,
        MobileInvoiceMappedResult mapped,
        ClientProfile client,
        string sellerName,
        string sellerGstin,
        string buyerName,
        string buyerGstin,
        bool useLlm,
        CancellationToken cancellationToken)
    {
        var exe = ResolveExecutable()
            ?? throw new FileNotFoundException("InvoiceVision Child v2 is not installed", InstalledExe);

        var runDir = Path.Combine(
            string.IsNullOrWhiteSpace(scan.EvidenceFolder) ? Path.GetTempPath() : scan.EvidenceFolder,
            "ChildHandoff");
        Directory.CreateDirectory(runDir);
        var reqPath = Path.Combine(runDir, "analyze_request.json");
        var outPath = Path.Combine(runDir, "analyze_result.json");
        if (File.Exists(outPath)) File.Delete(outPath);

        var blockingFlags = new List<string>();
        try
        {
            using var pDoc = JsonDocument.Parse(scan.PayloadJson);
            if (pDoc.RootElement.TryGetProperty("ocrBlockingFlags", out var bf) && bf.ValueKind == JsonValueKind.Array)
                blockingFlags.AddRange(bf.EnumerateArray().Select(x => x.GetString() ?? string.Empty).Where(s => s.Length > 0));
        }
        catch { }

        var payload = new
        {
            schema = "AAH-INVOICEVISION-ANALYSIS-REQUEST-V1",
            requestId = Guid.NewGuid().ToString("N"),
            invoiceNumber = mapped.InvoiceNumber,
            invoiceDate = mapped.InvoiceDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? scan.InvoiceDate,
            direction = mapped.Direction,
            recognitionMode = mapped.RecognitionMode,
            clientGstin = client.Gstin ?? string.Empty,
            sellerName,
            sellerGstin,
            buyerName,
            buyerGstin,
            taxableTotal = mapped.TaxableTotal,
            cgstTotal = mapped.CgstTotal,
            sgstTotal = mapped.SgstTotal,
            igstTotal = mapped.IgstTotal,
            cessTotal = mapped.CessTotal,
            creditNoteTotal = mapped.CreditNoteTotal,
            postTaxDiscountTotal = mapped.EffectivePostTaxDeduction,
            roundOff = mapped.RoundOff,
            invoiceTotal = mapped.InvoiceTotal,
            rows = mapped.Lines.Select(l => new
            {
                description = l.Description,
                hsnSac = l.HsnSac,
                quantity = l.Quantity,
                unit = l.Unit,
                rate = l.Rate,
                taxable = l.Taxable,
                gstRate = l.GstRate,
                cgst = l.Cgst,
                sgst = l.Sgst,
                igst = l.Igst,
                lineTotal = l.LineTotal
            }).ToArray(),
            gstSlabs = mapped.Lines
                .GroupBy(l => Math.Round(l.GstRate, 2))
                .Select(g => new
                {
                    gstRate = g.Key,
                    taxable = g.Sum(x => x.Taxable),
                    cgst = g.Sum(x => x.Cgst),
                    sgst = g.Sum(x => x.Sgst),
                    igst = g.Sum(x => x.Igst)
                }).ToArray(),
            rawOcrText = scan.RawOcr ?? string.Empty,
            blockingFlags,
            memoryDbPath = MobileSupplierMemoryStore.DatabasePath,
            useLlm,
            outputPath = outPath
        };

        await File.WriteAllTextAsync(reqPath, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);

        var acquiredQueue = false;
        try
        {
            await ExtractionQueue.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquiredQueue = true;
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(exe)!
            };
            psi.ArgumentList.Add("--analyze");
            psi.ArgumentList.Add(reqPath);

            using var proc = new Process { StartInfo = psi };
            if (!proc.Start())
                throw new IOException("InvoiceVision Child v2 failed to start for analysis.");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(130));
            var outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            try
            {
                await Task.WhenAll(outTask, errTask, proc.WaitForExitAsync(timeoutCts.Token)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                throw;
            }

            var stderr = await errTask.ConfigureAwait(false);
            if (proc.ExitCode != 0 || !File.Exists(outPath))
                throw new InvalidOperationException($"InvoiceVision AI analysis failed (exit {proc.ExitCode}): {stderr}");

            var resJson = await File.ReadAllTextAsync(outPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            using var resDoc = JsonDocument.Parse(resJson);
            var r = resDoc.RootElement;
            static string GS(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;
            static List<string> GA(JsonElement e, string n) => e.TryGetProperty(n, out var a) && a.ValueKind == JsonValueKind.Array
                ? a.EnumerateArray().Select(x => x.GetString() ?? string.Empty).Where(s => s.Length > 0).ToList()
                : [];

            return new MobileInvoiceAiAnalysisResult
            {
                Verdict = GS(r, "verdict"),
                Summary = GS(r, "summary"),
                PostingPreview = GS(r, "postingPreview"),
                SupplierMemoryStatus = GS(r, "supplierMemoryStatus"),
                Findings = GA(r, "findings"),
                Recommendations = GA(r, "recommendations"),
                LlmExplanation = GS(r, "llmExplanation"),
                LlmEngineUsed = GS(r, "llmEngineUsed"),
                ElapsedSec = r.TryGetProperty("elapsedSec", out var el) && el.TryGetDouble(out var ev) ? ev : 0.0
            };
        }
        finally
        {
            if (acquiredQueue) ExtractionQueue.Release();
        }
    }

    // Legacy Stage-1 entry kept compiling while routing directly through v2 extraction
    public static async Task<Status> TryStage1Async(IReadOnlyList<string> paths, long clientId, string financialYear,
        string scanId, string evidenceFolder, CancellationToken cancellationToken)
    {
        var (status, _) = await ExtractForPhoneLinkAsync(paths,
            new ClientProfile { Id = clientId, FinancialYear = financialYear },
            scanId, evidenceFolder, "{}", "", null, cancellationToken).ConfigureAwait(false);
        return status;
    }
}
