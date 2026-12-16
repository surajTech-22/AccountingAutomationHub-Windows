using AccountingAutomationHub.Application.Imports;
using AccountingAutomationHub.Application.Masters;
using AccountingAutomationHub.Application.Purchases;
using AccountingAutomationHub.Domain.Imports;
using AccountingAutomationHub.Domain.Purchases;
using AccountingAutomationHub.Infrastructure.Purchases;
using AccountingAutomationHub.Infrastructure.Spreadsheets;

namespace AccountingAutomationHub.Desktop.Services;

public sealed record PurchaseProfileResolution(
    PurchaseMappingProfile? SavedProfile,
    PurchaseManualInspection Inspection,
    bool RequiresManualReview);

public sealed record PurchaseUnifiedExecutionResult(
    PurchaseManualImportResult Result,
    int InsertedRows,
    StockNormalizationSummary StockSummary,
    int CommittedRowCount,
    string AppliedSheetName,
    int? AppliedHeaderRow,
    int? AppliedDataStartRow);

/// <summary>
/// Single unified Purchase Excel/CSV import coordinator shared by Manual Import,
/// Remap, Auto-Import Folder, and Universal Dump pathways.
/// </summary>
public sealed class PurchaseUnifiedImportCoordinator
{
    private readonly IPurchaseManualImportService _manualImportService;
    private readonly IPurchaseMappingRepository _mappingRepository;
    private readonly IPurchaseRecordRepository _recordRepository;
    private readonly PurchaseStockNormalizationService? _stockNormalizationService;

    public PurchaseUnifiedImportCoordinator(
        IPurchaseManualImportService manualImportService,
        IPurchaseMappingRepository mappingRepository,
        IPurchaseRecordRepository recordRepository,
        PurchaseStockNormalizationService? stockNormalizationService = null)
    {
        _manualImportService = manualImportService;
        _mappingRepository = mappingRepository;
        _recordRepository = recordRepository;
        _stockNormalizationService = stockNormalizationService;
    }

    public PurchaseUnifiedImportCoordinator(
        IPurchaseManualImportService manualImportService,
        IPurchaseMappingRepository mappingRepository,
        IPurchaseRecordRepository recordRepository,
        IStockMasterRepository stockRepository,
        IActionRequiredRepository actionRepository)
        : this(
            manualImportService,
            mappingRepository,
            recordRepository,
            new PurchaseStockNormalizationService(stockRepository, actionRepository))
    {
    }

    public PurchaseManualInspection InspectInitial(
        string sourcePath,
        OpenXmlWorkbookData? cachedWorkbook = null) =>
        cachedWorkbook is not null && _manualImportService is PurchaseManualImportService concrete
            ? concrete.Inspect(cachedWorkbook, sourcePath)
            : _manualImportService.Inspect(sourcePath);

    public PurchaseProfileResolution ResolveProfileAndInspect(
        long clientId,
        string financialYear,
        string sourcePath,
        OpenXmlWorkbookData? cachedWorkbook = null,
        PurchaseManualInspection? initialInspection = null,
        bool useSavedProfiles = true)
    {
        var first = initialInspection ?? InspectInitial(sourcePath, cachedWorkbook);
        if (!useSavedProfiles)
        {
            var reviewNoProfile =
                !first.HeaderDetected ||
                !first.IsComplete ||
                first.UnmappedImportantHeaders.Count > 0 ||
                first.NeedsManualMappingReview;
            return new PurchaseProfileResolution(null, first, reviewNoProfile);
        }

        var profiles = new List<PurchaseMappingProfile>();
        var exact = string.IsNullOrWhiteSpace(first.HeaderSignature)
            ? null
            : _mappingRepository.Get(clientId, financialYear, first.HeaderSignature);
        if (exact is not null)
            profiles.Add(exact);

        foreach (var profile in _mappingRepository.GetReusableProfiles(clientId, financialYear))
        {
            if (profiles.Any(existing =>
                existing.HeaderSignature.Equals(profile.HeaderSignature, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(existing.SheetName ?? string.Empty, profile.SheetName ?? string.Empty, StringComparison.OrdinalIgnoreCase) &&
                existing.HeaderRow == profile.HeaderRow &&
                existing.DataStartRow == profile.DataStartRow))
            {
                continue;
            }

            profiles.Add(profile);
        }

        foreach (var profile in profiles)
        {
            try
            {
                var profiled = cachedWorkbook is not null && _manualImportService is PurchaseManualImportService concrete
                    ? concrete.Inspect(
                        cachedWorkbook,
                        sourcePath,
                        profile.Mapping,
                        profile.SheetName,
                        profile.HeaderRow,
                        profile.DataStartRow)
                    : _manualImportService.Inspect(
                        sourcePath,
                        profile.Mapping,
                        profile.SheetName,
                        profile.HeaderRow,
                        profile.DataStartRow);

                if (!profiled.HeaderDetected ||
                    !profiled.IsComplete ||
                    !profiled.HeaderSignature.Equals(profile.HeaderSignature, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return new PurchaseProfileResolution(profile, profiled, RequiresManualReview: false);
            }
            catch
            {
                // A profile from another workbook format may reference a worksheet absent in this workbook.
            }
        }

        var requiresManualReview =
            !first.HeaderDetected ||
            !first.IsComplete ||
            first.UnmappedImportantHeaders.Count > 0 ||
            first.NeedsManualMappingReview;

        return new PurchaseProfileResolution(null, first, requiresManualReview);
    }

    public PurchaseUnifiedExecutionResult ExecuteImport(
        long clientId,
        string clientGstin,
        string companyName,
        string financialYear,
        string sourcePath,
        PurchaseManualInspection inspection,
        IReadOnlyDictionary<string, string>? mappingOverride = null,
        string? defaultGstTreatmentOverride = null,
        string? selectedSheetName = null,
        int? selectedHeaderRow = null,
        int? selectedDataStartRow = null,
        bool replaceAllExisting = false,
        bool replaceSourceRows = false,
        bool saveProfile = false,
        string? profileHeaderSignature = null,
        bool verifyCommittedReadBack = true,
        OpenXmlWorkbookData? cachedWorkbook = null)
    {
        var effectiveMapping = mappingOverride ?? inspection.SuggestedMapping;
        var effectiveTreatment = string.IsNullOrWhiteSpace(defaultGstTreatmentOverride)
            ? PurchaseTreatmentPolicy.NotShownInTwoB
            : defaultGstTreatmentOverride;

        // Always pin the inspected sheet when no explicit sheet override was passed so
        // multi-sheet workbooks (like GSTR2 Report + b2b) never double-import summary tabs.
        var effectiveSheet = !string.IsNullOrWhiteSpace(selectedSheetName)
            ? selectedSheetName.Trim()
            : (string.IsNullOrWhiteSpace(inspection.SheetName) ? null : inspection.SheetName.Trim());
        var effectiveHeaderRow = selectedHeaderRow ?? (inspection.HeaderRow > 0 ? inspection.HeaderRow : (int?)null);
        var effectiveDataStartRow = selectedDataStartRow ?? (inspection.DataStartRow > 0 ? inspection.DataStartRow : (int?)null);

        var result = cachedWorkbook is not null && _manualImportService is PurchaseManualImportService concrete
            ? concrete.Import(
                cachedWorkbook,
                sourcePath,
                clientId,
                clientGstin,
                companyName,
                financialYear,
                effectiveMapping,
                effectiveSheet,
                effectiveHeaderRow,
                effectiveDataStartRow,
                effectiveTreatment)
            : _manualImportService.Import(
                sourcePath,
                clientId,
                clientGstin,
                companyName,
                financialYear,
                effectiveMapping,
                effectiveSheet,
                effectiveHeaderRow,
                effectiveDataStartRow,
                effectiveTreatment);

        var stockSummary = _stockNormalizationService?.Normalize(
            clientId, financialYear, companyName, result.Records) ?? new StockNormalizationSummary();

        var inserted = _recordRepository.SaveManualImport(
            clientId,
            financialYear,
            result,
            replaceExisting: replaceAllExisting,
            replaceSourcePath: replaceAllExisting ? null : (replaceSourceRows ? result.SourcePath : null));

        var committedPurchaseRows = _recordRepository.GetRecords(clientId, financialYear);
        if (verifyCommittedReadBack && inserted > 0 && committedPurchaseRows.Count < inserted)
        {
            throw new InvalidOperationException(
                $"Purchase import committed {inserted:N0} row(s), but the durable AAH Purchase repository read-back returned only {committedPurchaseRows.Count:N0} total row(s). " +
                "AAH did not publish an empty prepared-cache success.");
        }

        if (saveProfile)
        {
            var signature = !string.IsNullOrWhiteSpace(profileHeaderSignature)
                ? profileHeaderSignature
                : (!string.IsNullOrWhiteSpace(result.HeaderSignature) ? result.HeaderSignature : inspection.HeaderSignature);
            if (!string.IsNullOrWhiteSpace(signature))
            {
                _mappingRepository.Save(clientId, financialYear, new PurchaseMappingProfile
                {
                    HeaderSignature = signature,
                    SheetName = effectiveSheet ?? string.Empty,
                    HeaderRow = effectiveHeaderRow ?? 0,
                    DataStartRow = effectiveDataStartRow ?? 0,
                    GstTreatment = effectiveTreatment,
                    Mapping = effectiveMapping
                });
            }
        }

        return new PurchaseUnifiedExecutionResult(
            result,
            inserted,
            stockSummary,
            committedPurchaseRows.Count,
            effectiveSheet ?? string.Empty,
            effectiveHeaderRow,
            effectiveDataStartRow);
    }
}
