using System.Globalization;
using AccountingAutomationHub.Application.Clients;
using AccountingAutomationHub.Application.Purchases;
using AccountingAutomationHub.Application.Sales;
using AccountingAutomationHub.Application.Settings;
using AccountingAutomationHub.Desktop.Models;
using AccountingAutomationHub.Domain.Banking;
using AccountingAutomationHub.Domain.Clients;
using AccountingAutomationHub.Domain.Common;
using AccountingAutomationHub.Domain.Finance;
using AccountingAutomationHub.Domain.Governance;
using AccountingAutomationHub.Domain.Journals;
using AccountingAutomationHub.Domain.Masters;
using AccountingAutomationHub.Domain.Purchases;
using AccountingAutomationHub.Domain.Sales;
using AccountingAutomationHub.Infrastructure.Banking;
using AccountingAutomationHub.Infrastructure.Clients;
using AccountingAutomationHub.Infrastructure.Finance;
using AccountingAutomationHub.Infrastructure.Governance;
using AccountingAutomationHub.Infrastructure.Journals;
using AccountingAutomationHub.Infrastructure.Masters;
using AccountingAutomationHub.Infrastructure.Persistence;
using AccountingAutomationHub.Infrastructure.Purchases;
using AccountingAutomationHub.Infrastructure.Sales;
using AccountingAutomationHub.Infrastructure.Settings;

namespace AccountingAutomationHub.Desktop.Services;

public sealed record PreviousFyCarryForwardOptions(
    bool IncludeMastersAndStock = true,
    bool IncludeBankAccountsAndMappings = true,
    bool IncludePartyAndModuleMappings = true,
    bool IncludePortalCredentialsAndAccess = true);

public sealed record GroupPyBatchPlanItem(
    ClientProfile SourceClient,
    string SourceFolderId,
    string GroupPath,
    string SourceFy,
    string TargetFy,
    bool IsEligible,
    string StatusText);

public sealed record GroupPyBatchImportSummary(
    int CreatedCount,
    int SkippedExistingCount,
    int FailedCount,
    int TotalCarriedItems,
    IReadOnlyList<ClientProfile> CreatedClients,
    IReadOnlyList<string> Errors);

public sealed record PreviousFyCarryForwardResult(
    ClientProfile SourceClient,
    int AccountingMasters,
    int StockItems,
    int Units,
    int SimpleMasters,
    int ItemAliases,
    int UnitMappings,
    int QuantityConversions,
    int UnitProfiles,
    int BankAccounts,
    int BankLedgerMappings,
    int PartyLedgerRules,
    int MobilePartyAliases,
    int SalesMappingProfiles,
    int PurchaseMappingProfiles,
    bool JournalSettingsCopied,
    int JournalLedgerMappings,
    bool CashSettingsCopied,
    int FixedAssetMappings,
    bool FixedAssetDepSettingsCopied,
    int RecurringProfiles,
    int PortalCredentials,
    int UserAccessGrants,
    bool LanAvailabilityCarried,
    int ManualHolidaysCarried)
{
    public int TotalItemsCarried =>
        AccountingMasters + StockItems + Units + SimpleMasters + ItemAliases + UnitMappings +
        QuantityConversions + UnitProfiles + BankAccounts + BankLedgerMappings + PartyLedgerRules +
        MobilePartyAliases + SalesMappingProfiles + PurchaseMappingProfiles +
        (JournalSettingsCopied ? 1 : 0) + JournalLedgerMappings +
        (CashSettingsCopied ? 1 : 0) + FixedAssetMappings + (FixedAssetDepSettingsCopied ? 1 : 0) +
        RecurringProfiles + PortalCredentials + UserAccessGrants + (LanAvailabilityCarried ? 1 : 0) +
        ManualHolidaysCarried;

    public string BuildSummaryText()
    {
        var parts = new List<string>();
        var mastersTotal = AccountingMasters + StockItems + Units + SimpleMasters + ItemAliases + UnitMappings + QuantityConversions + UnitProfiles;
        if (mastersTotal > 0)
            parts.Add($"{AccountingMasters:N0} Masters, {StockItems:N0} Stock Items, {Units:N0} Units, {ItemAliases + UnitMappings + QuantityConversions + UnitProfiles:N0} Stock rules/aliases");
        if (BankAccounts > 0 || BankLedgerMappings > 0)
            parts.Add($"{BankAccounts:N0} Bank Account(s), {BankLedgerMappings:N0} Bank rule(s)");
        if (PartyLedgerRules > 0 || MobilePartyAliases > 0)
            parts.Add($"{PartyLedgerRules:N0} Party rule(s), {MobilePartyAliases:N0} Mobile alias(es)");
        if (SalesMappingProfiles > 0 || PurchaseMappingProfiles > 0)
            parts.Add($"{SalesMappingProfiles:N0} Sales & {PurchaseMappingProfiles:N0} Purchase header map(s)");
        if (JournalSettingsCopied || JournalLedgerMappings > 0 || CashSettingsCopied)
            parts.Add($"{(JournalSettingsCopied ? "GST Journal settings + " : "")}{JournalLedgerMappings:N0} Journal map(s){(CashSettingsCopied ? " + Cash defaults" : "")}");
        if (FixedAssetMappings > 0 || FixedAssetDepSettingsCopied || RecurringProfiles > 0)
            parts.Add($"{FixedAssetMappings:N0} FA map(s), {RecurringProfiles:N0} recurring profile(s)");
        if (PortalCredentials > 0 || UserAccessGrants > 0 || LanAvailabilityCarried || ManualHolidaysCarried > 0)
            parts.Add($"{PortalCredentials:N0} portal login(s), {UserAccessGrants:N0} user access grant(s){(LanAvailabilityCarried ? ", LAN enabled" : "")}{(ManualHolidaysCarried > 0 ? $", {ManualHolidaysCarried:N0} holiday(s)" : "")}");

        return parts.Count == 0
            ? $"Previous FY profile checked ({SourceClient.ClientCode} · FY {SourceClient.FinancialYear}); no extra carry-forward items needed."
            : $"Carried forward from {SourceClient.ClientCode} · FY {SourceClient.FinancialYear}: " + string.Join(" · ", parts) + ".";
    }
}

/// <summary>
/// Carries forward ALL reusable Masters, Stock, Bank Account setup, Ledger/Party/Header mappings,
/// Journal/Cash/Fixed Asset settings, recurring templates, Portal Credentials, schedule rules, and
/// LAN access from a Previous FY Client into a newly created (or active) target Client/FY.
///
/// Strict Safety Guarantee: prior-year transactions (Bank, Sales, Purchase, Cash, Journal, GST),
/// opening balances, live Tally MASTERIDs/GUIDs, Tally company links, and Automation Folder links
/// are NEVER copied into the new Financial Year.
/// </summary>
public sealed class ClientPreviousFyCarryForwardService
{
    private readonly SqliteClientRepository _clientRepository;
    private readonly SqliteMasterRepository _masterRepository;
    private readonly SqliteStockMasterRepository _stockMasterRepository;
    private readonly SqliteBankingRepository _bankingRepository;
    private readonly SqlitePartyLedgerMappingRepository _partyMappingRepository;
    private readonly SqliteSalesMappingRepository _salesMappingRepository;
    private readonly SqlitePurchaseMappingRepository _purchaseMappingRepository;
    private readonly SqliteJournalRepository _journalRepository;
    private readonly SqliteFinanceControlRepository _financeRepository;
    private readonly SqliteGovernanceRepository _governanceRepository;
    private readonly IApplicationPreferenceRepository _preferenceRepository;

    public ClientPreviousFyCarryForwardService(
        SqliteClientRepository? clientRepository = null,
        SqliteMasterRepository? masterRepository = null,
        SqliteStockMasterRepository? stockMasterRepository = null,
        SqliteBankingRepository? bankingRepository = null,
        SqlitePartyLedgerMappingRepository? partyMappingRepository = null,
        SqliteSalesMappingRepository? salesMappingRepository = null,
        SqlitePurchaseMappingRepository? purchaseMappingRepository = null,
        SqliteJournalRepository? journalRepository = null,
        SqliteFinanceControlRepository? financeRepository = null,
        SqliteGovernanceRepository? governanceRepository = null,
        IApplicationPreferenceRepository? preferenceRepository = null)
    {
        var dbPath = ApplicationDataPaths.DatabasePath;
        var cs = $"Data Source={dbPath};Pooling=False;";
        _clientRepository = clientRepository ?? new SqliteClientRepository(dbPath);
        _masterRepository = masterRepository ?? new SqliteMasterRepository(cs);
        _stockMasterRepository = stockMasterRepository ?? new SqliteStockMasterRepository();
        _bankingRepository = bankingRepository ?? new SqliteBankingRepository(cs);
        _partyMappingRepository = partyMappingRepository ?? new SqlitePartyLedgerMappingRepository(dbPath);
        _salesMappingRepository = salesMappingRepository ?? new SqliteSalesMappingRepository();
        _purchaseMappingRepository = purchaseMappingRepository ?? new SqlitePurchaseMappingRepository();
        _journalRepository = journalRepository ?? new SqliteJournalRepository();
        _financeRepository = financeRepository ?? new SqliteFinanceControlRepository();
        _governanceRepository = governanceRepository ?? new SqliteGovernanceRepository();
        _preferenceRepository = preferenceRepository ?? new SqliteApplicationPreferenceRepository();
    }

    public PreviousFyCarryForwardResult CarryForwardFromImmediatePreviousFy(
        ClientProfile target,
        PreviousFyCarryForwardOptions? options = null)
    {
        if (target.Id <= 0 || string.IsNullOrWhiteSpace(target.FinancialYear))
            throw new InvalidOperationException("Select a saved Client / Financial Year first.");

        _clientRepository.Initialize();
        var prevFy = PreviousFinancialYear(target.FinancialYear);
        var source = ResolveSource(target, prevFy)
            ?? throw new InvalidOperationException(
                $"No matching Previous FY Client was found for FY {prevFy}. " +
                "Create/import the Previous FY Client profile first, then retry.");

        return CarryForward(source, target, options);
    }

    public PreviousFyCarryForwardResult CarryForward(
        ClientProfile source,
        ClientProfile target,
        PreviousFyCarryForwardOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        if (source.Id <= 0 || target.Id <= 0 || source.Id == target.Id)
            throw new InvalidOperationException("Previous FY carry-forward requires distinct saved source and target Client/FY records.");

        var opts = options ?? new PreviousFyCarryForwardOptions();

        // 1. Accounting Masters, Stock Items, Units, Categories/Godowns/Cost Centres & Stock rules
        var accountingMasters = 0;
        var stockItems = 0;
        var units = 0;
        var simpleMasters = 0;
        var itemAliases = 0;
        var unitMappings = 0;
        var quantityConversions = 0;
        var unitProfiles = 0;
        if (opts.IncludeMastersAndStock)
        {
            _masterRepository.Initialize();
            _stockMasterRepository.Initialize();
            var masterService = new PreviousFinancialYearMasterImportService(_clientRepository, _masterRepository, _stockMasterRepository);
            var mr = masterService.ImportFromSource(target, source);
            accountingMasters = mr.AccountingMasters;
            stockItems = mr.StockItems;
            units = mr.Units;
            simpleMasters = mr.SimpleMasters;
            itemAliases = mr.ItemAliases;
            unitMappings = mr.UnitMappings;
            quantityConversions = mr.QuantityConversions;
            unitProfiles = mr.UnitProfiles;
        }

        // 2. Bank Accounts (metadata + LedgerName, NO balances/Tally IDs) & Confirmed Bank Ledger Mappings
        var bankAccounts = 0;
        var bankLedgerMappings = 0;
        if (opts.IncludeBankAccountsAndMappings)
        {
            try
            {
                _bankingRepository.Initialize();
                var existingTargetAccounts = _bankingRepository.GetAccounts(target.Id, target.FinancialYear);
                var existingKeys = existingTargetAccounts
                    .Select(a => $"{AccountingText.DuplicateKey(a.BankName)}|{AccountingText.DuplicateKey(a.AccountNumber)}|{AccountingText.DuplicateKey(a.AccountType)}")
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                foreach (var srcAcct in _bankingRepository.GetAccounts(source.Id, source.FinancialYear))
                {
                    var key = $"{AccountingText.DuplicateKey(srcAcct.BankName)}|{AccountingText.DuplicateKey(srcAcct.AccountNumber)}|{AccountingText.DuplicateKey(srcAcct.AccountType)}";
                    if (!existingKeys.Contains(key))
                    {
                        _bankingRepository.UpsertAccount(new BankAccountRecord
                        {
                            ClientId = target.Id,
                            FinancialYear = target.FinancialYear,
                            BankName = srcAcct.BankName,
                            AccountNumber = srcAcct.AccountNumber,
                            AccountType = srcAcct.AccountType,
                            BranchName = srcAcct.BranchName,
                            IfscCode = srcAcct.IfscCode,
                            OdLimit = srcAcct.OdLimit,
                            DrawingPower = srcAcct.DrawingPower,
                            LedgerName = srcAcct.LedgerName,
                            // Never carry PY Tally bindings or balances into a new FY.
                            TallyLedgerMasterId = string.Empty,
                            TallyLedgerGuid = string.Empty,
                            TallyLedgerAlterId = 0,
                            TallyLedgerVerifiedName = string.Empty
                        });
                        existingKeys.Add(key);
                        bankAccounts++;
                    }
                }

                var existingBankMaps = _bankingRepository.GetLedgerMappings(target.Id, target.FinancialYear, pendingOnly: false)
                    .Select(m => BankMappingKey(m))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                foreach (var srcMap in _bankingRepository.GetLedgerMappings(source.Id, source.FinancialYear, pendingOnly: false))
                {
                    if (!srcMap.Status.Equals("Mapped", StringComparison.OrdinalIgnoreCase) &&
                        string.IsNullOrWhiteSpace(srcMap.LedgerName))
                        continue;

                    var clonedMap = new BankLedgerMapping
                    {
                        ClientId = target.Id,
                        FinancialYear = target.FinancialYear,
                        BankFilter = srcMap.BankFilter,
                        VoucherType = srcMap.VoucherType,
                        SummaryName = srcMap.SummaryName,
                        NarrationPattern = srcMap.NarrationPattern,
                        SourceLedgerName = srcMap.SourceLedgerName,
                        LedgerName = srcMap.LedgerName,
                        MasterGroup = srcMap.MasterGroup,
                        MatchCount = 0,
                        PaymentMatchCount = 0,
                        ReceiptMatchCount = 0,
                        Status = "Mapped"
                    };
                    var mapKey = BankMappingKey(clonedMap);
                    if (existingBankMaps.Contains(mapKey)) continue;

                    _bankingRepository.UpsertLedgerMapping(clonedMap);
                    existingBankMaps.Add(mapKey);
                    bankLedgerMappings++;
                }
            }
            catch { }
        }

        // 3. Party Ledger Rules, Mobile Aliases, Sales/Purchase Profiles, Journal/Cash/FA Settings & Recurring Profiles
        var partyLedgerRules = 0;
        var mobilePartyAliases = 0;
        var salesMappingProfiles = 0;
        var purchaseMappingProfiles = 0;
        var journalSettingsCopied = false;
        var journalLedgerMappings = 0;
        var cashSettingsCopied = false;
        var fixedAssetMappings = 0;
        var fixedAssetDepSettingsCopied = false;
        var recurringProfiles = 0;

        if (opts.IncludePartyAndModuleMappings)
        {
            try
            {
                _partyMappingRepository.Initialize();
                foreach (var module in new[] { GstAccountLedgerModules.Purchase, GstAccountLedgerModules.Sales })
                {
                    var srcRules = _partyMappingRepository.GetRules(source.Id, source.FinancialYear, module);
                    if (srcRules.Count == 0) continue;

                    var existingKeys = _partyMappingRepository.GetRules(target.Id, target.FinancialYear, module)
                        .Select(r => $"{r.SourceNormalizedKey}|{r.SourceGstin}")
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    var toCarry = srcRules
                        .Where(r => !existingKeys.Contains($"{r.SourceNormalizedKey}|{r.SourceGstin}"))
                        .Select(r => r with
                        {
                            Id = 0,
                            ClientId = target.Id,
                            FinancialYear = target.FinancialYear,
                            TargetTallyMasterId = string.Empty,
                            UpdatedUtc = DateTime.UtcNow
                        })
                        .ToArray();

                    if (toCarry.Length > 0)
                    {
                        _partyMappingRepository.SaveRules(target.Id, target.FinancialYear, module, toCarry);
                        partyLedgerRules += toCarry.Length;
                    }
                }
            }
            catch { }

            try
            {
                mobilePartyAliases = MobileSupplierMemoryStore.CarryForwardPartyNameAliases(
                    source.Id, source.FinancialYear, target.Id, target.FinancialYear);
            }
            catch { }

            try
            {
                _salesMappingRepository.Initialize();
                var existingSalesSigs = _salesMappingRepository.GetAllProfiles(target.Id, target.FinancialYear)
                    .Select(p => p.HeaderSignature)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var profile in _salesMappingRepository.GetAllProfiles(source.Id, source.FinancialYear))
                {
                    if (string.IsNullOrWhiteSpace(profile.HeaderSignature) || existingSalesSigs.Contains(profile.HeaderSignature))
                        continue;
                    _salesMappingRepository.SaveProfile(target.Id, target.FinancialYear, new SalesMappingProfile
                    {
                        HeaderSignature = profile.HeaderSignature,
                        SheetName = profile.SheetName,
                        HeaderRow = profile.HeaderRow,
                        DataStartRow = profile.DataStartRow,
                        GstTreatment = profile.GstTreatment,
                        TaxColumnMode = profile.TaxColumnMode,
                        Mapping = new Dictionary<string, string>(profile.Mapping, StringComparer.OrdinalIgnoreCase)
                    });
                    existingSalesSigs.Add(profile.HeaderSignature);
                    salesMappingProfiles++;
                }
            }
            catch { }

            try
            {
                _purchaseMappingRepository.Initialize();
                var existingPurchaseSigs = _purchaseMappingRepository.GetAll(target.Id, target.FinancialYear)
                    .Select(p => p.HeaderSignature)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var profile in _purchaseMappingRepository.GetAll(source.Id, source.FinancialYear))
                {
                    if (string.IsNullOrWhiteSpace(profile.HeaderSignature) || existingPurchaseSigs.Contains(profile.HeaderSignature))
                        continue;
                    _purchaseMappingRepository.Save(target.Id, target.FinancialYear, new PurchaseMappingProfile
                    {
                        HeaderSignature = profile.HeaderSignature,
                        SheetName = profile.SheetName,
                        HeaderRow = profile.HeaderRow,
                        DataStartRow = profile.DataStartRow,
                        GstTreatment = profile.GstTreatment,
                        Mapping = new Dictionary<string, string>(profile.Mapping, StringComparer.OrdinalIgnoreCase)
                    });
                    existingPurchaseSigs.Add(profile.HeaderSignature);
                    purchaseMappingProfiles++;
                }
            }
            catch { }

            try
            {
                _journalRepository.Initialize();
                var srcJ = _journalRepository.GetSettings(source.Id, source.FinancialYear);
                var tgtJ = _journalRepository.GetSettings(target.Id, target.FinancialYear);
                var srcHasCustomJournal = srcJ.UpdatedUtc != default;
                var tgtIsPristine = tgtJ.UpdatedUtc == default;
                if (srcHasCustomJournal && tgtIsPristine)
                {
                    _journalRepository.SaveSettings(new JournalGenerationSettings
                    {
                        ClientId = target.Id,
                        FinancialYear = target.FinancialYear,
                        FilingFrequency = srcJ.FilingFrequency,
                        SettlementLedgerMode = srcJ.SettlementLedgerMode,
                        BalanceType = srcJ.BalanceType,
                        SingleSettlementLedger = srcJ.SingleSettlementLedger,
                        IgstSettlementLedger = srcJ.IgstSettlementLedger,
                        CgstSettlementLedger = srcJ.CgstSettlementLedger,
                        SgstSettlementLedger = srcJ.SgstSettlementLedger,
                        TemporaryRcmIgstLedger = srcJ.TemporaryRcmIgstLedger,
                        TemporaryRcmCgstLedger = srcJ.TemporaryRcmCgstLedger,
                        TemporaryRcmSgstLedger = srcJ.TemporaryRcmSgstLedger,
                        RcmExpenseIgstLedger = srcJ.RcmExpenseIgstLedger,
                        RcmExpenseCgstLedger = srcJ.RcmExpenseCgstLedger,
                        RcmExpenseSgstLedger = srcJ.RcmExpenseSgstLedger,
                        NilSalesPeriods = "|",
                        NilSalesConflicts = "|",
                        OpeningBooksBalance = 0m,
                        UpdatedUtc = DateTime.UtcNow
                    });
                    journalSettingsCopied = true;
                }

                var srcResolved = _journalRepository.GetLedgerMappings(source.Id, source.FinancialYear, pendingOnly: false)
                    .Where(m => m.Status.Equals("Resolved", StringComparison.OrdinalIgnoreCase) &&
                                !string.IsNullOrWhiteSpace(m.LedgerName) &&
                                !string.IsNullOrWhiteSpace(m.MasterGroup))
                    .ToArray();
                if (srcResolved.Length > 0)
                {
                    var tgtMapDict = _journalRepository.GetLedgerMappings(target.Id, target.FinancialYear, pendingOnly: false)
                        .ToDictionary(m => m.LedgerName, StringComparer.OrdinalIgnoreCase);
                    var toInsert = srcResolved
                        .Where(m => !tgtMapDict.ContainsKey(m.LedgerName))
                        .Select(m => m.LedgerName)
                        .ToArray();
                    if (toInsert.Length > 0)
                    {
                        _journalRepository.UpsertPendingLedgerMappings(target.Id, target.FinancialYear, toInsert);
                        var reloaded = _journalRepository.GetLedgerMappings(target.Id, target.FinancialYear, pendingOnly: false)
                            .ToDictionary(m => m.LedgerName, StringComparer.OrdinalIgnoreCase);
                        foreach (var srcMap in srcResolved)
                        {
                            if (!reloaded.TryGetValue(srcMap.LedgerName, out var tgtRow)) continue;
                            if (tgtRow.Status.Equals("Resolved", StringComparison.OrdinalIgnoreCase) &&
                                !string.IsNullOrWhiteSpace(tgtRow.MasterGroup))
                                continue;
                            _journalRepository.ResolveLedgerMapping(tgtRow.PersistentId, srcMap.MasterGroup);
                            journalLedgerMappings++;
                        }
                    }
                }
            }
            catch { }

            try
            {
                _bankingRepository.Initialize();
                var srcCash = _bankingRepository.GetCashSettings(source.Id, source.FinancialYear);
                var tgtCash = _bankingRepository.GetCashSettings(target.Id, target.FinancialYear);
                var srcCustomCash = !srcCash.LayoutMode.Equals("Debit-Credit", StringComparison.OrdinalIgnoreCase) ||
                                    !srcCash.DefaultCommonLedger.Equals("Cash", StringComparison.OrdinalIgnoreCase);
                var tgtDefaultCash = tgtCash.UpdatedUtc == default && tgtCash.OpeningBalance == 0m;
                if (srcCustomCash && tgtDefaultCash)
                {
                    _bankingRepository.SaveCashSettings(new CashEntrySettings
                    {
                        ClientId = target.Id,
                        FinancialYear = target.FinancialYear,
                        LayoutMode = srcCash.LayoutMode,
                        DefaultCommonLedger = srcCash.DefaultCommonLedger,
                        OpeningBalance = 0m
                    });
                    cashSettingsCopied = true;
                }
            }
            catch { }

            try
            {
                _financeRepository.Initialize();
                var existingFaKeys = _financeRepository.GetFixedAssetPostingLedgerMappings(target.Id, target.FinancialYear)
                    .Select(x => AccountingText.DuplicateKey(x.AssetLedgerName))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var faMap in _financeRepository.GetFixedAssetPostingLedgerMappings(source.Id, source.FinancialYear))
                {
                    var key = AccountingText.DuplicateKey(faMap.AssetLedgerName);
                    if (key.Length == 0 || existingFaKeys.Contains(key)) continue;
                    _financeRepository.SaveFixedAssetPostingLedgerMapping(new FixedAssetPostingLedgerMappingRecord
                    {
                        ClientId = target.Id,
                        FinancialYear = target.FinancialYear,
                        AssetLedgerName = faMap.AssetLedgerName,
                        AssetLedgerMasterId = string.Empty,
                        AccumulatedLedgerName = faMap.AccumulatedLedgerName,
                        AccumulatedLedgerMasterId = string.Empty,
                        UpdatedUtc = DateTime.UtcNow
                    });
                    existingFaKeys.Add(key);
                    fixedAssetMappings++;
                }

                var srcDep = _financeRepository.GetFixedAssetDepreciationSettings(source.Id, source.FinancialYear);
                var tgtDep = _financeRepository.GetFixedAssetDepreciationSettings(target.Id, target.FinancialYear);
                if (srcDep.UpdatedUtc != default && tgtDep.UpdatedUtc == default)
                {
                    _financeRepository.SaveFixedAssetDepreciationSettings(new FixedAssetDepreciationSettingsRecord
                    {
                        ClientId = target.Id,
                        FinancialYear = target.FinancialYear,
                        DepreciationPolicy = srcDep.DepreciationPolicy,
                        DepreciationMethod = srcDep.DepreciationMethod,
                        CommonDepreciationRate = srcDep.CommonDepreciationRate,
                        ExistingAssetCalculation = srcDep.ExistingAssetCalculation,
                        AdditionCalculation = srcDep.AdditionCalculation,
                        AdditionalDepreciationEnabled = srcDep.AdditionalDepreciationEnabled,
                        AdditionalDepreciationRate = srcDep.AdditionalDepreciationRate,
                        DepreciationPosting = srcDep.DepreciationPosting,
                        ExpenseLedgerName = srcDep.ExpenseLedgerName,
                        ExpenseLedgerMasterId = string.Empty,
                        VoucherRoundOffMode = srcDep.VoucherRoundOffMode,
                        UpdatedUtc = DateTime.UtcNow
                    });
                    fixedAssetDepSettingsCopied = true;
                }
            }
            catch { }

            try
            {
                _governanceRepository.Initialize();
                foreach (var module in new[] { "Cash", "Journal", "Banking" })
                {
                    var existingNames = _governanceRepository.GetRecurringProfiles(target.Id, target.FinancialYear, module)
                        .Select(p => AccountingText.DuplicateKey(p.ProfileName))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    foreach (var profile in _governanceRepository.GetRecurringProfiles(source.Id, source.FinancialYear, module))
                    {
                        if (!profile.IsActive) continue;
                        var key = AccountingText.DuplicateKey(profile.ProfileName);
                        if (key.Length == 0 || existingNames.Contains(key)) continue;

                        _governanceRepository.SaveRecurringProfile(new RecurringTransactionProfile
                        {
                            Id = 0,
                            ClientId = target.Id,
                            FinancialYear = target.FinancialYear,
                            Module = profile.Module,
                            ProfileName = profile.ProfileName,
                            Frequency = profile.Frequency,
                            Interval = profile.Interval,
                            StartDate = SafeAddOneYear(profile.StartDate),
                            EndDate = profile.EndDate.HasValue ? SafeAddOneYear(profile.EndDate.Value) : null,
                            NextRunDate = SafeAddOneYear(profile.NextRunDate),
                            AutoCreateAsDraft = profile.AutoCreateAsDraft,
                            TemplateJson = profile.TemplateJson,
                            IsActive = true,
                            CreatedBy = "Previous FY carry-forward"
                        });
                        existingNames.Add(key);
                        recurringProfiles++;
                    }
                }
            }
            catch { }
        }

        // 4. Portal Credentials (Windows Credential Manager), Schedule Override, Auto-Import Policy & LAN User Access
        var portalCredentials = 0;
        var userAccessGrants = 0;
        var lanAvailabilityCarried = false;
        var manualHolidaysCarried = 0;

        if (opts.IncludePortalCredentialsAndAccess)
        {
            if (OperatingSystem.IsWindows())
            {
                foreach (var portal in new[] { PortalLoginKind.Gst, PortalLoginKind.IncomeTax })
                {
                    try
                    {
                        var srcCred = PortalCredentialStore.Load(source.Id, source.FinancialYear, portal);
                        if (string.IsNullOrWhiteSpace(srcCred.UserId) && string.IsNullOrWhiteSpace(srcCred.Password))
                            continue;
                        var tgtCred = PortalCredentialStore.Load(target.Id, target.FinancialYear, portal);
                        if (!string.IsNullOrWhiteSpace(tgtCred.UserId) || !string.IsNullOrWhiteSpace(tgtCred.Password))
                            continue;
                        PortalCredentialStore.Save(target.Id, target.FinancialYear, portal, srcCred.UserId, srcCred.Password);
                        portalCredentials++;
                    }
                    catch { }
                }
            }

            try
            {
                _preferenceRepository.Initialize();
                var overrideKeySrc = $"ClientSchedule.{source.Id}.{source.FinancialYear.Trim()}.OverrideAdvancedRules";
                var overrideKeyTgt = $"ClientSchedule.{target.Id}.{target.FinancialYear.Trim()}.OverrideAdvancedRules";
                if (bool.TryParse(_preferenceRepository.Get(overrideKeySrc), out var srcOverride) && srcOverride)
                    _preferenceRepository.Set(overrideKeyTgt, "True");
            }
            catch { }

            try
            {
                var autoPolicyService = new ClientAutoImportPolicyService();
                var srcPolicy = autoPolicyService.Get(source.Id);
                if (srcPolicy.UpdatedUtc != default && !srcPolicy.Enabled)
                    autoPolicyService.Set(target.Id, false);
            }
            catch { }

            try
            {
                _governanceRepository.Initialize();
                if (_governanceRepository.IsClientLanAvailable(source.Id) && !_governanceRepository.IsClientLanAvailable(target.Id))
                {
                    _governanceRepository.SetClientLanAvailable(target.Id, true);
                    lanAvailabilityCarried = true;
                }

                var now = DateTime.UtcNow;
                foreach (var user in _governanceRepository.GetUsers())
                {
                    if (!user.IsActive) continue;
                    if (!_governanceRepository.HasExplicitClientAccess(user.WindowsUserName, source.Id, source.FinancialYear))
                        continue;
                    var expiry = _governanceRepository.GetUserClientAccessExpiry(user.WindowsUserName, source.Id, source.FinancialYear);
                    if (expiry.HasValue && expiry.Value <= now) continue;
                    if (_governanceRepository.HasExplicitClientAccess(user.WindowsUserName, target.Id, target.FinancialYear))
                        continue;

                    _governanceRepository.SetUserClientAccess(user.WindowsUserName, target.Id, target.FinancialYear, true, expiry);
                    userAccessGrants++;
                }
            }
            catch { }
        }

        AutomationDiagnosticLog.Write(
            "PREVIOUS-FY-CARRYFORWARD",
            BuildResultLog(source, target, accountingMasters, stockItems, bankAccounts, bankLedgerMappings, partyLedgerRules,
                mobilePartyAliases, salesMappingProfiles, purchaseMappingProfiles, journalSettingsCopied,
                journalLedgerMappings, cashSettingsCopied, fixedAssetMappings, recurringProfiles, portalCredentials,
                userAccessGrants),
            $"{target.ClientCode}|{target.FinancialYear}");

        return new PreviousFyCarryForwardResult(
            source,
            accountingMasters,
            stockItems,
            units,
            simpleMasters,
            itemAliases,
            unitMappings,
            quantityConversions,
            unitProfiles,
            bankAccounts,
            bankLedgerMappings,
            partyLedgerRules,
            mobilePartyAliases,
            salesMappingProfiles,
            purchaseMappingProfiles,
            journalSettingsCopied,
            journalLedgerMappings,
            cashSettingsCopied,
            fixedAssetMappings,
            fixedAssetDepSettingsCopied,
            recurringProfiles,
            portalCredentials,
            userAccessGrants,
            lanAvailabilityCarried,
            manualHolidaysCarried);
    }

    private ClientProfile? ResolveSource(ClientProfile target, string previousFy)
    {
        var candidates = _clientRepository.GetAll(includeArchived: true)
            .Where(client => client.Id != target.Id &&
                             client.FinancialYear.Equals(previousFy, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var gstin = (target.Gstin ?? string.Empty).Trim();
        if (gstin.Length > 0)
        {
            var gstMatch = candidates
                .Where(client => client.Gstin.Trim().Equals(gstin, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(client => client.UpdatedUtc)
                .FirstOrDefault();
            if (gstMatch is not null) return gstMatch;
        }

        var clientNameKey = AccountingText.DuplicateKey(target.ClientName);
        return candidates
            .Where(client => AccountingText.DuplicateKey(client.ClientName) == clientNameKey)
            .OrderByDescending(client => client.UpdatedUtc)
            .FirstOrDefault();
    }

    public const string AllLatestEligibleFysOption = "All Latest Eligible FYs";

    public static HashSet<string> CollectSubtreeFolderIds(ClientGroupCatalogData grouping, string rootFolderId)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (grouping is null || string.IsNullOrWhiteSpace(rootFolderId)) return result;
        var root = rootFolderId.Trim();
        if (!grouping.Folders.Any(f => f.Id.Equals(root, StringComparison.OrdinalIgnoreCase)))
            return result;

        var queue = new Queue<string>();
        result.Add(root);
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var child in grouping.Folders.Where(f => f.ParentId.Equals(current, StringComparison.OrdinalIgnoreCase)))
            {
                if (result.Add(child.Id))
                    queue.Enqueue(child.Id);
            }
        }
        return result;
    }

    public static string NextFinancialYear(string financialYear)
    {
        var text = (financialYear ?? string.Empty).Trim();
        var parts = text.Split('-', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && int.TryParse(parts[0], out var start) && start is >= 1900 and <= 2200)
        {
            var nextStart = start + 1;
            return $"{nextStart:0000}-{(nextStart + 1) % 100:00}";
        }
        var today = DateTime.Today;
        var fyStart = today.Month >= 4 ? today.Year : today.Year - 1;
        return $"{fyStart:0000}-{(fyStart + 1) % 100:00}";
    }

    public static string TryPreviousFinancialYear(string financialYear)
    {
        var text = (financialYear ?? string.Empty).Trim();
        var parts = text.Split('-', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && int.TryParse(parts[0], out var start) && start is >= 1901 and <= 2200)
        {
            var prevStart = start - 1;
            return $"{prevStart:0000}-{(prevStart + 1) % 100:00}";
        }
        return string.Empty;
    }

    public static bool ClientExistsInFinancialYear(
        IEnumerable<ClientProfile> allClients,
        ClientProfile source,
        string targetFy)
    {
        var fy = (targetFy ?? string.Empty).Trim();
        if (fy.Length == 0 || source is null) return false;

        var srcGstins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var primary = (source.Gstin ?? string.Empty).Trim();
        if (primary.Length == 15) srcGstins.Add(primary);
        if (source.AdditionalGstins is not null)
        {
            foreach (var g in source.AdditionalGstins)
            {
                var trimmed = (g ?? string.Empty).Trim();
                if (trimmed.Length == 15) srcGstins.Add(trimmed);
            }
        }

        var srcNameKey = AccountingText.DuplicateKey(source.ClientName);

        foreach (var existing in allClients)
        {
            if (existing.IsArchived) continue;
            if (!existing.FinancialYear.Trim().Equals(fy, StringComparison.OrdinalIgnoreCase)) continue;

            if (srcGstins.Count > 0)
            {
                var existingPrimary = (existing.Gstin ?? string.Empty).Trim();
                if (existingPrimary.Length == 15 && srcGstins.Contains(existingPrimary))
                    return true;
                if (existing.AdditionalGstins is not null &&
                    existing.AdditionalGstins.Any(g => !string.IsNullOrWhiteSpace(g) && srcGstins.Contains(g.Trim())))
                    return true;
            }

            if (srcNameKey.Length > 0 &&
                AccountingText.DuplicateKey(existing.ClientName).Equals(srcNameKey, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    public static IReadOnlyList<GroupPyBatchPlanItem> BuildGroupBatchPlan(
        ClientGroupCatalogData grouping,
        IReadOnlyList<ClientProfile> allClients,
        string rootFolderId,
        string sourceFyFilter,
        Func<ClientGroupCatalogData, string, string> pathResolver)
    {
        var subtreeIds = CollectSubtreeFolderIds(grouping, rootFolderId);
        if (subtreeIds.Count == 0) return [];

        var folderByClientId = grouping.Assignments
            .GroupBy(a => a.ClientId)
            .ToDictionary(g => g.Key, g => g.Last().FolderId);

        var activeMembers = allClients
            .Where(c => !c.IsArchived &&
                        folderByClientId.TryGetValue(c.Id, out var folderId) &&
                        subtreeIds.Contains(folderId))
            .ToList();

        if (activeMembers.Count == 0) return [];

        var filter = (sourceFyFilter ?? string.Empty).Trim();
        var useAllLatest = filter.Length == 0 ||
                           filter.Equals(AllLatestEligibleFysOption, StringComparison.OrdinalIgnoreCase);

        IEnumerable<ClientProfile> candidates;
        if (useAllLatest)
        {
            candidates = activeMembers
                .GroupBy(c =>
                {
                    var g = (c.Gstin ?? string.Empty).Trim();
                    return g.Length == 15
                        ? $"GSTIN:{g.ToUpperInvariant()}"
                        : $"NAME:{AccountingText.DuplicateKey(c.ClientName)}";
                }, StringComparer.OrdinalIgnoreCase)
                .Select(grp => grp
                    .OrderByDescending(c => c.FinancialYear, StringComparer.OrdinalIgnoreCase)
                    .ThenByDescending(c => c.UpdatedUtc)
                    .First());
        }
        else
        {
            candidates = activeMembers
                .Where(c => c.FinancialYear.Trim().Equals(filter, StringComparison.OrdinalIgnoreCase));
        }

        var plan = new List<GroupPyBatchPlanItem>();
        foreach (var src in candidates)
        {
            var folderId = folderByClientId[src.Id];
            var path = pathResolver(grouping, folderId);
            var sourceFy = src.FinancialYear.Trim();
            var targetFy = NextFinancialYear(sourceFy);
            var alreadyExists = ClientExistsInFinancialYear(allClients, src, targetFy);
            plan.Add(new GroupPyBatchPlanItem(
                SourceClient: src,
                SourceFolderId: folderId,
                GroupPath: path,
                SourceFy: sourceFy,
                TargetFy: targetFy,
                IsEligible: !alreadyExists,
                StatusText: alreadyExists
                    ? $"Already exists in FY {targetFy} (Skipped)"
                    : $"Ready → FY {targetFy}"));
        }

        return plan
            .OrderByDescending(p => p.IsEligible)
            .ThenBy(p => p.GroupPath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.SourceClient.ClientName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.SourceClient.ClientCode, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public GroupPyBatchImportSummary ImportGroupBatch(
        IReadOnlyList<GroupPyBatchPlanItem> selectedItems,
        PreviousFyCarryForwardOptions options,
        Action<long, IReadOnlyList<ClientBranchRecord>>? onSeparateBranchBooksEnabled = null)
    {
        ArgumentNullException.ThrowIfNull(selectedItems);
        _clientRepository.Initialize();
        _masterRepository.Initialize();
        _preferenceRepository.Initialize();

        var allClients = _clientRepository.GetAll(includeArchived: true).ToList();
        var usedCodes = allClients
            .Select(c => c.ClientCode)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var grouping = ClientGroupingCatalog.Load(_preferenceRepository.Get(ClientGroupingCatalog.PreferenceKey));
        var validFolderIds = grouping.Folders.Select(f => f.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var createdClients = new List<ClientProfile>();
        var errors = new List<string>();
        var skippedExisting = 0;
        var totalCarriedItems = 0;

        foreach (var item in selectedItems)
        {
            if (!item.IsEligible || item.SourceClient is null) continue;
            var source = item.SourceClient;
            if (ClientExistsInFinancialYear(allClients, source, item.TargetFy))
            {
                skippedExisting++;
                continue;
            }

            try
            {
                var nextCode = AllocateUniqueClientCode(usedCodes);
                var sourceBranches = ClientBranchCatalog.Resolve(
                    source,
                    _preferenceRepository.Get(ClientBranchCatalog.Key(source.Id))).ToArray();
                var separateBooks = BranchAccountingModePreference.IsEnabled(
                    _preferenceRepository.Get(BranchAccountingModePreference.Key(source.Id)));
                var normalizedGstin = (source.Gstin ?? string.Empty).Trim().ToUpperInvariant();
                var normalizedPan = (source.Pan ?? string.Empty).Trim().ToUpperInvariant();
                var clonedBranches = ClientBranchCatalog.Reconcile(0, sourceBranches, Array.Empty<ClientBranchRecord>());
                var additionalGstins = ClientBranchCatalog.AdditionalGstins(clonedBranches, normalizedGstin, normalizedPan);

                var saved = _clientRepository.Save(new ClientProfile
                {
                    Id = 0,
                    ClientCode = nextCode,
                    ClientName = source.ClientName,
                    LegalName = source.LegalName,
                    TradeName = source.TradeName,
                    LegalNameIsManual = source.LegalNameIsManual,
                    TradeNameIsManual = source.TradeNameIsManual,
                    Gstin = normalizedGstin,
                    AdditionalGstins = additionalGstins,
                    Pan = normalizedPan,
                    State = source.State,
                    FinancialYear = item.TargetFy,
                    Address = source.Address,
                    Phone = source.Phone,
                    Email = source.Email,
                    Notes = source.Notes,
                    IsArchived = false
                });

                _preferenceRepository.Set(ClientBranchCatalog.Key(saved.Id), ClientBranchCatalog.Serialize(clonedBranches));
                _preferenceRepository.Set(BranchAccountingModePreference.Key(saved.Id), separateBooks ? "true" : "false");
                if (separateBooks && clonedBranches.Count > 0)
                    onSeparateBranchBooksEnabled?.Invoke(saved.Id, clonedBranches);

                var company = string.IsNullOrWhiteSpace(saved.LegalName) ? saved.ClientName : saved.LegalName;
                _masterRepository.Upsert(
                    saved.Id,
                    saved.FinancialYear,
                    MasterSynchronizationService.StandardStructure(company));

                var carryResult = CarryForward(source, saved, options);
                totalCarriedItems += carryResult.TotalItemsCarried;

                if (!string.IsNullOrWhiteSpace(item.SourceFolderId) && validFolderIds.Contains(item.SourceFolderId))
                {
                    grouping.Assignments.RemoveAll(a => a.ClientId == saved.Id);
                    grouping.Assignments.Add(new ClientGroupAssignmentRecord
                    {
                        ClientId = saved.Id,
                        FolderId = item.SourceFolderId
                    });
                }

                allClients.Add(saved);
                createdClients.Add(saved);
            }
            catch (Exception ex)
            {
                errors.Add($"{source.ClientName} ({source.ClientCode}): {ex.Message}");
            }
        }

        if (createdClients.Count > 0)
        {
            _preferenceRepository.Set(ClientGroupingCatalog.PreferenceKey, ClientGroupingCatalog.Save(grouping));
        }

        return new GroupPyBatchImportSummary(
            CreatedCount: createdClients.Count,
            SkippedExistingCount: skippedExisting,
            FailedCount: errors.Count,
            TotalCarriedItems: totalCarriedItems,
            CreatedClients: createdClients,
            Errors: errors);
    }

    private static string AllocateUniqueClientCode(HashSet<string> usedCodes)
    {
        for (var number = 1; number <= 99999; number++)
        {
            var candidate = $"CL{number:000}";
            if (usedCodes.Add(candidate))
                return candidate;
        }
        var fallback = $"CL{DateTime.Now:HHmmss}";
        usedCodes.Add(fallback);
        return fallback;
    }

    private static string PreviousFinancialYear(string financialYear)
    {
        var text = financialYear.Trim();
        var parts = text.Split('-', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !int.TryParse(parts[0], out var start) || start < 1900 || start > 2200)
            throw new InvalidOperationException($"Financial Year '{financialYear}' is not in the supported YYYY-YY format.");
        var previousStart = start - 1;
        return $"{previousStart:0000}-{(previousStart + 1) % 100:00}";
    }

    private static string BankMappingKey(BankLedgerMapping m) =>
        $"{AccountingText.DuplicateKey(m.BankFilter)}\u001f{AccountingText.DuplicateKey(m.VoucherType)}\u001f{AccountingText.DuplicateKey(m.NarrationPattern)}\u001f{AccountingText.DuplicateKey(m.SourceLedgerName)}";

    private static DateTime SafeAddOneYear(DateTime date)
    {
        try { return date.AddYears(1); }
        catch { return date; }
    }

    private static string BuildResultLog(
        ClientProfile source, ClientProfile target, int masters, int stockItems, int bankAccounts,
        int bankMappings, int partyRules, int mobileAliases, int salesProfiles, int purchaseProfiles,
        bool journalSettings, int journalMappings, bool cashSettings, int faMappings, int recurring,
        int portalCreds, int userGrants) =>
        $"From {source.ClientCode} ({source.FinancialYear}) -> {target.ClientCode} ({target.FinancialYear}): " +
        $"Masters={masters}, Stock={stockItems}, BankAccts={bankAccounts}, BankMaps={bankMappings}, PartyRules={partyRules}, " +
        $"MobileAliases={mobileAliases}, SalesMaps={salesProfiles}, PurchaseMaps={purchaseProfiles}, JournalSettings={journalSettings}, " +
        $"JournalMaps={journalMappings}, CashSettings={cashSettings}, FaMaps={faMappings}, Recurring={recurring}, " +
        $"PortalCreds={portalCreds}, AccessGrants={userGrants}.";
}
