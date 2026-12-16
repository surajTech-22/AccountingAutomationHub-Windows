using System.IO;
using AccountingAutomationHub.Application.Imports;
using AccountingAutomationHub.Application.Masters;
using AccountingAutomationHub.Application.Sales;
using AccountingAutomationHub.Domain.Imports;
using AccountingAutomationHub.Infrastructure.Masters;
using AccountingAutomationHub.Infrastructure.Sales;
using AccountingAutomationHub.Infrastructure.Spreadsheets;

namespace AccountingAutomationHub.Desktop.Services;

public sealed record SalesProfileResolution(
    SalesMappingProfile? SavedProfile,
    SalesManualInspection Inspection,
    bool RequiresManualReview);

public sealed record SalesUnifiedExecutionResult(
    SalesManualImportResult Result,
    int InsertedRows,
    int UpdatedRateRows,
    int EmbeddedTallyMasters,
    SalesAccountingMasterSyncSummary MasterSummary,
    StockNormalizationSummary StockSummary,
    int CommittedRowCount,
    string AppliedSheetName,
    int? AppliedHeaderRow,
    int? AppliedDataStartRow);

/// <summary>
/// Single unified Sales import coordinator shared by Manual Import, Remap,
/// Auto-Import Folder, and Universal Dump pathways.
/// </summary>
public sealed class SalesUnifiedImportCoordinator
{
    internal const string Fix93SntSalesHeaderSignature =
        "EEB42DA0CA6DD4289D8B64C7CFCD9602ED198A7231BDA1F9CB420A2B9233B108";

    private readonly ISalesManualImportService _manualImportService;
    private readonly ISalesMappingRepository _mappingRepository;
    private readonly ISalesRecordRepository _recordRepository;
    private readonly IMasterRepository _masterRepository;
    private readonly SalesStockNormalizationService _stockNormalizationService;

    public SalesUnifiedImportCoordinator(
        ISalesManualImportService manualImportService,
        ISalesMappingRepository mappingRepository,
        ISalesRecordRepository recordRepository,
        IMasterRepository masterRepository,
        SalesStockNormalizationService stockNormalizationService)
    {
        _manualImportService = manualImportService;
        _mappingRepository = mappingRepository;
        _recordRepository = recordRepository;
        _masterRepository = masterRepository;
        _stockNormalizationService = stockNormalizationService;
    }

    public SalesUnifiedImportCoordinator(
        ISalesManualImportService manualImportService,
        ISalesMappingRepository mappingRepository,
        ISalesRecordRepository recordRepository,
        IMasterRepository masterRepository,
        IStockMasterRepository stockRepository,
        IActionRequiredRepository actionRepository)
        : this(
            manualImportService,
            mappingRepository,
            recordRepository,
            masterRepository,
            new SalesStockNormalizationService(stockRepository, actionRepository))
    {
    }

    public SalesManualInspection InspectInitial(
        string sourcePath,
        OpenXmlWorkbookData? cachedWorkbook = null) =>
        cachedWorkbook is not null && _manualImportService is SalesManualImportService concrete
            ? concrete.Inspect(cachedWorkbook, sourcePath)
            : _manualImportService.Inspect(sourcePath);

    public SalesProfileResolution ResolveProfileAndInspect(
        long clientId,
        string financialYear,
        string sourcePath,
        OpenXmlWorkbookData? cachedWorkbook = null,
        SalesManualInspection? initialInspection = null,
        bool useSavedProfiles = true)
    {
        var first = initialInspection ?? InspectInitial(sourcePath, cachedWorkbook);
        if (first.IsTallyRateSummaryMapping)
            return new SalesProfileResolution(null, first, RequiresManualReview: false);

        if (!useSavedProfiles)
        {
            var reviewNoProfile =
                !first.HeaderDetected ||
                !first.IsComplete ||
                first.UnmappedImportantHeaders.Count > 0 ||
                first.NeedsManualMappingReview;
            return new SalesProfileResolution(null, first, reviewNoProfile);
        }

        var profiles = new List<SalesMappingProfile>();
        var exact = string.IsNullOrWhiteSpace(first.HeaderSignature)
            ? null
            : _mappingRepository.GetProfile(clientId, financialYear, first.HeaderSignature);
        if (exact is not null)
        {
            if (IsFix93StaleSalesRegisterProfile(exact.HeaderSignature, exact.Mapping))
                _mappingRepository.Delete(clientId, financialYear, exact.HeaderSignature);
            else
                profiles.Add(exact);
        }

        foreach (var profile in _mappingRepository.GetReusableProfiles(clientId, financialYear))
        {
            if (IsFix93StaleSalesRegisterProfile(profile.HeaderSignature, profile.Mapping))
                continue;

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
                var profiled = cachedWorkbook is not null && _manualImportService is SalesManualImportService concrete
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

                return new SalesProfileResolution(profile, profiled, RequiresManualReview: false);
            }
            catch
            {
                // A profile saved for another workbook format may reference a sheet absent in this file.
            }
        }

        var requiresManualReview =
            !first.HeaderDetected ||
            !first.IsComplete ||
            first.UnmappedImportantHeaders.Count > 0 ||
            first.NeedsManualMappingReview;

        return new SalesProfileResolution(null, first, requiresManualReview);
    }

    public SalesUnifiedExecutionResult ExecuteImport(
        long clientId,
        string clientGstin,
        string companyName,
        string financialYear,
        string sourcePath,
        SalesManualInspection inspection,
        IReadOnlyDictionary<string, string>? mappingOverride = null,
        string? gstTreatmentOverride = null,
        string? taxColumnModeOverride = null,
        string? selectedSheetName = null,
        int? selectedHeaderRow = null,
        int? selectedDataStartRow = null,
        bool replaceAllExisting = false,
        bool replaceSourceRows = false,
        bool saveProfile = false,
        string? profileHeaderSignature = null,
        bool verifyCommittedReadBack = true,
        OpenXmlWorkbookData? cachedWorkbook = null,
        string? precomputedSourceHash = null)
    {
        if (inspection.IsTallyRateSummaryMapping)
        {
            var emptyMapping = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var rateResult = cachedWorkbook is not null && _manualImportService is SalesManualImportService concreteRate
                ? concreteRate.Import(
                    cachedWorkbook,
                    sourcePath,
                    clientId,
                    clientGstin,
                    companyName,
                    financialYear,
                    emptyMapping,
                    "LOCAL",
                    "SINGLE",
                    precomputedSourceHash ?? string.Empty)
                : _manualImportService.Import(
                    sourcePath,
                    clientId,
                    clientGstin,
                    companyName,
                    financialYear,
                    emptyMapping,
                    "LOCAL",
                    "SINGLE");

            var updatedRateRows = _recordRepository.ApplyTallySalesRegisterRateMappings(
                clientId, financialYear, rateResult.RateMappings, rateResult.SourcePath, rateResult.SourceHash);
            var summaryRows = 0;
            if (updatedRateRows == 0 && rateResult.Records.Count > 0)
            {
                summaryRows = _recordRepository.SaveManualImport(
                    clientId,
                    financialYear,
                    rateResult,
                    replaceExisting: false,
                    replaceSourcePath: rateResult.SourcePath);
            }

            var rateCommittedCount = _recordRepository.GetRecords(clientId, financialYear).Count;
            return new SalesUnifiedExecutionResult(
                rateResult,
                summaryRows,
                updatedRateRows,
                EmbeddedTallyMasters: 0,
                new SalesAccountingMasterSyncSummary(),
                new StockNormalizationSummary(),
                rateCommittedCount,
                inspection.SheetName,
                inspection.HeaderRow > 0 ? inspection.HeaderRow : null,
                inspection.DataStartRow > 0 ? inspection.DataStartRow : null);
        }

        var effectiveMapping = mappingOverride ?? inspection.SuggestedMapping;
        var effectiveGstTreatment = string.IsNullOrWhiteSpace(gstTreatmentOverride) ? "AUTO" : gstTreatmentOverride;
        var effectiveTaxColumnMode = string.IsNullOrWhiteSpace(taxColumnModeOverride) ? "SINGLE" : taxColumnModeOverride;

        var effectiveSheet = !string.IsNullOrWhiteSpace(selectedSheetName)
            ? selectedSheetName.Trim()
            : (string.IsNullOrWhiteSpace(inspection.SheetName) ? null : inspection.SheetName.Trim());
        var effectiveHeaderRow = selectedHeaderRow ?? (inspection.HeaderRow > 0 ? inspection.HeaderRow : (int?)null);
        var effectiveDataStartRow = selectedDataStartRow ?? (inspection.DataStartRow > 0 ? inspection.DataStartRow : (int?)null);

        var result = cachedWorkbook is not null && _manualImportService is SalesManualImportService concrete
            ? concrete.Import(
                cachedWorkbook,
                sourcePath,
                clientId,
                clientGstin,
                companyName,
                financialYear,
                effectiveMapping,
                effectiveGstTreatment,
                effectiveTaxColumnMode,
                precomputedSourceHash ?? string.Empty,
                effectiveSheet,
                effectiveHeaderRow,
                effectiveDataStartRow)
            : _manualImportService.Import(
                sourcePath,
                clientId,
                clientGstin,
                companyName,
                financialYear,
                effectiveMapping,
                effectiveGstTreatment,
                effectiveTaxColumnMode,
                effectiveSheet,
                effectiveHeaderRow,
                effectiveDataStartRow);

        var embeddedTallyMasters = 0;
        if (Path.GetExtension(sourcePath).Equals(".xml", StringComparison.OrdinalIgnoreCase))
        {
            var parsedMasters = new TallyMasterImportService().Parse(sourcePath, clientId, financialYear, companyName);
            var accountingMasters = parsedMasters.Records
                .Where(master => master.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase) ||
                                 master.Type.Equals("Group", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            embeddedTallyMasters = _masterRepository.Upsert(clientId, financialYear, accountingMasters, markUserEdited: false);
        }

        var masterSummary = new SalesAccountingMasterSyncService(_masterRepository).Ensure(
            clientId, financialYear, companyName, result.Records);
        var stockSummary = _stockNormalizationService.Normalize(
            clientId, financialYear, companyName, result.Records);

        var inserted = _recordRepository.SaveManualImport(
            clientId,
            financialYear,
            result,
            replaceExisting: replaceAllExisting,
            replaceSourcePath: replaceAllExisting ? null : (replaceSourceRows ? result.SourcePath : null));

        var committedSalesRows = _recordRepository.GetRecords(clientId, financialYear);
        if (verifyCommittedReadBack && inserted > 0 && committedSalesRows.Count < inserted)
        {
            throw new InvalidOperationException(
                $"Sales import committed {inserted:N0} row(s), but the durable AAH Sales repository read-back returned only {committedSalesRows.Count:N0} total row(s). " +
                "AAH did not publish an empty prepared-cache success.");
        }

        if (saveProfile)
        {
            var signature = !string.IsNullOrWhiteSpace(profileHeaderSignature)
                ? profileHeaderSignature
                : (!string.IsNullOrWhiteSpace(result.HeaderSignature) ? result.HeaderSignature : inspection.HeaderSignature);
            if (!string.IsNullOrWhiteSpace(signature))
            {
                _mappingRepository.SaveProfile(clientId, financialYear, new SalesMappingProfile
                {
                    HeaderSignature = signature,
                    SheetName = effectiveSheet ?? string.Empty,
                    HeaderRow = effectiveHeaderRow ?? 0,
                    DataStartRow = effectiveDataStartRow ?? 0,
                    GstTreatment = effectiveGstTreatment,
                    TaxColumnMode = effectiveTaxColumnMode,
                    Mapping = effectiveMapping
                });
            }
        }

        return new SalesUnifiedExecutionResult(
            result,
            inserted,
            UpdatedRateRows: 0,
            embeddedTallyMasters,
            masterSummary,
            stockSummary,
            committedSalesRows.Count,
            effectiveSheet ?? string.Empty,
            effectiveHeaderRow,
            effectiveDataStartRow);
    }

    internal static bool IsFix93StaleSalesRegisterProfile(
        string headerSignature,
        IReadOnlyDictionary<string, string>? savedMapping)
    {
        if (!headerSignature.Equals(Fix93SntSalesHeaderSignature, StringComparison.OrdinalIgnoreCase) ||
            savedMapping is null)
            return false;

        return savedMapping.Any(pair =>
            SalesManualFieldCatalog.Normalize(pair.Key).Equals("RATE", StringComparison.OrdinalIgnoreCase) &&
            pair.Value.Equals("Rate", StringComparison.OrdinalIgnoreCase));
    }
}
