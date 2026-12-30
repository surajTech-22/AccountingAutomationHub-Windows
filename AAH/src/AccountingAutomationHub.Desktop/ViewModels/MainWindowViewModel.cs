using System.Windows.Threading;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Globalization;
using System.Windows;
using AccountingAutomationHub.Desktop.Commands;
using AccountingAutomationHub.Desktop.Models;
using AccountingAutomationHub.Desktop.Services;
using AccountingAutomationHub.Application.Imports;
using AccountingAutomationHub.Application.Settings;
using AccountingAutomationHub.Domain.Clients;
using AccountingAutomationHub.Desktop.Views;
using AccountingAutomationHub.Domain.Journals;
using AccountingAutomationHub.Domain.Banking;
using AccountingAutomationHub.Domain.Common;
using AccountingAutomationHub.Domain.Imports;
using AccountingAutomationHub.Domain.Governance;
using AccountingAutomationHub.Infrastructure.Accounting;
using AccountingAutomationHub.Infrastructure.Banking;
using AccountingAutomationHub.Infrastructure.Branches;
using AccountingAutomationHub.Infrastructure.Clients;
using AccountingAutomationHub.Infrastructure.Imports;
using AccountingAutomationHub.Infrastructure.Gst;
using AccountingAutomationHub.Infrastructure.Governance;
using AccountingAutomationHub.Infrastructure.Finance;
using AccountingAutomationHub.Infrastructure.Journals;
using AccountingAutomationHub.Infrastructure.Masters;
using AccountingAutomationHub.Infrastructure.Purchases;
using AccountingAutomationHub.Infrastructure.Persistence;
using AccountingAutomationHub.Infrastructure.Reconciliation;
using AccountingAutomationHub.Infrastructure.Sales;
using AccountingAutomationHub.Infrastructure.Settings;
using AccountingAutomationHub.Infrastructure.Tally;
using AccountingAutomationHub.Infrastructure.Tax;
using AccountingAutomationHub.Domain.Masters;
using AccountingAutomationHub.Domain.Reconciliation;
using AccountingAutomationHub.Domain.Tally;

namespace AccountingAutomationHub.Desktop.ViewModels;

public sealed class TopClientWorkspaceChoice
{
    public string IdentityKey { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public IReadOnlyList<ClientProfile> Profiles { get; init; } = Array.Empty<ClientProfile>();
    public override string ToString() => DisplayName;
}

public sealed class TopFinancialYearChoice
{
    public long ClientId { get; init; }
    public string FinancialYear { get; init; } = string.Empty;
    public string DisplayText => FinancialYear;
}

public sealed class MainWindowViewModel :
    ViewModelBase,
    IDisposable
{
    private const string DisplayNameSettingKey =
        "DashboardClientNameMode";

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, System.Reflection.PropertyInfo[]> GlobalSearchScalarProperties = new();

    private readonly ActiveClientContext _clientContext;
    private readonly SqliteClientRepository _clientRepository;
    private readonly SqliteClientPreferenceRepository _clientPreferenceRepository;
    private readonly SqliteBankingRepository _bankingRepository;
    private readonly GstinProfileLookupService _gstinProfileLookupService;
    private readonly EReturnsRootContext _eReturnsRootContext;
    private readonly ClientProfileSyncContext _profileSyncContext;
    private readonly ImportActivityContext _importActivityContext;
    private readonly SqliteImportActivityRepository _importActivityRepository;
    private readonly SqlitePurchaseRecordRepository _purchaseRecordRepository;
    private readonly SqliteSalesRecordRepository _salesRecordRepository;
    private readonly SqliteMasterRepository _masterRepository;
    private readonly SqliteStockMasterRepository _stockMasterRepository;
    private readonly SqliteActionRequiredRepository _actionRequiredRepository;
    private readonly SqliteSalesMappingRepository _salesMappingRepository;
    private readonly SqlitePurchaseMappingRepository _purchaseMappingRepository;
    private readonly SqliteJournalRepository _journalRepository;
    private readonly SqliteGstRepository _gstRepository;
    private readonly AccountingRefreshCoordinator _refreshCoordinator;
    private readonly AccountingLiveChangeHub _liveChangeHub;
    private readonly SqliteTallyRepository _tallyRepository;
    private readonly TallyHttpService _tallyHttpService;
    private readonly TallyAccountingVoucherExportService _branchXmlPreparationService;
    private readonly TallyBranchConsolidationImportService _consolidatedMasterImporter;
    private readonly TallyLiveConnectionCoordinator _tallyCoordinator;
    private readonly TallyApplicationLaunchService _tallyApplicationLaunchService = new();
    private readonly ApplicationPreferenceService _applicationPreferences;
    private readonly BackgroundAutomationService _automationService;
    private readonly SecureLanServerService? _secureLanServerService;
    private readonly ClientWorkspaceStateCache _workspaceStateCache;
    private bool _accountingPresentationActive = true;
    private bool _financialTaxPresentationActive;
    private int _deferredWorkspacePreparationStarted;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _startupStockVerified = new(StringComparer.OrdinalIgnoreCase);
    private readonly TransactionAutomationService _transactionAutomationService;
    private readonly LedgerTotalService _ledgerTotalService;
    private readonly StockMasterLiveProjectionService _stockMasterLiveProjectionService;
    private readonly SqliteGovernanceRepository _governanceRepository;
    private bool _lastBankingTallyConnectionState;
    private int _workspaceNavigationRefreshVersion;
    private readonly Dictionary<string, long> _presentationWarmGenerations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<PageViewModel, string> _preparedPagePresentations = new();

    private readonly ClientManagementViewModel _clientsViewModel;
    private readonly DashboardViewModel _dashboardViewModel;
    private readonly BankingViewModel _bankingViewModel;
    private readonly PurchaseImportViewModel _purchaseViewModel;
    private readonly SalesImportViewModel _salesViewModel;
    private readonly MasterCentreViewModel _masterViewModel;
    private readonly StockMasterViewModel _stockMasterViewModel;
    private readonly FixedAssetsViewModel _fixedAssetsViewModel;
    private readonly JournalViewModel _journalViewModel;
    private readonly GstReconciliationViewModel _gstViewModel;
    private readonly PortalLoginsViewModel _portalLoginsViewModel;
    private readonly TaxCreditReconciliationViewModel _taxCreditViewModel;
    private readonly LedgerVerificationViewModel _ledgerVerificationViewModel;
    private readonly BranchDivisionEngine _branchDivisionEngine;
    private readonly BranchDivisionsViewModel _branchDivisionsViewModel;
    private readonly TallyClientViewModel _tallyClientViewModel;
    private readonly MobileLinkViewModel _mobileLinkViewModel;
    private readonly AccountingStatementViewModel _balanceSheetViewModel;
    private readonly AccountingStatementViewModel _profitAndLossViewModel;
    private readonly FinancialStatementsViewModel _financialStatementsViewModel;
    private readonly IncomeTaxViewModel _incomeTaxViewModel;
    private readonly NavigationItem _dashboardNavigationItem;
    private readonly NavigationItem _bankingNavigationItem;
    private readonly NavigationItem _cashEntryNavigationItem;
    private readonly NavigationItem _purchaseNavigationItem;
    private readonly NavigationItem _salesNavigationItem;
    private readonly NavigationItem _ledgerMasterNavigationItem;
    private readonly NavigationItem _stockMasterNavigationItem;
    private readonly NavigationItem _fixedAssetsNavigationItem;
    private readonly NavigationItem _journalNavigationItem;
    private readonly NavigationItem _balanceSheetNavigationItem;
    private readonly NavigationItem _profitAndLossNavigationItem;
    private readonly NavigationItem _financialStatementsNavigationItem;
    private readonly NavigationItem _incomeTaxNavigationItem;
    private bool _showBalanceSheet;
    private bool _showProfitAndLoss;
    private string _financialStatementToggleScope = string.Empty;
    private readonly NavigationItem _gstNavigationItem;
    private readonly NavigationItem _portalLoginsNavigationItem;
    private readonly NavigationItem _taxCreditNavigationItem;
    private readonly NavigationItem _ledgerVerificationNavigationItem;
    private readonly NavigationItem _branchDivisionsNavigationItem;
    private string _ensuredSiblingBranchScope = string.Empty;
    private readonly NavigationItem _tallyNavigationItem;
    private readonly NavigationItem _mobileLinkNavigationItem;
    private readonly NavigationItem _nilReturnsNavigationItem;
    private readonly FinanceControlCenterViewModel _financeControlCenterViewModel;
    private readonly NavigationItem _financeNavigationItem;
    private readonly ActionCenterViewModel _actionCenterViewModel;
    private readonly NavigationItem _actionCenterNavigationItem;
    private SettingsViewModel? _settingsViewModel;
    private readonly NavigationItem _settingsNavigationItem;
    private readonly TeamViewModel _teamViewModel;
    private readonly WorkViewModel _workViewModel;
    private readonly NotificationCenterViewModel _notificationCenterViewModel;
    private readonly RemoteAssistViewModel? _remoteAssistViewModel;
    private AdministrationViewModel? _administrationViewModel;
    private readonly NavigationItem _teamNavigationItem;
    private readonly NavigationItem _workNavigationItem;
    private readonly NavigationItem _notificationNavigationItem;
    private readonly NavigationItem? _remoteAssistNavigationItem;
    private readonly NavigationItem? _administrationNavigationItem;

    private CancellationTokenSource? _profileSyncCancellation;
    private bool _changingWorkspace;
    private int _navigationPrepareGeneration;
    private int _visiblePresentationGeneration;
    private int _safePresentationWarmGeneration;
    private NavigationItem? _selectedNavigationItem;
    private PageViewModel? _selectedNavigationPage;
    private PageViewModel? _currentPage;
    private ConsolidatedBranchDashboardViewModel? _consolidatedDashboardPage;
    private ConsolidatedTallyImportViewModel? _consolidatedTallyImportPage;
    // Presentation-only pointer to the last already-prepared consolidated
    // XML preview for the current Client/FY. Never used for posting/replaying.
    // Prevents re-reading 349 voucher XML objects every navigation redraw.
    private string _lastConsolidatedDisplayPreviewToken = string.Empty;
    // One source-only, read-only preview warm per original consolidated
    // Client/FY/Tally link. Never rerun for heartbeat/navigation redraws.
    private string _consolidatedDisplayWarmScopeKey = string.Empty;
    private string _applicationState =
        "Client Directory ready.";
    private TopClientWorkspaceChoice? _selectedTopClientChoice;
    private TopFinancialYearChoice? _selectedTopFinancialYearChoice;
    private bool _refreshingTopWorkspaceSelectors;
    private BranchAccountingWorkspace? _selectedBranchWorkspace;
    private bool _refreshingBranchWorkspaces;
    private long _privateBranchParentClientId;
    private bool _isPrivateBranchActive;
    private readonly SqliteInternalBranchAccountRepository _privateBranchAccounts = new();
    private string _branchWorkspaceProblem = string.Empty;
    private string _branchParentDisplayName = string.Empty;
    private int _pendingTallyPartyUpdateCount;

    public MainWindowViewModel()
        : this(null, null, null, null)
    {
    }

    public BackgroundAutomationService AutomationService => _automationService;

    // Fix95: Accounting and Audit are separate workspaces with separate client bases. Explicit Audit links may read Accounting/Tally evidence without merging client ownership.
    // Audit consumes these existing repository/service instances; it never starts a second
    // Tally connection, Auto Import watcher, GST source watcher, or accounting database.
    public event EventHandler? SharedAuthorityChanged;
    // Fix92: Audit consumes the same already-synchronized Tally Voucher authority.
    // This event is notification-only; Audit never opens its own Tally connection.
    public event EventHandler? SharedTallyAuthorityChanged;
    public ActiveClientContext SharedClientContext => _clientContext;
    public SqliteBankingRepository SharedBankingRepository => _bankingRepository;
    public SqlitePurchaseRecordRepository SharedPurchaseRepository => _purchaseRecordRepository;
    public SqliteSalesRecordRepository SharedSalesRepository => _salesRecordRepository;
    public SqliteJournalRepository SharedJournalRepository => _journalRepository;
    public SqliteGstRepository SharedGstRepository => _gstRepository;
    public SqliteMasterRepository SharedMasterRepository => _masterRepository;
    public SqliteTallyRepository SharedTallyRepository => _tallyRepository;
    public ApplicationPreferenceService SharedPreferences => _applicationPreferences;
    public SettingsViewModel SharedSettingsViewModel => GetSettingsViewModel();
    public FinancialStatementsViewModel SharedFinancialStatementsViewModel => _financialStatementsViewModel;

    public System.Windows.Media.ImageSource? WorkspaceMobileQrImage => _clientsViewModel.HomeMobileQrImage;
    public string WorkspaceMobileQrText => _clientsViewModel.HomeMobileQrText;
    public string WorkspaceMobileCode => _clientsViewModel.HomeMobileCode;
    public string WorkspaceMobileUserCaption => _clientsViewModel.HomeMobileUserCaption;
    public AsyncRelayCommand RefreshWorkspaceMobileQrCommand { get; }

    public MainWindowViewModel(
        IApplicationPreferenceRepository? preferenceRepository,
        ApplicationPreferenceService? applicationPreferences,
        BackgroundAutomationService? automationService,
        SecureLanServerService? secureLanServerService)
    {
        _clientRepository =
            new SqliteClientRepository();
        _clientRepository.Initialize();

        var applicationPreferenceRepository =
            preferenceRepository ?? new SqliteApplicationPreferenceRepository();
        applicationPreferenceRepository.Initialize();
        _applicationPreferences =
            applicationPreferences ?? new ApplicationPreferenceService(applicationPreferenceRepository);
        _automationService =
            automationService ?? new BackgroundAutomationService(_applicationPreferences);
        _secureLanServerService = secureLanServerService;
        if (_secureLanServerService is not null)
        {
            _automationService.AttachInvoiceVisionIngestHandler((clientId, fy, paths) =>
            {
                var active = _clientContext?.CurrentClient;
                var isSelectedClient = active is not null &&
                    active.Id == clientId &&
                    string.Equals(active.FinancialYear, fy, StringComparison.OrdinalIgnoreCase);
                var res = _secureLanServerService.ImportLocalInvoicePhotos(clientId, fy, paths, "Accounting Invoice", triggerOcr: isSelectedClient);
                return (res.QueuedCount, res.DuplicateCount, res.Summary);
            });
            _secureLanServerService.AttachBankOcrHandoffHandler((clientId, fy, paths) =>
                _automationService.EnqueueBankOcrSourcesFromMobileLink(clientId, fy, paths));
        }

        _clientContext =
            new ActiveClientContext();
        _clientContext.SetDisplayNameMode(
            _applicationPreferences.Get(
                DisplayNameSettingKey));
        _clientContext.PropertyChanged +=
            OnClientContextPropertyChanged;

        var purchaseImportService =
            new PurchaseImportService();
        var purchaseManualImportService =
            new PurchaseManualImportService();
        var purchaseAutoImportService =
            new PurchaseAutoImportService();

        _purchaseRecordRepository =
            new SqlitePurchaseRecordRepository();
        _purchaseRecordRepository.Initialize();

        _clientPreferenceRepository =
            new SqliteClientPreferenceRepository();
        _clientPreferenceRepository.Initialize();
        var clientPreferenceRepository = _clientPreferenceRepository;

        _importActivityRepository =
            new SqliteImportActivityRepository();
        _importActivityRepository.Initialize();

        _importActivityContext =
            new ImportActivityContext();
        _importActivityContext.Changed +=
            OnImportActivityChanged;

        _eReturnsRootContext =
            new EReturnsRootContext(
                applicationPreferenceRepository);

        _gstinProfileLookupService =
            new GstinProfileLookupService();
        _gstinProfileLookupService.Initialize();

        _profileSyncContext =
            new ClientProfileSyncContext();

        var salesAutoImportService =
            new SalesAutoImportService();

        _salesRecordRepository =
            new SqliteSalesRecordRepository();
        _salesRecordRepository.Initialize();

        _masterRepository = new SqliteMasterRepository();
        _masterRepository.Initialize();

        _stockMasterRepository = new SqliteStockMasterRepository();
        _stockMasterRepository.Initialize();

        _actionRequiredRepository = new SqliteActionRequiredRepository();
        _actionRequiredRepository.Initialize();

        _salesMappingRepository = new SqliteSalesMappingRepository();
        _salesMappingRepository.Initialize();

        _purchaseMappingRepository = new SqlitePurchaseMappingRepository();
        _purchaseMappingRepository.Initialize();

        _journalRepository = new SqliteJournalRepository();
        _journalRepository.Initialize();

        _gstRepository = new SqliteGstRepository();
        _gstRepository.Initialize();

        _bankingRepository = new SqliteBankingRepository();
        _bankingRepository.Initialize();

        // Schema/index creation is complete. Ask SQLite to refresh planner
        // statistics only when useful; this is fast/no-op in the common case.
        SqliteDatabaseOptimizer.OptimizeOnce();

        _governanceRepository = new SqliteGovernanceRepository();
        _governanceRepository.Initialize();
        var governanceRepository = _governanceRepository;
        _transactionAutomationService = new TransactionAutomationService(
            _bankingRepository,
            _masterRepository,
            _journalRepository,
            governanceRepository);
        // Fix137 R23: recurring Cash/Journal is now explicit direct generation from its
        // independent panel. Preserve legacy profile rows for audit/backward compatibility,
        // but never let the retired hourly scheduler silently create duplicate entries.
        // Direct generation has no background recurring timer.

        // Keep one mapping service instance so startup cache repair, Banking and the
        // review-workbook sync all use the same parser/service implementation.
        var bankLedgerMappingService = new BankLedgerMappingService(_bankingRepository, _masterRepository, governanceRepository);

        var journalGenerationService =
            new GstJournalGenerationService(
                _journalRepository,
                _purchaseRecordRepository,
                _salesRecordRepository);

        var masterSynchronizationService =
            new MasterSynchronizationService(
                _masterRepository,
                _purchaseRecordRepository,
                _salesRecordRepository,
                _journalRepository);

        var reconciliationService =
            new GstReconciliationService(
                _gstRepository,
                _journalRepository,
                _purchaseRecordRepository);

        _refreshCoordinator =
            new AccountingRefreshCoordinator(
                masterSynchronizationService,
                journalGenerationService,
                reconciliationService,
                _gstRepository,
                _journalRepository);

        _liveChangeHub = new AccountingLiveChangeHub();
        _liveChangeHub.Changed += (_, change) => _secureLanServerService?.NotifyLocalDataChanged(change.ClientId, change.FinancialYear, $"{change.Area}: {change.Reason}");

        _ledgerTotalService = new LedgerTotalService(
            _bankingRepository,
            _purchaseRecordRepository,
            _salesRecordRepository,
            _journalRepository,
            _masterRepository,
            clientPreferenceRepository);

        _workspaceStateCache = new ClientWorkspaceStateCache(
            _bankingRepository,
            _purchaseRecordRepository,
            _salesRecordRepository,
            _journalRepository,
            _gstRepository,
            _masterRepository,
            _stockMasterRepository,
            _actionRequiredRepository,
            bankLedgerMappingService,
            _ledgerTotalService,
            _clientRepository);

        _purchaseViewModel =
            new PurchaseImportViewModel(
                purchaseImportService,
                purchaseManualImportService,
                purchaseAutoImportService,
                _purchaseRecordRepository,
                _purchaseMappingRepository,
                clientPreferenceRepository,
                applicationPreferenceRepository,
                _eReturnsRootContext,
                _clientContext,
                _importActivityRepository,
                _importActivityContext);
        var purchaseStockNormalizationService =
            new PurchaseStockNormalizationService(
                _stockMasterRepository,
                _actionRequiredRepository);
        _purchaseViewModel.AttachParityServices(
            _masterRepository, _refreshCoordinator, _ledgerTotalService, _liveChangeHub,
            _stockMasterRepository, purchaseStockNormalizationService, _automationService);
        _purchaseViewModel.AttachLinkedTallyCompanyProvider(clientId => _tallyRepository?.GetLinkForClient(clientId)?.CompanyName);

        _balanceSheetViewModel = new AccountingStatementViewModel(
            profitAndLoss: false,
            _clientContext,
            _masterRepository,
            _ledgerTotalService,
            _bankingRepository,
            _journalRepository,
            _workspaceStateCache,
            _liveChangeHub);
        _profitAndLossViewModel = new AccountingStatementViewModel(
            profitAndLoss: true,
            _clientContext,
            _masterRepository,
            _ledgerTotalService,
            _bankingRepository,
            _journalRepository,
            _workspaceStateCache,
            _liveChangeHub);
        _financialStatementsViewModel = new FinancialStatementsViewModel(
            _clientContext,
            _masterRepository,
            _stockMasterRepository,
            _ledgerTotalService,
            _applicationPreferences,
            _workspaceStateCache);
        _incomeTaxViewModel = new IncomeTaxViewModel(_clientContext, _applicationPreferences);

        _tallyRepository = new SqliteTallyRepository();
        _tallyRepository.Initialize();

        var tallyHttpService = new TallyHttpService(
            _applicationPreferences.Get(ApplicationSettingKeys.TallyHost),
            _applicationPreferences.GetInt(ApplicationSettingKeys.TallyPort, 9000));
        _tallyHttpService = tallyHttpService;
        _consolidatedMasterImporter = new TallyBranchConsolidationImportService(tallyHttpService);
        var tallyMasterImportService = new TallyMasterImportService();
        var tallyLiveMasterSyncService =
            new TallyLiveMasterSynchronizationService(
                _masterRepository,
                _stockMasterRepository,
                tallyMasterImportService);
        var tallyBankImportService =
            new TallyBankVoucherImportService(
                _bankingRepository,
                _masterRepository,
                _tallyRepository,
                tallyHttpService,
                tallyLiveMasterSyncService,
                clientPreferenceRepository);
        var tallyAccountingExportService =
            new TallyAccountingVoucherExportService(
                _bankingRepository,
                _purchaseRecordRepository,
                _salesRecordRepository,
                _journalRepository,
                _masterRepository,
                _stockMasterRepository,
                _tallyRepository,
                tallyHttpService,
                tallyLiveMasterSyncService);
        _branchXmlPreparationService = tallyAccountingExportService;
        var bankTransferReconciliationService =
            new BankTransferReconciliationService(_bankingRepository, _masterRepository);
        var tallyBankStatementReconciliationService =
            new TallyBankStatementReconciliationService(
                _bankingRepository,
                _tallyRepository,
                tallyHttpService,
                _masterRepository,
                bankTransferReconciliationService,
                tallyHostEnabled: !NetworkClientRuntime.IsNetworkClient);
        _automationService.AttachTallyBankStatementReconciliationService(tallyBankStatementReconciliationService);
        _automationService.AttachAccountingRefreshCoordinator(_refreshCoordinator);

        _tallyCoordinator =
            new TallyLiveConnectionCoordinator(
                _clientContext,
                _clientRepository,
                _tallyRepository,
                _stockMasterRepository,
                tallyHttpService,
                tallyLiveMasterSyncService,
                tallyBankImportService,
                tallyAccountingExportService,
                tallyBankStatementReconciliationService,
                _refreshCoordinator,
                _automationService,
                _liveChangeHub);
        // The SAME saved separate-books setting/real private-branch ClientId
        // already controls workspace navigation. Reuse it for the coordinator
        // so its background Live XML/ordinary Export cannot accidentally use
        // parent Purchase/Sales/Journal records as consolidated postings.
        // No new Tally writer or reclassification of branch-prepared DR/CR.
        _tallyCoordinator.AttachConsolidatedParentScopeProvider(client =>
            _privateBranchAccounts.FindByChild(client.Id) is null &&
            (BranchAccountingModePreference.IsEnabled(
                 _applicationPreferences.Get(BranchAccountingModePreference.Key(client.Id))) ||
             _privateBranchAccounts.FindByParent(client.Id).Count > 0));
        _automationService.AttachLocalPreparationReadyProvider(() => _workspaceStateCache.IsStartupPreparationComplete);
        // FIXED41 R5: restore the proven Tally-last startup boundary without reintroducing the
        // old runtime interlock. The coordinator releases only after workspace startup scheduling,
        // central source discovery and startup recovery have completed once. Its own one-time latch
        // then stays open permanently; normal Auto Import/Bank queues can refill without blocking
        // later five-second ALTERID synchronization.
        _tallyCoordinator.AttachLocalPreparationReadyProvider(() =>
            _workspaceStateCache.IsStartupPreparationComplete && _automationService.IsInitialLocalPreparationComplete);
        _tallyCoordinator.Changed += OnTallyCoordinatorChanged;
        _financialStatementsViewModel.AttachTallyCoordinator(_tallyCoordinator);
        _purchaseViewModel.AttachTallyCoordinator(_tallyCoordinator);
        _automationService.AttachTallyConnectionStateProvider(() => _tallyCoordinator.IsConnected);

        var salesStockNormalizationService =
            new SalesStockNormalizationService(
                _stockMasterRepository,
                _actionRequiredRepository);

        _stockMasterLiveProjectionService = new StockMasterLiveProjectionService(
            _purchaseRecordRepository,
            _salesRecordRepository,
            purchaseStockNormalizationService,
            salesStockNormalizationService,
            _liveChangeHub);

        _workspaceStateCache.AttachLiveChangeHub(_liveChangeHub);
        _liveChangeHub.Changed += OnAccountingLiveCacheChanged;
        _secureLanServerService?.AttachLiveChangeHub(_liveChangeHub);

        _salesViewModel =
            new SalesImportViewModel(
                salesAutoImportService,
                new SalesManualImportService(),
                _salesRecordRepository,
                _salesMappingRepository,
                _masterRepository,
                salesStockNormalizationService,
                _stockMasterRepository,
                _actionRequiredRepository,
                _eReturnsRootContext,
                _clientContext,
                _importActivityRepository,
                _importActivityContext,
                _refreshCoordinator,
                _liveChangeHub,
                _applicationPreferences,
                _automationService);
        _salesViewModel.AttachLinkedTallyCompanyProvider(clientId => _tallyRepository.GetLinkForClient(clientId)?.CompanyName);
        _salesViewModel.AttachTallyCoordinator(_tallyCoordinator);

        _masterViewModel =
            new MasterCentreViewModel(
                _masterRepository,
                tallyMasterImportService,
                _refreshCoordinator,
                _clientContext,
                _liveChangeHub,
                governanceRepository,
                _tallyCoordinator,
                new PreviousFinancialYearMasterImportService(_clientRepository, _masterRepository, _stockMasterRepository),
                _automationService,
                () => _ = OpenPartyLedgerMappingShortcutAsync(GstAccountLedgerModules.Purchase));

        _stockMasterViewModel =
            new StockMasterViewModel(
                _stockMasterRepository,
                tallyMasterImportService,
                _clientContext,
                _liveChangeHub,
                _tallyCoordinator,
                _automationService);

        _journalViewModel =
            new JournalViewModel(
                _journalRepository,
                _masterRepository,
                _ledgerTotalService,
                _gstRepository,
                _refreshCoordinator,
                _liveChangeHub,
                new ManualJournalBulkImportService(),
                _clientContext,
                _transactionAutomationService,
                _automationService);

        var gstr3bImportService = new Gstr3bPdfImportService(_gstRepository);
        var gstLedgerImportService = new GstLedgerImportService(_gstRepository);
        _gstViewModel =
            new GstReconciliationViewModel(
                _gstRepository,
                _journalRepository,
                gstr3bImportService,
                gstLedgerImportService,
                new GstPortalAutoImportService(
                    _gstRepository,
                    gstr3bImportService,
                    gstLedgerImportService),
                _refreshCoordinator,
                reconciliationService,
                _eReturnsRootContext,
                _clientContext,
                _liveChangeHub,
                _automationService);

        var taxCreditRepository = new SqliteTaxCreditRepository();
        taxCreditRepository.Initialize();
        _taxCreditViewModel = new TaxCreditReconciliationViewModel(
            _clientContext,
            taxCreditRepository,
            _salesRecordRepository,
            _journalRepository,
            _masterRepository,
            _automationService);

        var ledgerVerificationRepo = new SqliteLedgerVerificationRepository();
        ledgerVerificationRepo.Initialize();
        var ledgerVerificationBookSource = new AccountingPartyLedgerBookSource(
            _ledgerTotalService,
            _masterRepository,
            _bankingRepository,
            _tallyRepository,
            ledgerVerificationRepo,
            BuildLedgerVerificationLiveTallyStatus,
            _journalRepository,
            _purchaseRecordRepository,
            _salesRecordRepository);
        var ledgerStatementParser = new PartyStatementFormatAnalyzer(
            new DesktopOcrStatementTextExtractor(),
            ledgerVerificationRepo);
        var ledgerVerificationService = new LedgerVerificationEngine(
            ledgerStatementParser,
            ledgerVerificationBookSource,
            ledgerVerificationRepo);

        async Task<(int Synced, string ErrorMessage)> SyncLedgerVerificationVouchersToTallyAsync(
            long clientId,
            string financialYear,
            DirectVoucherActionKind actionKind,
            DateTime? fromDate,
            DateTime? toDate,
            CancellationToken ct)
        {
            if (NetworkClientRuntime.IsNetworkClient)
                return (0, "Read-only LAN client cannot export directly to Tally.");
            if (!_tallyCoordinator.IsConnected)
                return (0, "Tally is currently offline.");
            var openClient = _clientContext.CurrentClient;
            if (openClient is null || openClient.Id != clientId)
                return (0, "Active client changed before Tally sync ran.");
            if (_privateBranchAccounts.FindByParent(clientId).Count > 0)
                return (0, "Consolidated parent company must export via Consolidated Tally Import.");
            var link = _tallyRepository.GetLinkForClient(clientId);
            if (link is null || string.IsNullOrWhiteSpace(link.CompanyKey))
                return (0, "Client is not linked to a Tally company.");
            if (!IsTallyCompanyOpenInCoordinator(link.CompanyKey))
                return (0, $"Linked Tally company '{link.CompanyName}' is not currently open in Tally.");

            var (fyFrom, fyTo) = TallyLiveConnectionCoordinator.FinancialYearDates(financialYear);
            var rangeFrom = fromDate?.Date ?? fyFrom;
            var rangeTo = toDate?.Date ?? fyTo;
            if (rangeTo < rangeFrom)
                (rangeFrom, rangeTo) = (rangeTo, rangeFrom);
            var scopedRange = new TallyVoucherExportRange
            {
                FromDate = rangeFrom,
                ToDate = rangeTo
            };
            var exportRequest = actionKind switch
            {
                DirectVoucherActionKind.JournalVoucher => new TallyVoucherExportRequest
                {
                    JournalRanges = [scopedRange],
                    GenerateDiagnosticPack = false
                },
                DirectVoucherActionKind.BankLedgerRemap => new TallyVoucherExportRequest
                {
                    BankStatementRanges = [scopedRange],
                    GenerateDiagnosticPack = false
                },
                DirectVoucherActionKind.CashOrPaymentReceipt => new TallyVoucherExportRequest
                {
                    CashEntryRanges = [scopedRange],
                    GenerateDiagnosticPack = false
                },
                DirectVoucherActionKind.PurchaseOrDebitNote => new TallyVoucherExportRequest
                {
                    PurchaseRanges = [scopedRange],
                    GenerateDiagnosticPack = false
                },
                DirectVoucherActionKind.SalesOrCreditNote => new TallyVoucherExportRequest
                {
                    SalesRanges = [scopedRange],
                    GenerateDiagnosticPack = false
                },
                _ => null
            };
            if (exportRequest is null)
                return (0, $"No Tally export route for action '{actionKind}'.");

            var exportResult = await _tallyCoordinator.ExportSelectedAsync(exportRequest, ct).ConfigureAwait(false);
            if (exportResult.Imported > 0)
                return (exportResult.Imported, string.Empty);

            var status = !string.IsNullOrWhiteSpace(exportResult.Status)
                ? exportResult.Status.Trim()
                : $"Export returned 0 imported (Errors={exportResult.TallyErrors}, Conflicts={exportResult.ConflictsBlocked}).";
            return (0, status);
        }

        var ledgerVoucherActionService = new AccountingPartyVoucherActionService(
            ledgerVerificationBookSource,
            ledgerVerificationRepo,
            _journalRepository,
            _bankingRepository,
            _purchaseRecordRepository,
            _salesRecordRepository,
            _masterRepository,
            _ledgerTotalService,
            async (clientId, financialYear, actionKind, fromDate, toDate, ct) =>
            {
                var (synced, _) = await SyncLedgerVerificationVouchersToTallyAsync(
                    clientId, financialYear, actionKind, fromDate, toDate, ct).ConfigureAwait(false);
                return synced;
            },
            QueueDeletedAahVoucherFromLedgerVerification,
            SyncLedgerVerificationVouchersToTallyAsync);
        _ledgerVerificationViewModel = new LedgerVerificationViewModel(
            _clientContext,
            ledgerVerificationService,
            ledgerVerificationBookSource,
            ledgerVerificationRepo,
            ledgerVoucherActionService,
            new PartyReconciliationWorkbookExporter(),
            _liveChangeHub,
            (clientId, fy) => _masterRepository.Get(clientId, fy, includeArchived: false)
                .Where(m => m.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase) && !m.IsArchived && !string.IsNullOrWhiteSpace(m.Gstin))
                .GroupBy(m => TallyMasterIdentity.Key(m.Name), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Gstin.Trim(), StringComparer.OrdinalIgnoreCase),
            () => !NetworkClientRuntime.IsNetworkClient &&
                  (DesktopPermissionService.CanMutateAccounting(_governanceRepository, GovernancePermissions.EditAccounting) ||
                   DesktopPermissionService.CanMutateAccounting(_governanceRepository, GovernancePermissions.JournalCreate)),
            NavigateFromLedgerVerification,
            OpenLedgerMasterForParty);

        var tallyExportSelectionContext = new TallyExportSelectionContext();

        _bankingViewModel =
            new BankingViewModel(
                _bankingRepository,
                new BankStatementImportService(_bankingRepository, _masterRepository),
                new BankReconciliationService(_bankingRepository),
                bankTransferReconciliationService,
                bankLedgerMappingService,
                new CashEntryService(_bankingRepository, _masterRepository),
                new BankingWorkbookReportService(_bankingRepository, _masterRepository),
                _masterRepository,
                _ledgerTotalService,
                new AdvancedClosingCashRepairService(_ledgerTotalService, _bankingRepository, _journalRepository, _masterRepository, clientPreferenceRepository),
                _clientContext,
                _importActivityRepository,
                _importActivityContext,
                tallyExportSelectionContext,
                new PdfBankStatementPipelineService(_applicationPreferences),
                _liveChangeHub,
                _workspaceStateCache,
                clientPreferenceRepository,
                _applicationPreferences.GetBool(ApplicationSettingKeys.BankingShowMappedDefault),
                _automationService,
                _transactionAutomationService,
                tallyBankStatementReconciliationService,
                () => _tallyCoordinator.IsConnected,
                () =>
                {
                    var currentClient = _clientContext.CurrentClient;
                    return currentClient is not null && _tallyRepository.GetLinkForClient(currentClient.Id) is not null;
                },
                () => _ = OpenPartyLedgerMappingShortcutAsync(GstAccountLedgerModules.Purchase));

        _journalViewModel.AttachTallyCoordinator(_tallyCoordinator);
        _bankingViewModel.AttachTallyCoordinator(_tallyCoordinator);
        _balanceSheetViewModel.AttachTallyCoordinator(_tallyCoordinator);
        _profitAndLossViewModel.AttachTallyCoordinator(_tallyCoordinator);
        _ledgerVerificationViewModel.AttachTallyCoordinator(_tallyCoordinator);

        _branchDivisionEngine = new BranchDivisionEngine(
            ApplicationDataPaths.DatabasePath,
            (changedClientId, changedFy) => _ledgerTotalService.Invalidate(changedClientId, changedFy),
            QueueDeletedCounterpartJournalInTally);
        _branchDivisionsViewModel = new BranchDivisionsViewModel(
            _clientContext,
            _branchDivisionEngine,
            _liveChangeHub,
            () => !NetworkClientRuntime.IsNetworkClient &&
                  (DesktopPermissionService.CanMutateAccounting(_governanceRepository, GovernancePermissions.EditAccounting) ||
                   DesktopPermissionService.CanMutateAccounting(_governanceRepository, GovernancePermissions.JournalCreate)),
            NavigateToBranchJournalVoucher);

        _clientsViewModel =
            new ClientManagementViewModel(
                _clientRepository,
                _gstinProfileLookupService,
                _eReturnsRootContext,
                _clientContext,
                _profileSyncContext,
                _importActivityRepository,
                applicationPreferenceRepository,
                governanceRepository,
                _masterRepository,
                _secureLanServerService,
                _automationService);
        RefreshWorkspaceMobileQrCommand = new AsyncRelayCommand(() => _clientsViewModel.RefreshWorkspaceMobileQrAsync());
        _clientsViewModel.WorkspaceOpenRequested +=
            OnClientWorkspaceOpenRequested;

        _clientsViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ClientManagementViewModel.HomeMobileQrImage)) OnPropertyChanged(nameof(WorkspaceMobileQrImage));
            if (e.PropertyName == nameof(ClientManagementViewModel.HomeMobileQrText)) OnPropertyChanged(nameof(WorkspaceMobileQrText));
            if (e.PropertyName == nameof(ClientManagementViewModel.HomeMobileCode)) OnPropertyChanged(nameof(WorkspaceMobileCode));
            if (e.PropertyName == nameof(ClientManagementViewModel.HomeMobileUserCaption)) OnPropertyChanged(nameof(WorkspaceMobileUserCaption));
        };

        _portalLoginsViewModel = new PortalLoginsViewModel(
            _clientContext,
            clientPreferenceRepository,
            _automationService);

        _dashboardViewModel =
            new DashboardViewModel(
                _clientContext,
                _importActivityRepository,
                _importActivityContext,
                _tallyCoordinator,
                _refreshCoordinator,
                _bankingRepository,
                _purchaseRecordRepository,
                _salesRecordRepository,
                _journalRepository,
                _gstRepository,
                _masterRepository,
                _stockMasterRepository,
                _actionRequiredRepository,
                _tallyRepository,
                tallyExportSelectionContext,
                _automationService,
                clientPreferenceRepository,
                _workspaceStateCache,
                _liveChangeHub,
                _applicationPreferences,
                bankLedgerMappingService,
                governanceRepository,
                _applicationPreferences.GetBool(ApplicationSettingKeys.TallySelectAllDefault));

        _dashboardNavigationItem =
            new NavigationItem(
                "Dashboard",
                "⌂",
                "Detailed selected-client overview",
                () => _dashboardViewModel);

        var cashEntryViewModel =
            new CashEntryViewModel(
                _bankingViewModel);

        _bankingNavigationItem =
            new NavigationItem(
                "Banking",
                "B",
                "Bank Statements, balances, transfers, mapping and reports",
                () => _bankingViewModel);

        _cashEntryNavigationItem =
            new NavigationItem(
                "Cash Entry",
                "C",
                "Cash Payment, Cash Receipt, Journal and mapping",
                () => cashEntryViewModel);

        _purchaseNavigationItem =
            new NavigationItem(
                "Purchase",
                "P",
                "Purchase, RCM and Debit Note records",
                () => _purchaseViewModel);

        _salesNavigationItem =
            new NavigationItem(
                "Sales",
                "S",
                "Sales and Credit Note records",
                () => _salesViewModel);

        _ledgerMasterNavigationItem =
            new NavigationItem(
                "Ledger Master",
                "L",
                "Tally Groups, Ledgers, Voucher Types and accounting masters",
                () => _masterViewModel);

        _stockMasterNavigationItem =
            new NavigationItem(
                "Stock Master",
                "M",
                "Tally Stock Items, Groups, Units, Godowns and conversion mappings",
                () => _stockMasterViewModel);

        _journalNavigationItem =
            new NavigationItem(
                "Journal",
                "J",
                "Generated and manual GST Journal vouchers",
                () => _journalViewModel);

        _balanceSheetNavigationItem =
            new NavigationItem(
                "Balance Sheet",
                "BS",
                "Linked to Tally synced vouchers & opening balances (with AAH Books view)",
                () => _balanceSheetViewModel);

        _profitAndLossNavigationItem =
            new NavigationItem(
                "P&L",
                "PL",
                "Linked to Tally synced vouchers & opening balances (with AAH Books view)",
                () => _profitAndLossViewModel);

        _financialStatementsNavigationItem =
            new NavigationItem(
                "Financial Statements",
                "FS",
                "Basic Info, FY/PY TB, Stock, Debtors, Creditors, Notes and complete exports",
                () => _financialStatementsViewModel,
                showToggle: true,
                toggleChanged: enabled =>
                {
                    if (_clientContext.CurrentClient is not null && _financialStatementsViewModel.FinancialStatementsEnabled != enabled)
                        _financialStatementsViewModel.FinancialStatementsEnabled = enabled;
                });
        _financialStatementsViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(FinancialStatementsViewModel.FinancialStatementsEnabled))
                _financialStatementsNavigationItem.SetToggleValue(_financialStatementsViewModel.FinancialStatementsEnabled, notifyAction: false);
        };

        _incomeTaxNavigationItem =
            new NavigationItem(
                "Income Tax",
                "IT",
                "Form 3CB preparation and future Income Tax reports",
                () => _incomeTaxViewModel);

        _gstNavigationItem =
            new NavigationItem(
                "GST",
                "G",
                "GSTR-3B and portal ledger reconciliation",
                () => { _gstViewModel.SelectedTabIndex = 0; return _gstViewModel; });

        _portalLoginsNavigationItem =
            new NavigationItem(
                "Portal Logins",
                "↗",
                "GST and Income Tax credentials, assisted Chrome login and login status",
                () => { _portalLoginsViewModel.PrepareForDisplay(); return _portalLoginsViewModel; });

        _taxCreditNavigationItem =
            new NavigationItem(
                "26AS",
                "26",
                "Form 26AS tax-credit import and Books reconciliation",
                () => _taxCreditViewModel);

        _ledgerVerificationNavigationItem =
            new NavigationItem(
                "Ledger Verification",
                "LV",
                "3-Way Party Statement, AAH Books & Tally XML matching, monthly closing & voucher creation",
                () => _ledgerVerificationViewModel);

        _branchDivisionsNavigationItem =
            new NavigationItem(
                "Branch / Divisions",
                "BD",
                "Auto-created sibling branch ledgers, inter-branch bank transfer matching & counterpart Journals",
                () => { _branchDivisionsViewModel.PrepareForDisplay(); return _branchDivisionsViewModel; });

        _tallyClientViewModel = new TallyClientViewModel(
            _clientContext, _tallyRepository, _tallyCoordinator, _governanceRepository);
        _tallyNavigationItem =
            new NavigationItem(
                "Tally",
                "TY",
                "Client-specific Tally connection, authority and deleted-voucher re-import",
                () => { _tallyClientViewModel.RefreshLocal(); return _tallyClientViewModel; });

        _mobileLinkViewModel = new MobileLinkViewModel(
            _clientContext,
            _secureLanServerService,
            _applicationPreferences,
            _liveChangeHub,
            module => _ = OpenPartyLedgerMappingShortcutAsync(module));
        _mobileLinkNavigationItem =
            new NavigationItem(
                "Mobile Link",
                "ML",
                "Client/FY-specific phone link, live status and invoice mapping queue",
                () => { _mobileLinkViewModel.PrepareForDisplay(); return _mobileLinkViewModel; });

        _nilReturnsNavigationItem =
            new NavigationItem(
                "Nil Returns",
                "NR",
                "Verified GSTR-3B Nil/Nil-Sales periods used by GST Journal creation",
                () => { _gstViewModel.SelectedTabIndex = 1; return _gstViewModel; });

        var financeRepository = new SqliteFinanceControlRepository();
        financeRepository.Initialize();
        var fixedAssetDiscoveryService = new FixedAssetDiscoveryService(_masterRepository, _tallyRepository);
        _fixedAssetsViewModel = new FixedAssetsViewModel(_clientContext, financeRepository, fixedAssetDiscoveryService, _liveChangeHub);
        _fixedAssetsNavigationItem =
            new NavigationItem(
                "Fixed Assets",
                "FA",
                "Fixed asset register, depreciation and disposal details",
                () => _fixedAssetsViewModel);
        _financeControlCenterViewModel = new FinanceControlCenterViewModel(
            _clientContext,
            financeRepository,
            _automationService,
            _liveChangeHub,
            _applicationPreferences);
        _financeNavigationItem =
            new NavigationItem(
                "Finance Center",
                "F",
                "Close, search, audit, cash flow, ageing, rules, budgets and controls",
                () => _financeControlCenterViewModel);

        _actionCenterViewModel =
            new ActionCenterViewModel(
                _clientContext,
                _actionRequiredRepository,
                _clientRepository,
                _automationService);
        _actionCenterViewModel.OpenActionRequested += (_, action) => NavigateFromActionCenter(action);
        _actionCenterViewModel.ActionAvailabilityChanged +=
            OnActionAvailabilityChanged;

        _actionCenterNavigationItem =
            new NavigationItem(
                "Action Center",
                "!",
                "Shows only files/imports that failed or were blocked before successful import",
                () => _actionCenterViewModel);

        // Settings performs folder, notification, holiday and LAN diagnostics reads.
        // Do not do that work while the shell is being composed; create the page on first use.
        _settingsNavigationItem =
            new NavigationItem(
                "Settings",
                "⚙",
                "Application, automation folders, PDF, Tally, Security & LAN, shortcut and appearance settings",
                GetSettingsViewModel);

        _teamViewModel = new TeamViewModel(_clientContext);
        _teamViewModel.PropertyChanged += OnTeamViewModelPropertyChanged;
        _workViewModel = new WorkViewModel(_clientContext);
        _notificationCenterViewModel = new NotificationCenterViewModel();
        _teamNavigationItem = new NavigationItem("Team", "T", "Private/Global/Client chat, presence and shared files", () => _teamViewModel);
        _workNavigationItem = new NavigationItem("Work", "W", "Tasks, Queries, Access Requests and Approvals", () => _workViewModel);
        _notificationNavigationItem = new NavigationItem("Notifications", "N", "Security, messages, remote assist, tasks, imports, updates and system history", () => _notificationCenterViewModel);
        if (NetworkClientRuntime.IsNetworkClient)
        {
            _remoteAssistViewModel = new RemoteAssistViewModel();
            _remoteAssistNavigationItem = new NavigationItem("Remote Assist", "R", "Review, accept, decline or end Main Server Remote Assist requests", () => _remoteAssistViewModel);
        }
        var canAdminister = !NetworkClientRuntime.IsNetworkClient && (
            governanceRepository.GetCurrentUser().RoleName.Equals(GovernanceRoles.Administrator, StringComparison.OrdinalIgnoreCase) ||
            governanceRepository.HasPermission(Environment.UserName, GovernancePermissions.ManageServer) ||
            governanceRepository.HasPermission(Environment.UserName, GovernancePermissions.ManageUsers) ||
            governanceRepository.HasPermission(Environment.UserName, GovernancePermissions.ManageDevices) ||
            governanceRepository.HasPermission(Environment.UserName, GovernancePermissions.ManageClientAccess) ||
            governanceRepository.HasPermission(Environment.UserName, GovernancePermissions.ViewAudit));
        if (canAdminister)
        {
            // Administration performs multiple security/audit reads and starts live timers.
            // Keep it completely lazy so it cannot delay normal accounting startup.
            _administrationNavigationItem = new NavigationItem(
                "Administration",
                "A",
                "Users, devices, access, security, remote AAH, deployment and audit",
                GetAdministrationViewModel);
        }

        _automationService.ActionRequiredChanged +=
            OnActionAvailabilityChanged;
        _automationService.ClientRegistryChanged +=
            OnAutomationClientRegistryChanged;

        NavigationItems = [];
        TopClientChoices = [];
        TopFinancialYearChoices = [];
        CloseWorkspaceCommand = new RelayCommand(CloseWorkspace);
        OpenSettingsCommand = new RelayCommand(OpenSettings);
        RefreshTallyCommand = new AsyncRelayCommand(
            RefreshTallySafeAsync,
            () => !_tallyCoordinator.IsBusy);
        ConfirmTopTallyLinkCommand = new AsyncRelayCommand(
            ConfirmTopTallyLinkAsync, CanConfirmTopTallyLink);
        OpenLinkedTallyCommand = new AsyncRelayCommand(
            OpenLinkedTallyAsync,
            CanOpenLinkedTally);
        ShowLinkedTallyInfoCommand = new RelayCommand(ShowLinkedTallyInfo);
        ToggleTallyBackgroundSyncPauseCommand = new RelayCommand(() =>
        {
            _tallyCoordinator.IsBackgroundSyncPaused = !_tallyCoordinator.IsBackgroundSyncPaused;
            ApplicationState = _tallyCoordinator.IsBackgroundSyncPaused
                ? "Tally background sync paused (manual Refresh/Export still active)."
                : "Tally background sync resumed.";
        });
        FlushPendingTallyPartyUpdatesCommand = new AsyncRelayCommand(FlushPendingTallyPartyUpdatesAsync, () => PendingTallyPartyUpdateCount > 0 && !_tallyCoordinator.IsBusy);

        // Startup is intentionally neutral: always open the Client Directory instead
        // of silently reopening the client from the previous session. This avoids
        // posting/importing into a workspace merely because it was open yesterday.
        CloseWorkspaceCore(clearRepository: true);
        RefreshTopWorkspaceSelectors();
        ApplicationState = "Client Directory ready. Preparing client caches in the background…";

        _taxCreditViewModel.AttachWorkspaceCache(_workspaceStateCache);
        _workspaceStateCache.ModuleReady += OnWorkspaceModuleReady;
        _workspaceStateCache.ModuleAuthoritativeReady += OnWorkspaceModuleAuthoritativeReady;
        _workspaceStateCache.ModuleFailed += OnWorkspaceModuleFailed;
        // Fix130: do not start multi-client SQLite/cache preparation synchronously inside
        // the Accounting shell constructor. App starts it immediately after the persistent
        // application host / Workspace Selector paints, before any Client/FY must be opened.
        // The bounded cache service then prepares every non-archived client in Last-Opened order.

        // LAN clients must never probe/control local Tally. They consume only the filtered Main Server
        // snapshot and server-approved collaboration/update APIs. Tally live connectivity remains
        // Main Server/local-desktop authority even if a copied preference says Auto Connect.
        if (!NetworkClientRuntime.IsNetworkClient && _applicationPreferences.GetBool(ApplicationSettingKeys.TallyAutoConnect))
            _tallyCoordinator.Start();
    }

    /// <summary>
    /// Fix130: start bounded global Client/FY preparation after the application host has painted.
    /// No Client/FY selection is required. Safe to call repeatedly; the first call owns startup scheduling.
    /// </summary>
    public void StartDeferredWorkspacePreparation()
    {
        if (Interlocked.Exchange(ref _deferredWorkspacePreparationStarted, 1) != 0) return;
        // Client enumeration and all snapshot reads belong off the WPF dispatcher.
        _ = Task.Run(() =>
        {
            try
            {
                var clients = _clientRepository.GetAll(includeArchived: false).ToArray();
                _workspaceStateCache.StartPreload(clients);
                _financeControlCenterViewModel.StartBackgroundPreparation(clients);
            }
            catch (Exception exception) { PipelineRuntimeDiagnostics.NavigationFailed("Global startup cache", exception); }
        });
    }

    /// <summary>
    /// Accounting and Audit share repositories/background authority, but only the visible shell
    /// should hydrate WPF collections/navigation. Hidden Accounting remains current through the
    /// workspace cache and paints the latest prepared snapshot when reactivated.
    /// </summary>
    public void SetAccountingPresentationActive(bool active)
    {
        if (_accountingPresentationActive == active) return;
        _accountingPresentationActive = active;
        if (!active)
        {
            var closingClient = _clientContext.CurrentClient;
            if (closingClient is not null)
                _workspaceStateCache.CheckpointPresentationClose(
                    closingClient.Id, closingClient.FinancialYear, _workspaceStateCache.RegisteredModules);
            _financeControlCenterViewModel.CheckpointPresentationClose();
            _financeControlCenterViewModel.SetPresentationActive(false);
            Interlocked.Increment(ref _workspaceNavigationRefreshVersion);
            return;
        }

        var client = _clientContext.CurrentClient;
        if (client is not null && _workspaceStateCache.TryPeekReadOnly(client.Id, client.FinancialYear, out var snapshot))
            QueueWarmCurrentWorkspaceAfterPaint(snapshot);
        QueueWorkspaceNavigationRefresh();
    }

    public ObservableCollection<NavigationItem> NavigationItems { get; }

    public RelayCommand CloseWorkspaceCommand { get; }

    public RelayCommand OpenSettingsCommand { get; }

    public AsyncRelayCommand RefreshTallyCommand { get; }
    public AsyncRelayCommand ConfirmTopTallyLinkCommand { get; }
    public AsyncRelayCommand OpenLinkedTallyCommand { get; }
    public RelayCommand ShowLinkedTallyInfoCommand { get; }

    public ObservableCollection<TopClientWorkspaceChoice> TopClientChoices { get; }
    public ObservableCollection<TopFinancialYearChoice> TopFinancialYearChoices { get; }

    public TopClientWorkspaceChoice? SelectedTopClientChoice
    {
        get => _selectedTopClientChoice;
        set
        {
            if (ReferenceEquals(_selectedTopClientChoice, value))
                return;
            _selectedTopClientChoice = value;
            OnPropertyChanged();
            if (_refreshingTopWorkspaceSelectors)
                return;

            RebuildTopFinancialYearChoices(value, _clientContext.CurrentClient?.FinancialYear);
            if (_selectedTopFinancialYearChoice is not null)
                SwitchTopWorkspace(_selectedTopFinancialYearChoice.ClientId);
        }
    }

    public TopFinancialYearChoice? SelectedTopFinancialYearChoice
    {
        get => _selectedTopFinancialYearChoice;
        set
        {
            if (ReferenceEquals(_selectedTopFinancialYearChoice, value))
                return;
            _selectedTopFinancialYearChoice = value;
            OnPropertyChanged();
            if (!_refreshingTopWorkspaceSelectors && value is not null)
                SwitchTopWorkspace(value.ClientId);
        }
    }

    public ObservableCollection<TallyCompanyInfo> TallyCompanies =>
        _tallyCoordinator.OpenCompanies;

    public TallyCompanyInfo? SelectedTallyCompany
    {
        get => _tallyCoordinator.SelectedCompany;
        set
        {
            if (ReferenceEquals(_tallyCoordinator.SelectedCompany, value))
            {
                return;
            }

            _tallyCoordinator.SelectedCompany = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TallyLinkActionLabel));
            OnPropertyChanged(nameof(TallyLinkActionTooltip));
            OnPropertyChanged(nameof(TallyConnectionBadgeText));
            ConfirmTopTallyLinkCommand.RaiseCanExecuteChanged();
            OpenLinkedTallyCommand.RaiseCanExecuteChanged();
        }
    }

    // Mirror the original singular Tally module's three distinct stages:
    // Confirm Link (unlinked), Change Link (different chosen CompanyKey),
    // Linked (already confirmed). A saved link is not proof of a LIVE company.
    // The coordinator's own connection status handles offline/not-open/syncing.
    public string TallyLinkActionLabel
    {
        get
        {
            var current = _clientContext.CurrentClient;
            var link = current is null ? null : _tallyRepository.GetLinkForClient(current.Id);
            if (link is null) return "Link";
            return _tallyCoordinator.IsCurrentSelectionPending() ? "Change Link" : "Linked";
        }
    }

    private bool CanConfirmTopTallyLink()
    {
        var current = _clientContext.CurrentClient;
        var selected = SelectedTallyCompany;
        if (NetworkClientRuntime.IsNetworkClient || current is null || selected is null ||
            _tallyCoordinator.IsBusy || !_tallyCoordinator.IsConnected ||
            !_tallyCoordinator.IsCurrentSelectionPending()) return false;
        // Reuse exactly the normal link identity gate; a company linked to
        // another client or an invalid GST/FY is never silently adopted.
        return (!selected.IsLinked || selected.LinkedClientId == current.Id) &&
               TallyLiveConnectionCoordinator.CanConfirmIdentity(current, selected);
    }

    public string TallyLinkActionTooltip =>
        TallyLinkActionLabel == "Linked"
            ? "Already linked to this active Client/FY. The live Tally company may still be closed."
            : "Confirm the selected open Tally CompanyKey only for the active Client/FY accounting scope.";

    public string TallyConnectionStatus => _tallyCoordinator.ConnectionStatus;

    public string TallyConnectionBadgeText => FormatTallyConnectionBadge(
        IsTallyConnected, IsTallyBusy, TallyConnectionStatus, TallyLinkActionLabel);

    internal static string FormatTallyConnectionBadge(
        bool isConnected, bool isBusy, string? connectionStatus, string? linkActionLabel)
    {
        if (isBusy) return "Syncing…";
        var status = (connectionStatus ?? string.Empty).Trim();
        if (status.Contains("offline", StringComparison.OrdinalIgnoreCase) ||
            status.Contains("not reachable", StringComparison.OrdinalIgnoreCase) ||
            !isConnected)
            return "Offline";
        if (status.Contains("rechecking", StringComparison.OrdinalIgnoreCase) ||
            status.Contains("cooling down", StringComparison.OrdinalIgnoreCase) ||
            status.Contains("retry", StringComparison.OrdinalIgnoreCase))
            return "Rechecking";
        if (status.Contains("linked", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(linkActionLabel, "Linked", StringComparison.OrdinalIgnoreCase))
            return "Linked";
        return status.Contains("checking", StringComparison.OrdinalIgnoreCase)
            ? "Checking…"
            : "Connected";
    }

    public bool IsTallyConnected =>
        _tallyCoordinator.IsConnected;

    public bool IsTallyBusy =>
        _tallyCoordinator.IsBusy;

    public bool IsTallyBackgroundSyncPaused =>
        _tallyCoordinator.IsBackgroundSyncPaused;

    public string TallyPauseButtonToolTip => IsTallyBackgroundSyncPaused
        ? "Background 5s Tally sync is PAUSED. Click to resume auto-sync (manual Refresh/Export always work)."
        : "Pause background 5s Tally polling while keeping manual Refresh & Export instant.";

    public RelayCommand ToggleTallyBackgroundSyncPauseCommand { get; }

    public int PendingTallyPartyUpdateCount
    {
        get => _pendingTallyPartyUpdateCount;
        private set
        {
            if (!SetProperty(ref _pendingTallyPartyUpdateCount, value)) return;
            OnPropertyChanged(nameof(HasPendingTallyPartyUpdates));
            OnPropertyChanged(nameof(PendingTallyPartyButtonLabel));
            FlushPendingTallyPartyUpdatesCommand.RaiseCanExecuteChanged();
        }
    }

    public bool HasPendingTallyPartyUpdates => _pendingTallyPartyUpdateCount > 0;

    public string PendingTallyPartyButtonLabel => $"Sync Party ({_pendingTallyPartyUpdateCount})";

    public AsyncRelayCommand FlushPendingTallyPartyUpdatesCommand { get; }

    private void RefreshPendingTallyPartyUpdateCount() =>
        PendingTallyPartyUpdateCount = _tallyCoordinator.GetPendingPartyMetadataUpdateCount(_clientContext.CurrentClient);

    private async Task FlushPendingTallyPartyUpdatesAsync()
    {
        var result = await _tallyCoordinator.FlushPendingPartyMetadataNowAsync();
        RefreshPendingTallyPartyUpdateCount();
        ApplicationState = result.Message;
    }

    private readonly Stack<string> _navBackStack = new();
    private readonly Stack<string> _navForwardStack = new();
    private bool _suppressNavHistory;
    private RelayCommand? _navigateBackCommand;
    private RelayCommand? _navigateForwardCommand;

    public string AppVersionDisplay =>
        System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(4) ?? "4.0.0";

    public RelayCommand NavigateBackCommand =>
        _navigateBackCommand ??= new RelayCommand(NavigateBack, () => _navBackStack.Count > 0);

    public RelayCommand NavigateForwardCommand =>
        _navigateForwardCommand ??= new RelayCommand(NavigateForward, () => _navForwardStack.Count > 0);

    private void NavigateBack()
    {
        if (_navBackStack.Count == 0) return;
        var currentTitle = _selectedNavigationItem?.Title;
        var target = _navBackStack.Pop();
        if (!string.IsNullOrWhiteSpace(currentTitle))
            _navForwardStack.Push(currentTitle);
        _suppressNavHistory = true;
        try { NavigateAnywhere(target); }
        finally
        {
            _suppressNavHistory = false;
            NavigateBackCommand.RaiseCanExecuteChanged();
            NavigateForwardCommand.RaiseCanExecuteChanged();
        }
    }

    private void NavigateForward()
    {
        if (_navForwardStack.Count == 0) return;
        var currentTitle = _selectedNavigationItem?.Title;
        var target = _navForwardStack.Pop();
        if (!string.IsNullOrWhiteSpace(currentTitle))
            _navBackStack.Push(currentTitle);
        _suppressNavHistory = true;
        try { NavigateAnywhere(target); }
        finally
        {
            _suppressNavHistory = false;
            NavigateBackCommand.RaiseCanExecuteChanged();
            NavigateForwardCommand.RaiseCanExecuteChanged();
        }
    }

    public NavigationItem? SelectedNavigationItem
    {
        get => _selectedNavigationItem;
        set
        {
            if (HasBranchWorkspaces && value is not null && !NavigationItems.Contains(value))
                return;
            var previousTitle = _selectedNavigationItem?.Title;
            if (!SetProperty(ref _selectedNavigationItem, value))
                return;
            if (!_suppressNavHistory &&
                !string.IsNullOrWhiteSpace(previousTitle) &&
                value is not null &&
                !previousTitle.Equals(value.Title, StringComparison.OrdinalIgnoreCase))
            {
                _navBackStack.Push(previousTitle);
                if (_navBackStack.Count > 40)
                {
                    var keep = _navBackStack.Take(40).Reverse().ToArray();
                    _navBackStack.Clear();
                    foreach (var item in keep) _navBackStack.Push(item);
                }
                _navForwardStack.Clear();
                NavigateBackCommand.RaiseCanExecuteChanged();
                NavigateForwardCommand.RaiseCanExecuteChanged();
            }
            if (value is null)
            {
                _selectedNavigationPage = null;
                return;
            }

            var nextPage = value.PageFactory();
            _selectedNavigationPage = nextPage;
            if (ReferenceEquals(CurrentPage, nextPage))
            {
                // Sidebar/workspace rebuilds can temporarily clear and re-select the
                // same NavigationItem.  That is not a real navigation and must not
                // reload Journal/GST/Purchase or start another accounting refresh.
                return;
            }

            var previousPage = CurrentPage;
            CurrentPage = nextPage;
            SchedulePageTransition(previousPage, nextPage);
        }
    }

    private bool _teamChatPopupOpen;

    internal void SetTeamChatPopupOpen(bool open)
    {
        _teamChatPopupOpen = open;
        _teamViewModel?.SetPollingActive(open || ReferenceEquals(_currentPage, _teamViewModel));
    }

    public PageViewModel? CurrentPage
    {
        get => _currentPage;
        private set
        {
            if (SetProperty(ref _currentPage, value))
            {
                OnPropertyChanged(nameof(WorkspacePageTitle));
                OnPropertyChanged(nameof(WorkspacePageSubtitle));
                _workViewModel?.SetPollingActive(ReferenceEquals(value, _workViewModel));
                _teamViewModel?.SetPollingActive(_teamChatPopupOpen || ReferenceEquals(value, _teamViewModel));
            }
        }
    }

    public bool HasActiveWorkspace =>
        _clientContext.CurrentClient is not null;

    public string WorkspacePageTitle =>
        _isPrivateBranchActive && SelectedBranchWorkspace is { } selected
            ? selected.DisplayName + " · " + (CurrentPage?.Title ?? "Dashboard")
            : CurrentPage?.Title ?? string.Empty;
    public string WorkspacePageSubtitle =>
        _isPrivateBranchActive && SelectedBranchWorkspace is { } selected
            ? "Branch · " + selected.Gstin + " · FY " + CurrentFinancialYear
            : CurrentPage?.Subtitle ?? string.Empty;

    // Branch scopes must never reuse legacy ClientId/FY repositories under a
    // different visual label. Only the unbranched NORMAL scope can post there.
    public ObservableCollection<BranchAccountingWorkspace> BranchWorkspaces { get; } = [];
    public bool HasBranchWorkspaces => BranchWorkspaces.Count > 1;

    // Display every configured branch on the LEFT, even when separate books
    // have not yet been enabled. Browsing never silently activates a new
    // accounting importer or reassigns historical parent records.
    public ObservableCollection<BranchAccountingWorkspace> SidebarBranchWorkspaces { get; } = [];
    public bool HasConfiguredBranchWorkspaces => SidebarBranchWorkspaces.Count > 1;
    public string BranchAccountingHint => _branchWorkspaceProblem.Length > 0
        ? "Branch review required: " + _branchWorkspaceProblem
        : HasBranchWorkspaces
            ? "Select Consolidated or a branch"
            : "Separate books are off. Enable them in Client Directory to open branch modules.";
    public BranchAccountingWorkspace? SelectedSidebarBranchWorkspace
    {
        get => HasBranchWorkspaces ? _selectedBranchWorkspace : SidebarBranchWorkspaces.FirstOrDefault();
        set
        {
            if (value is null || !HasBranchWorkspaces) return;
            // Match the authoritative, permission-gated accounting scopes, not
            // arbitrary display rows constructed from GST registrations.
            var authorizedScope = BranchWorkspaces.FirstOrDefault(x =>
                x.ScopeId.Equals(value.ScopeId, StringComparison.OrdinalIgnoreCase));
            if (authorizedScope is not null) SelectedBranchWorkspace = authorizedScope;
        }
    }

    public BranchAccountingWorkspace? SelectedBranchWorkspace
    {
        get => _selectedBranchWorkspace;
        set
        {
            if (value is null || _clientContext.CurrentClient is null) return;
            if (!BranchWorkspaces.Contains(value) || ReferenceEquals(_selectedBranchWorkspace, value)) return;
            if (_refreshingBranchWorkspaces) return;
            try
            {
                var client = _clientContext.CurrentClient;
                var parent = _privateBranchParentClientId > 0
                    ? _clientRepository.GetById(_privateBranchParentClientId)
                    : client;
                if (parent is null || parent.IsArchived ||
                    !_governanceRepository.HasClientAccess(Environment.UserName, parent.Id, parent.FinancialYear))
                    throw new InvalidOperationException("The parent Client is not authorised for this user.");
                if (value.IsConsolidated)
                {
                    if (client.Id != parent.Id)
                    {
                        _clientRepository.SetCurrent(parent.Id);
                        _clientContext.SetCurrent(_clientRepository.GetCurrent());
                    }
                    else
                    {
                        _selectedBranchWorkspace = value;
                        OnPropertyChanged();
                        RebuildWorkspaceNavigation("Dashboard");
                    }
                    return;
                }
                if (value.ScopeId == "REVIEW")
                    throw new InvalidOperationException("Branch ownership must be corrected before opening its books.");
                var savedBranches = ClientBranchCatalog.Resolve(parent,
                    _applicationPreferences.Get(ClientBranchCatalog.Key(parent.Id)));
                var selectedBranch = savedBranches.SingleOrDefault(b =>
                    b.BranchId.Equals(value.ScopeId, StringComparison.OrdinalIgnoreCase));
                if (selectedBranch is null)
                    throw new InvalidOperationException("The selected branch no longer belongs to this parent Client.");
                var privateClient = _privateBranchAccounts.GetOrCreate(
                    parent.Id, selectedBranch.BranchId, selectedBranch.Name, selectedBranch.Gstin);
                // Reuse the existing new-Client Master-first chart preparation
                // under the branch's private ClientId; never clone vouchers or
                // overwrite a branch chart that has already been edited.
                if (!_masterRepository.HasRecords(privateClient.Id, privateClient.FinancialYear))
                    _masterRepository.Upsert(privateClient.Id, privateClient.FinancialYear,
                        MasterSynchronizationService.StandardStructure(
                            string.IsNullOrWhiteSpace(parent.LegalName) ? parent.ClientName : parent.LegalName));
                var familyForNewBranch = _branchDivisionEngine.GetBranchFamily(privateClient.Id);
                if (familyForNewBranch is not null)
                    _branchDivisionEngine.EnsureSiblingBranchLedgers(familyForNewBranch);
                // The existing Purchase/Sales/Banking/Journal repositories are
                // keyed by ClientId + FY. A private saved ClientId isolates the
                // branch without duplicating the Client Directory entry.
                _clientRepository.SetCurrent(privateClient.Id);
                _clientContext.SetCurrent(_clientRepository.GetCurrent());
            }
            catch (Exception ex)
            {
                _branchWorkspaceProblem = ex.Message;
                ApplicationState = "Branch scope not changed: " + ex.Message;
                OnPropertyChanged(nameof(SelectedBranchWorkspace));
            }
        }
    }

    private void RefreshBranchWorkspaces()
    {
        _refreshingBranchWorkspaces = true;
        try
        {
            BranchWorkspaces.Clear();
            SidebarBranchWorkspaces.Clear();
            _selectedBranchWorkspace = null;
            _branchWorkspaceProblem = string.Empty;
            _branchParentDisplayName = string.Empty;
            _privateBranchParentClientId = 0;
            _isPrivateBranchActive = false;
            var current = _clientContext.CurrentClient;
            if (current is not null && !NetworkClientRuntime.IsNetworkClient)
            {
                var owner = _privateBranchAccounts.FindByChild(current.Id);
                _isPrivateBranchActive = owner is not null;
                var parent = owner is null ? current : _clientRepository.GetById(owner.ParentClientId);
                if (parent is null)
                    throw new InvalidOperationException("The private branch parent was not found.");
                _privateBranchParentClientId = parent.Id;
                _branchParentDisplayName = parent.ClientName;
                var existingBranchCount = _privateBranchAccounts.FindByParent(parent.Id).Count;
                if (existingBranchCount >= 2)
                {
                    var ensureKey = $"{parent.Id}|{parent.FinancialYear}|{existingBranchCount}";
                    if (!_ensuredSiblingBranchScope.Equals(ensureKey, StringComparison.OrdinalIgnoreCase))
                    {
                        _ensuredSiblingBranchScope = ensureKey;
                        var ensureParentId = parent.Id;
                        _ = Task.Run(() =>
                        {
                            try
                            {
                                var fam = _branchDivisionEngine.GetBranchFamily(ensureParentId);
                                if (fam is not null)
                                {
                                    var ensured = _branchDivisionEngine.EnsureSiblingBranchLedgers(fam);
                                    if (ensured.CreatedGroups > 0 || ensured.CreatedLedgers > 0)
                                    {
                                        foreach (var b in fam.Branches)
                                            _liveChangeHub.Publish(b.ClientId, fam.FinancialYear, AccountingLiveArea.Masters, "Auto-created sibling branch ledgers");
                                    }
                                }
                            }
                            catch
                            {
                                // Non-fatal background ledger sync; opening Branch / Divisions retries directly.
                            }
                        });
                    }
                }
                var separateBooksEnabled = BranchAccountingModePreference.IsEnabled(
                    _applicationPreferences.Get(BranchAccountingModePreference.Key(parent.Id)));
                var configuredBranches = ClientBranchCatalog.Resolve(parent,
                    _applicationPreferences.Get(ClientBranchCatalog.Key(parent.Id)));
                // Navigation visibility and accounting activation are separate.
                // GSTIN registration displays a branch, but cannot turn on
                // private books or send its imports into the old parent ledger.
                try
                {
                    foreach (var scope in BranchAccountingWorkspaceCatalog.Build(parent, configuredBranches))
                        SidebarBranchWorkspaces.Add(scope);
                }
                catch (InvalidOperationException ex)
                {
                    _branchWorkspaceProblem = ex.Message;
                }
                var branches = separateBooksEnabled
                    ? configuredBranches
                    : Array.Empty<ClientBranchRecord>();
                try
                {
                    if (!separateBooksEnabled &&
                        (_isPrivateBranchActive || _privateBranchAccounts.FindByParent(parent.Id).Count > 0))
                        throw new InvalidOperationException(
                            "Private branch accounting already exists but the separate-books setting is disabled. Accounting remains locked pending reconciliation.");
                    foreach (var scope in BranchAccountingWorkspaceCatalog.Build(parent, branches))
                        BranchWorkspaces.Add(scope);
                    if (owner is not null && !BranchWorkspaces.Any(x => x.ScopeId.Equals(owner.BranchId, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException("Private branch no longer belongs to the registered parent.");
                    _selectedBranchWorkspace = owner is null
                        ? BranchWorkspaces.FirstOrDefault()
                        : BranchWorkspaces.First(x => x.ScopeId.Equals(owner.BranchId, StringComparison.OrdinalIgnoreCase));
                }
                catch (InvalidOperationException ex)
                {
                    _branchWorkspaceProblem = ex.Message;
                    _isPrivateBranchActive = false;
                    BranchWorkspaces.Clear();
                    BranchWorkspaces.Add(new BranchAccountingWorkspace(
                        parent.Id, parent.FinancialYear, "CONSOLIDATED",
                        "Consolidated — review required", "", "", true,
                        ["Dashboard", "Tally Import"], false));
                    BranchWorkspaces.Add(new BranchAccountingWorkspace(
                        parent.Id, parent.FinancialYear, "REVIEW",
                        "Branch configuration blocked", "", "", false, ["Branch Overview"], false));
                    _selectedBranchWorkspace = BranchWorkspaces[0];
                    if (SidebarBranchWorkspaces.Count < 2)
                    {
                        SidebarBranchWorkspaces.Clear();
                        foreach (var scope in BranchWorkspaces) SidebarBranchWorkspaces.Add(scope);
                    }
                }
            }
            OnPropertyChanged(nameof(SelectedBranchWorkspace));
            OnPropertyChanged(nameof(SelectedSidebarBranchWorkspace));
            OnPropertyChanged(nameof(HasBranchWorkspaces));
            OnPropertyChanged(nameof(HasConfiguredBranchWorkspaces));
            OnPropertyChanged(nameof(BranchAccountingHint));
            OnPropertyChanged(nameof(WorkspacePageTitle));
            OnPropertyChanged(nameof(WorkspacePageSubtitle));
            OnPropertyChanged(nameof(TallyConnectionStatus));
            OnPropertyChanged(nameof(TallyConnectionBadgeText));
            OnPropertyChanged(nameof(TallyLinkActionLabel));
            OnPropertyChanged(nameof(TallyLinkActionTooltip));
        }
        finally { _refreshingBranchWorkspaces = false; }
    }

    private void OpenBranchWorkspaceByScopeId(string scopeId)
    {
        if (string.IsNullOrWhiteSpace(scopeId) || !HasBranchWorkspaces) return;
        var target = SidebarBranchWorkspaces.FirstOrDefault(x =>
            x.ScopeId.Equals(scopeId, StringComparison.OrdinalIgnoreCase));
        if (target is not null)
            SelectedSidebarBranchWorkspace = target;
    }

    public double SidebarWidth => NetworkClientRuntime.IsNetworkClient ? 200d : 260d;

    public string CurrentClient =>
        string.IsNullOrWhiteSpace(_clientContext.CurrentClient?.ClientName)
            ? _clientContext.CurrentClient?.ClientCode ?? string.Empty
            : _clientContext.CurrentClient.ClientName.Trim();

    public long CurrentClientId => _clientContext.CurrentClient?.Id ?? 0;
    public string CurrentFinancialYear => _clientContext.CurrentClient?.FinancialYear ?? string.Empty;


    // Fix137 R46 R9: Ctrl+G and Dashboard All Search share one permission-aware set of
    // destinations. Hidden accounting-activity pages are included because NavigateTo already
    // knows how to open them without making them permanent sidebar items.
    public IReadOnlyList<string> GetGoToDestinations()
    {
        if (HasBranchWorkspaces)
            return NavigationItems.Select(item => item.Title).ToArray();
        var result = NavigationItems
            .Select(item => item.Title)
            .Where(title => !string.IsNullOrWhiteSpace(title))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        static void AddIfMissing(List<string> values, string title)
        {
            if (!values.Contains(title, StringComparer.OrdinalIgnoreCase)) values.Add(title);
        }

        AddIfMissing(result, "Clients");
        AddIfMissing(result, "Settings");
        if (HasActiveWorkspace)
        {
            var client = _clientContext.CurrentClient;
            if (CanViewModule(GovernancePermissions.BankView)) AddIfMissing(result, "Banking");
            if (CanViewModule(GovernancePermissions.ReadData)) AddIfMissing(result, "Cash Entry");
            if (CanViewModule(GovernancePermissions.PurchaseView)) AddIfMissing(result, "Purchase");
            if (CanViewModule(GovernancePermissions.SalesView)) AddIfMissing(result, "Sales");
            if (CanViewModule(GovernancePermissions.StockView)) AddIfMissing(result, "Stock Master");
            if (!NetworkClientRuntime.IsNetworkClient && CanViewModule(GovernancePermissions.ReadData)) AddIfMissing(result, "Fixed Assets");
            if (CanViewModule(GovernancePermissions.JournalView)) AddIfMissing(result, "Journal");
            if (CanViewModule(GovernancePermissions.ReadData))
            {
                AddIfMissing(result, "Balance Sheet");
                AddIfMissing(result, "P&L");
            }
            if (client is not null && HasValidGstin(client) && CanViewModule(GovernancePermissions.GstView))
                AddIfMissing(result, "GST");
        }

        result.Sort(StringComparer.CurrentCultureIgnoreCase);
        return result;
    }

    // Dashboard All Search works only from the already prepared current Client/FY snapshot.
    // It does not issue a new SQLite scan per keypress and therefore cannot recreate the old
    // background-refresh/scroll lag. As each module cache becomes ready it appears in search.
    public IReadOnlyList<GlobalSearchResult> SearchWorkspace(string? query, int limit = 100)
    {
        var search = (query ?? string.Empty).Trim();
        var results = new List<GlobalSearchResult>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string category, string module, string primary, string secondary, string searchable)
        {
            primary = (primary ?? string.Empty).Trim();
            secondary = (secondary ?? string.Empty).Trim();
            searchable = string.Join(" | ", new[] { category, module, primary, secondary, searchable }
                .Where(value => !string.IsNullOrWhiteSpace(value)));
            var score = GlobalSearchScore(search, primary, searchable);
            if (score < 0) return;
            var signature = $"{module}\u001f{category}\u001f{primary}\u001f{secondary}";
            if (!seen.Add(signature)) return;
            results.Add(new GlobalSearchResult
            {
                Category = category,
                ModuleTitle = module,
                PrimaryText = primary.Length == 0 ? module : primary,
                SecondaryText = secondary,
                SearchText = search,
                Score = score
            });
        }

        foreach (var destination in GetGoToDestinations())
            Add("Module", destination, destination, "Open module/page", destination);

        var client = _clientContext.CurrentClient;
        if (client is null || search.Length == 0)
            return results.OrderByDescending(item => item.Score)
                .ThenBy(item => item.PrimaryText, StringComparer.CurrentCultureIgnoreCase)
                .Take(Math.Max(1, limit)).ToArray();

        Add("Client", "Dashboard", client.ClientName.Length == 0 ? client.ClientCode : client.ClientName,
            $"{client.ClientCode} · {client.Gstin} · FY {client.FinancialYear}", GlobalSearchRecordText(client));

        if (!_workspaceStateCache.TryPeekReadOnly(client.Id, client.FinancialYear, out var snapshot))
            return results.OrderByDescending(item => item.Score)
                .ThenBy(item => item.PrimaryText, StringComparer.CurrentCultureIgnoreCase)
                .Take(Math.Max(1, limit)).ToArray();

        foreach (var record in snapshot.Masters.Where(item => !item.IsArchived))
            Add(record.Type.Length == 0 ? "Master" : record.Type, "Ledger Master", record.Name,
                $"Parent: {record.Parent} · Tally ID: {record.TallyMasterId}", GlobalSearchRecordText(record));

        foreach (var record in snapshot.StockItems)
            Add("Stock Item", "Stock Master", record.Name,
                $"Group: {record.StockGroup} · Unit: {record.BaseUnit} · HSN/SAC: {record.HsnSac}", GlobalSearchRecordText(record));

        foreach (var record in snapshot.StockUnits)
            Add("Stock Unit", "Stock Master", record.Name,
                $"UQC: {record.ReportingUqc} · Decimals: {record.DecimalPlaces}", GlobalSearchRecordText(record));

        foreach (var record in snapshot.StockSimpleMasters)
            Add(record.Type.Length == 0 ? "Stock Master" : record.Type, "Stock Master", record.Name,
                $"Parent: {record.Parent}", GlobalSearchRecordText(record));

        foreach (var record in snapshot.StockItemAliases)
            Add("Stock Item Alias", "Stock Master", record.ImportedAlias,
                $"→ {record.StockItemName} · {record.Source}", GlobalSearchRecordText(record));

        foreach (var record in snapshot.StockUnitMappings)
            Add("Stock Unit Mapping", "Stock Master", record.StockItemName,
                $"{record.ImportedUnit} → {record.FinalUnit}", GlobalSearchRecordText(record));

        foreach (var record in snapshot.QuantityConversions)
            Add("Quantity Conversion", "Stock Master", record.StockItemName,
                $"{record.ImportedUnit} → {record.FinalUnit} × {record.Factor:0.########}", GlobalSearchRecordText(record));

        foreach (var record in snapshot.StockItemUnitProfiles)
            Add("Stock Item Unit Profile", "Stock Master", record.StockItemName,
                $"{record.UnitCode} · Factor {record.FactorToBase:0.########} · {record.Source}", GlobalSearchRecordText(record));

        foreach (var record in snapshot.Purchases)
        {
            var number = string.IsNullOrWhiteSpace(record.DocumentNumber) ? record.SupplierName : record.DocumentNumber;
            var date = record.DocumentDate?.ToString("dd-MM-yyyy") ?? string.Empty;
            Add("Purchase Invoice / Voucher", "Purchase", number,
                $"{record.SupplierName} · {date} · {record.DocumentValue:0.00} · {record.ItemName}", GlobalSearchRecordText(record));
        }

        foreach (var record in snapshot.Sales)
        {
            var number = string.IsNullOrWhiteSpace(record.DocumentNumber) ? record.CustomerName : record.DocumentNumber;
            var date = record.DocumentDate?.ToString("dd-MM-yyyy") ?? string.Empty;
            Add("Sales Invoice / Voucher", "Sales", number,
                $"{record.CustomerName} · {date} · {record.DocumentValue:0.00} · {record.ItemName}", GlobalSearchRecordText(record));
        }

        foreach (var record in snapshot.Journals)
        {
            var lineText = string.Join(" | ", record.Lines.Select(line => GlobalSearchRecordText(line)));
            Add("Journal Voucher", "Journal",
                string.IsNullOrWhiteSpace(record.VoucherNumber) ? record.ReferenceNumber : record.VoucherNumber,
                $"{record.VoucherType} · {record.VoucherDate:dd-MM-yyyy} · {record.Narration}",
                GlobalSearchRecordText(record) + " | " + lineText);
        }

        foreach (var record in snapshot.JournalLedgerMappings)
            Add("Journal Ledger Mapping", "Journal", record.LedgerName,
                $"{record.Status} · Group {record.MasterGroup} · {record.Source}",
                GlobalSearchRecordText(record));

        if (snapshot.JournalSettings is not null)
            Add("Journal Settings", "Journal", "Journal generation settings", string.Empty,
                GlobalSearchRecordText(snapshot.JournalSettings));

        foreach (var record in snapshot.BankAccounts)
            Add("Bank Account", "Banking", record.AuthorityName,
                $"{record.BankName} · {record.AccountNumber} · {record.IfscCode}", GlobalSearchRecordText(record));

        foreach (var record in snapshot.BankTransactions)
            Add("Bank Voucher / Transaction", "Banking",
                string.IsNullOrWhiteSpace(record.ReferenceNumber) ? record.Narration : record.ReferenceNumber,
                $"{record.TransactionDate:dd-MM-yyyy} · Dr {record.Debit:0.00} · Cr {record.Credit:0.00} · {record.LedgerName}",
                GlobalSearchRecordText(record));

        foreach (var record in snapshot.BankStatements)
            Add("Bank Statement", "Banking",
                string.IsNullOrWhiteSpace(record.SourceFile) ? $"Statement #{record.Id}" : record.SourceFile,
                $"{record.PeriodFrom:dd-MM-yyyy} to {record.PeriodTo:dd-MM-yyyy} · {record.ReconciliationStatus} · Closing {record.ClosingBalance:0.00}",
                GlobalSearchRecordText(record));

        foreach (var record in snapshot.BankReconciliation)
            Add("Bank Reconciliation", "Banking",
                string.IsNullOrWhiteSpace(record.AccountName) ? record.PeriodLabel : record.AccountName,
                $"{record.PeriodLabel} · {record.Status} · Difference {record.Difference:0.00}",
                GlobalSearchRecordText(record));

        foreach (var record in snapshot.BankTransfers)
            Add("Inter-Bank Transfer", "Banking",
                string.IsNullOrWhiteSpace(record.ReferenceNumber) ? record.MatchId : record.ReferenceNumber,
                $"{record.MatchDate:dd-MM-yyyy} · {record.Amount:0.00} · {record.Status} · {record.MatchOrigin}",
                GlobalSearchRecordText(record));

        foreach (var record in snapshot.BankLedgerMappings)
            Add("Bank Ledger Mapping", "Banking",
                string.IsNullOrWhiteSpace(record.SummaryName) ? record.SourceLedgerName : record.SummaryName,
                $"{record.Status} · Source {record.SourceLedgerName} · Final {record.LedgerName} · Group {record.MasterGroup}",
                GlobalSearchRecordText(record));

        foreach (var record in snapshot.CashEntries)
            Add("Cash Voucher", "Cash Entry",
                string.IsNullOrWhiteSpace(record.ReferenceNumber) ? record.EntryLedger : record.ReferenceNumber,
                $"{record.EntryDate:dd-MM-yyyy} · Dr {record.Debit:0.00} · Cr {record.Credit:0.00} · {record.Narration}",
                GlobalSearchRecordText(record));

        foreach (var record in snapshot.GstReturns)
            Add("GST Return", "GST", record.PeriodLabel.Length == 0 ? record.PeriodKey : record.PeriodLabel,
                $"ARN {record.Arn} · {record.Gstin} · {(record.IsNilReturn ? "Nil Return" : "Filed Return")}",
                GlobalSearchRecordText(record));

        foreach (var record in snapshot.GstReconciliation)
            Add("GST Reconciliation", "GST", record.PeriodLabel.Length == 0 ? record.PeriodKey : record.PeriodLabel,
                $"{record.Status} · {record.ReviewNotes}", GlobalSearchRecordText(record));

        foreach (var record in snapshot.GstLedgerPeriods)
            Add("GST Ledger Period", "GST", record.PeriodLabel.Length == 0 ? record.PeriodKey : record.PeriodLabel,
                $"{record.LedgerType} · Closing {record.ClosingTotal:0.00} · {record.SourcePath}",
                GlobalSearchRecordText(record));

        foreach (var record in snapshot.GstNilSalesOptions)
            Add("GST Nil / Missing Sales", "Nil Returns", record.PeriodLabel.Length == 0 ? record.PeriodKey : record.PeriodLabel,
                $"{record.Status} · Input GST {record.InputGst:0.00} · {record.Source}",
                GlobalSearchRecordText(record));

        if (snapshot.GstJournalSettings is not null)
            Add("GST Journal Settings", "GST", "GST Journal generation settings", string.Empty,
                GlobalSearchRecordText(snapshot.GstJournalSettings));

        foreach (var record in snapshot.TaxCreditRows)
            Add("26AS / Tax Credit", "26AS",
                string.IsNullOrWhiteSpace(record.DeductorName) ? record.DeductorTan : record.DeductorName,
                $"TAN {record.DeductorTan} · Section {record.Section} · {record.TransactionDate:dd-MM-yyyy} · TDS {record.TaxDeducted:0.00}",
                GlobalSearchRecordText(record));

        foreach (var record in snapshot.TaxCreditReconciliationRows)
            Add("26AS Reconciliation", "26AS",
                string.IsNullOrWhiteSpace(record.DeductorName) ? record.DeductorTan : record.DeductorName,
                $"{record.Status} · {record.BooksReference} · {record.StatementAmount:0.00}", GlobalSearchRecordText(record));

        if (snapshot.TaxCreditImport is not null)
            Add("26AS Statement", "26AS",
                string.IsNullOrWhiteSpace(snapshot.TaxCreditImport.AssesseeName) ? snapshot.TaxCreditImport.Pan : snapshot.TaxCreditImport.AssesseeName,
                $"{snapshot.TaxCreditImport.StatementType} · AY {snapshot.TaxCreditImport.AssessmentYear} · PAN {snapshot.TaxCreditImport.Pan}",
                GlobalSearchRecordText(snapshot.TaxCreditImport));

        foreach (var record in snapshot.TaxCreditLedgerMasters)
            Add("26AS Ledger Master", "Ledger Master", record.Name,
                $"Parent: {record.Parent} · Tally ID: {record.TallyMasterId}", GlobalSearchRecordText(record));

        foreach (var record in snapshot.LedgerTotals)
            Add("Statement Ledger", "Balance Sheet", record.LedgerName,
                $"{record.ParentGroup} · Closing {record.ClosingBalance:0.00} · Movements {record.MovementCount}", GlobalSearchRecordText(record));

        foreach (var record in snapshot.StatementMasters)
            Add("Statement Master", "Ledger Master", record.Name,
                $"Parent: {record.Parent} · Tally ID: {record.TallyMasterId}", GlobalSearchRecordText(record));

        foreach (var record in snapshot.DashboardAccountingMetrics)
            Add("Dashboard Metric", string.IsNullOrWhiteSpace(record.TargetPage) ? "Dashboard" : record.TargetPage,
                record.Label, record.Detail, GlobalSearchRecordText(record));

        foreach (var record in snapshot.OpenActions)
            Add("Action Required", "Action Center", record.Title,
                $"{record.Module} · {record.ActionType} · {record.Detail}", GlobalSearchRecordText(record));

        return results.OrderByDescending(item => item.Score)
            .ThenBy(item => item.Category, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.PrimaryText, StringComparer.CurrentCultureIgnoreCase)
            .Take(Math.Max(1, limit)).ToArray();
    }

    private static int GlobalSearchScore(string query, string primary, string searchable)
    {
        if (query.Length == 0) return 10;
        var terms = FlexibleFilterMatcher.SplitFilterTerms(query);
        if (terms.Count == 0) return 10;
        if (!terms.All(term => MatchesGlobalSearchTerm(term, searchable))) return -1;
        if (primary.Equals(query, StringComparison.OrdinalIgnoreCase)) return 1000;
        if (primary.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 900;
        if (primary.Contains(query, StringComparison.OrdinalIgnoreCase)) return 800;
        if (searchable.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 700;
        if (searchable.Contains(query, StringComparison.OrdinalIgnoreCase)) return 600 + Math.Min(terms.Count, 20);
        return 500;
    }

    private static bool MatchesGlobalSearchTerm(string term, string searchable)
    {
        if (searchable.Contains(term, StringComparison.OrdinalIgnoreCase)) return true;
        if (FlexibleFilterMatcher.IsComparisonQuery(term) || FlexibleFilterMatcher.TryParseAmount(term, out _))
        {
            foreach (var segment in searchable.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (decimal.TryParse(segment, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture, out var numericValue) &&
                    FlexibleFilterMatcher.MatchesAmount(numericValue, term))
                    return true;
            }
            return false;
        }
        var words = term.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return words.Length > 1 && words.All(word => searchable.Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    private static string GlobalSearchRecordText(object? record)
    {
        if (record is null) return string.Empty;
        var properties = GlobalSearchScalarProperties.GetOrAdd(record.GetType(), static type =>
            type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                .Where(property => property.CanRead && property.GetIndexParameters().Length == 0 &&
                                   !property.Name.Equals("RawText", StringComparison.OrdinalIgnoreCase) &&
                                   IsGlobalSearchScalar(property.PropertyType))
                .ToArray());
        var values = new List<string>(properties.Length);
        foreach (var property in properties)
        {
            try
            {
                var value = property.GetValue(record);
                if (value is null) continue;
                var text = value switch
                {
                    DateTime date => date.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
                    DateTimeOffset date => date.ToString("yyyy-MM-dd HH:mm:ss zzz", System.Globalization.CultureInfo.InvariantCulture),
                    IFormattable formattable => formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
                    _ => value.ToString() ?? string.Empty
                };
                if (text.Length > 0) values.Add(text);
            }
            catch
            {
                // Search is an optional read-only projection; one calculated property must
                // never break Dashboard navigation or the accounting cache.
            }
        }
        return string.Join(" | ", values);
    }

    private static bool IsGlobalSearchScalar(Type type)
    {
        var actual = Nullable.GetUnderlyingType(type) ?? type;
        return actual == typeof(string) || actual == typeof(decimal) || actual == typeof(DateTime) ||
               actual == typeof(DateTimeOffset) || actual == typeof(Guid) || actual.IsPrimitive || actual.IsEnum;
    }

    public string CurrentClientDetail =>
        _clientContext.DetailText;

    public string WorkspaceButtonText =>
        HasActiveWorkspace
            ? $"←  {(_isPrivateBranchActive && _branchParentDisplayName.Length > 0 ? _branchParentDisplayName : CurrentClient)}"
            : "Client Directory";

    public string ApplicationState
    {
        get => _applicationState;
        private set => SetProperty(
            ref _applicationState,
            value);
    }

    /// <summary>Dashboard-only GSTIN panel uses the existing Client Management
    /// repository/registration save rules without opening the full client editor.</summary>
    public (string Primary, string Additional)? GetDashboardGstinSnapshot()
    {
        var current = _clientContext.CurrentClient;
        if (current is null) return null;
        var fresh = _clientRepository.GetById(current.Id);
        if (fresh is null || !fresh.FinancialYear.Equals(current.FinancialYear, StringComparison.OrdinalIgnoreCase))
            return null;
        return (fresh.Gstin, string.Join(Environment.NewLine, fresh.AdditionalGstins ?? []));
    }

    public bool SaveDashboardGstinRegistrations(
        long clientId, string financialYear, string primary, string additional,
        string originalPrimary, string originalAdditional, out string status) =>
        _clientsViewModel.SaveDashboardGstinRegistrations(
            clientId, financialYear, primary, additional,
            originalPrimary, originalAdditional, out status);

    internal TeamViewModel TeamViewModel => _teamViewModel;

    public int TeamUnreadCount => _teamViewModel.UnreadCount;

    public bool HasTeamUnread => _teamViewModel.UnreadCount > 0;

    public string TeamUnreadBadgeText =>
        _teamViewModel.UnreadCount > 99
            ? "99+"
            : _teamViewModel.UnreadCount.ToString(CultureInfo.InvariantCulture);

    private void OnTeamViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) ||
            e.PropertyName.Equals(nameof(TeamViewModel.UnreadCount), StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(TeamUnreadCount));
            OnPropertyChanged(nameof(HasTeamUnread));
            OnPropertyChanged(nameof(TeamUnreadBadgeText));
        }
    }

    internal bool CanOpenTeamChat =>
        NavigationItems.Contains(_teamNavigationItem) ||
        CanViewModule(GovernancePermissions.MessagesSend) ||
        CanViewModule(GovernancePermissions.FilesShare);

    public bool NavigateTo(
        string title)
    {
        if (title.Equals(
                "Clients",
                StringComparison.OrdinalIgnoreCase))
        {
            CloseWorkspace();
            return true;
        }

        if (title.Equals("Settings", StringComparison.OrdinalIgnoreCase))
        {
            OpenSettings();
            return true;
        }

        var item = NavigationItems.FirstOrDefault(candidate =>
            candidate.Title.Equals(
                title,
                StringComparison.OrdinalIgnoreCase));

        if (item is null)
        {
            return false;
        }

        SelectedNavigationItem = item;
        return true;
    }

    public bool NavigateAnywhere(string title) =>
        NavigateTo(title) || NavigateFromAccountingActivity(title);

    public bool OpenLinkedClientWorkspace(long clientId, string moduleTitle, out string error)
    {
        error = string.Empty;
        var client = _clientRepository.GetById(clientId);
        if (client is null || client.IsArchived)
        {
            error = "The linked Accounting client is no longer available.";
            return false;
        }
        if (NetworkClientRuntime.IsNetworkClient && NetworkClientRuntime.AccountingAccessSuspended)
        {
            error = string.IsNullOrWhiteSpace(NetworkClientRuntime.AccountingAccessSuspensionReason)
                ? "Main Server policy currently suspends accounting access on this device."
                : NetworkClientRuntime.AccountingAccessSuspensionReason;
            return false;
        }
        if (!_governanceRepository.HasClientAccess(Environment.UserName, client.Id, client.FinancialYear))
        {
            error = "Your application user does not have access to the linked Accounting Client / Financial Year.";
            return false;
        }

        // R4 R7: navigation targets an existing linked Client/FY only. No ClientProfile is
        // created or cloned and Audit never becomes Accounting identity authority.
        _clientRepository.SetCurrent(client.Id);
        var current = _clientRepository.GetCurrent() ?? client;
        _clientContext.SetCurrent(current);
        RebuildWorkspaceNavigation(_dashboardNavigationItem.Title);

        var target = string.IsNullOrWhiteSpace(moduleTitle) ? "Dashboard" : moduleTitle.Trim();
        if (NavigateAnywhere(target)) return true;

        error = $"The linked Accounting client opened, but module '{target}' is not currently available.";
        return false;
    }

    public void OpenOppositeAccountingStatement(bool fromBalanceSheet)
    {
        _ = NavigateFromAccountingActivity(fromBalanceSheet ? "P&L" : "Balance Sheet");
    }

    public void OpenAccountingReports(string initialReport = "Trial Balance")
    {
        var client = _clientContext.CurrentClient;
        if (client is null) return;
        var window = new AccountingReportsWindow(
            client,
            _ledgerTotalService,
            _bankingRepository,
            _purchaseRecordRepository,
            _salesRecordRepository,
            _journalRepository,
            _masterRepository,
            _stockMasterRepository,
            _tallyCoordinator,
            initialReport)
        {
            Owner = System.Windows.Application.Current?.MainWindow
        };
        window.Show();
    }

    public void OpenAdvancedBalanceSheetClosingEntry(IReadOnlyCollection<string>? scopedLedgerNames = null)
    {
        if (!DesktopPermissionService.CanMutateAccounting(_governanceRepository, GovernancePermissions.EditAccounting))
        {
            MessageBox.Show(DesktopPermissionService.DeniedMessage(_governanceRepository, GovernancePermissions.EditAccounting, "create Balance Sheet closure entries"), "Permission Required", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var client = _clientContext.CurrentClient;
        if (client is null) return;

        // Fix27: a Balance Sheet selection is a Closure scope, not merely a
        // preselection hint.  One selected/open Ledger means the Closure panel shows
        // only that Ledger; Ctrl/Shift/range multi-selection means it shows only that
        // selected set.  With no Balance Sheet selection the full Balance Sheet ledger
        // set remains available.
        var requested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (scopedLedgerNames is not null)
        {
            foreach (var name in scopedLedgerNames)
            {
                var normalized = name?.Trim() ?? string.Empty;
                if (normalized.Length > 0) requested.Add(normalized);
            }
        }

        var eligible = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (requested.Count > 0)
        {
            foreach (var name in requested) eligible.Add(name);
        }
        else
        {
            foreach (var row in _balanceSheetViewModel.LeftRows)
            {
                if (string.Equals(row.RowType, "Ledger", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(row.Label))
                    eligible.Add(row.Label.Trim());
            }
            foreach (var row in _balanceSheetViewModel.RightRows)
            {
                if (string.Equals(row.RowType, "Ledger", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(row.Label))
                    eligible.Add(row.Label.Trim());
            }
            foreach (var row in _balanceSheetViewModel.ScheduleRows)
            {
                if (string.Equals(row.RowType, "Ledger", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(row.Label))
                    eligible.Add(row.Label.Trim());
            }
            foreach (var row in _balanceSheetViewModel.DrilldownRows)
            {
                if (string.Equals(row.RowType, "Ledger", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(row.Label))
                    eligible.Add(row.Label.Trim());
            }
        }

        var allBalanceSheetLedgers = _balanceSheetViewModel.GetAllBalanceSheetLedgerNames();
        if (eligible.Count == 0 && allBalanceSheetLedgers.Count > 0)
        {
            foreach (var name in allBalanceSheetLedgers) eligible.Add(name);
        }

        var scoped = eligible.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
        var preselected = requested.Count > 0
            ? requested.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray()
            : null;
        var activeTallyBook = _balanceSheetViewModel.ActiveTallyLedgerBook;

        var window = new AdvancedClosingEntryWindow(
            client,
            _ledgerTotalService,
            _bankingRepository,
            _journalRepository,
            _masterRepository,
            _clientPreferenceRepository,
            _liveChangeHub,
            () =>
            {
                // Fix27 live authority: closure creation changes accounting immediately.
                // Invalidate the ledger book and the prepared Statement snapshot, then
                // rebuild the currently visible Balance Sheet/P&L from live totals so an
                // open ledger account shows its new closing balance without manual Refresh.
                _ledgerTotalService.Invalidate(client.Id, client.FinancialYear);
                _workspaceStateCache.Invalidate(client.Id, client.FinancialYear, ClientWorkspaceModule.Statements);
                _balanceSheetViewModel.RefreshFromLiveLedgerTotals();
                _profitAndLossViewModel.RefreshFromLiveLedgerTotals();
                _workspaceStateCache.QueueModuleRefresh(client.Id, client.FinancialYear, ClientWorkspaceModule.Statements);
            },
            scoped,
            preselected,
            activeTallyBook,
            allBalanceSheetLedgers)
        {
            Owner = System.Windows.Application.Current?.MainWindow
        };
        window.ShowDialog();
    }

    public void CreateBalanceSheetClosingEntry(AccountingStatementLine line)
    {
        if (!DesktopPermissionService.CanMutateAccounting(_governanceRepository, GovernancePermissions.EditAccounting))
        {
            MessageBox.Show(DesktopPermissionService.DeniedMessage(_governanceRepository, GovernancePermissions.EditAccounting, "create a Balance Sheet closing entry"), "Permission Required", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var client = _clientContext.CurrentClient;
        if (client is null || line.RowType != "Ledger" || string.IsNullOrWhiteSpace(line.Label)) return;
        _ledgerTotalService.Invalidate(client.Id, client.FinancialYear);
        var snapshot = _balanceSheetViewModel.ActiveTallyLedgerBook?.Get(line.Label)
                       ?? _ledgerTotalService.Get(client.Id, client.FinancialYear, line.Label);
        var balance = snapshot?.ClosingBalance ?? line.ClosingBalance;
        if (Math.Abs(balance) < 0.005m)
        {
            MessageBox.Show($"'{line.Label}' is already closed at zero.", "Closing Entry", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var masters = _masterRepository.Get(client.Id, client.FinancialYear, includeArchived: false)
            .Where(item => item.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase) && !item.IsArchived && !string.IsNullOrWhiteSpace(item.Name))
            .ToArray();
        var allLedgers = masters.Select(item => item.Name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
        var cashLedgers = masters.Where(item => item.Parent.Equals("Cash-in-Hand", StringComparison.OrdinalIgnoreCase) || item.Parent.Equals("Cash-in-hand", StringComparison.OrdinalIgnoreCase))
            .Select(item => item.Name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
        var lastDate = _ledgerTotalService.GetLastMovementDate(client.Id, client.FinancialYear, line.Label) ?? FinancialYearStart(client.FinancialYear);
        var dialog = new BalanceClosingEntryWindow(line.Label, balance, lastDate.AddDays(1), cashLedgers, allLedgers) { Owner = System.Windows.Application.Current?.MainWindow };
        if (dialog.ShowDialog() != true) return;
        try
        {
            var amount = Math.Round(Math.Abs(balance), 2, MidpointRounding.AwayFromZero);
            if (dialog.EntryMode.Equals("Cash", StringComparison.OrdinalIgnoreCase))
            {
                var cashService = new CashEntryService(_bankingRepository, _masterRepository);
                var settings = cashService.EnsureSettings(client.Id, client.FinancialYear);
                var entry = new CashEntryRecord
                {
                    ClientId = client.Id, FinancialYear = client.FinancialYear, EntryDate = dialog.EntryDate, EntryLedger = line.Label,
                    CommonLedger = dialog.CashLedger, MappedMasterLedger = line.Label, Narration = $"Closing entry for {line.Label}",
                    Debit = balance < 0m ? amount : 0m, Credit = balance > 0m ? amount : 0m,
                    SingleAmount = amount, SingleDrCr = balance < 0m ? "Dr" : "Cr", WorkflowStatus = "Ready", Status = "Ready",
                    EntryId = $"BS-CLOSE-{DateTime.Now:yyyyMMddHHmmssfff}", IsUserEdited = true, UpdatedUtc = DateTime.UtcNow
                };
                var saved = cashService.ValidateAndSave(entry, settings);
                if (!saved.Status.Equals("Ready", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException(saved.Status);
                _ledgerTotalService.Invalidate(client.Id, client.FinancialYear);
                _liveChangeHub.Publish(client.Id, client.FinancialYear, AccountingLiveArea.Banking, $"Balance Sheet closing entry for {line.Label}");
                NavigateFromAccountingActivity("Cash Entry");
            }
            else
            {
                var date = dialog.EntryDate;
                var periodKey = GstJournalGenerationService.PeriodKey(date, "Monthly");
                var selectedSide = balance > 0m ? "Cr" : "Dr";
                var oppositeSide = balance > 0m ? "Dr" : "Cr";
                var voucher = new JournalVoucher
                {
                    ClientId = client.Id, FinancialYear = client.FinancialYear, PeriodKey = periodKey, PeriodLabel = GstJournalGenerationService.PeriodLabel(periodKey, "Monthly"),
                    VoucherDate = date, VoucherNumber = $"CLOSE-{date:yyyyMMdd}-{DateTime.Now:HHmmss}", VoucherType = "Journal",
                    Narration = $"Closing entry for {line.Label}", GenerationMode = "Manual", WorkflowStatus = "Ready", IsUserEdited = true, CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow,
                    Lines =
                    [
                        new JournalLine { LineNumber = 1, LedgerName = line.Label, Amount = amount, DrCr = selectedSide, LineRole = "Manual Note" },
                        new JournalLine { LineNumber = 2, LedgerName = dialog.OppositeLedger, Amount = amount, DrCr = oppositeSide, LineRole = "Manual Note" }
                    ]
                };
                _journalRepository.SaveVoucher(voucher);
                _ledgerTotalService.Invalidate(client.Id, client.FinancialYear);
                _liveChangeHub.Publish(client.Id, client.FinancialYear, AccountingLiveArea.Journal, $"Balance Sheet closing entry for {line.Label}");
                NavigateFromAccountingActivity("Journal");
            }
            _balanceSheetViewModel.Refresh();
        }
        catch (Exception exception)
        {
            MessageBox.Show($"Closing entry was not created.\n\n{exception.Message}", "Closing Entry", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static DateTime FinancialYearStart(string financialYear)
    {
        var first = financialYear.Split('-', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        return int.TryParse(first, out var year) ? new DateTime(year, 4, 1) : DateTime.Today;
    }

    public bool NavigateFromAccountingActivity(string title)
    {
        var client = _clientContext.CurrentClient;
        if (client is null || (HasBranchWorkspaces && !_isPrivateBranchActive)) return false;
        if (title.Equals("GST", StringComparison.OrdinalIgnoreCase) && (!HasValidGstin(client) || !CanViewModule(GovernancePermissions.GstView)))
            return false;
        if (title.Equals("Banking", StringComparison.OrdinalIgnoreCase) && !CanViewModule(GovernancePermissions.BankView)) return false;
        if (title.Equals("Purchase", StringComparison.OrdinalIgnoreCase) && !CanViewModule(GovernancePermissions.PurchaseView)) return false;
        if (title.Equals("Sales", StringComparison.OrdinalIgnoreCase) && !CanViewModule(GovernancePermissions.SalesView)) return false;
        if (title.Equals("Cash Entry", StringComparison.OrdinalIgnoreCase) && !CanViewModule(GovernancePermissions.ReadData)) return false;
        if (title.Equals("Stock Master", StringComparison.OrdinalIgnoreCase) && !CanViewModule(GovernancePermissions.StockView)) return false;
        if (title.Equals("Fixed Assets", StringComparison.OrdinalIgnoreCase) && (NetworkClientRuntime.IsNetworkClient || !CanViewModule(GovernancePermissions.ReadData))) return false;
        if (title.Equals("Journal", StringComparison.OrdinalIgnoreCase) && !CanViewModule(GovernancePermissions.JournalView)) return false;
        if ((title.Equals("Balance Sheet", StringComparison.OrdinalIgnoreCase) || title.Equals("P&L", StringComparison.OrdinalIgnoreCase) || title.Equals("Profit & Loss", StringComparison.OrdinalIgnoreCase)) && !CanViewModule(GovernancePermissions.ReadData)) return false;
        if (title.Equals("Ledger Verification", StringComparison.OrdinalIgnoreCase) && !CanViewModule(GovernancePermissions.ReadData)) return false;

        var listed = NavigationItems.FirstOrDefault(candidate =>
            candidate.Title.Equals(title, StringComparison.OrdinalIgnoreCase));
        if (listed is not null)
        {
            SelectedNavigationItem = listed;
            return true;
        }

        var hidden = title.Equals("Banking", StringComparison.OrdinalIgnoreCase)
            ? _bankingNavigationItem
            : title.Equals("GST", StringComparison.OrdinalIgnoreCase)
                ? _gstNavigationItem
                : title.Equals("Purchase", StringComparison.OrdinalIgnoreCase)
                    ? _purchaseNavigationItem
            : title.Equals("Sales", StringComparison.OrdinalIgnoreCase)
                ? _salesNavigationItem
                : title.Equals("Cash Entry", StringComparison.OrdinalIgnoreCase)
                    ? _cashEntryNavigationItem
                    : title.Equals("Stock Master", StringComparison.OrdinalIgnoreCase)
                        ? _stockMasterNavigationItem
                        : title.Equals("Fixed Assets", StringComparison.OrdinalIgnoreCase)
                            ? _fixedAssetsNavigationItem
                        : title.Equals("Journal", StringComparison.OrdinalIgnoreCase)
                            ? _journalNavigationItem
                            : title.Equals("Balance Sheet", StringComparison.OrdinalIgnoreCase)
                                ? _balanceSheetNavigationItem
                                : title.Equals("P&L", StringComparison.OrdinalIgnoreCase) || title.Equals("Profit & Loss", StringComparison.OrdinalIgnoreCase)
                                    ? _profitAndLossNavigationItem
                                    : title.Equals("Ledger Verification", StringComparison.OrdinalIgnoreCase)
                                        ? _ledgerVerificationNavigationItem
                                        : null;
        if (hidden is null) return false;

        _selectedNavigationItem = null;
        OnPropertyChanged(nameof(SelectedNavigationItem));
        var nextPage = hidden.PageFactory();
        if (!ReferenceEquals(CurrentPage, nextPage))
        {
            var previousPage = CurrentPage;
            CurrentPage = nextPage;
            SchedulePageTransition(previousPage, nextPage);
        }
        ApplicationState = CurrentPage is AccountingStatementViewModel
            ? $"{hidden.Title} generated on demand."
            : $"{hidden.Title} manual import opened from Accounting Activity.";
        return true;
    }

    public void OpenLedgerVerification(string partyLedgerName)
    {
        if (!CanViewModule(GovernancePermissions.ReadData) || _clientContext.CurrentClient is null) return;
        SelectedNavigationItem = _ledgerVerificationNavigationItem;
        _ledgerVerificationViewModel.OpenParty(partyLedgerName);
        ApplicationState = $"Ledger Verification opened for '{partyLedgerName}'.";
    }

    public void OpenLedgerMasterForParty(string partyLedgerName)
    {
        if (_clientContext.CurrentClient is null) return;
        if (NavigateFromAccountingActivity("Ledger Master"))
        {
            _masterViewModel.SearchText = (partyLedgerName ?? string.Empty).Trim();
            ApplicationState = $"Opened Ledger Master for '{partyLedgerName}'.";
        }
    }

    public void NavigateFromLedgerVerification(string module, long recordId, string? voucherNumber, string? searchText)
    {
        if (_clientContext.CurrentClient is null) return;
        var cleanMod = (module ?? string.Empty).Trim();
        var filter = !string.IsNullOrWhiteSpace(voucherNumber)
            ? voucherNumber.Trim()
            : (searchText ?? string.Empty).Trim();

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        void OpenTarget()
        {
            if (cleanMod.Equals("Journal", StringComparison.OrdinalIgnoreCase))
            {
                if (!NavigateFromAccountingActivity("Journal")) return;
                _journalViewModel.OpenVoucherById(recordId, voucherNumber);
                ApplicationState = $"Opened Journal {(string.IsNullOrWhiteSpace(voucherNumber) ? $"#{recordId}" : voucherNumber)} from Ledger Verification.";
                return;
            }

            if (cleanMod.Equals("Cash", StringComparison.OrdinalIgnoreCase) ||
                cleanMod.Equals("Cash Entry", StringComparison.OrdinalIgnoreCase))
            {
                if (!NavigateFromAccountingActivity("Cash Entry")) return;
                if (recordId > 0)
                {
                    var cashMatch = _bankingViewModel.CashEntries.FirstOrDefault(c => c.Id == recordId);
                    if (cashMatch is not null)
                        _bankingViewModel.SelectedCashEntry = cashMatch;
                }
                ApplicationState = $"Opened Cash Entry {(string.IsNullOrWhiteSpace(voucherNumber) ? $"#{recordId}" : voucherNumber)} from Ledger Verification.";
                return;
            }

            if (cleanMod.Equals("Banking", StringComparison.OrdinalIgnoreCase))
            {
                if (!NavigateFromAccountingActivity("Banking")) return;
                if (_bankingViewModel.OpenBankStatementCommand.CanExecute(null))
                    _bankingViewModel.OpenBankStatementCommand.Execute(null);
                if (!string.IsNullOrWhiteSpace(filter))
                    _bankingViewModel.BankStatementFilterText = filter;
                if (recordId > 0)
                {
                    var txMatch = _bankingViewModel.FilteredTransactions.FirstOrDefault(t => t.Id == recordId)
                                  ?? _bankingViewModel.Transactions.FirstOrDefault(t => t.Id == recordId);
                    if (txMatch is not null)
                        _bankingViewModel.SelectedTransaction = txMatch;
                }
                ApplicationState = $"Opened Banking entry {(string.IsNullOrWhiteSpace(filter) ? $"#{recordId}" : filter)} from Ledger Verification.";
                return;
            }

            if (cleanMod.Equals("Purchase", StringComparison.OrdinalIgnoreCase))
            {
                if (!NavigateFromAccountingActivity("Purchase")) return;
                if (!string.IsNullOrWhiteSpace(filter))
                    _purchaseViewModel.SearchText = filter;
                ApplicationState = $"Opened Purchase filtered to '{filter}' from Ledger Verification.";
                return;
            }

            if (cleanMod.Equals("Sales", StringComparison.OrdinalIgnoreCase))
            {
                if (!NavigateFromAccountingActivity("Sales")) return;
                if (!string.IsNullOrWhiteSpace(filter))
                    _salesViewModel.SearchText = filter;
                ApplicationState = $"Opened Sales filtered to '{filter}' from Ledger Verification.";
            }
        }

        if (dispatcher is not null)
            _ = dispatcher.BeginInvoke(new Action(OpenTarget), DispatcherPriority.Background);
        else
            OpenTarget();
    }

    private void QueueDeletedAahVoucherFromLedgerVerification(
        long targetClientId,
        string financialYear,
        string sourceModule,
        long recordId,
        string voucherNumber)
    {
        if (targetClientId <= 0 || recordId <= 0 || NetworkClientRuntime.IsNetworkClient)
            return;
        try
        {
            var targetClient = _clientRepository.GetById(targetClientId);
            if (targetClient is null) return;
            var anchor = sourceModule.Equals("Cash Entry", StringComparison.OrdinalIgnoreCase)
                ? $"AAH|CASH|{targetClient.Id}|{financialYear}|ID:{recordId}"
                : $"AAH|JOURNAL|{targetClient.Id}|{financialYear}|PID:{recordId}";
            _tallyCoordinator.QueueExclusiveAahVoucherDeletesForAnchors(
                targetClient,
                sourceModule,
                [anchor],
                $"{sourceModule} {voucherNumber} deleted from Ledger Verification");
        }
        catch
        {
            // Never block UI delete if Tally queue lookup fails.
        }
    }

    public bool NavigateFromGstPeriod(
        string targetModule,
        string? periodKey,
        string? reportingFrequency,
        int? targetTabIndex = null)
    {
        var filterText = GstPeriodNavigationHelper.BuildModuleSearchFilterText(periodKey, reportingFrequency);
        var periodLabel = GstPeriodNavigationHelper.BuildPeriodShortLabel(periodKey, reportingFrequency);

        if (targetModule.Equals("Purchase", StringComparison.OrdinalIgnoreCase))
        {
            _purchaseViewModel.ApplyPeriodNavigation(filterText, targetTabIndex ?? 0, periodLabel);
            if (!NavigateFromAccountingActivity("Purchase")) return false;
            ApplicationState = filterText.Length > 0
                ? $"Opened Purchase ({(targetTabIndex == 1 ? "RCM" : "Purchase")}) for {periodLabel}."
                : "Opened Purchase from GSTR-3B.";
            return true;
        }

        if (targetModule.Equals("Sales", StringComparison.OrdinalIgnoreCase))
        {
            _salesViewModel.ApplyPeriodNavigation(filterText, targetTabIndex ?? 0, periodLabel);
            if (!NavigateFromAccountingActivity("Sales")) return false;
            ApplicationState = filterText.Length > 0
                ? $"Opened Sales for {periodLabel}."
                : "Opened Sales from GSTR-3B.";
            return true;
        }

        if (targetModule.Equals("Journal", StringComparison.OrdinalIgnoreCase))
        {
            if (!NavigateFromAccountingActivity("Journal")) return false;
            if (!string.IsNullOrWhiteSpace(periodKey))
                _journalViewModel.NavigateToPeriod(periodKey);
            ApplicationState = !string.IsNullOrWhiteSpace(periodLabel)
                ? $"Opened Journal for {periodLabel}."
                : "Opened Journal from GSTR-3B.";
            return true;
        }

        return NavigateFromAccountingActivity(targetModule);
    }

    public bool NavigateToGstPeriod(string? periodKey)
    {
        if (!NavigateFromAccountingActivity("GST")) return false;
        if (!string.IsNullOrWhiteSpace(periodKey))
        {
            _gstViewModel.SelectReconciliationPeriod(periodKey);
            var label = GstPeriodNavigationHelper.BuildPeriodShortLabel(periodKey, _gstViewModel.ReportingFrequency);
            ApplicationState = $"Opened GSTR-3B focused on {label}.";
        }
        return true;
    }

    public bool NavigateToJournalPeriod(string? periodKey)
    {
        if (!NavigateFromAccountingActivity("Journal")) return false;
        if (!string.IsNullOrWhiteSpace(periodKey))
            _journalViewModel.NavigateToPeriod(periodKey);
        return true;
    }

    private void QueueDeletedCounterpartJournalInTally(long targetClientId, string financialYear, long voucherId, string voucherNumber)
    {
        if (targetClientId <= 0 || voucherId <= 0 || NetworkClientRuntime.IsNetworkClient)
            return;
        try
        {
            var targetClient = _clientRepository.GetById(targetClientId);
            if (targetClient is null) return;
            _tallyCoordinator.QueueExclusiveAahVoucherDeletesForAnchors(
                targetClient,
                "Manual Journal",
                [$"AAH|JOURNAL|{targetClient.Id}|{financialYear}|PID:{voucherId}"],
                $"Inter-branch counterpart journal {voucherNumber} unlinked in AAH");
        }
        catch
        {
            // Never block UI unlink if Tally queue lookup fails.
        }
    }

    public void NavigateToBranchJournalVoucher(long targetClientId, long voucherId, string? voucherNumber)
    {
        if (targetClientId <= 0) return;
        var current = _clientContext.CurrentClient;
        if (current is null || current.Id != targetClientId)
        {
            var owner = _privateBranchAccounts.FindByChild(targetClientId);
            if (owner is not null && SidebarBranchWorkspaces.Count > 0)
            {
                var scope = SidebarBranchWorkspaces.FirstOrDefault(x =>
                    x.ScopeId.Equals(owner.BranchId, StringComparison.OrdinalIgnoreCase));
                if (scope is not null)
                    SelectedSidebarBranchWorkspace = scope;
            }
            if ((_clientContext.CurrentClient?.Id ?? 0) != targetClientId)
            {
                var targetProfile = _clientRepository.GetById(targetClientId);
                if (targetProfile is null) return;
                _clientRepository.SetCurrent(targetProfile.Id);
                _clientContext.SetCurrent(_clientRepository.GetCurrent());
            }
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        void OpenJournalTarget()
        {
            if (!NavigateFromAccountingActivity("Journal"))
            {
                SelectedNavigationItem = _journalNavigationItem;
            }
            _journalViewModel.OpenVoucherById(voucherId, voucherNumber);
            ApplicationState = !string.IsNullOrWhiteSpace(voucherNumber)
                ? $"Opened branch Journal {voucherNumber}."
                : "Opened branch Journal.";
        }

        if (dispatcher is not null)
            _ = dispatcher.BeginInvoke(new Action(OpenJournalTarget), DispatcherPriority.Background);
        else
            OpenJournalTarget();
    }

    public bool IsFinancialStatementEnabled(string title) =>
        title.Equals("Balance Sheet", StringComparison.OrdinalIgnoreCase)
            ? _showBalanceSheet
            : title.Equals("P&L", StringComparison.OrdinalIgnoreCase) || title.Equals("Profit & Loss", StringComparison.OrdinalIgnoreCase)
                ? _showProfitAndLoss
                : false;

    public bool SetFinancialStatementEnabled(string title, bool enabled)
    {
        if (_clientContext.CurrentClient is null) return false;
        if (title.Equals("Balance Sheet", StringComparison.OrdinalIgnoreCase))
            _showBalanceSheet = enabled;
        else if (title.Equals("P&L", StringComparison.OrdinalIgnoreCase) || title.Equals("Profit & Loss", StringComparison.OrdinalIgnoreCase))
            _showProfitAndLoss = enabled;
        else
            return false;

        var currentIsDisabledStatement = !enabled &&
            ((ReferenceEquals(CurrentPage, _balanceSheetViewModel) && title.Equals("Balance Sheet", StringComparison.OrdinalIgnoreCase)) ||
             (ReferenceEquals(CurrentPage, _profitAndLossViewModel) && !title.Equals("Balance Sheet", StringComparison.OrdinalIgnoreCase)));
        RebuildWorkspaceNavigation(currentIsDisabledStatement ? _dashboardNavigationItem.Title : SelectedNavigationItem?.Title ?? _dashboardNavigationItem.Title);
        ApplicationState = enabled
            ? $"{title} enabled. It will generate only when opened."
            : $"{title} hidden. No background statement generation is running.";
        return true;
    }

    public bool OpenActionCenter(string? module = null)
    {
        if (NetworkClientRuntime.IsNetworkClient && !NetworkClientRuntime.HasPermission(GovernancePermissions.ViewAudit)) return false;
        if (!HasActiveWorkspace) return false;
        _actionCenterViewModel.SelectModule(module);
        if (!NavigationItems.Contains(_actionCenterNavigationItem))
            NavigationItems.Add(_actionCenterNavigationItem);
        SelectedNavigationItem = _actionCenterNavigationItem;
        return true;
    }

    private void NavigateFromActionCenter(ActionRequiredItem action)
    {
        var client = _clientRepository.GetById(action.ClientId);
        if (client is null)
        {
            ApplicationState = $"Action Required belongs to client #{action.ClientId}, but that client is no longer available.";
            return;
        }

        var current = _clientContext.CurrentClient;
        if (current?.Id != client.Id)
        {
            _clientRepository.SetCurrent(client.Id);
            _clientContext.SetCurrent(client);
        }

        var module = action.Module.Equals("Automation", StringComparison.OrdinalIgnoreCase)
            ? "Settings"
            : action.Module;
        if (module.Equals("Settings", StringComparison.OrdinalIgnoreCase))
        {
            NavigateTo("Settings");
            return;
        }

        if (!NavigateFromAccountingActivity(module))
            ApplicationState = $"Opened {client.ClientName} • FY {client.FinancialYear}, but module '{module}' is not currently available.";
    }

    private SettingsViewModel GetSettingsViewModel()
    {
        if (_settingsViewModel is not null) return _settingsViewModel;
        _secureLanServerService?.EnsureInitializedForUi();
        return _settingsViewModel = new SettingsViewModel(
            _applicationPreferences,
            _automationService,
            _clientContext,
            _secureLanServerService);
    }

    private AdministrationViewModel GetAdministrationViewModel()
    {
        if (_administrationViewModel is not null) return _administrationViewModel;
        _secureLanServerService?.EnsureInitializedForUi();
        return _administrationViewModel = new AdministrationViewModel(
            _applicationPreferences,
            _secureLanServerService);
    }

    private void OpenSettings()
    {
        ReleasePageForNavigation(CurrentPage);
        _selectedNavigationItem = null;
        OnPropertyChanged(nameof(SelectedNavigationItem));
        CurrentPage = GetSettingsViewModel();
        ApplicationState = "Application Settings opened.";
    }

    public void ApplyNetworkLiveStatusRefresh()
    {
        if(!NetworkClientRuntime.IsNetworkClient)return;
        _settingsViewModel?.RefreshNetworkIdentityPresentation();
        _remoteAssistViewModel?.Refresh();
        if(CurrentPage is NotificationCenterViewModel notificationCenter)notificationCenter.Refresh();
        NotifyWorkspaceChanged();
    }

    public void ApplyNetworkIdentityRefresh()
    {
        if (!NetworkClientRuntime.IsNetworkClient) return;
        _settingsViewModel?.RefreshNetworkIdentityPresentation();
        if (_clientContext.CurrentClient is not null)
            RebuildWorkspaceNavigation(SelectedNavigationItem?.Title);
        else
            NotifyWorkspaceChanged();
    }

    public bool TryRemoteAssistNavigate(string pageTitle, out string detail)
    {
        detail = string.Empty;
        if (!NetworkClientRuntime.IsNetworkClient) { detail = "Remote Assist navigation is available only in the LAN/remote client."; return false; }
        if (string.IsNullOrWhiteSpace(pageTitle)) { detail = "A page name is required."; return false; }
        var target = NavigationItems.FirstOrDefault(x => x.Title.Equals(pageTitle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (target is null)
        {
            detail = $"Page '{pageTitle}' is not available to this user's current permissions/client workspace.";
            return false;
        }
        SelectedNavigationItem = target;
        detail = $"Navigated AAH to {target.Title}.";
        return true;
    }

    public void ApplyNetworkAccessSuspension(string reason)
    {
        if (!NetworkClientRuntime.IsNetworkClient) return;
        NetworkClientRuntime.AccountingAccessSuspended = true;
        NetworkClientRuntime.AccountingAccessSuspensionReason = reason;
        CloseWorkspaceCore(clearRepository: true);
        ApplicationState = $"LAN accounting access suspended by Main Server policy · {reason}. Team, Work, Notifications, Remote Assist and Settings remain available.";
        NotifyWorkspaceChanged();
    }

    public void ClearNetworkAccessSuspension()
    {
        if (!NetworkClientRuntime.IsNetworkClient) return;
        NetworkClientRuntime.AccountingAccessSuspended = false;
        NetworkClientRuntime.AccountingAccessSuspensionReason = string.Empty;
        ApplicationState = "Main Server policy allows accounting access. Refresh Server Data if Client Directory needs the latest assignment.";
        NotifyWorkspaceChanged();
    }

    public void SetNetworkStatusMessage(string message)
    {
        if (!string.IsNullOrWhiteSpace(message))
            ApplicationState = message;
    }

    public void ApplyNetworkLiveSnapshotRefresh()
    {
        if (!NetworkClientRuntime.IsNetworkClient) return;
        NetworkLocalPreferenceService.ApplyTo(_applicationPreferences);
        AppearanceService.Apply(_applicationPreferences);
        _settingsViewModel?.RefreshNetworkIdentityPresentation();
        _profileSyncCancellation?.Cancel();

        // v4.0.0.759: Clear cached presentation flags so already-open pages ALWAYS re-hydrate
        // from the freshly swapped Main Server SQLite snapshot instead of retaining stale rows.
        lock (_presentationWarmGenerations) _presentationWarmGenerations.Clear();
        _preparedPagePresentations.Clear();

        var previousClientId=_clientContext.CurrentClient?.Id??0;
        var previousFinancialYear=_clientContext.CurrentClient?.FinancialYear??string.Empty;
        var previousPageTitle=CurrentPage?.Title??string.Empty;
        var previousNavigationTitle=SelectedNavigationItem?.Title;
        var currentClients=_clientRepository.GetAll(includeArchived:false);
        _workspaceStateCache.ResetForNetworkSnapshot(currentClients);

        if(previousClientId>0)
        {
            var refreshed=currentClients.FirstOrDefault(x=>x.Id==previousClientId&&x.FinancialYear.Equals(previousFinancialYear,StringComparison.OrdinalIgnoreCase));
            if(refreshed is null)
            {
                CloseWorkspaceCore(clearRepository:true);
                _clientsViewModel.RefreshFromExternalChange();
                ApplicationState="Main Server live sync removed or revoked the previously open Client/FY. Client Directory is current.";
                return;
            }

            _clientContext.SetCurrent(refreshed);
            _ = Task.Run(() => _workspaceStateCache.RecordClientOpenedAndEnsurePrepared(refreshed));

            if(!string.IsNullOrWhiteSpace(previousNavigationTitle))
                RebuildWorkspaceNavigation(previousNavigationTitle);
            else if(!string.IsNullOrWhiteSpace(previousPageTitle)&&!NavigateFromAccountingActivity(previousPageTitle))
                PreparePageForDisplay(CurrentPage);
            else
                PreparePageForDisplay(CurrentPage);

            // Force live refresh on currently active page (especially non-cache-backed modules)
            switch (CurrentPage)
            {
                case LedgerVerificationViewModel lv:
                    lv.RefreshCatalog();
                    break;
                case FinancialStatementsViewModel fs:
                    if (fs.RefreshCommand.CanExecute(null)) fs.RefreshCommand.Execute(null);
                    break;
                case MobileLinkViewModel ml:
                    ml.Refresh();
                    break;
            }

            _clientsViewModel.RefreshFromExternalChange();
            _actionCenterViewModel.Refresh();
            if (System.Windows.Application.Current is App app)
                app.RefreshAuditWorkspaceAfterNetworkSnapshot();
            ApplicationState=$"Live Main Server data synchronized · {refreshed.ClientCode} · FY {refreshed.FinancialYear}.";
            NotifyWorkspaceChanged();
            return;
        }

        _clientsViewModel.RefreshFromExternalChange();
        PreparePageForDisplay(CurrentPage);
        if (System.Windows.Application.Current is App appNoClient)
            appNoClient.RefreshAuditWorkspaceAfterNetworkSnapshot();
        ApplicationState=$"Live Main Server data synchronized · {currentClients.Count:N0} authorised client(s).";
        NotifyWorkspaceChanged();
    }

    public void ApplyNetworkSnapshotRefresh()
    {
        if (!NetworkClientRuntime.IsNetworkClient) return;
        NetworkLocalPreferenceService.ApplyTo(_applicationPreferences);
        AppearanceService.Apply(_applicationPreferences);
        _settingsViewModel?.RefreshNetworkIdentityPresentation();
        _profileSyncCancellation?.Cancel();
        ReleasePageForNavigation(CurrentPage);
        _clientRepository.ClearCurrent();
        _clientContext.SetCurrent(null);
        _selectedNavigationItem = null;
        OnPropertyChanged(nameof(SelectedNavigationItem));
        NavigationItems.Clear();
        AppendGlobalNavigation(NavigationItems);
        CurrentPage = _clientsViewModel;
        _clientsViewModel.ReloadCommand.Execute(null);
        var currentClients = _clientRepository.GetAll(includeArchived: false);
        _workspaceStateCache.ResetForNetworkSnapshot(currentClients);
        ApplicationState = $"LAN data refreshed from Main Server · {currentClients.Count:N0} authorised client(s) · {NetworkClientRuntime.RoleName}.";
        NotifyWorkspaceChanged();
    }

    public bool FinancialTaxPresentationActive => _financialTaxPresentationActive;

    public void SetFinancialTaxPresentationActive(bool active)
    {
        if (_financialTaxPresentationActive == active) return;
        _financialTaxPresentationActive = active;
        OnPropertyChanged(nameof(FinancialTaxPresentationActive));
        if (_clientContext.CurrentClient is not null)
            RebuildWorkspaceNavigation(active
                ? (ReleaseFeatureGates.FinancialStatements ? "Financial Statements" : "Income Tax")
                : null);
    }

    public void CloseWorkspace() =>
        CloseWorkspaceCore(clearRepository: true);

    private void CloseWorkspaceCore(
        bool clearRepository)
    {
        // The left WORKSPACE / Client Directory control is also the canonical way
        // out of the Client Groups overlay when no client workspace is open.
        _clientsViewModel.CloseGroupManager();
        if (_changingWorkspace)
        {
            return;
        }

        _changingWorkspace = true;

        try
        {
            _profileSyncCancellation?.Cancel();

            // SQLite has already received edits as they are made.  On workspace close
            // refresh the in-memory snapshot from SQLite so reopening the client is an
            // immediate cache bind with the latest committed values.
            var closingClient = _clientContext.CurrentClient;
            if (closingClient is not null) _workspaceStateCache.QueueRefresh(closingClient);

            if (clearRepository)
            {
                _clientRepository.ClearCurrent();
            }

            ReleasePageForNavigation(CurrentPage);
            _clientContext.SetCurrent(null);

            _selectedNavigationItem = null;
            OnPropertyChanged(nameof(SelectedNavigationItem));
            NavigationItems.Clear();
            AppendGlobalNavigation(NavigationItems);
            CurrentPage = _clientsViewModel;
            ApplicationState =
                "Client Directory ready. Team, Work, Notifications, Remote Assist and authorised Administration remain available without opening a client.";
            NotifyWorkspaceChanged();
        }
        finally
        {
            _changingWorkspace = false;
        }
    }

    /// <summary>
    /// Only a scope wrapper: preserve the normal Dashboard's saved parent link,
    /// open-company selection and Tally transport. Never create a new link or
    /// regenerate CompanyKey from a renamed / different first-book-year company.
    /// </summary>
    private TallyCompanyInfo ResolveConsolidatedLinkedDestination(
        TallyClientLink link, string accountingFinancialYear) =>
        TallyBranchConsolidationImportService.ResolveLinkedDestination(
            link, _tallyCoordinator.SelectedCompany, _tallyCoordinator.OpenCompanies.ToArray(),
            accountingFinancialYear);

    // Do not create another diagnostic format. Route every consolidated
    // operation to the ORIGINAL coordinator's comprehensive AAH_TALLY_DIAGNOSTIC
    // ZIP in the parent's linked AutoFolder/AAH_TALLY_REPORTS directory.
    // A logging failure never causes a Tally mutation or a voucher resend.
    private async Task<string> SaveConsolidatedExistingDiagnosticsAsync(
        ClientProfile parent, TallyCompanyInfo company, string outcome,
        int preparedVouchers, int verifiedImported,
        IReadOnlyDictionary<string, string>? artifacts = null,
        int? tallyAcknowledgedCreates = null, string? readbackError = null,
        int? tallyAcknowledgedAlters = null,
        int? manualReadyCreates = null, int? manualReadyAlters = null,
        int? manualAlreadyIdentical = null)
    {
        try
        {
            var path = await _tallyCoordinator.SaveConsolidatedDiagnosticPackAsync(
                parent, company, outcome, preparedVouchers, verifiedImported,
                artifacts, acknowledgedVoucherCreates: tallyAcknowledgedCreates,
                readbackError: readbackError,
                acknowledgedVoucherAlters: tallyAcknowledgedAlters,
                manualReadyCreates: manualReadyCreates,
                manualReadyAlters: manualReadyAlters,
                manualAlreadyIdentical: manualAlreadyIdentical);
            return "Detailed Tally diagnostics saved: " + path;
        }
        catch (Exception exception)
        {
            AutomationDiagnosticLog.Write("CONSOLIDATED-TALLY-DIAGNOSTIC-ERROR",
                exception.ToString(), parent.ClientCode);
            return "Detailed Tally diagnostics NOT saved in linked AutoFolder: " + exception.Message;
        }
    }

    /// <summary>
    /// Consolidated master stage only. Always reuse the current Dashboard
    /// Tally link and the already constructed Tally HTTP transport.
    /// Never select a branch's own Tally link for the consolidated destination.
    /// </summary>
    private async Task<TallyBranchMasterImportResult> ImportConsolidatedMastersAsync(
        long parentClientId, string financialYear, bool separateVoucherTypes, bool separateCashLedgers)
    {
        var current = _clientContext.CurrentClient;
        if (current is null || current.Id != parentClientId ||
            !current.FinancialYear.Equals(financialYear, StringComparison.OrdinalIgnoreCase) ||
            !HasBranchWorkspaces || _isPrivateBranchActive ||
            SelectedBranchWorkspace?.IsConsolidated != true)
            throw new InvalidOperationException("Select the original consolidated Client/FY workspace before importing.");
        if (NetworkClientRuntime.IsNetworkClient ||
            !_governanceRepository.HasPermission(Environment.UserName, GovernancePermissions.TallyExport))
            throw new InvalidOperationException("Tally export permission on the host computer is required.");
        if (_tallyCoordinator.IsBusy || !_tallyCoordinator.IsConnected)
            throw new InvalidOperationException("The existing Tally link is not ready.");
        if (!BranchAccountingModePreference.IsEnabled(
                _applicationPreferences.Get(BranchAccountingModePreference.Key(current.Id))))
            throw new InvalidOperationException("Separate branch books are not enabled for this client.");

        var link = _tallyCoordinator.GetCurrentClientLink();
        if (link is null || link.ClientId != parentClientId)
            throw new InvalidOperationException("Confirm the parent Client/FY Tally Link first.");
        var destination = ResolveConsolidatedLinkedDestination(link, financialYear);

        var parent = _clientRepository.GetById(parentClientId);
        if (parent is null || parent.IsArchived || parent.FinancialYear != financialYear)
            throw new InvalidOperationException("The saved parent Client/FY is not available.");
        var configured = ClientBranchCatalog.Resolve(parent,
            _applicationPreferences.Get(ClientBranchCatalog.Key(parent.Id)));
        if (configured.Count < 2)
            throw new InvalidOperationException("At least two saved, same-PAN branches are required.");
        if (configured.Any(x => x.Name.Length > 80))
            throw new InvalidOperationException("Tally branch names must not exceed 80 characters.");
        var pan = (parent.Pan ?? "").Trim().ToUpperInvariant();
        var parentGstin = (parent.Gstin ?? "").Trim();
        if (pan.Length == 0 && parentGstin.Length == 15)
            pan = parentGstin.Substring(2, 10).ToUpperInvariant();

        // The private ClientId is the existing branch accounting scope, not a
        // duplicate Directory client. No parent voucher is moved by this stage.
        var identities = configured.Select(branch =>
        {
            var scope = _privateBranchAccounts.GetOrCreate(
                parent.Id, branch.BranchId, branch.Name, branch.Gstin);
            return new TallyBranchMasterIdentity(
                scope.Id, branch.BranchId, branch.Name, pan,
                branch.Gstin, parent.FinancialYear);
        }).ToArray();
        try
        {
            // Inspect the SAME already-persisted branch vouchers used by the
            // consolidated XML builder. Only types actually present in a branch
            // may become destination subtypes; never create one copy of every
            // type exposed by Tally's entire voucher type catalog.
            IReadOnlyDictionary<string, IReadOnlyCollection<string>>? usedTypes = null;
            if (separateVoucherTypes)
            {
                var prepared = new List<TallyPreparedBranchXml>();
                var fingerprints = new List<(ClientProfile Client, string BranchName, string Fingerprint)>();
                foreach (var identity in identities)
                {
                    // Private branch accounts are separate scopes, not
                    // necessarily entries in the parent Client Directory.
                    // Resolve through the ORIGINAL branch account catalog.
                    var child = _privateBranchAccounts.GetOrCreate(
                        parent.Id, identity.BranchId, identity.DisplayName, identity.Gstin);
                    if (child.Id != identity.ClientId ||
                        !child.FinancialYear.Equals(financialYear, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException(
                            "Original private branch Client/FY changed before type planning.");
                    var (xml, _, fingerprint) = await PrepareMissingBranchXmlAsync(
                        child, identity.DisplayName, financialYear);
                    prepared.Add(new TallyPreparedBranchXml(
                        identity, xml, Array.Empty<MasterRecord>()));
                    fingerprints.Add((child, identity.DisplayName, fingerprint));
                }
                TallyConsolidatedBranchXmlSnapshotCache.RequireUnchangedSources(
                    fingerprints,
                    child => _branchXmlPreparationService.ComputeOfflineConsolidationSourceFingerprint(child));
                usedTypes = TallyBranchConsolidationMasterPlanner.ReadUsedVoucherTypes(prepared);
            }
            // For now, selecting branch voucher types is CREATE-MISSING-TYPE
            // ONLY. Never create Groups/Cash or modify existing vouchers/type
            // settings through this option. The original master planner still
            // verifies the required branch Groups and linked Tally identity.
            var imported = await _consolidatedMasterImporter.ImportMastersAsync(
                link, destination, identities, separateVoucherTypes,
                separateVoucherTypes ? false : separateCashLedgers,
                accountingFinancialYear: financialYear, usedVoucherTypesByBranch: usedTypes,
                createOnlyVoucherTypes: separateVoucherTypes);
            if ((imported.CreatedGroups > 0 || imported.CreatedCashLedgers > 0 || imported.CreatedVoucherTypes > 0) &&
                _clientContext.CurrentClient?.Id == parent.Id &&
                _tallyCoordinator.GetCurrentClientLink() is { } masterLink &&
                masterLink.ClientId == parent.Id &&
                masterLink.CompanyKey.Equals(link.CompanyKey, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    await _tallyCoordinator.RefreshNowAsync(
                        forceLinkedSynchronization: true, forceFullBaseline: false);
                }
                catch (Exception syncError) when (syncError is not OperationCanceledException)
                {
                    ApplicationState = "Consolidated masters created in Tally; live authority sync pending: " + syncError.Message;
                }
            }
            var diagnostic = await SaveConsolidatedExistingDiagnosticsAsync(
                parent, destination, "Consolidated branch master verification: " + imported.Status,
                0, 0);
            return imported with { Status = imported.Status + " " + diagnostic };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            var diagnostic = await SaveConsolidatedExistingDiagnosticsAsync(
                parent, destination, "Consolidated branch master import stopped: " + exception,
                0, 0);
            throw new InvalidOperationException(exception.Message + " " + diagnostic, exception);
        }
    }

    /// <summary>
    /// Collect already-built branch XML only; never run sales, purchase, bank, GST,
    /// journal preparation or the parent exporter in the consolidated workspace.
    /// Generate emits true, read-only bound manual Tally import XML separately
    /// from the original AAH source preview. It NEVER posts to Tally.
    /// </summary>
    private async Task<TallyConsolidatedPreparedXmlResult> GenerateConsolidatedPreparedXmlAsync(
        long parentId, string financialYear, bool separateTypes, bool separateCash,
        bool produceManualImportFiles = true, bool displayOnlyWarm = false)
    {
        // This update is branch VOUCHER TYPE MASTER creation only. The existing
        // branch vouchers must remain unchanged. Do not emit any manually
        // importable Voucher CREATE/ALTER XML while this option is selected.
        if (separateTypes) produceManualImportFiles = false;
        if (displayOnlyWarm && produceManualImportFiles)
            throw new InvalidOperationException("Automatic preview must not generate importable XML files.");
        var current = _clientContext.CurrentClient;
        if (current is null || current.Id != parentId ||
            !current.FinancialYear.Equals(financialYear, StringComparison.OrdinalIgnoreCase) ||
            _isPrivateBranchActive || SelectedBranchWorkspace?.IsConsolidated != true)
            throw new InvalidOperationException("Select the saved consolidated branch workspace.");
        if (NetworkClientRuntime.IsNetworkClient ||
            !_governanceRepository.HasPermission(Environment.UserName, GovernancePermissions.TallyExport))
            throw new InvalidOperationException("Tally export permission on the host computer is required.");
        if (_tallyCoordinator.IsBusy || !_tallyCoordinator.IsConnected)
            throw new InvalidOperationException("Verify the existing Dashboard Tally Link.");
        // Even an accidental call into the standard importer from this XML
        // generation path must fail BEFORE transport. No Tally master/voucher
        // CREATE, ALTER or DELETE can leave the Generate command.
        using var readOnlyTallyScope = TallyHttpService.BeginReadOnlyTallyScope();
        var link = _tallyCoordinator.GetCurrentClientLink();
        if (link is null || link.ClientId != parentId)
            throw new InvalidOperationException("Confirm the parent Client/FY Tally Link first.");
        var company = ResolveConsolidatedLinkedDestination(link, financialYear);

        var parent = _clientRepository.GetById(parentId)
            ?? throw new InvalidOperationException("Parent Client/FY is missing.");
        var configured = ClientBranchCatalog.Resolve(parent,
            _applicationPreferences.Get(ClientBranchCatalog.Key(parent.Id)));
        if (configured.Count < 2)
            throw new InvalidOperationException("Two or more saved branches are required.");
        var safeClient = string.Concat(parent.ClientCode.Where(c =>
            !Path.GetInvalidFileNameChars().Contains(c)));
        var manualDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads", "AAH Consolidated Tally", safeClient + "-" + financialYear);
        // A display-only, verify or export preflight must NEVER delete the
        // user's last generated manual XML. Only the explicit Generate XML
        // command replaces files whose names mean they are importable.
        Directory.CreateDirectory(manualDirectory);
        if (produceManualImportFiles)
            foreach (var filename in new[] { "AAH_CONSOLIDATED_MASTERS.xml",
                         "AAH_CONSOLIDATED_VOUCHERS.xml",
                         "AAH_CONSOLIDATED_MANUAL_IMPORT_AUDIT.txt" })
                File.Delete(Path.Combine(manualDirectory, filename));
        var pan = (parent.Pan ?? "").Trim().ToUpperInvariant();
        var parentGstin = (parent.Gstin ?? "").Trim();
        if (pan.Length == 0 && parentGstin.Length == 15)
            pan = parentGstin.Substring(2, 10).ToUpperInvariant();

        var identities = new List<TallyBranchMasterIdentity>();
        var branchSources = new List<TallyPreparedBranchXml>();
        var branchSourceFingerprints = new List<(ClientProfile Client, string BranchName, string Fingerprint)>();
        var skippedOptionalSourceLinks = 0;
        // This is the same Tally HTTP service as the Dashboard, not another
        // connection. Read original master XML only for linked OPEN branch
        // companies, to preserve complete party/GST/bank master definitions.
        var openCompanies = await _tallyHttpService.DiscoverCompaniesAsync();
        foreach (var branch in configured)
        {
            var child = _privateBranchAccounts.GetOrCreate(
                parent.Id, branch.BranchId, branch.Name, branch.Gstin);
            var identity = new TallyBranchMasterIdentity(
                child.Id, branch.BranchId, branch.Name, pan, branch.Gstin, financialYear);
            identities.Add(identity);
            // Always prepare a CURRENT read-only snapshot from this branch's
            // saved ClientId/FY accounting. Previous Live XML files may be empty,
            // Tally-link-gated or a stale pre-import snapshot even when the
            // source branch still has its original prepared accounting.
            // Never choose a watched Automation Folder XML as consolidation
            // authority or accept the first of multiple stale file paths.
            // The existing offline stage verifies completeness BEFORE atomically
            // replacing the owned AppData snapshot. No Tally POST occurs.
            // Pass the working branch exporter's ACTUAL in-memory XML directly
            // to the consolidated wrapper. Persisting its diagnostic copy must
            // never become a second, stale source authority.
            var (xml, statusText, sourceFingerprint) = await PrepareMissingBranchXmlAsync(
                child, branch.Name, financialYear);
            branchSourceFingerprints.Add((child, branch.Name, sourceFingerprint));
            var savedSourceLink = _tallyRepository.GetLinkForClient(child.Id);
            // The original branch's prepared accounting is owned by its AAH
            // private ClientId/FY, not by a separate Tally company. A source
            // Tally link is OPTIONAL. Only the consolidated destination must
            // be linked to Tally for the final import.
            // AAH's own ClientId/FY and generated XML are the branch source
            // authority. Its older optional Tally link may belong to another
            // FY/company and must not veto the saved branch's prepared vouchers.
            var sourceCompany = TallyConsolidatedBranchSourcePolicy.Validate(
                xml, statusText, child.ClientCode, financialYear, company, null);
            var sourceLink = TallyConsolidatedBranchSourcePolicy.SelectOptionalLiveSourceLink(
                savedSourceLink, child.Id, financialYear, company, sourceCompany);
            if (savedSourceLink is not null && sourceLink is null)
                skippedOptionalSourceLinks++;

            // Pass only the raw source ledger/group classification. Private
            // branch TallyMasterId/GUID/ALTERID must never cross into the
            // consolidated builder or influence its new destination IDs.
            var masters = _masterRepository.Get(child.Id, financialYear, false)
                .Select(m => new MasterRecord
                {
                    Name = m.Name, Parent = m.Parent, Type = m.Type,
                    IsArchived = m.IsArchived, Source = "Raw branch classification"
                })
                .ToArray();
            // A separate branch Tally company is NOT required. If one is
            // explicitly linked and open, its full Master export can supply
            // source-defined GST/party/bank attributes without reconstruction.
            // Source Tally is OPTIONAL, never a second consolidated company.
            // Use the existing normal linked-company identity wrapper for the
            // read-only source master export as well. Tally rediscovery may
            // change the CompanyKey/name when its FIRST-books FY is returned.
            // Refuse ambiguous/unrelated source companies without blocking the
            // authoritative branch-prepared voucher XML itself.
            TallyCompanyInfo? originalSource = null;
            if (sourceLink is not null)
            {
                try
                {
                    var selectedSource = TallyBranchConsolidationImportService.ResolveLinkedDestination(
                        sourceLink, null, openCompanies, financialYear);
                    originalSource = TallyBranchConsolidationImportService.RequireUniqueLiveDestination(
                        sourceLink, selectedSource, openCompanies, financialYear);
                }
                catch (InvalidOperationException)
                {
                    skippedOptionalSourceLinks++;
                }
            }
            var fullSourceMasterXml = originalSource is null
                ? "" : await _tallyHttpService.ExportMastersAsync(originalSource);
            branchSources.Add(new TallyPreparedBranchXml(identity, xml, masters, fullSourceMasterXml));
        }

        // Each branch XML is individually verified, but an earlier branch can
        // change while another is collected or its optional live master is read.
        // Recheck the entire set before assembling one consolidated document.
        TallyConsolidatedBranchXmlSnapshotCache.RequireUnchangedSources(
            branchSourceFingerprints,
            child => _branchXmlPreparationService.ComputeOfflineConsolidationSourceFingerprint(child));
        var usedTypes = separateTypes
            ? await Task.Run(() =>
                TallyBranchConsolidationMasterPlanner.ReadUsedVoucherTypes(branchSources))
            : null;
        var plan = await _consolidatedMasterImporter.PreviewPlanAsync(
            link, company, identities, separateTypes, separateCash,
            accountingFinancialYear: financialYear, usedVoucherTypesByBranch: usedTypes);
        // Existing CPU-only XML consolidation can involve hundreds of branch
        // voucher objects. Keep WPF responsive while the unchanged builder
        // parses and assembles the original accounting (never recalculating it).
        var result = await Task.Run(() =>
            TallyConsolidatedPreparedXmlBuilder.Build(plan, branchSources));

        var destination = manualDirectory;
        var sourcePreviewPath = Path.Combine(destination,
            "AAH_CONSOLIDATED_SOURCE_PREVIEW_DO_NOT_IMPORT.txt");
        var mastersPath = Path.Combine(destination, "AAH_CONSOLIDATED_MASTERS.xml");
        var vouchersPath = Path.Combine(destination, "AAH_CONSOLIDATED_VOUCHERS.xml");
        var auditPath = Path.Combine(destination, "AAH_CONSOLIDATED_MANUAL_IMPORT_AUDIT.txt");
        // Original AAH preview always remains identity-free and is NEVER the
        // manually-importable voucher file. Manual XML is materialized from
        // a fresh, read-only same-company MASTERID/ALTERID/signed-DRCR check.
        TallyConsolidatedXmlTextSafety.ParseDocument(result.MastersXml,
            "original consolidated master preview");
        TallyConsolidatedXmlTextSafety.ParseDocument(result.VouchersXml,
            "original consolidated voucher preview");
        // The branch-prepared source counts are valid even when a different
        // source has disputed ownership of a live destination MASTERID.
        // Show source counts in the ORIGINAL Tally panel without treating
        // those counts as permission to post or as imported vouchers.
        TallyConsolidatedBranchXmlSnapshotCache.RequireUnchangedSources(
            branchSourceFingerprints,
            child => _branchXmlPreparationService.ComputeOfflineConsolidationSourceFingerprint(child));
        _dashboardViewModel.ApplyConsolidatedPreparedVoucherDisplay(
            parentId, financialYear, result.VouchersXml,
            voucherTypeParents: result.VoucherTypeBaseByDestination,
            configuredBranchNames: configured.Select(branch => branch.Name).ToArray());
        TallyConsolidatedManualImportXmlResult? manual = null;
        try
        {
            if (produceManualImportFiles)
            {
                var readonlyMaterializer = new TallyConsolidatedVoucherImportService(
                    _tallyHttpService, tallyRepository: _tallyRepository);
                manual = await readonlyMaterializer.PrepareManualImportXmlAsync(
                    link, company, result, accountingFinancialYear: financialYear);
            }
        }
        catch (InvalidOperationException ex)
        {
            // Keep the safe, plainly non-importable source preview available
            // for the original Dashboard counts. Never leave a stale manual
            // CREATE/ALTER XML under an importable filename after rejection.
            TallyConsolidatedBranchXmlSnapshotCache.RequireUnchangedSources(
                branchSourceFingerprints,
                child => _branchXmlPreparationService.ComputeOfflineConsolidationSourceFingerprint(child));
            File.WriteAllText(sourcePreviewPath, result.VouchersXml, System.Text.Encoding.UTF8);
            _lastConsolidatedDisplayPreviewToken = string.Empty;
            throw new InvalidOperationException(
                $"Source preview: {result.FinalVouchers} prepared vouchers from " +
                $"{result.BranchCount} branch(es). REAL MANUAL IMPORT XML BLOCKED " +
                "without posting anything to Tally: " + ex.Message +
                " Resolve disputed source MASTERID ownership before manual import.",
                ex);
        }
        TallyConsolidatedBranchXmlSnapshotCache.RequireUnchangedSources(
            branchSourceFingerprints,
            child => _branchXmlPreparationService.ComputeOfflineConsolidationSourceFingerprint(child));
        if (_clientContext.CurrentClient?.Id != parentId ||
            SelectedBranchWorkspace?.IsConsolidated != true ||
            _tallyCoordinator.GetCurrentClientLink() is not { } stillLinked ||
            !stillLinked.CompanyKey.Equals(link.CompanyKey, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "The linked consolidated Tally company changed while generating XML.");
        File.WriteAllText(sourcePreviewPath, result.VouchersXml, System.Text.Encoding.UTF8);
        if (manual is not null)
        {
            // These are the ONLY importable output filenames. Never write
            // an unbound 645-voucher CREATE preview under these names.
            File.WriteAllText(mastersPath, manual.MastersXml, System.Text.Encoding.UTF8);
            File.WriteAllText(vouchersPath, manual.VouchersXml, System.Text.Encoding.UTF8);
            File.WriteAllText(auditPath, manual.Audit, System.Text.Encoding.UTF8);
        }
        // A background tab-opening preview must only refresh the original
        // Dashboard counts and saved source preview, not create diagnostics
        // packs or importable XML without a user request.
        var diagnostic = displayOnlyWarm
            ? "Read-only saved source preview refreshed; no Tally write or diagnostic pack."
            : await SaveConsolidatedExistingDiagnosticsAsync(
                parent, company, (manual is null
                    ? "Internal read-only source preview; no Tally posting. "
                    : "Real manual-import XML generated; no Tally posting. " +
                      $"Ready CREATE={manual.ReadyCreates}; Ready ALTER={manual.ReadyAlters}; " +
                      $"unchanged={manual.UnchangedVouchers}; missing masters={manual.MissingMasters}. ") +
                result.Status, result.FinalVouchers, 0,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["INTERNAL-Source-Masters-DO-NOT-IMPORT.xml"] = result.MastersXml,
                    ["INTERNAL-Source-Vouchers-DO-NOT-IMPORT.xml"] = result.VouchersXml
                },
                manualReadyCreates: manual?.ReadyCreates,
                manualReadyAlters: manual?.ReadyAlters,
                manualAlreadyIdentical: manual?.UnchangedVouchers);
        // Already applied the original prepared voucher projection before
        // the read-only manual materializer. Rebuilding the Dashboard month
        // tiles AGAIN here freezes WPF for no accounting change.
        _lastConsolidatedDisplayPreviewToken = string.Empty;
        return result with
        {
            Status = (manual is null ? "Internal source preparation only. " :
                      $"REAL MANUAL XML: ready CREATE {manual.ReadyCreates}, " +
                      $"ALTER {manual.ReadyAlters}, unchanged {manual.UnchangedVouchers}, " +
                      $"missing masters {manual.MissingMasters}. " +
                      "Import missing masters first, then vouchers. " +
                      "Manual imports need subsequent AAH readback; do not reuse the file. " +
                      "No Tally write was sent. ") +
                     $"Prepared {result.FinalVouchers} vouchers from {result.BranchCount} branches, " +
                     $"matched {result.InterbankReconciled} explicit interbank transfers. " +
                     $"{plan.Groups.Count(g => !g.Create)} compulsory Groups verified in the linked Tally company; " +
                     $"{plan.Groups.Count(g => g.Create)} missing compulsory Groups included for master-first CREATE. " +
                     (skippedOptionalSourceLinks == 0 ? "" :
                         $"Ignored {skippedOptionalSourceLinks} unrelated/outdated optional branch Tally link(s). ") +
                     (manual is null ? "Internal source preview saved to: " :
                         "REAL Tally manual import XML saved to: ") + destination +
                     ". No Tally import was sent; duplicate/version/readback gate still required. " +
                     diagnostic
        };
    }

    /// <summary>
    /// Prepare missing source XML from this private branch's already-persisted
    /// accounting vouchers through the ORIGINAL branch exporter. Consolidation
    /// itself only gathers these source XML files. Never post to Tally, create
    /// accounting records, or reuse the consolidated Tally company's identity
    /// as a pretend branch link.
    /// </summary>
    private async Task<(string Xml, string StatusText, string SourceFingerprint)> PrepareMissingBranchXmlAsync(
        ClientProfile branchClient, string branchName, string financialYear)
    {
        if (_privateBranchAccounts.FindByChild(branchClient.Id) is null ||
            !branchClient.FinancialYear.Equals(financialYear, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Source branch Client/FY ownership changed before XML preparation.");
        return await Task.Run(() =>
        {
            var (from, to) = TallyLiveConnectionCoordinator.FinancialYearDates(financialYear);
            // This string is an OFFLINE XML destination marker, not a link or
            // another company in Tally. The final consolidated writer selects
            // only its separately confirmed real destination link.
            var sourceCompany = new TallyCompanyInfo
            {
                Name = "AAH Prepared Branch " + branchClient.ClientCode,
                CompanyKey = "AAH-OFFLINE-BRANCH-" + branchClient.Id,
                FinancialYear = financialYear
            };
            var safeCode = string.Concat(branchClient.ClientCode.Where(c =>
                !Path.GetInvalidFileNameChars().Contains(c)));
            var folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Accounting Automation Hub", "Live Tally XML", safeCode, financialYear);
            var path = Path.Combine(folder, "AAH_TALLY_LIVE_CURRENT.xml");
            var status = Path.Combine(folder, "AAH_TALLY_LIVE_CURRENT_STATUS.txt");

            // Every consolidation explicitly rechecks AAH's persisted branch
            // accounting sources before selecting an XML. An unchanged, verified
            // snapshot is returned as-is; original XML and timestamp are not
            // rewritten. Older snapshots without a source and content digest
            // are rebuilt once, using the existing INDIVIDUAL exporter.
            var fingerprint = _branchXmlPreparationService
                .ComputeOfflineConsolidationSourceFingerprint(branchClient);
            if (TallyConsolidatedBranchXmlSnapshotCache.TryRead(
                path, status, branchClient.ClientCode, financialYear,
                fingerprint, out var cachedXml, out var cachedStatus))
            {
                // Fail closed against a write arriving during the cache read.
                if (fingerprint.Equals(_branchXmlPreparationService
                        .ComputeOfflineConsolidationSourceFingerprint(branchClient),
                        StringComparison.Ordinal))
                    return (cachedXml, cachedStatus, fingerprint);
            }

            // On ANY branch input change, call the original individual-account
            // voucher/XML generator with the existing FY and offline mode. Do
            // not recalculate or merge DR/CR/GST in this consolidated wrapper.
            fingerprint = _branchXmlPreparationService
                .ComputeOfflineConsolidationSourceFingerprint(branchClient);
            var snapshot = _branchXmlPreparationService.GenerateLiveXml(
                branchClient, sourceCompany, from, to,
                offlineConsolidatedBranchSource: true);
            if (!fingerprint.Equals(_branchXmlPreparationService
                    .ComputeOfflineConsolidationSourceFingerprint(branchClient),
                    StringComparison.Ordinal))
                throw new InvalidOperationException(
                    "Branch '" + branchName +
                    "' accounting changed during Live XML preparation. Retry after the source transaction completes.");
            if (snapshot.Ready == 0)
                throw new InvalidOperationException(
                    "Branch '" + branchName + "' has no original, ready voucher entries in its saved FY books. " +
                    "Verify the branch's actual Sales/Purchase/Bank/Journal imports before consolidating.");
            if (snapshot.Unsupported != 0 || snapshot.MissingLedgers != 0 ||
                snapshot.ConflictsBlocked != 0)
                throw new InvalidOperationException(
                    "Branch '" + branchName + "' has incomplete prepared source vouchers (" +
                    snapshot.MissingLedgers + " missing ledgers, " + snapshot.Unsupported +
                    " unsupported, " + snapshot.ConflictsBlocked +
                    " conflicts). Resolve branch source records first; no partial XML exported.");

            // Verify the REAL output of the existing normal branch exporter:
            // it must contain exactly the ready vouchers as Tally messages.
            // This is not a second voucher generator or a GST/DR/CR recalculation.
            TallyConsolidatedBranchSourcePolicy.RequirePreparedVoucherCount(
                snapshot.Xml, snapshot.Ready, branchClient.ClientCode);
            Directory.CreateDirectory(folder);
            // Stage to temporary files and commit with atomic replacements.
            // Reopening Consolidated reuses the exact same owned source.
            var tempXml = path + ".tmp";
            var tempStatus = status + ".tmp";
            var preparedAt = DateTime.Now;
            var statusText = "Accounting Automation Hub - Live Tally XML" + Environment.NewLine +
                "Source: saved offline branch accounting; no Tally posting" + Environment.NewLine +
                "Client: " + branchClient.ClientCode + " | FY " + financialYear + Environment.NewLine +
                "Tally company: " + sourceCompany.Name + Environment.NewLine +
                "Generated: " + preparedAt.ToString("yyyy-MM-dd HH:mm:ss",
                    System.Globalization.CultureInfo.InvariantCulture) + Environment.NewLine +
                "Ready in XML: " + snapshot.Ready + Environment.NewLine +
                "Original Bank Statement source rows: " +
                    snapshot.BankStatementSelected + Environment.NewLine +
                "Original Bank vouchers eligible and prepared: " +
                    snapshot.BankStatementPrepared + Environment.NewLine +
                "Original Bank rows not separately prepared: " +
                    (snapshot.BankStatementSelected - snapshot.BankStatementPrepared) +
                    " (unmapped, unsupported, rejected/reversed or one shared Contra" +
                    " for a confirmed transfer). Unprepared rows were not sent" +
                    " to Tally or modified." + Environment.NewLine;
            statusText = TallyConsolidatedBranchXmlSnapshotCache.StampStatus(
                statusText, fingerprint, snapshot.Xml);
            File.WriteAllText(tempXml, snapshot.Xml, System.Text.Encoding.UTF8);
            File.WriteAllText(tempStatus, statusText, System.Text.Encoding.UTF8);
            File.Move(tempXml, path, overwrite: true);
            File.Move(tempStatus, status, overwrite: true);
            return (snapshot.Xml, statusText, fingerprint);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Uses the exact prepared branch XML stage, then the existing Tally HTTP
    /// transport with a fresh destination voucher and master readback.
    /// It never invokes the normal parent-client Export Selected route.
    /// </summary>
    // A destination import has its OWN durable Tally authority. Parent/branch
    // accounting rows are source counts and must not be displayed as the number
    // of vouchers successfully imported into the consolidated Tally company.
    // Local read only; never sends a voucher or creates a separate import route.
    // v602 restored the last source voucher XML immediately on navigation.
    // v603 split that source-only file from the REAL manual import file, so
    // a new Client/FY with no source preview remained incorrectly at ZERO
    // until the user generated XML. Warm the SAME existing branch->consolidated
    // wrapper once in the background after painting a consolidated screen.
    // NEVER call the manual XML materializer, voucher writer, or master importer.
    private void QueueConsolidatedSourcePreviewWarm(ClientProfile client)
    {
        if (!_dashboardViewModel.IsConsolidatedTallyScope ||
            SelectedBranchWorkspace?.IsConsolidated != true || _isPrivateBranchActive ||
            !_tallyCoordinator.IsConnected || _tallyCoordinator.IsBusy ||
            _tallyCoordinator.GetCurrentClientLink() is not { } link ||
            link.ClientId != client.Id)
            return;
        var key = client.Id.ToString(CultureInfo.InvariantCulture) + "|" +
            client.FinancialYear + "|" + link.CompanyKey;
        if (string.Equals(_consolidatedDisplayWarmScopeKey, key, StringComparison.Ordinal))
            return;
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null) return;
        _consolidatedDisplayWarmScopeKey = key;
        _ = dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            // Delayed execution must recheck the selected workspace/link; a
            // navigation or switch of company cannot warm the previous scope.
            if (_clientContext.CurrentClient?.Id != client.Id ||
                !_clientContext.CurrentClient.FinancialYear.Equals(
                    client.FinancialYear, StringComparison.OrdinalIgnoreCase) ||
                SelectedBranchWorkspace?.IsConsolidated != true || _isPrivateBranchActive ||
                _tallyCoordinator.GetCurrentClientLink()?.CompanyKey != link.CompanyKey)
            {
                _consolidatedDisplayWarmScopeKey = string.Empty;
                return;
            }
            _ = WarmConsolidatedSourcePreviewReadOnlyAsync(
                client.Id, client.FinancialYear, link.CompanyKey);
        }));
    }

    private async Task WarmConsolidatedSourcePreviewReadOnlyAsync(
        long parentId, string financialYear, string companyKey)
    {
        try
        {
            // Existing wrapper only. This prepares ORIGINAL branch vouchers,
            // preserves complete signed DR/CR and explicit interbank matching,
            // refreshes the original Tally tiles and saves a local source-only
            // preview. No manually importable XML, Tally mutation, or diagnostic
            // pack is created by opening a dashboard.
            await GenerateConsolidatedPreparedXmlAsync(
                parentId, financialYear, separateTypes: false, separateCash: false,
                produceManualImportFiles: false, displayOnlyWarm: true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (_clientContext.CurrentClient?.Id == parentId &&
                _clientContext.CurrentClient.FinancialYear.Equals(
                    financialYear, StringComparison.OrdinalIgnoreCase) &&
                SelectedBranchWorkspace?.IsConsolidated == true &&
                _tallyCoordinator.GetCurrentClientLink()?.CompanyKey == companyKey)
            {
                _dashboardViewModel.ReportConsolidatedSourcePreviewLoadFailure(
                    "Source preview unavailable: " + exception.Message +
                    ". No Tally vouchers were posted. Use Export Consolidated to Tally " +
                    "to revalidate the same original branch exporter.");
                ApplicationState = "Consolidated source counts not refreshed: " +
                    exception.Message;
            }
        }
    }

    private void RestoreConsolidatedDisplayCountsFromLastPreparedXml(
        ClientProfile client)
    {
        // Reuse the existing original Downloads XML preview ONLY for visible
        // source counts. It is never submitted to Tally or considered fresh
        // accounting authority; actual import regenerates and revalidates
        // the original branch XML and saved source versions independently.
        if (SelectedBranchWorkspace?.IsConsolidated != true ||
            _isPrivateBranchActive) return;
        try
        {
            var safeClient = string.Concat(client.ClientCode.Where(c =>
                !Path.GetInvalidFileNameChars().Contains(c)));
            var folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads", "AAH Consolidated Tally",
                safeClient + "-" + client.FinancialYear);
            var sourcePath = Path.Combine(folder,
                "AAH_CONSOLIDATED_SOURCE_PREVIEW_DO_NOT_IMPORT.txt");
            // Backward-compatible, read-only migration of the ORIGINAL v602
            // source preview. NEVER load v603/v604's manually importable
            // AAH_CONSOLIDATED_VOUCHERS.xml (which may be only a subset or
            // contain live MASTERIDs/ALTERs) as source accounting evidence.
            var legacyPath = Path.Combine(folder, "AAH_CONSOLIDATED_VOUCHERS.xml");
            var isLegacyPreview = false;
            if (!File.Exists(sourcePath) &&
                File.Exists(legacyPath) &&
                !File.Exists(Path.Combine(folder, "AAH_CONSOLIDATED_MANUAL_IMPORT_AUDIT.txt")))
            {
                sourcePath = legacyPath;
                isLegacyPreview = true;
            }
            var file = new FileInfo(sourcePath);
            if (!file.Exists || file.Length <= 0 || file.Length > 64L * 1024 * 1024)
                return;
            var token = sourcePath + "|" +
                file.Length.ToString(CultureInfo.InvariantCulture) + "|" +
                file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
            if (_lastConsolidatedDisplayPreviewToken.Equals(token, StringComparison.Ordinal))
                return;
            var xml = File.ReadAllText(sourcePath, System.Text.Encoding.UTF8);
            if (isLegacyPreview)
                TallyConsolidatedPreparedXmlBuilder.RequireNoForeignTallyIdentity(
                    xml, "v602 original source-only voucher preview");
            // Recover the same original branch parent categories when
            // reopening the existing Downloads preview. This only drives
            // presentation: never treat a saved XML as posting evidence.
            var branches = ClientBranchCatalog.Resolve(client,
                _applicationPreferences.Get(ClientBranchCatalog.Key(client.Id)));
            _dashboardViewModel.ApplyConsolidatedPreparedVoucherDisplay(
                client.Id, client.FinancialYear, xml, savedPreview: true,
                configuredBranchNames: branches.Select(branch => branch.Name).ToArray());
            _lastConsolidatedDisplayPreviewToken = token;
        }
        catch (Exception ex)
        {
            // A corrupt/stale preview is never posting evidence and must
            // never break client navigation or Tally's original link.
            ApplicationState = "Last consolidated XML preview cannot be shown: " +
                ex.Message + ". Export Consolidated to Tally prepares and verifies current source counts.";
        }
    }

    private string ReadConsolidatedTallyProgressStatus(long parentId, string financialYear)
    {
        var client = _clientContext.CurrentClient;
        var link = _tallyCoordinator.GetCurrentClientLink();
        if (client is null || client.Id != parentId ||
            !client.FinancialYear.Equals(financialYear, StringComparison.OrdinalIgnoreCase) ||
            link is null || link.ClientId != parentId)
            return "Consolidated destination verification is unavailable until this Client/FY is linked to its own Tally company.";
        var counts = _tallyRepository.ReadConsolidatedVoucherProgress(
            parentId, financialYear, link.CompanyKey);
        return "Destination Tally verification: " +
            counts.Verified.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) +
            " source voucher(s) live-verified · " +
            counts.AwaitingVerification.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) +
            " accepted by Tally awaiting exact MASTERID/DRCR verification · " +
            counts.HeldForReview.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) +
            " held/pending. These figures are not the original branch accounting totals. " +
            "Accepted/pending sources are never automatically resent.";
    }

    // User-invoked READ-ONLY reconciliation of accepted, unverified Tally
    // CREATEs (CL019 LASTVCHID=337). Uses the SAME existing Tally link,
    // staged original branch XML and source-binding repository, without
    // calling the Voucher Import API or posting additional source rows.
    private async Task<int> VerifyConsolidatedAcceptedReadOnlyAsync(
        long parentId, string financialYear, bool separateTypes, bool separateCash)
    {
        var prepared = await GenerateConsolidatedPreparedXmlAsync(
            parentId, financialYear, separateTypes, separateCash,
            produceManualImportFiles: false);
        var client = _clientContext.CurrentClient;
        var link = _tallyCoordinator.GetCurrentClientLink();
        if (client is null || client.Id != parentId ||
            !client.FinancialYear.Equals(financialYear, StringComparison.OrdinalIgnoreCase) ||
            link is null || link.ClientId != parentId ||
            _tallyCoordinator.IsBusy || !_tallyCoordinator.IsConnected ||
            _isPrivateBranchActive || SelectedBranchWorkspace?.IsConsolidated != true)
            throw new InvalidOperationException(
                "Read-only reconciliation requires the same linked consolidated Client/FY and idle Tally.");
        var company = ResolveConsolidatedLinkedDestination(link, financialYear);
        var importer = new TallyConsolidatedVoucherImportService(
            _tallyHttpService, tallyRepository: _tallyRepository);
        try
        {
            return await importer.ReconcileAcceptedReadOnlyAsync(
                link, company, prepared, accountingFinancialYear: financialYear);
        }
        finally
        {
            // Read-only refresher; no change to the established accounting
            // import gate, no separate background voucher import stream.
            _consolidatedTallyImportPage?.RefreshTallyImportProgress();
            _consolidatedDashboardPage?.RefreshTallyImportProgress();
        }
    }

    private async Task<TallyConsolidatedVoucherImportResult> ExportConsolidatedVouchersAsync(
        long parentId, string financialYear, bool separateTypes, bool separateCash)
    {
        // Phase 2 after v632: create any genuinely missing branch Voucher
        // Type masters using the SAME linked-Tally importer, then use the
        // EXISTING strict previous-version / MASTERID / ALTERID writer to
        // change the type of VERIFIED vouchers only. Never CREATE a voucher,
        // cash ledger or Group from the separate-type option.
        // Optional branch Cash ledgers are real masters, independent of
        // voucher types. Verify/create them FIRST when selected. The voucher
        // import later combines any Cash allocation change and voucher-type
        // change into ONE ALTER per bound MASTERID, not one ALTER per option.
        if (separateCash)
            await ImportConsolidatedMastersAsync(
                parentId, financialYear, separateVoucherTypes: false,
                separateCashLedgers: true);
        if (separateTypes)
            await ImportConsolidatedMastersAsync(
                parentId, financialYear, separateVoucherTypes: true,
                separateCashLedgers: false);
        var prepared = await GenerateConsolidatedPreparedXmlAsync(
            parentId, financialYear, separateTypes, separateCash,
            produceManualImportFiles: false);
        var current = _clientContext.CurrentClient;
        var link = _tallyCoordinator.GetCurrentClientLink();
        if (current is null || current.Id != parentId ||
            !current.FinancialYear.Equals(financialYear, StringComparison.OrdinalIgnoreCase) ||
            link is null || link.ClientId != parentId ||
            _tallyCoordinator.IsBusy || !_tallyCoordinator.IsConnected ||
            _isPrivateBranchActive || SelectedBranchWorkspace?.IsConsolidated != true)
            throw new InvalidOperationException(
                "The verified consolidated workspace or original Dashboard Tally link changed.");
        // Re-resolve the same saved parent link immediately before posting.
        // A selection that changed while preparing XML must fail at the destination
        // / original Tally envelope and live readback gates, never redirect vouchers.
        var company = ResolveConsolidatedLinkedDestination(link, financialYear);
        var evidence = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Prepared-Masters.xml"] = prepared.MastersXml,
            ["Prepared-Vouchers.xml"] = prepared.VouchersXml
        };
        var exchangeNumber = 0;
        var verifiedVoucherCount = 0;
        var tallyAcknowledgedCreateCount = 0;
        var tallyAcknowledgedAlterCount = 0;
        // Consolidated-only adapter; the normal Tally coordinator and every
        // individual-client import still use their existing unchanged code.
        var authorityWrapper = new TallyConsolidatedPreImportAuthorityWrapper(
            _tallyCoordinator, _tallyHttpService, _tallyRepository);
        var importer = new TallyConsolidatedVoucherImportService(_tallyHttpService,
            (stage, requestXml, responseXml) =>
            {
                // These are the actual original Tally POSTs and responses, not
                // another exporter or any new network diagnostic requests.
                var prefix = (++exchangeNumber).ToString("D4",
                    System.Globalization.CultureInfo.InvariantCulture) + "-" + stage;
                evidence[prefix + "-Request.xml"] = requestXml;
                evidence[prefix + (responseXml.StartsWith("Transport exception:", StringComparison.Ordinal)
                    ? "-Error.txt" : "-Response.xml")] = responseXml;
            },
            () => verifiedVoucherCount++,
            _tallyRepository, () => tallyAcknowledgedCreateCount++,
            () => tallyAcknowledgedAlterCount++,
            consolidatedVerifiedMarkerReader: authorityWrapper.ReadVerifiedMarkerAsync);
        var postImportCheckpointConfirmed = false;
        try
        {
            // Consolidated-only wrapper around the ORIGINAL, unchanged
            // linked-Tally coordinator. Never add an import-specific branch
            // to the normal individual-client refresh or voucher writer.
            // Keep this inside the established diagnostic catch so a stale
            // checkpoint records its exact live/saved marker comparison.
            await authorityWrapper.VerifyAsync(current, link, company);
            // Client/FY selection can change while the original normal
            // synchronization is awaiting Tally. Never import into a
            // previously selected company after the workspace has switched.
            var afterSyncClient = _clientContext.CurrentClient;
            var afterSyncLink = _tallyCoordinator.GetCurrentClientLink();
            if (afterSyncClient is null || afterSyncClient.Id != parentId ||
                !afterSyncClient.FinancialYear.Equals(financialYear, StringComparison.OrdinalIgnoreCase) ||
                afterSyncLink is null || afterSyncLink.ClientId != parentId ||
                !afterSyncLink.CompanyKey.Equals(link.CompanyKey, StringComparison.OrdinalIgnoreCase) ||
                _tallyCoordinator.IsBusy || !_tallyCoordinator.IsConnected ||
                _isPrivateBranchActive || SelectedBranchWorkspace?.IsConsolidated != true)
                throw new InvalidOperationException(
                    "Consolidated Client/FY or linked Tally CompanyKey changed during normal pre-import synchronization. No voucher was posted.");
            var result = await importer.ImportAsync(link, company, prepared,
                accountingFinancialYear: financialYear,
                voucherTypeOnlyAlter: separateTypes);

            // CL019: v642's batch-only readback verified 645 vouchers with
            // ALTERIDs 7881..8525, but the 09:04 diagnostic captured the
            // ORIGINAL normal checkpoint 7879. The normal Sync was in FINALLY,
            // i.e. AFTER the diagnostic file was already written. Consume
            // the original linked Master+Voucher ALTERID delta NOW, before
            // generating the diagnostic, with no second voucher POST.
            // If the sync is unavailable, the real accepted vouchers stay
            // VERIFIED, the diagnostics explicitly say PENDING, and the
            // existing finally retry remains read-only.
            if ((result.ImportedVouchers > 0 || result.CreatedMasters > 0) &&
                _clientContext.CurrentClient?.Id == parentId &&
                _tallyCoordinator.GetCurrentClientLink() is { } checkpointLink &&
                checkpointLink.ClientId == parentId &&
                checkpointLink.CompanyKey.Equals(link.CompanyKey,
                    StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    await _tallyCoordinator.RefreshNowAsync(
                        forceLinkedSynchronization: true, forceFullBaseline: false);
                    var synced = _tallyRepository.GetBankSyncState(
                        parentId, financialYear, link.CompanyKey);
                    var fyRange = TallyLiveConnectionCoordinator.FinancialYearDates(financialYear);
                    var index = _tallyRepository.GetVoucherIndexRange(
                        link.CompanyKey, financialYear, fyRange.From, fyRange.To);
                    var highestNativeAlterId = index
                        .Select(v => long.TryParse(v.AlterId,
                            System.Globalization.NumberStyles.Integer,
                            System.Globalization.CultureInfo.InvariantCulture,
                            out var alter) ? alter : 0)
                        .DefaultIfEmpty(0L).Max();
                    if (synced is null ||
                        synced.LastFyVoucherCount != index.Count ||
                        !(_tallyRepository.HasCompleteVoucherXmlAuthority(
                            link.CompanyKey, financialYear, index.Count)) ||
                        synced.LastAlterId < highestNativeAlterId)
                        throw new InvalidOperationException(
                            "Native voucher readback is newer than the normal " +
                            "Master+Voucher synchronization checkpoint. " +
                            "The accepted vouchers are preserved; no resend.");
                    postImportCheckpointConfirmed = true;
                    evidence["PostImport-Sync-Checkpoint.txt"] =
                        "PASS: original Tally Link checkpoint advanced to " +
                        synced.LastAlterId + "; FY native verified maximum ALTERID " +
                        highestNativeAlterId + "; FY vouchers " + index.Count +
                        ". No extra voucher write or full-month import readback.";
                }
                catch (Exception syncError) when (syncError is not OperationCanceledException)
                {
                    evidence["PostImport-Sync-Checkpoint.txt"] =
                        "PENDING: original Tally Link authority synchronization: " +
                        syncError.Message + ". Verified voucher postings are retained. " +
                        "No automatic import resend.";
                    ApplicationState = evidence["PostImport-Sync-Checkpoint.txt"];
                }
            }
            var diagnostic = await SaveConsolidatedExistingDiagnosticsAsync(
                current, company, "Consolidated voucher import: " + result.Status,
                prepared.FinalVouchers, result.ImportedVouchers, evidence,
                tallyAcknowledgedCreateCount, tallyAcknowledgedAlters: tallyAcknowledgedAlterCount);
            return result with { Status = result.Status + " " + diagnostic };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // An ambiguous Tally acknowledgement must remain blocked, while
            // its exact in-flight request/response is preserved for inspection.
            var diagnostic = await SaveConsolidatedExistingDiagnosticsAsync(
                current, company, "Consolidated voucher import STOPPED: " + exception,
                prepared.FinalVouchers, verifiedVoucherCount, evidence,
                tallyAcknowledgedCreateCount, exception.Message, tallyAcknowledgedAlterCount);
            throw new InvalidOperationException(exception.Message + " " + diagnostic, exception);
        }
        finally
        {
            // The importer deliberately bypasses the normal export command but
            // the ordinary Dashboard still depends on the shared Tally
            // coordinator's synchronized read cache. Request ONE existing
            // read-only linked synchronization AFTER the write loop (including
            // partial acceptance), never another voucher POST or retry.
            if (!postImportCheckpointConfirmed &&
                (tallyAcknowledgedCreateCount > 0 || tallyAcknowledgedAlterCount > 0) &&
                _clientContext.CurrentClient is { } visible &&
                visible.Id == parentId &&
                visible.FinancialYear.Equals(financialYear, StringComparison.OrdinalIgnoreCase) &&
                _tallyCoordinator.GetCurrentClientLink() is { } stillLinked &&
                stillLinked.ClientId == parentId &&
                stillLinked.CompanyKey.Equals(link.CompanyKey, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    // Reuse the SAME Live Tally Link authority verification
                    // after a real accepted write. This refreshes changed native
                    // vouchers without requiring a fabricated new full baseline.
                    // Every CREATE/ALTER was already individually live-verified,
                    // so no write request is resent here.
                    await authorityWrapper.VerifyAsync(visible, stillLinked, company);
                }
                catch (Exception readFailure)
                {
                    // An unsuccessful read MUST NOT undo the real accepted
                    // statuses or allow a second CREATE. The persisted
                    // AcceptedAwaitingVerification state is the authority.
                    ApplicationState = "Tally accepted voucher CREATE/ALTER but live synchronization is pending: " +
                        readFailure.Message;
                }
            }
            _dashboardViewModel.RefreshConsolidatedTallyExportPresentation();
            _consolidatedTallyImportPage?.RefreshTallyImportProgress();
            _consolidatedDashboardPage?.RefreshTallyImportProgress();
        }
    }

    private void RebuildWorkspaceNavigation(
        string? preferredTitle = null)
    {
        var client =
            _clientContext.CurrentClient;

        if (client is null)
        {
            CloseWorkspaceCore(clearRepository: false);
            return;
        }

        // Consolidated has its own link but must never export legacy parent
        // vouchers through the ordinary branch/Client-FY exporter.
        _dashboardViewModel.SetConsolidatedTallyScope(
            HasBranchWorkspaces && !_isPrivateBranchActive &&
            (SelectedBranchWorkspace?.IsConsolidated ?? false));
        if (_clientContext.CurrentClient is { } scopedSourceClient &&
            HasBranchWorkspaces && !_isPrivateBranchActive &&
            (SelectedBranchWorkspace?.IsConsolidated ?? false))
            RestoreConsolidatedDisplayCountsFromLastPreparedXml(scopedSourceClient);

        if (HasBranchWorkspaces && !_isPrivateBranchActive)
        {
            var scope = SelectedBranchWorkspace ?? BranchWorkspaces[0];
            var note = _branchWorkspaceProblem.Length > 0
                ? "Branch identity review required: " + _branchWorkspaceProblem
                : scope.IsConsolidated
                    ? "Consolidated reporting is for the saved branch scopes only. Live combined balances and Tally import remain blocked until every member ledger is scope-verified."
                    : "Dedicated branch records and modules require verified scope-aware repositories. Existing parent Client/FY rows cannot be presented as this branch's books.";
            // A navigation/cache update is not a change of Tally company.
            // Preserve the loaded consolidated Dashboard view and its controls
            // while the real accounting ClientId/FY remains unchanged.
            if (scope.IsConsolidated && _branchWorkspaceProblem.Length == 0)
            {
                if (_consolidatedDashboardPage is null ||
                    _consolidatedDashboardPage.ParentClientId != client.Id ||
                    !_consolidatedDashboardPage.FinancialYear.Equals(client.FinancialYear, StringComparison.OrdinalIgnoreCase))
                    _consolidatedDashboardPage = new ConsolidatedBranchDashboardViewModel(
                        client, _dashboardViewModel,
                        () => ReadConsolidatedTallyProgressStatus(client.Id, client.FinancialYear),
                        OpenBranchWorkspaceByScopeId);
                if (_consolidatedTallyImportPage is null ||
                    _consolidatedTallyImportPage.ParentClientId != client.Id ||
                    !_consolidatedTallyImportPage.FinancialYear.Equals(client.FinancialYear, StringComparison.OrdinalIgnoreCase))
                    _consolidatedTallyImportPage = new ConsolidatedTallyImportViewModel(
                        client.Id, client.FinancialYear, _dashboardViewModel,
                        (types, cash) => ImportConsolidatedMastersAsync(client.Id, client.FinancialYear, types, cash),
                        (types, cash) => GenerateConsolidatedPreparedXmlAsync(client.Id, client.FinancialYear, types, cash),
                        (types, cash) => ExportConsolidatedVouchersAsync(client.Id, client.FinancialYear, types, cash),
                        (types, cash) => VerifyConsolidatedAcceptedReadOnlyAsync(
                            client.Id, client.FinancialYear, types, cash),
                        () => ReadConsolidatedTallyProgressStatus(client.Id, client.FinancialYear),
                        _clientPreferenceRepository);
                // Both screens reuse the exact same import commands, safety gates,
                // option selections and prepared-XML statuses. Dashboard must not
                // display a disabled export card without its real importer.
                _consolidatedDashboardPage!.AttachExistingConsolidatedImport(
                    _consolidatedTallyImportPage!);
            }

            PageViewModel view = scope.IsConsolidated && _branchWorkspaceProblem.Length == 0
                ? _consolidatedDashboardPage!
                : new BranchScopePreviewViewModel(
                    "Dashboard", "Account scope / import verification", scope.DisplayName,
                    scope.ScopeId, scope.FinancialYear, note);
            var choices = new List<NavigationItem>
            {
                new("Dashboard", "⌂", "Source-verified scope overview", () => view)
            };
            if (scope.IsConsolidated && _branchWorkspaceProblem.Length == 0 &&
                CanViewModule(GovernancePermissions.TallyView))
            {
                // Keep Dashboard's existing Tally panel as-is, but expose the
                // EXACT SAME link/settings/export design on its own module page.
                // The generic Tally recovery/import page is not the consolidated
                // group voucher importer and must never replace these controls.
                choices.Add(new NavigationItem("Tally Import", "T",
                    "Consolidated · existing Dashboard Tally link and export design",
                    () => _consolidatedTallyImportPage!));
                if (CanViewModule(GovernancePermissions.ReadData))
                    choices.Add(_branchDivisionsNavigationItem);
                // The normal Client/FY already has a distinct Tally connection
                // and deleted-voucher recovery module. Reuse that SAME page
                // for the consolidated parent as well; it remains separate
                // from branch-prepared Tally Import and never posts parent XML.
                choices.Add(_tallyNavigationItem);
            }
            else if (scope.IsConsolidated && _branchWorkspaceProblem.Length == 0 &&
                     CanViewModule(GovernancePermissions.ReadData))
            {
                choices.Add(_branchDivisionsNavigationItem);
            }

            var title = preferredTitle ?? SelectedNavigationItem?.Title ?? "Dashboard";
            var expected = choices.FirstOrDefault(x =>
                x.Title.Equals(title, StringComparison.OrdinalIgnoreCase)) ?? choices[0];
            // Snapshot-ready notifications are not navigation actions. Reuse the
            // current WPF page, controls and scroll without recreating the sidebar.
            if (NavigationItems.Count == choices.Count &&
                NavigationItems.Select(x => x.Title).SequenceEqual(
                    choices.Select(x => x.Title), StringComparer.OrdinalIgnoreCase) &&
                SelectedNavigationItem is { } selected &&
                selected.Title.Equals(expected.Title, StringComparison.OrdinalIgnoreCase) &&
                ReferenceEquals(CurrentPage, _selectedNavigationPage) &&
                ReferenceEquals(CurrentPage, expected.PageFactory()))
                return;

            _selectedNavigationItem = null;
            _selectedNavigationPage = null;
            OnPropertyChanged(nameof(SelectedNavigationItem));
            NavigationItems.Clear();
            foreach (var item in choices) NavigationItems.Add(item);
            SelectedNavigationItem = choices.FirstOrDefault(x =>
                x.Title.Equals(title, StringComparison.OrdinalIgnoreCase)) ?? choices[0];
            ApplicationState = scope.DisplayName +
                " · branch-scoped accounting pending verified storage/importer routing; parent records preserved.";
            NotifyWorkspaceChanged();
            return;
        }

        _financialStatementsNavigationItem.SetToggleValue(_financialStatementsViewModel.IsEnabledFor(client), notifyAction: false);

        var statementScope = $"{client.Id}|{client.FinancialYear.Trim().ToUpperInvariant()}";
        if (!_financialStatementToggleScope.Equals(statementScope, StringComparison.OrdinalIgnoreCase))
        {
            _financialStatementToggleScope = statementScope;
            _showBalanceSheet = false;
            _showProfitAndLoss = false;
        }

        var hiddenActivityPageTitle = SelectedNavigationItem is null && CurrentPage is PurchaseImportViewModel
            ? "Purchase"
            : SelectedNavigationItem is null && CurrentPage is SalesImportViewModel
                ? "Sales"
                : SelectedNavigationItem is null && CurrentPage is CashEntryViewModel
                    ? "Cash Entry"
                    : SelectedNavigationItem is null && CurrentPage is StockMasterViewModel
                        ? "Stock Master"
                        : SelectedNavigationItem is null && CurrentPage is FixedAssetsViewModel
                            ? "Fixed Assets"
                        : SelectedNavigationItem is null && CurrentPage is JournalViewModel
                            ? "Journal"
                            : SelectedNavigationItem is null && CurrentPage is BranchDivisionsViewModel
                                ? "Branch / Divisions"
                            : SelectedNavigationItem is null && ReferenceEquals(CurrentPage, _balanceSheetViewModel)
                                ? "Balance Sheet"
                                : SelectedNavigationItem is null && ReferenceEquals(CurrentPage, _profitAndLossViewModel)
                                    ? "P&L"
                                    : SelectedNavigationItem is null && CurrentPage is TallyClientViewModel
                                        ? "Tally"
                                    : SelectedNavigationItem is null && CurrentPage is MobileLinkViewModel
                                        ? "Mobile Link"
                                    : SelectedNavigationItem is null && CurrentPage is IncomeTaxViewModel
                                        ? "Income Tax"
                                    : SelectedNavigationItem is null && CurrentPage is PortalLoginsViewModel
                                        ? "Portal Logins"
                                    : SelectedNavigationItem is null && CurrentPage is SettingsViewModel
                                        ? "Settings"
                                        : SelectedNavigationItem is null && CurrentPage is TeamViewModel
                                            ? "Team"
                                            : SelectedNavigationItem is null && CurrentPage is WorkViewModel
                                                ? "Work"
                                                : SelectedNavigationItem is null && CurrentPage is NotificationCenterViewModel
                                                    ? "Notifications"
                                                    : SelectedNavigationItem is null && CurrentPage is RemoteAssistViewModel
                                                        ? "Remote Assist"
                                                        : SelectedNavigationItem is null && CurrentPage is AdministrationViewModel
                                                            ? "Administration"
                                                            : string.Empty;

        var previousTitle =
            preferredTitle
            ?? SelectedNavigationItem?.Title
            ?? (hiddenActivityPageTitle.Length > 0 ? hiddenActivityPageTitle : _dashboardNavigationItem.Title);

        var canReadNetworkData = !NetworkClientRuntime.IsNetworkClient || NetworkClientRuntime.HasPermission(GovernancePermissions.ReadData);
        var available = new List<NavigationItem>();
        if (canReadNetworkData)
        {
            // The private branch already IS an isolated saved ClientId/FY.
            // Use the same real DashboardViewModel, cache, accounting cards and
            // Auto Import activity as every ordinary client workspace. A
            // verification-placeholder page must never replace its Dashboard.
            // Tally export remains separately guarded for branch accounts.
            available.Add(_dashboardNavigationItem);
        }

        var hasValidGstin = HasValidGstin(client);
        if (!canReadNetworkData)
        {
            _selectedNavigationItem = null;
            OnPropertyChanged(nameof(SelectedNavigationItem));
            NavigationItems.Clear();
            AppendGlobalNavigation(NavigationItems);
            CurrentPage = _clientsViewModel;
            ApplicationState = $"{client.ClientCode} selected · {NetworkClientRuntime.RoleName}. This AAH user may upload/import for authorised clients but does not have Read Data permission.";
            NotifyWorkspaceChanged();
            return;
        }

        if (_financialTaxPresentationActive)
        {
            // R52 FIXED22: Financial Statements & Income Tax is a separate domain surface over
            // the SAME Accounting Client/FY authority. Financial Statements is the existing shared
            // ViewModel; there is no duplicate mapping/data store. Income Tax starts with Form 3CB.
            if (CanViewModule(GovernancePermissions.ReadData))
            {
                if (ReleaseFeatureGates.FinancialStatements)
                    available.Add(_financialStatementsNavigationItem);
                available.Add(_incomeTaxNavigationItem);
            }
            AppendGlobalNavigation(available);
            _selectedNavigationItem = null;
            OnPropertyChanged(nameof(SelectedNavigationItem));
            NavigationItems.Clear();
            foreach (var item in available) NavigationItems.Add(item);
            var financialTaxTarget = previousTitle.Equals("Income Tax", StringComparison.OrdinalIgnoreCase)
                ? available.FirstOrDefault(item => ReferenceEquals(item, _incomeTaxNavigationItem))
                : available.FirstOrDefault(item => ReferenceEquals(item, _financialStatementsNavigationItem));
            if (!ReleaseFeatureGates.FinancialStatements)
                financialTaxTarget = available.FirstOrDefault(item => ReferenceEquals(item, _incomeTaxNavigationItem));
            financialTaxTarget ??= available.FirstOrDefault();
            if (financialTaxTarget is not null) SelectedNavigationItem = financialTaxTarget;
            NotifyWorkspaceChanged();
            return;
        }

        // Fix129: restore the original data-driven sidebar contract. Purchase/Sales
        // stay hidden until durable rows exist for this Client/FY. Manual Import is still
        // reachable from Accounting Activity through NavigateFromAccountingActivity.
        // R9 FIXED16: accounting refresh invalidates the prepared Sales/Purchase cache
        // before the replacement snapshot is ready. Never interpret that short cache gap
        // as "module has no data" while the user is already on that page; doing so removed
        // the active navigation item and fell back to Dashboard immediately after XML
        // autosave. Hold the active module in navigation until its refreshed snapshot lands.
        var holdActivePurchasePage = CurrentPage is PurchaseImportViewModel ||
                                     ReferenceEquals(SelectedNavigationItem, _purchaseNavigationItem);
        var holdActiveSalesPage = CurrentPage is SalesImportViewModel ||
                                  ReferenceEquals(SelectedNavigationItem, _salesNavigationItem);

        if (CanViewModule(GovernancePermissions.PurchaseView) &&
            (HasPurchaseData(client) || holdActivePurchasePage || _isPrivateBranchActive))
        {
            available.Add(_purchaseNavigationItem);
        }

        if (CanViewModule(GovernancePermissions.SalesView) &&
            (HasSalesData(client) || holdActiveSalesPage || _isPrivateBranchActive))
        {
            available.Add(_salesNavigationItem);
        }

        // Navigation follows effective module-view permissions. A fixed Read Only role
        // sees the accounting centres it may inspect; a Custom role sees only the
        // modules explicitly granted to it. Mutation remains separately permissioned.
        if (CanViewModule(GovernancePermissions.BankView)) available.Add(_bankingNavigationItem);
        if (CanViewModule(GovernancePermissions.ReadData) && (HasCashData(client) || _isPrivateBranchActive)) available.Add(_cashEntryNavigationItem);
        if (CanViewModule(GovernancePermissions.MasterView)) available.Add(_ledgerMasterNavigationItem);
        if (CanViewModule(GovernancePermissions.StockView) && (HasStockData(client) || _isPrivateBranchActive)) available.Add(_stockMasterNavigationItem);
        if (!NetworkClientRuntime.IsNetworkClient && CanViewModule(GovernancePermissions.ReadData)) available.Add(_fixedAssetsNavigationItem);
        if (CanViewModule(GovernancePermissions.JournalView) && (HasJournalData(client) || _isPrivateBranchActive)) available.Add(_journalNavigationItem);
        if (_showBalanceSheet && CanViewModule(GovernancePermissions.ReadData)) available.Add(_balanceSheetNavigationItem);
        if (_showProfitAndLoss && CanViewModule(GovernancePermissions.ReadData)) available.Add(_profitAndLossNavigationItem);
        if (ReleaseFeatureGates.FinancialStatements && CanViewModule(GovernancePermissions.ReadData))
            available.Add(_financialStatementsNavigationItem);
        if (hasValidGstin && CanViewModule(GovernancePermissions.GstView))
        {
            available.Add(_gstNavigationItem);
        }
        if (!NetworkClientRuntime.IsNetworkClient && CanViewModule(GovernancePermissions.ReadData)) available.Add(_portalLoginsNavigationItem);
        if (CanViewModule(GovernancePermissions.ReadData)) available.Add(_taxCreditNavigationItem);
        if (CanViewModule(GovernancePermissions.ReadData)) available.Add(_ledgerVerificationNavigationItem);
        if (!NetworkClientRuntime.IsNetworkClient && CanViewModule(GovernancePermissions.ReadData) &&
            _branchDivisionEngine.HasBranches(client.Id))
            available.Add(_branchDivisionsNavigationItem);
        if (!NetworkClientRuntime.IsNetworkClient && CanViewModule(GovernancePermissions.TallyView)) available.Add(_tallyNavigationItem);
        // R42 Mobile Link is a Client/FY module on the Main Server Windows app. Android
        // authentication and access checks remain enforced by SecureLanServerService.
        if (!NetworkClientRuntime.IsNetworkClient && _secureLanServerService is not null && CanViewModule(GovernancePermissions.ReadData)) available.Add(_mobileLinkNavigationItem);
        if (!NetworkClientRuntime.IsNetworkClient && CanViewModule(GovernancePermissions.BankView)) available.Add(_financeNavigationItem);
        // Completion 59: Action Center is client-specific and appears only while a real
        // unresolved blocking item exists. Historical/resolved rows are self-healed by the
        // ActionCenterViewModel and must not keep the sidebar entry visible forever.
        // Action Center is hydrated by its independent cache stream. Never perform a
        // synchronous SQLite refresh while rebuilding shell navigation; the Actions module
        // will warm this ViewModel and request one coalesced navigation refresh when ready.
        if (!_workspaceStateCache.IsModuleReady(client.Id, client.FinancialYear, ClientWorkspaceModule.Actions))
            _workspaceStateCache.EnsureModulePrepared(client.Id, client.FinancialYear, ClientWorkspaceModule.Actions);
        if (_actionCenterViewModel.OpenBlockingCount > 0 &&
            (!NetworkClientRuntime.IsNetworkClient ||
             NetworkClientRuntime.HasPermission(GovernancePermissions.ViewAudit) ||
             NetworkClientRuntime.HasPermission(GovernancePermissions.Import) ||
             NetworkClientRuntime.HasPermission(GovernancePermissions.UploadFiles)))
            available.Add(_actionCenterNavigationItem);
        AppendGlobalNavigation(available);

        // The prepared-cache framework publishes module readiness independently.
        // A completion or re-activation does NOT imply the sidebar changed.
        // Preserve the existing NavigationItem objects, selected page, WPF frame
        // and scroll state when the computed menu and requested page match.
        if (NavigationItems.SequenceEqual(available) &&
            ((SelectedNavigationItem is { } activeItem &&
              activeItem.Title.Equals(previousTitle, StringComparison.OrdinalIgnoreCase) &&
              ReferenceEquals(CurrentPage, _selectedNavigationPage)) ||
             (SelectedNavigationItem is null && hiddenActivityPageTitle.Length > 0 &&
              hiddenActivityPageTitle.Equals(previousTitle, StringComparison.OrdinalIgnoreCase))))
        {
            return;
        }

        _selectedNavigationItem = null;
        OnPropertyChanged(nameof(SelectedNavigationItem));
        NavigationItems.Clear();

        foreach (var item in available)
        {
            NavigationItems.Add(item);
        }

        var target =
            available.FirstOrDefault(item =>
                item.Title.Equals(
                    previousTitle,
                    StringComparison.OrdinalIgnoreCase));

        if (target is not null)
        {
            SelectedNavigationItem = target;
        }
        else if (hiddenActivityPageTitle.Length > 0 &&
                 hiddenActivityPageTitle.Equals(previousTitle, StringComparison.OrdinalIgnoreCase))
        {
            _selectedNavigationItem = null;
            OnPropertyChanged(nameof(SelectedNavigationItem));
            // Keep the explicitly opened manual-import page active without adding
            // a permanent sidebar entry.
        }
        else
        {
            SelectedNavigationItem = available.FirstOrDefault(x =>
                x.Title.Equals("Dashboard", StringComparison.OrdinalIgnoreCase)) ?? _dashboardNavigationItem;
        }

        ApplicationState = BuildWorkspaceStatus(
            client,
            available);
        NotifyWorkspaceChanged();
    }

    private bool CanViewModule(string permission) =>
        DesktopPermissionService.HasPermission(_governanceRepository, permission);

    private void AppendGlobalNavigation(ICollection<NavigationItem> target)
    {
        // Team, Work and Notifications are authenticated collaboration surfaces, not accounting
        // mutation permissions. Every signed-in AAH user can open them; the Main Server/API still
        // enforces Send/Share/Manage/Approve capabilities on each action. This keeps a Read Only or
        // Import Only AAH user from losing the collaboration tabs merely because accounting access
        // is narrower than another role.
        if (NetworkClientRuntime.IsNetworkClient)
        {
            if (!target.Contains(_teamNavigationItem)) target.Add(_teamNavigationItem);
            if (!target.Contains(_workNavigationItem)) target.Add(_workNavigationItem);
            if (!target.Contains(_notificationNavigationItem)) target.Add(_notificationNavigationItem);
            if (_remoteAssistNavigationItem is not null && !target.Contains(_remoteAssistNavigationItem)) target.Add(_remoteAssistNavigationItem);
        }
        else
        {
            if ((CanViewModule(GovernancePermissions.MessagesSend) || CanViewModule(GovernancePermissions.FilesShare)) && !target.Contains(_teamNavigationItem)) target.Add(_teamNavigationItem);
            if ((CanViewModule(GovernancePermissions.ReadData) || CanViewModule(GovernancePermissions.TasksManage) || CanViewModule(GovernancePermissions.ApprovalsManage)) && !target.Contains(_workNavigationItem)) target.Add(_workNavigationItem);
            if ((CanViewModule(GovernancePermissions.ReadData) || CanViewModule(GovernancePermissions.ViewAudit)) && !target.Contains(_notificationNavigationItem)) target.Add(_notificationNavigationItem);
        }
        if (_administrationNavigationItem is not null && !target.Contains(_administrationNavigationItem)) target.Add(_administrationNavigationItem);
    }

    private static bool HasValidGstin(ClientProfile client) =>
        TallyCompanyInfo.NormalizeGstin(client.Gstin).Length == 15;

    private bool HasPurchaseData(ClientProfile client)
    {
        if (_workspaceStateCache.IsModuleReady(client.Id, client.FinancialYear, ClientWorkspaceModule.Purchase) &&
            _workspaceStateCache.TryPeekReadOnly(client.Id, client.FinancialYear, out var cached))
            return cached.Purchases.Count > 0;
        _workspaceStateCache.EnsureModulePrepared(client.Id, client.FinancialYear, ClientWorkspaceModule.Purchase);
        return false;
    }

    private bool HasSalesData(ClientProfile client)
    {
        if (_workspaceStateCache.IsModuleReady(client.Id, client.FinancialYear, ClientWorkspaceModule.Sales) &&
            _workspaceStateCache.TryPeekReadOnly(client.Id, client.FinancialYear, out var cached))
            return cached.Sales.Count > 0;
        _workspaceStateCache.EnsureModulePrepared(client.Id, client.FinancialYear, ClientWorkspaceModule.Sales);
        return false;
    }

    private static string BuildWorkspaceStatus(
        ClientProfile client,
        IReadOnlyCollection<NavigationItem> available)
    {
        var displayName = string.IsNullOrWhiteSpace(client.ClientName)
            ? client.ClientCode
            : client.ClientName.Trim();
        var fy = client.FinancialYear?.Trim() ?? string.Empty;
        return fy.Length > 0
            ? $"{displayName} • FY {fy}"
            : displayName;
    }

    private bool HasOpenImportFailures()
    {
        var client = _clientContext.CurrentClient;
        if (client is null) return false;
        if (_workspaceStateCache.IsModuleReady(client.Id, client.FinancialYear, ClientWorkspaceModule.Actions) &&
            _workspaceStateCache.TryPeekReadOnly(client.Id, client.FinancialYear, out var cached))
            return cached.OpenActions.Any(ActionRequiredPolicy.IsImportBlocking);
        _workspaceStateCache.EnsureModulePrepared(client.Id, client.FinancialYear, ClientWorkspaceModule.Actions);
        return false;
    }

    private bool HasCashData(ClientProfile client)
    {
        if (_workspaceStateCache.IsModuleReady(client.Id, client.FinancialYear, ClientWorkspaceModule.Cash) &&
            _workspaceStateCache.TryPeekReadOnly(client.Id, client.FinancialYear, out var cached)) return cached.CashEntries.Count > 0;
        _workspaceStateCache.EnsureModulePrepared(client.Id, client.FinancialYear, ClientWorkspaceModule.Cash);
        return false;
    }

    private bool HasStockData(ClientProfile client)
    {
        if (_workspaceStateCache.IsModuleReady(client.Id, client.FinancialYear, ClientWorkspaceModule.Stock) &&
            _workspaceStateCache.TryPeekReadOnly(client.Id, client.FinancialYear, out var cached)) return cached.StockItems.Count > 0;
        _workspaceStateCache.EnsureModulePrepared(client.Id, client.FinancialYear, ClientWorkspaceModule.Stock);
        return false;
    }

    private bool HasJournalData(ClientProfile client)
    {
        if (_workspaceStateCache.IsModuleReady(client.Id, client.FinancialYear, ClientWorkspaceModule.Journal) &&
            _workspaceStateCache.TryPeekReadOnly(client.Id, client.FinancialYear, out var cached)) return cached.Journals.Count > 0;
        _workspaceStateCache.EnsureModulePrepared(client.Id, client.FinancialYear, ClientWorkspaceModule.Journal);
        return false;
    }

    private void OnClientWorkspaceOpenRequested(
        object? sender,
        EventArgs e)
    {
        if (_clientContext.CurrentClient is null)
        {
            return;
        }

        // A client selected from Client Directory must immediately become a real
        // workspace: populate its module navigation and move to Dashboard. This
        // defensive path prevents the contradictory state where the footer says
        // a client is active while the shell still says "Client Directory ready".
        RebuildWorkspaceNavigation(_dashboardNavigationItem.Title);
    }

    private void OnActionAvailabilityChanged(
        object? sender,
        EventArgs e)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(() => OnActionAvailabilityChanged(sender, e)));
            return;
        }

        _actionCenterViewModel.Refresh();

        if (HasActiveWorkspace)
        {
            RebuildWorkspaceNavigation(SelectedNavigationItem?.Title);
            return;
        }

        // Action Required is client-specific; no workspace means no global Action Center.
        if (NavigationItems.Contains(_actionCenterNavigationItem))
            NavigationItems.Remove(_actionCenterNavigationItem);
    }

    private void NotifyWorkspaceChanged()
    {
        OnPropertyChanged(nameof(HasActiveWorkspace));
        OnPropertyChanged(nameof(SidebarWidth));
        OnPropertyChanged(nameof(CurrentClient));
        OnPropertyChanged(nameof(CurrentFinancialYear));
        OnPropertyChanged(nameof(CurrentClientDetail));
        OnPropertyChanged(nameof(WorkspaceButtonText));
        SharedAuthorityChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnClientContextPropertyChanged(
        object? sender,
        PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ActiveClientContext.CurrentClient))
        {
            RefreshBranchWorkspaces();
            _dashboardViewModel.SetPrivateBranchDashboard(_isPrivateBranchActive);
            // A branch and consolidated parent have DIFFERENT confirmed
            // Tally links. The top selector must never retain the branch's
            // previous selection when the active ClientId/FY changes.
            _tallyCoordinator.RestoreSelectionForActiveClientScope();
            OnPropertyChanged(nameof(SelectedTallyCompany));
            OnPropertyChanged(nameof(TallyLinkActionLabel));
            OnPropertyChanged(nameof(TallyLinkActionTooltip));
            OnPropertyChanged(nameof(TallyConnectionStatus));
            OnPropertyChanged(nameof(TallyConnectionBadgeText));
        }
        NotifyWorkspaceChanged();
        ConfirmTopTallyLinkCommand.RaiseCanExecuteChanged();
        OpenLinkedTallyCommand.RaiseCanExecuteChanged();
        RefreshTallyCommand.RaiseCanExecuteChanged();

        if (e.PropertyName !=
            nameof(ActiveClientContext.CurrentClient))
        {
            return;
        }

        RefreshTopWorkspaceSelectors();

        if (_changingWorkspace)
        {
            return;
        }

        if (_clientContext.CurrentClient is null)
        {
            CloseWorkspaceCore(clearRepository: false);
            return;
        }

        var openedClient = _clientContext.CurrentClient;
        lock (_presentationWarmGenerations) _presentationWarmGenerations.Clear();
        _preparedPagePresentations.Clear();

        // Fix38: opening a Client is a cache-consumer operation, never the trigger for
        // normal accounting preparation. The shell paints immediately from the latest
        // startup-prepared/frozen snapshot. Timestamp/reactivation work runs after paint;
        // only a six-month frozen or still-missing stream is rescanned in background.
        RebuildWorkspaceNavigation(_dashboardNavigationItem.Title);
        if (HasBranchWorkspaces && !_isPrivateBranchActive) return; // never warm/display parent books as a branch.
        if (_workspaceStateCache.TryPeekReadOnly(openedClient.Id, openedClient.FinancialYear, out var openingSnapshot))
        {
            QueueWarmCurrentWorkspaceAfterPaint(openingSnapshot);
            QueueAllSafeModulePresentations(openingSnapshot);
        }
        _ = Task.Run(() => _workspaceStateCache.RecordClientOpenedAndEnsurePrepared(openedClient));
        if (_secureLanServerService is not null)
        {
            var selectedClientId = openedClient.Id;
            var selectedFy = openedClient.FinancialYear;
            _ = Task.Run(() => _secureLanServerService.ActivateDeferredQueueOcrForClient(selectedClientId, selectedFy));
        }

        // Fix38: do not start GSTIN/e-returns profile discovery from client-open. Auto Import's
        // registered-client GST bootstrap owns that work in the background; opening a client
        // remains snapshot -> paint -> timestamp only.

        // Do not regenerate Masters/Journal/GSTR-3B merely because the user opened
        // an unchanged client. That pipeline is triggered by real import/activity
        // changes. Running it on every workspace open competed with the cache reads
        // and made a 1,000-row client feel much larger than it is.
    }

    private void OnImportActivityChanged(
        object? sender,
        EventArgs e)
    {
        if (!HasActiveWorkspace)
        {
            return;
        }

        // ImportActivity is dashboard/audit metadata, not an accounting source event.
        // Purchase/Sales/Journal/GST modules request AccountingRefreshCoordinator
        // themselves when persisted accounting data changes. Running that pipeline
        // here caused a second full refresh after those modules completed and even
        // regenerated Journal/GST after Bank-only imports. Keep this event lightweight.
        // Accounting cache refresh is driven by the narrow AccountingLiveChange event,
        // not by generic import-activity/audit metadata.
        if (CurrentPage is DashboardViewModel)
        {
            _dashboardViewModel.RefreshAccountingOverviewAfterExternalChange();
        }
    }

    private void QueuePriorityWorkspaceRefreshAfterPaint(ClientProfile client)
    {
        // Fix38 retained compatibility hook. Client-open no longer calls this method: startup
        // preparation owns normal cache generation and RecordClientOpenedAndEnsurePrepared
        // promotes only missing/reactivated streams after the screen has already painted.
    }

    private async Task SynchronizeCurrentClientProfileAsync()
    {
        _profileSyncCancellation?.Cancel();
        _profileSyncCancellation?.Dispose();

        var cancellationSource =
            new CancellationTokenSource();
        _profileSyncCancellation =
            cancellationSource;
        var cancellationToken =
            cancellationSource.Token;

        var client =
            _clientContext.CurrentClient;

        if (client is null ||
            client.Gstin.Length != 15)
        {
            _profileSyncCancellation = null;
            cancellationSource.Dispose();
            return;
        }

        ApplicationState =
            "Checking GSTR-3B client profile…";

        try
        {
            var profile =
                await _gstinProfileLookupService.LookupAsync(
                    client.Gstin,
                    _eReturnsRootContext.RootPath,
                    cancellationToken);

            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            var saved =
                _clientRepository.ApplyImportedGstProfile(
                    client.Id,
                    profile);

            if (_clientContext.CurrentClient?.Id == saved.Id &&
                HasProfileDifference(client, saved))
            {
                _clientContext.SetCurrent(saved);
            }

            var sourceName =
                profile.SourcePath.Length > 0
                    ? Path.GetFileName(profile.SourcePath)
                      ?? profile.SourcePath
                    : string.Empty;

            var status =
                profile.HasGstr3bMetadata
                    ? $"GSTR-3B profile updated from {sourceName}."
                    : profile.WasFound
                        ? $"GST client profile updated from {sourceName}."
                        : "No new Legal or Trade Name was found; PAN and State remain derived from GSTIN.";

            _profileSyncContext.Publish(
                saved.Id,
                status);
            ApplicationState = status;
        }
        catch (OperationCanceledException)
        {
            // A different workspace replaced this check.
        }
        catch (Exception exception)
        {
            var status =
                $"Client profile check could not complete: {exception.Message}";

            _profileSyncContext.Publish(
                client.Id,
                status);
            ApplicationState = status;
        }
        finally
        {
            if (ReferenceEquals(
                    _profileSyncCancellation,
                    cancellationSource))
            {
                _profileSyncCancellation = null;
                cancellationSource.Dispose();
            }
        }
    }

    private void RefreshTopWorkspaceSelectors()
    {
        var current = _clientContext.CurrentClient;
        // The top Client/FY selectors continue displaying the real parent.
        // A private branch never becomes another selectable Directory client,
        // even though all accounting modules run under its isolated ClientId.
        var branchLink = current is null || NetworkClientRuntime.IsNetworkClient
            ? null : _privateBranchAccounts.FindByChild(current.Id);
        var displayedParent = branchLink is null ? current :
            _clientRepository.GetById(branchLink.ParentClientId);
        var currentIdentity = displayedParent is null ? string.Empty : BuildTopClientIdentity(displayedParent);
        var priorGuard = _refreshingTopWorkspaceSelectors;
        _refreshingTopWorkspaceSelectors = true;
        try
        {
            var accessible = _clientRepository.GetAll(includeArchived: false)
                .Where(client => _governanceRepository.HasClientAccess(Environment.UserName, client.Id, client.FinancialYear))
                .ToArray();

            var choices = accessible
                .GroupBy(BuildTopClientIdentity, StringComparer.OrdinalIgnoreCase)
                .Select(group =>
                {
                    var ordered = group
                        .OrderByDescending(profile => FinancialYearSortKey(profile.FinancialYear))
                        .ThenByDescending(profile => profile.UpdatedUtc)
                        .ToArray();
                    var displayProfile = current is not null && group.Any(profile => profile.Id == current.Id)
                        ? group.First(profile => profile.Id == current.Id)
                        : ordered.First();
                    return new TopClientWorkspaceChoice
                    {
                        IdentityKey = group.Key,
                        DisplayName = TopClientDisplayName(displayProfile),
                        Profiles = ordered
                    };
                })
                .OrderBy(choice => choice.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();

            TopClientChoices.Clear();
            foreach (var choice in choices)
                TopClientChoices.Add(choice);

            _selectedTopClientChoice = currentIdentity.Length == 0
                ? null
                : TopClientChoices.FirstOrDefault(choice => choice.IdentityKey.Equals(currentIdentity, StringComparison.OrdinalIgnoreCase));
            OnPropertyChanged(nameof(SelectedTopClientChoice));

            RebuildTopFinancialYearChoices(_selectedTopClientChoice, current?.FinancialYear);
        }
        catch (Exception exception)
        {
            PipelineRuntimeDiagnostics.NavigationFailed("Top Client/FY selector refresh", exception);
        }
        finally
        {
            _refreshingTopWorkspaceSelectors = priorGuard;
        }
    }

    private void RebuildTopFinancialYearChoices(TopClientWorkspaceChoice? clientChoice, string? preferredFinancialYear)
    {
        var priorGuard = _refreshingTopWorkspaceSelectors;
        _refreshingTopWorkspaceSelectors = true;
        try
        {
            TopFinancialYearChoices.Clear();
            if (clientChoice is null)
            {
                _selectedTopFinancialYearChoice = null;
                OnPropertyChanged(nameof(SelectedTopFinancialYearChoice));
                return;
            }

            foreach (var profile in clientChoice.Profiles
                         .OrderByDescending(profile => FinancialYearSortKey(profile.FinancialYear))
                         .ThenByDescending(profile => profile.UpdatedUtc))
            {
                TopFinancialYearChoices.Add(new TopFinancialYearChoice
                {
                    ClientId = profile.Id,
                    FinancialYear = profile.FinancialYear.Trim()
                });
            }

            _selectedTopFinancialYearChoice = TopFinancialYearChoices.FirstOrDefault(choice =>
                preferredFinancialYear is not null &&
                choice.FinancialYear.Equals(preferredFinancialYear.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? TopFinancialYearChoices.FirstOrDefault();
            OnPropertyChanged(nameof(SelectedTopFinancialYearChoice));
        }
        finally
        {
            _refreshingTopWorkspaceSelectors = priorGuard;
        }
    }

    private void SwitchTopWorkspace(long clientId)
    {
        if (clientId <= 0 || _clientContext.CurrentClient?.Id == clientId)
            return;

        try
        {
            var selected = _clientRepository.GetById(clientId)
                ?? throw new InvalidOperationException("The selected Client/FY is no longer available.");
            if (selected.IsArchived)
                throw new InvalidOperationException("The selected Client/FY is archived.");
            if (NetworkClientRuntime.IsNetworkClient && NetworkClientRuntime.AccountingAccessSuspended)
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(NetworkClientRuntime.AccountingAccessSuspensionReason)
                    ? "Main Server policy currently suspends accounting access on this device."
                    : NetworkClientRuntime.AccountingAccessSuspensionReason);
            if (!_governanceRepository.HasClientAccess(Environment.UserName, selected.Id, selected.FinancialYear))
                throw new InvalidOperationException("Your application user does not have access to this Client / Financial Year.");

            // This uses the same authority transition as Client Directory. The existing
            // ActiveClientContext handler remains the single cache-first navigation path:
            // prepared snapshot -> immediate paint -> background freshness/Tally work.
            _clientRepository.SetCurrent(selected.Id);
            var current = _clientRepository.GetCurrent()
                ?? throw new InvalidOperationException("AAH could not activate the selected Client/FY.");
            _clientContext.SetCurrent(current);
            ApplicationState = $"{TopClientDisplayName(current)} • FY {current.FinancialYear}";
        }
        catch (Exception exception)
        {
            RefreshTopWorkspaceSelectors();
            ApplicationState = "Client/FY was not changed: " + exception.Message;
            MessageBox.Show(exception.Message, "Change Client / FY", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static string BuildTopClientIdentity(ClientProfile profile)
    {
        var gstin = new string((profile.Gstin ?? string.Empty)
            .Where(char.IsLetterOrDigit)
            .Select(char.ToUpperInvariant)
            .ToArray());
        if (gstin.Length == 15)
            return "GSTIN|" + gstin;

        var pan = new string((profile.Pan ?? string.Empty)
            .Where(char.IsLetterOrDigit)
            .Select(char.ToUpperInvariant)
            .ToArray());
        if (pan.Length == 10)
            return "PAN|" + pan;

        var legal = NormalizeTopClientToken(profile.LegalName);
        if (legal.Length > 0)
            return "LEGAL|" + legal;

        return "NAME|" + NormalizeTopClientToken(profile.ClientName) + "|STATE|" + NormalizeTopClientToken(profile.State);
    }

    private static string NormalizeTopClientToken(string? value) =>
        new((value ?? string.Empty)
            .Where(char.IsLetterOrDigit)
            .Select(char.ToUpperInvariant)
            .ToArray());

    private static string TopClientDisplayName(ClientProfile profile)
    {
        if (!string.IsNullOrWhiteSpace(profile.ClientName)) return profile.ClientName.Trim();
        if (!string.IsNullOrWhiteSpace(profile.TradeName)) return profile.TradeName.Trim();
        if (!string.IsNullOrWhiteSpace(profile.LegalName)) return profile.LegalName.Trim();
        return profile.ClientCode.Trim();
    }

    private static int FinancialYearSortKey(string? financialYear)
    {
        var digits = new string((financialYear ?? string.Empty).Where(char.IsDigit).ToArray());
        return digits.Length >= 4 && int.TryParse(digits[..4], out var year) ? year : 0;
    }

    private bool CanOpenLinkedTally() =>
        !NetworkClientRuntime.IsNetworkClient &&
        _clientContext.CurrentClient is not null;

    private async Task OpenLinkedTallyAsync()
    {
        var client = _clientContext.CurrentClient;
        if (client is null)
        {
            ApplicationState = "Open a Client/FY before opening linked Tally.";
            return;
        }

        // Open ONLY this active Client/FY's independently linked Tally company.
        var linkClient = client;
        var link = _tallyRepository.GetLinkForClient(linkClient.Id);
        if (link is null)
        {
            var message = "This Client/FY does not have a confirmed Tally link yet. Open Tally, select the exact company in the top Tally dropdown and press Link first.";
            ApplicationState = message;
            MessageBox.Show(message, "Open Linked Tally", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var result = await _tallyApplicationLaunchService.OpenLinkedCompanyAsync(linkClient, link, _tallyCoordinator);
        ApplicationState = result.Message;
        if (!result.Success)
            MessageBox.Show(result.Message, "Open Linked Tally", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void ShowLinkedTallyInfo()
    {
        var client = _clientContext.CurrentClient;
        var linkClient = client;
        var link = linkClient is null ? null : _tallyRepository.GetLinkForClient(linkClient.Id);
        var saved = linkClient is null ? null : _tallyApplicationLaunchService.GetSavedLaunchProfile(linkClient.Id);
        var linkedText = link is null
            ? "No confirmed Tally company is linked to the active Client/FY."
            : $"Linked company: {link.CompanyName}\nCompany No.: {(string.IsNullOrWhiteSpace(link.CompanyNumber) ? "Not available" : link.CompanyNumber)}";
        var executableText = saved is not null && !string.IsNullOrWhiteSpace(saved.ExecutablePath)
            ? $"\nTally program: {saved.ExecutablePath}"
            : string.Empty;

        var message =
            "OPEN LINKED TALLY\n\n" +
            linkedText + executableText + "\n\n" +
            "• The red T button is only a launcher. It does not export, create, alter or delete any Tally voucher.\n" +
            "• If the linked company is already open, AAH brings the running Tally window to the front.\n" +
            "• Otherwise AAH uses a private Tally.ini with the exact company folder registered in Settings, then starts /NOINILOAD /LOAD:<Company Number>.\n" +
            "• Client and FY are separate authorities. Changing the top Client/FY selector changes which saved Tally link this button uses.\n" +
            "• AAH does not edit the installed Tally.ini. The exact data root comes only from the verified Client/FY company folder registered in Auto Tally Import settings.\n" +
            "• If Tally was moved or upgraded and AAH cannot locate it, open Tally once, select the exact company and press Link again.\n" +
            "• Manual Export and Automatic Tally Sync remain separate and keep the existing MASTERID/duplicate/version checks.";

        MessageBox.Show(message, "Tally Launcher Information", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private (bool IsLive, string StatusText) BuildLedgerVerificationLiveTallyStatus(long clientId)
    {
        if (NetworkClientRuntime.IsNetworkClient)
            return (false, "LAN read-only snapshot (Main Server Tally)");

        var snapshot = clientId > 0 ? _tallyCoordinator.GetAuthoritySnapshotForClient(clientId) : null;
        if (snapshot is null)
        {
            return _tallyCoordinator.IsConnected
                ? (false, "Tally connected • client not linked")
                : (false, "Tally offline • client not linked");
        }

        var indianCulture = System.Globalization.CultureInfo.GetCultureInfo("en-IN");
        var alterPart = snapshot.LastAlterId > 0
            ? $" • ALTERID {snapshot.LastAlterId.ToString("N0", indianCulture)}"
            : string.Empty;

        if (!snapshot.IsConnected)
        {
            var lastSyncText = snapshot.LastSyncUtc != DateTime.MinValue
                ? $" • last sync {AppTime.ToLocal(snapshot.LastSyncUtc):dd-MMM HH:mm}"
                : string.Empty;
            return (false, $"Tally offline ({snapshot.CompanyName}){alterPart}{lastSyncText}");
        }

        if (!snapshot.IsLinkedCompanyOpen)
            return (false, $"Tally connected • '{snapshot.CompanyName}' not open");

        if (snapshot.IsBusy)
            return (true, $"Tally Live Connected • syncing {snapshot.CompanyName}{alterPart}…");

        var syncedText = snapshot.LastSyncUtc != DateTime.MinValue
            ? $" • synced {AppTime.ToLocal(snapshot.LastSyncUtc):dd-MMM HH:mm:ss}"
            : string.Empty;
        var pausedText = !snapshot.IsAutoTallyImportEnabled
            ? " • Auto Tally Sync paused"
            : string.Empty;
        return (true, $"Tally Live Connected • {snapshot.CompanyName}{alterPart}{syncedText}{pausedText}");
    }

    private bool IsTallyCompanyOpenInCoordinator(string companyKey)
    {
        if (string.IsNullOrWhiteSpace(companyKey))
            return false;

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                return _tallyCoordinator.OpenCompanies.Any(c =>
                    c.CompanyKey.Equals(companyKey, StringComparison.OrdinalIgnoreCase));
            }
            catch (InvalidOperationException)
            {
                // Retry if OpenCompanies is mutated concurrently on the UI dispatcher.
            }
        }
        return false;
    }

    private async Task RefreshTallySafeAsync()
    {
        if (NetworkClientRuntime.IsNetworkClient)
            return;

        try
        {
            ApplicationState = "Refreshing Tally connection…";
            await _tallyCoordinator.RefreshNowAsync(forceLinkedSynchronization: true);
            ApplicationState = string.IsNullOrWhiteSpace(_tallyCoordinator.LastOperationStatus)
                ? _tallyCoordinator.ConnectionStatus
                : _tallyCoordinator.LastOperationStatus;
        }
        catch (OperationCanceledException)
        {
            ApplicationState = "Tally refresh cancelled.";
        }
        catch (Exception exception)
        {
            ApplicationState = $"Tally refresh failed: {exception.Message}";
        }
    }

    private async Task ConfirmTopTallyLinkAsync()
    {
        var client = _clientContext.CurrentClient;
        if (client is null)
        {
            ApplicationState = "Open an Accounting client before linking a Tally company.";
            return;
        }
        if (SelectedTallyCompany is null)
        {
            ApplicationState = "Select an open Tally company before pressing Link.";
            return;
        }

        try
        {
            var link = await _tallyCoordinator.ConfirmSelectedCompanyAsync();
            ApplicationState = $"Tally linked to {link.CompanyName} for {client.ClientCode}. Shared Audit ownership has been synchronized where an explicit Audit link exists.";
            _bankingViewModel.Refresh();
            _consolidatedTallyImportPage?.RefreshTallyImportProgress();
            _consolidatedDashboardPage?.RefreshTallyImportProgress();
        }
        catch (Exception exception)
        {
            ApplicationState = "Tally link was not changed: " + exception.Message;
            MessageBox.Show(exception.Message, "Link Tally Company", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnTallyCoordinatorChanged(
        object? sender,
        EventArgs e)
    {
        var uiDispatcher = System.Windows.Application.Current?.Dispatcher;
        if (uiDispatcher is not null && !uiDispatcher.CheckAccess())
        {
            _ = uiDispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => OnTallyCoordinatorChanged(sender, e)));
            return;
        }

        OnPropertyChanged(nameof(TallyCompanies));
        OnPropertyChanged(nameof(SelectedTallyCompany));
        OnPropertyChanged(nameof(TallyConnectionStatus));
        OnPropertyChanged(nameof(TallyConnectionBadgeText));
        OnPropertyChanged(nameof(TallyLinkActionLabel));
        OnPropertyChanged(nameof(TallyLinkActionTooltip));
        OnPropertyChanged(nameof(IsTallyConnected));
        OnPropertyChanged(nameof(IsTallyBusy));
        OnPropertyChanged(nameof(IsTallyBackgroundSyncPaused));
        OnPropertyChanged(nameof(TallyPauseButtonToolTip));
        RefreshTallyCommand.RaiseCanExecuteChanged();
        ConfirmTopTallyLinkCommand.RaiseCanExecuteChanged();
        OpenLinkedTallyCommand.RaiseCanExecuteChanged();
        RefreshPendingTallyPartyUpdateCount();

        // The coordinator raises Changed for status/master refreshes too. Re-run the
        // Bank/Tally reconciliation only on the actual disconnected -> connected edge;
        // Banking workspace open and explicit Refresh cover already-connected Tally.
        var tallyConnectedNow = IsTallyConnected;
        if (tallyConnectedNow && !_lastBankingTallyConnectionState)
            _bankingViewModel.NotifyTallyConnectionChanged(true);
        _lastBankingTallyConnectionState = tallyConnectedNow;

        // A read-only consolidated preview skipped while Tally was briefly
        // busy gets exactly one opportunity when the existing link becomes
        // idle. The scope-key gate prevents a new XML preparation on any
        // subsequent 5-second heartbeat or passive link-status notification.
        if (tallyConnectedNow && !_tallyCoordinator.IsBusy &&
            CurrentPage is ConsolidatedBranchDashboardViewModel &&
            _clientContext.CurrentClient is { } previewClient)
        {
            var linkKey = _tallyCoordinator.GetCurrentClientLink();
            var scopeKey = previewClient.Id.ToString(CultureInfo.InvariantCulture) + "|" +
                previewClient.FinancialYear + "|" + linkKey?.CompanyKey;
            if (!string.Equals(_consolidatedDisplayWarmScopeKey, scopeKey, StringComparison.Ordinal))
            {
                var dispatcher = System.Windows.Application.Current?.Dispatcher;
                if (dispatcher is not null)
                    _ = dispatcher.BeginInvoke(DispatcherPriority.Background,
                        new Action(() =>
                        {
                            if (_clientContext.CurrentClient?.Id == previewClient.Id &&
                                CurrentPage is ConsolidatedBranchDashboardViewModel)
                                QueueConsolidatedSourcePreviewWarm(previewClient);
                        }));
            }
        }

        // Fix92: the coordinator has already merged the current baseline/ALTERID delta
        // into the shared SQLite authority before this notification. Audit therefore
        // refreshes from local cached authority only and never adds a second Tally read.
        SharedTallyAuthorityChanged?.Invoke(this, EventArgs.Empty);
    }

    private void BridgeCommittedImportToCache(AutomationAccountingDataChangedEventArgs change)
    {
        // Background imports are global. No selected-client check belongs in the
        // authority notification path; the visible shell remains selected-client-only.
        var module = (change.Module ?? string.Empty).Trim();
        var area = module.Equals("Banking", StringComparison.OrdinalIgnoreCase) ? AccountingLiveArea.Banking
            : module.Equals("Cash", StringComparison.OrdinalIgnoreCase) ? AccountingLiveArea.Cash
            : module.Equals("Purchase", StringComparison.OrdinalIgnoreCase) ? AccountingLiveArea.Purchase
            : module.Equals("Sales", StringComparison.OrdinalIgnoreCase) ? AccountingLiveArea.Sales
            : module.Equals("Journal", StringComparison.OrdinalIgnoreCase) ? AccountingLiveArea.Journal
            : module.Equals("GST", StringComparison.OrdinalIgnoreCase) ? AccountingLiveArea.Gst
            : module.Equals("Masters", StringComparison.OrdinalIgnoreCase) ? AccountingLiveArea.Masters
            : module.Equals("Stock", StringComparison.OrdinalIgnoreCase) ? AccountingLiveArea.StockMasters
            : module.Equals("26AS", StringComparison.OrdinalIgnoreCase) ? AccountingLiveArea.TaxCredit
            : module.Equals("Actions", StringComparison.OrdinalIgnoreCase) ? AccountingLiveArea.Actions
            : (AccountingLiveArea?)null;
        if (area.HasValue)
            _liveChangeHub.Publish(change.ClientId, change.FinancialYear, area.Value, $"{change.ImportMethod} committed {module}");
        _workspaceStateCache.QueueModuleRefresh(change.ClientId, change.FinancialYear, ClientWorkspaceModule.Actions);
    }

    public void NotifyExternalDataChanged(AutomationAccountingDataChangedEventArgs change)
    {
        var client = _clientContext.CurrentClient;
        if (client is null || client.Id != change.ClientId ||
            !client.FinancialYear.Equals(change.FinancialYear, StringComparison.OrdinalIgnoreCase))
        {
            BridgeCommittedImportToCache(change);
            return;
        }

        ApplicationState = $"{change.ImportMethod} updated {change.Module}: {change.RecordCount:N0} record(s).";
        PipelineRuntimeDiagnostics.LiveNotification(change.ClientId, change.FinancialYear, change.Module);
        // Fix91 Audit projection refreshes for every committed module, including domains such
        // as 26AS/Cash that are not represented by the historical AccountingLiveArea enum.
        SharedAuthorityChanged?.Invoke(this, EventArgs.Empty);

        // First update only the visible module from the authoritative repository.
        // The full workspace snapshot is queued afterwards.  This removes the old
        // import -> navigation rebuild -> cache snapshot -> navigation rebuild chain
        // that made imported rows appear several beats after the import completed.

        // Refresh only the currently visible module when its actual source changed.
        // RebuildWorkspaceNavigation itself no longer reloads the same page merely
        // because a cache snapshot temporarily cleared/reselected the sidebar item.
        var module = change.Module.Trim();

        // Auto Import commits originate in BackgroundAutomationService, outside the normal
        // page ViewModels that publish AccountingLiveChangeHub notifications. Bridge the
        // detailed committed event into the same live-change stream so Dashboard cards update
        // immediately from authoritative repositories instead of waiting for SnapshotReady.
        var liveArea = module.Equals("Banking", StringComparison.OrdinalIgnoreCase) ? AccountingLiveArea.Banking
            : module.Equals("Purchase", StringComparison.OrdinalIgnoreCase) ? AccountingLiveArea.Purchase
            : module.Equals("Sales", StringComparison.OrdinalIgnoreCase) ? AccountingLiveArea.Sales
            : module.Equals("Journal", StringComparison.OrdinalIgnoreCase) ? AccountingLiveArea.Journal
            : module.Equals("GST", StringComparison.OrdinalIgnoreCase) ? AccountingLiveArea.Gst
            : module.Equals("Cash", StringComparison.OrdinalIgnoreCase) ? AccountingLiveArea.Cash
            : module.Equals("Masters", StringComparison.OrdinalIgnoreCase) ? AccountingLiveArea.Masters
            : module.Equals("Stock", StringComparison.OrdinalIgnoreCase) ? AccountingLiveArea.StockMasters
            : module.Equals("26AS", StringComparison.OrdinalIgnoreCase) ? AccountingLiveArea.TaxCredit
            : module.Equals("Actions", StringComparison.OrdinalIgnoreCase) ? AccountingLiveArea.Actions
            : (AccountingLiveArea?)null;
        if (liveArea is not null)
        {
            _liveChangeHub.Publish(change.ClientId, change.FinancialYear, liveArea.Value, $"{change.ImportMethod} committed {module}");

            // Fix127: every successful intake method uses the same post-import cache path.
            // The live-change handler invalidates the affected dependency streams; this
            // promotion makes the directly committed module authoritative immediately and
            // writes its persisted prepared cache without waiting behind startup/background work.
            var committedModule = module.Equals("Banking", StringComparison.OrdinalIgnoreCase) ? ClientWorkspaceModule.Banking
                : module.Equals("Purchase", StringComparison.OrdinalIgnoreCase) ? ClientWorkspaceModule.Purchase
                : module.Equals("Sales", StringComparison.OrdinalIgnoreCase) ? ClientWorkspaceModule.Sales
                : module.Equals("Journal", StringComparison.OrdinalIgnoreCase) ? ClientWorkspaceModule.Journal
                : module.Equals("GST", StringComparison.OrdinalIgnoreCase) ? ClientWorkspaceModule.Gst
                : module.Equals("Cash", StringComparison.OrdinalIgnoreCase) ? ClientWorkspaceModule.Cash
                : module.Equals("Masters", StringComparison.OrdinalIgnoreCase) ? ClientWorkspaceModule.Masters
                : module.Equals("Stock", StringComparison.OrdinalIgnoreCase) ? ClientWorkspaceModule.Stock
                : (ClientWorkspaceModule?)null;
            if (committedModule.HasValue)
                _workspaceStateCache.QueuePriorityModuleRefresh(change.ClientId, change.FinancialYear, committedModule.Value);
        }

        // 26AS is a first-class prepared stream. Its page consumes the published cache. 

        // Completion 61: do not perform a second synchronous repository refresh in the
        // visible ViewModel. The live-change event above invalidates and queues only the
        // affected module streams; each module publishes its replacement independently.

        // One coalesced background snapshot updates counts/navigation after the visible
        // page has already populated. Action Required remains lightweight and immediate.
        _workspaceStateCache.QueueModuleRefresh(change.ClientId, change.FinancialYear, ClientWorkspaceModule.Actions);
        PipelineRuntimeDiagnostics.WriteReportIfDue();
    }

    private void OnWorkspaceModuleAuthoritativeReady(ClientWorkspaceModuleUpdate update)
    {
        if (update.Module != ClientWorkspaceModule.Stock || NetworkClientRuntime.IsNetworkClient ||
            !update.IsAuthoritative || !_workspaceStateCache.IsUpdateCurrent(update)) return;
        var scope = $"{update.ClientId}|{update.FinancialYear.Trim().ToUpperInvariant()}";
        if (!_startupStockVerified.TryAdd(scope, 0)) return;
        // A one-time startup verification is owned by the shared Stock authority, not
        // by Stock Master navigation. It is independent of which client/page is open.
        try
        {
            _stockMasterLiveProjectionService.Queue(update.ClientId, update.FinancialYear, string.Empty,
                "Startup imported Unit authority verification");
        }
        catch (Exception exception)
        {
            _startupStockVerified.TryRemove(scope, out _);
            PipelineRuntimeDiagnostics.NavigationFailed("Startup Stock authority", exception);
        }
    }

    private void OnWorkspaceModuleReady(ClientWorkspaceModuleUpdate update)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null) return;
        dispatcher.BeginInvoke(new Action(() =>
        {
            var client = _clientContext.CurrentClient;
            if (client is null || client.Id != update.ClientId ||
                !client.FinancialYear.Equals(update.FinancialYear, StringComparison.OrdinalIgnoreCase)) return;
            if (!_accountingPresentationActive || !_workspaceStateCache.IsUpdateCurrent(update)) return;

            // A background completion must not mutate a hidden WPF DataGrid or replay
            // an older event snapshot over a newer committed cache generation.
            try
            {
                InvalidatePreparedPresentations(update.Module);
                var page = CurrentPage;
                if (page is not null && VisibleModulesForPage(page).Contains(update.Module))
                    QueueAtomicVisiblePageRefresh(page, client);

                // R8 Repair 12: a module-ready event invalidates only presentations that
                // depend on that module, so warm only those pages. Repair 11 queued the full
                // ten-page sweep for every module completion, which repeatedly rebuilt hidden
                // WPF collections and stalled the dispatcher even though navigation ViewModels
                // were already cached.
                QueueHiddenModulePresentationWarm(update.Snapshot, update);
                // Only data-dependent sidebar entries need reconciliation.
                // All other module completions update their own prepared page;
                // rebuilding navigation here clears controls, tabs and scroll
                // positions despite the active Client/FY never changing.
                if (!(HasBranchWorkspaces && !_isPrivateBranchActive) &&
                    (update.Module is ClientWorkspaceModule.Purchase or
                        ClientWorkspaceModule.Sales or ClientWorkspaceModule.Cash or
                        ClientWorkspaceModule.Stock or ClientWorkspaceModule.Journal or
                        ClientWorkspaceModule.Actions))
                    QueueWorkspaceNavigationRefresh();
            }
            catch (Exception exception)
            {
                PipelineRuntimeDiagnostics.NavigationFailed($"Cache/{update.Module}", exception);
                ApplicationState = $"{update.Module} presentation failed; saved data is unchanged. See navigation diagnostics.";
            }
        }), DispatcherPriority.Background);
    }

    private void QueueAllSafeModulePresentations(ClientWorkspaceSnapshot snapshot)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null) return;

        var generation = Interlocked.Increment(ref _safePresentationWarmGeneration);
        var clientId = snapshot.ClientId;
        var financialYear = snapshot.FinancialYear;

        // R8 Repair 11: coalesce bursts of module-ready events, then warm
        // one complete page presentation per idle slice. This reconnects the dormant fast-presentation
        // path without bringing back the old all-at-once dispatcher stall.
        _ = Task.Run(async () =>
        {
            await Task.Delay(60).ConfigureAwait(false);
            if (generation != Volatile.Read(ref _safePresentationWarmGeneration)) return;
            QueueSafePresentationWarmSlice(clientId, financialYear, generation, 0);
        });
    }

    private void QueueSafePresentationWarmSlice(long clientId, string financialYear, int generation, int slice)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null) return;

        _ = dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            var client = _clientContext.CurrentClient;
            if (generation != Volatile.Read(ref _safePresentationWarmGeneration) ||
                client is null || client.Id != clientId ||
                !client.FinancialYear.Equals(financialYear, StringComparison.OrdinalIgnoreCase) ||
                !_accountingPresentationActive)
                return;

            try
            {
                switch (slice)
                {
                    case 0:
                        WarmHiddenMasterPresentation(client);
                        break;
                    case 1:
                        WarmHiddenPurchasePresentation(client);
                        break;
                    case 2:
                        WarmHiddenSalesPresentation(client);
                        break;
                    case 3:
                        WarmHiddenJournalPresentation(client);
                        break;
                    case 4:
                        WarmHiddenGstPresentation(client);
                        break;
                    case 5:
                        WarmHiddenStockPresentation(client);
                        break;
                    case 6:
                        WarmHiddenTaxCreditPresentation(client);
                        break;
                    case 7:
                        WarmHiddenStatementPresentations(client);
                        break;
                    case 8:
                        WarmHiddenActionPresentation(client);
                        break;
                    case 9:
                        WarmHiddenLedgerMappingPresentation(client);
                        break;
                }
            }
            catch (Exception exception)
            {
                PipelineRuntimeDiagnostics.NavigationFailed($"Idle presentation warm/{slice}", exception);
            }

            if (slice < 9 && generation == Volatile.Read(ref _safePresentationWarmGeneration))
                QueueSafePresentationWarmSlice(clientId, financialYear, generation, slice + 1);
        }));
    }

    private bool TryGetReadyPresentation(
        ClientProfile client,
        IReadOnlyList<ClientWorkspaceModule> modules,
        out ClientWorkspaceSnapshot snapshot)
    {
        if (modules.Any(module => !_workspaceStateCache.IsModuleReady(client.Id, client.FinancialYear, module)))
        {
            snapshot = default!;
            return false;
        }

        return _workspaceStateCache.TryGetModulesForPresentation(
            client.Id, client.FinancialYear, modules, out snapshot);
    }

    private void WarmHiddenMasterPresentation(ClientProfile client)
    {
        if (ReferenceEquals(CurrentPage, _masterViewModel) || IsPagePresentationPrepared(_masterViewModel, client)) return;
        ClientWorkspaceModule[] modules = [ClientWorkspaceModule.Masters];
        if (TryGetReadyPresentation(client, modules, out var snapshot))
        {
            _masterViewModel.WarmFromPreparedSnapshot(snapshot);
            MarkPagePresentationPrepared(_masterViewModel, snapshot);
        }
    }

    private void WarmHiddenPurchasePresentation(ClientProfile client)
    {
        if (ReferenceEquals(CurrentPage, _purchaseViewModel) || IsPagePresentationPrepared(_purchaseViewModel, client)) return;
        ClientWorkspaceModule[] modules = [ClientWorkspaceModule.Purchase, ClientWorkspaceModule.Masters];
        if (!TryGetReadyPresentation(client, modules, out var snapshot)) return;
        _purchaseViewModel.WarmFromPreparedSnapshot(snapshot);
        _purchaseViewModel.WarmMasterDependenciesFromPreparedSnapshot(snapshot);
        MarkPagePresentationPrepared(_purchaseViewModel, snapshot);
    }

    private void WarmHiddenSalesPresentation(ClientProfile client)
    {
        if (ReferenceEquals(CurrentPage, _salesViewModel) || IsPagePresentationPrepared(_salesViewModel, client)) return;
        ClientWorkspaceModule[] modules = [ClientWorkspaceModule.Sales];
        if (TryGetReadyPresentation(client, modules, out var snapshot))
        {
            _salesViewModel.WarmFromPreparedSnapshot(snapshot);
            MarkPagePresentationPrepared(_salesViewModel, snapshot);
        }
    }

    private void WarmHiddenJournalPresentation(ClientProfile client)
    {
        if (ReferenceEquals(CurrentPage, _journalViewModel) || IsPagePresentationPrepared(_journalViewModel, client)) return;
        ClientWorkspaceModule[] modules =
            [ClientWorkspaceModule.Journal, ClientWorkspaceModule.Gst, ClientWorkspaceModule.Masters];
        if (!TryGetReadyPresentation(client, modules, out var snapshot)) return;
        _journalViewModel.WarmFromPreparedSnapshot(snapshot);
        _journalViewModel.WarmGstDependenciesFromPreparedSnapshot(snapshot);
        _journalViewModel.WarmMasterDependenciesFromPreparedSnapshot(snapshot);
        MarkPagePresentationPrepared(_journalViewModel, snapshot);
    }

    private void WarmHiddenGstPresentation(ClientProfile client)
    {
        if (ReferenceEquals(CurrentPage, _gstViewModel) || IsPagePresentationPrepared(_gstViewModel, client)) return;
        ClientWorkspaceModule[] modules = [ClientWorkspaceModule.Gst];
        if (TryGetReadyPresentation(client, modules, out var snapshot))
        {
            _gstViewModel.WarmFromPreparedSnapshot(snapshot);
            MarkPagePresentationPrepared(_gstViewModel, snapshot);
        }
    }

    private void WarmHiddenStockPresentation(ClientProfile client)
    {
        if (ReferenceEquals(CurrentPage, _stockMasterViewModel) || IsPagePresentationPrepared(_stockMasterViewModel, client)) return;
        ClientWorkspaceModule[] modules = [ClientWorkspaceModule.Stock];
        if (TryGetReadyPresentation(client, modules, out var snapshot))
        {
            _stockMasterViewModel.WarmFromPreparedSnapshot(snapshot);
            MarkPagePresentationPrepared(_stockMasterViewModel, snapshot);
        }
    }

    private void WarmHiddenTaxCreditPresentation(ClientProfile client)
    {
        if (ReferenceEquals(CurrentPage, _taxCreditViewModel) || IsPagePresentationPrepared(_taxCreditViewModel, client)) return;
        ClientWorkspaceModule[] modules = [ClientWorkspaceModule.TaxCredit, ClientWorkspaceModule.Masters];
        if (TryGetReadyPresentation(client, modules, out var snapshot))
        {
            _taxCreditViewModel.WarmFromPreparedSnapshot(snapshot);
            MarkPagePresentationPrepared(_taxCreditViewModel, snapshot);
        }
    }

    private void WarmHiddenStatementPresentations(ClientProfile client)
    {
        if (CurrentPage is AccountingStatementViewModel ||
            (IsPagePresentationPrepared(_balanceSheetViewModel, client) &&
             IsPagePresentationPrepared(_profitAndLossViewModel, client))) return;
        ClientWorkspaceModule[] modules = [ClientWorkspaceModule.Statements];
        if (!TryGetReadyPresentation(client, modules, out var snapshot)) return;
        _balanceSheetViewModel.WarmFromPreparedSnapshot(snapshot);
        _profitAndLossViewModel.WarmFromPreparedSnapshot(snapshot);
        MarkPagePresentationPrepared(_balanceSheetViewModel, snapshot);
        MarkPagePresentationPrepared(_profitAndLossViewModel, snapshot);
    }

    private void WarmHiddenActionPresentation(ClientProfile client)
    {
        if (ReferenceEquals(CurrentPage, _actionCenterViewModel) || IsPagePresentationPrepared(_actionCenterViewModel, client)) return;
        ClientWorkspaceModule[] modules = [ClientWorkspaceModule.Actions];
        if (TryGetReadyPresentation(client, modules, out var snapshot))
        {
            _actionCenterViewModel.WarmFromPreparedSnapshot(snapshot);
            MarkPagePresentationPrepared(_actionCenterViewModel, snapshot);
        }
    }

    private void WarmHiddenLedgerMappingPresentation(ClientProfile client)
    {
        // Banking and Cash retain their existing visible-page lifecycle because their
        // full presentation can queue reconciliation/repair work. Only the persisted
        // Ledger Mapping projection is safe to prebuild while hidden.
        if (CurrentPage is BankingViewModel or CashEntryViewModel) return;
        ClientWorkspaceModule[] modules = [ClientWorkspaceModule.LedgerMapping];
        if (TryGetReadyPresentation(client, modules, out var snapshot))
            _bankingViewModel.WarmFromPreparedSnapshot(snapshot, ClientWorkspaceModule.LedgerMapping);
    }

    private static string PresentationScope(ClientWorkspaceSnapshot snapshot) =>
        $"{snapshot.ClientId}|{snapshot.FinancialYear.Trim().ToUpperInvariant()}";

    private void MarkPagePresentationPrepared(PageViewModel page, ClientWorkspaceSnapshot snapshot) =>
        _preparedPagePresentations[page] = PresentationScope(snapshot);

    private bool IsPagePresentationPrepared(PageViewModel page, ClientProfile client)
    {
        var modules = VisibleModulesForPage(page);
        if (modules.Count == 0 ||
            modules.Any(module => !_workspaceStateCache.IsModuleReady(client.Id, client.FinancialYear, module)))
            return false;
        return _preparedPagePresentations.TryGetValue(page, out var scope) &&
               scope.Equals($"{client.Id}|{client.FinancialYear.Trim().ToUpperInvariant()}", StringComparison.Ordinal);
    }

    private void InvalidatePreparedPresentations(ClientWorkspaceModule module)
    {
        foreach (var page in _preparedPagePresentations.Keys
                     .Where(page => VisibleModulesForPage(page).Contains(module))
                     .ToArray())
            _preparedPagePresentations.Remove(page);
    }

    private void QueueHiddenModulePresentationWarm(ClientWorkspaceSnapshot snapshot, ClientWorkspaceModuleUpdate update)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null) return;
        var key = $"{snapshot.ClientId}|{snapshot.FinancialYear.Trim().ToUpperInvariant()}|{update.Module}";
        lock (_presentationWarmGenerations)
        {
            if (_presentationWarmGenerations.TryGetValue(key, out var prior) && prior >= update.Generation) return;
            _presentationWarmGenerations[key] = update.Generation;
        }

        _ = dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            var client = _clientContext.CurrentClient;
            if (client is null || client.Id != snapshot.ClientId ||
                !client.FinancialYear.Equals(snapshot.FinancialYear, StringComparison.OrdinalIgnoreCase) ||
                !_accountingPresentationActive || !_workspaceStateCache.IsUpdateCurrent(update)) return;
            try
            {
                // R8 Repair 12: warm only page presentations whose dependency set contains
                // the completed module. Each helper first proves all of its dependencies are
                // ready and skips an already-current presentation. This prevents one module
                // completion from replaying the entire hidden WPF presentation sweep.
                switch (update.Module)
                {
                    case ClientWorkspaceModule.LedgerMapping:
                        WarmHiddenLedgerMappingPresentation(client);
                        break;
                    case ClientWorkspaceModule.Purchase:
                        WarmHiddenPurchasePresentation(client);
                        break;
                    case ClientWorkspaceModule.Sales:
                        WarmHiddenSalesPresentation(client);
                        break;
                    case ClientWorkspaceModule.Journal:
                        WarmHiddenJournalPresentation(client);
                        break;
                    case ClientWorkspaceModule.Gst:
                        WarmHiddenGstPresentation(client);
                        WarmHiddenJournalPresentation(client);
                        break;
                    case ClientWorkspaceModule.Masters:
                        WarmHiddenMasterPresentation(client);
                        WarmHiddenPurchasePresentation(client);
                        WarmHiddenJournalPresentation(client);
                        WarmHiddenTaxCreditPresentation(client);
                        break;
                    case ClientWorkspaceModule.Stock:
                        WarmHiddenStockPresentation(client);
                        break;
                    case ClientWorkspaceModule.TaxCredit:
                        WarmHiddenTaxCreditPresentation(client);
                        break;
                    case ClientWorkspaceModule.Statements:
                        WarmHiddenStatementPresentations(client);
                        break;
                    case ClientWorkspaceModule.Actions:
                        WarmHiddenActionPresentation(client);
                        break;
                }
            }
            catch (Exception exception)
            {
                PipelineRuntimeDiagnostics.NavigationFailed($"Background presentation warm/{update.Module}", exception);
            }
        }));
    }

    private void OnWorkspaceModuleFailed(ClientWorkspaceModuleFailure failure)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null) return;
        dispatcher.BeginInvoke(new Action(() =>
        {
            var client = _clientContext.CurrentClient;
            if (client is null || client.Id != failure.ClientId ||
                !client.FinancialYear.Equals(failure.FinancialYear, StringComparison.OrdinalIgnoreCase)) return;

            ApplicationState = $"{failure.Module} prepared-cache read failed (attempt {failure.Attempt}): {failure.Error}";
            if (_accountingPresentationActive && failure.Module == ClientWorkspaceModule.Sales && CurrentPage is SalesImportViewModel)
                _salesViewModel.NotifyPreparedCacheFailure(failure.Error, failure.Attempt);
        }), DispatcherPriority.Background);
    }

    private void QueueWarmCurrentWorkspaceAfterPaint(ClientWorkspaceSnapshot snapshot)
    {
        if (!_accountingPresentationActive) return;
        // R8 Repair 11: the visible page still paints first from the latest prepared
        // snapshot. Safe hidden presentations are queued separately at ApplicationIdle,
        // one complete page dependency-set at a time, so navigation does not become
        // the first place where names/counts/rows are constructed.
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            try
            {
                var page = CurrentPage;
                IReadOnlyList<ClientWorkspaceModule> modules = page is null ? Array.Empty<ClientWorkspaceModule>() : VisibleModulesForPage(page);
                if (page is not null && modules.Count > 0 &&
                    _workspaceStateCache.TryGetModulesForPresentation(snapshot.ClientId, snapshot.FinancialYear, modules, out var latest))
                    WarmVisiblePageFromSnapshot(page, latest);
            }
            catch (Exception exception) { PipelineRuntimeDiagnostics.NavigationFailed("Workspace snapshot presentation", exception); }
            return;
        }
        _ = dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            var current = _clientContext.CurrentClient;
            if (current is null || current.Id != snapshot.ClientId ||
                !current.FinancialYear.Equals(snapshot.FinancialYear, StringComparison.OrdinalIgnoreCase)) return;
            if (!_accountingPresentationActive) return;
            try
            {
                var page = CurrentPage;
                IReadOnlyList<ClientWorkspaceModule> modules = page is null ? Array.Empty<ClientWorkspaceModule>() : VisibleModulesForPage(page);
                if (page is not null && modules.Count > 0 &&
                    _workspaceStateCache.TryGetModulesForPresentation(current.Id, current.FinancialYear, modules, out var latest))
                    WarmVisiblePageFromSnapshot(page, latest);
            }
            catch (Exception exception) { PipelineRuntimeDiagnostics.NavigationFailed("Workspace snapshot presentation", exception); }
        }));
    }

    private void WarmCurrentWorkspaceFromSnapshot(ClientWorkspaceSnapshot snapshot)
    {
        if (CurrentPage is not null) WarmVisiblePageFromSnapshot(CurrentPage, snapshot);
    }

    private void WarmVisibleWorkspaceModule(ClientWorkspaceSnapshot snapshot, ClientWorkspaceModule module)
    {
        var page = CurrentPage;
        if (page is null) return;
        switch (page)
        {
            case DashboardViewModel:
                // Dashboard reads published/cache outputs; it does not hydrate hidden modules.
                _dashboardViewModel.RefreshAccountingOverviewAfterExternalChange();
                return;
            case BankingViewModel when module is ClientWorkspaceModule.Banking or ClientWorkspaceModule.LedgerMapping or ClientWorkspaceModule.Masters:
            case CashEntryViewModel when module is ClientWorkspaceModule.Cash or ClientWorkspaceModule.Masters:
                _bankingViewModel.WarmFromPreparedSnapshot(snapshot, module);
                return;
            case PurchaseImportViewModel when module == ClientWorkspaceModule.Purchase:
                _purchaseViewModel.WarmFromPreparedSnapshot(snapshot);
                return;
            case PurchaseImportViewModel when module == ClientWorkspaceModule.Masters:
                _purchaseViewModel.WarmMasterDependenciesFromPreparedSnapshot(snapshot);
                return;
            case SalesImportViewModel when module == ClientWorkspaceModule.Sales:
                _salesViewModel.WarmFromPreparedSnapshot(snapshot);
                return;
            case JournalViewModel when module == ClientWorkspaceModule.Journal:
                _journalViewModel.WarmFromPreparedSnapshot(snapshot);
                return;
            case JournalViewModel when module == ClientWorkspaceModule.Gst:
                _journalViewModel.WarmGstDependenciesFromPreparedSnapshot(snapshot);
                return;
            case JournalViewModel when module == ClientWorkspaceModule.Masters:
                _journalViewModel.WarmMasterDependenciesFromPreparedSnapshot(snapshot);
                return;
            case GstReconciliationViewModel when module == ClientWorkspaceModule.Gst:
                _gstViewModel.WarmFromPreparedSnapshot(snapshot);
                return;
            case MasterCentreViewModel when module == ClientWorkspaceModule.Masters:
                _masterViewModel.WarmFromPreparedSnapshot(snapshot);
                return;
            case StockMasterViewModel when module == ClientWorkspaceModule.Stock:
                _stockMasterViewModel.WarmFromPreparedSnapshot(snapshot);
                return;
            case TaxCreditReconciliationViewModel when module == ClientWorkspaceModule.TaxCredit:
                _taxCreditViewModel.WarmFromPreparedSnapshot(snapshot);
                return;
            case AccountingStatementViewModel when module == ClientWorkspaceModule.Statements:
                if (ReferenceEquals(page, _balanceSheetViewModel)) _balanceSheetViewModel.WarmFromPreparedSnapshot(snapshot);
                else if (ReferenceEquals(page, _profitAndLossViewModel)) _profitAndLossViewModel.WarmFromPreparedSnapshot(snapshot);
                return;
            case ActionCenterViewModel when module == ClientWorkspaceModule.Actions:
                _actionCenterViewModel.WarmFromPreparedSnapshot(snapshot);
                return;
        }
    }

    private void WarmVisiblePageFromSnapshot(PageViewModel page, ClientWorkspaceSnapshot snapshot)
    {
        // R8 Repair 8 presentation transaction: a visible page is hydrated from one
        // projected Client/FY snapshot. Do not paint Purchase first and Masters later,
        // or Journal first and GST/Masters later. All visible streams are applied in the
        // same dispatcher turn so tab headers, names, counts and rows move together.
        foreach (var module in VisibleModulesForPage(page))
            WarmVisibleWorkspaceModule(snapshot, module);
        MarkPagePresentationPrepared(page, snapshot);
    }

    private void QueueAtomicVisiblePageRefresh(PageViewModel page, ClientProfile client)
    {
        var modules = VisibleModulesForPage(page);
        if (modules.Count == 0) return;

        // Do not replace a complete on-screen snapshot with a partially refreshed one.
        // Invalidation clears module readiness, so the last committed presentation remains
        // visible until every stream required by this page is ready again.
        if (modules.Any(module => !_workspaceStateCache.IsModuleReady(client.Id, client.FinancialYear, module)))
            return;

        var generation = Interlocked.Increment(ref _visiblePresentationGeneration);
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            if (_workspaceStateCache.TryGetModulesForPresentation(client.Id, client.FinancialYear, modules, out var immediate))
                WarmVisiblePageFromSnapshot(page, immediate);
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(45).ConfigureAwait(false);
            if (generation != Volatile.Read(ref _visiblePresentationGeneration)) return;
            _ = dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                var current = _clientContext.CurrentClient;
                if (generation != Volatile.Read(ref _visiblePresentationGeneration) ||
                    !ReferenceEquals(CurrentPage, page) ||
                    current is null || current.Id != client.Id ||
                    !current.FinancialYear.Equals(client.FinancialYear, StringComparison.OrdinalIgnoreCase) ||
                    modules.Any(module => !_workspaceStateCache.IsModuleReady(client.Id, client.FinancialYear, module)))
                    return;

                if (_workspaceStateCache.TryGetModulesForPresentation(client.Id, client.FinancialYear, modules, out var latest))
                    WarmVisiblePageFromSnapshot(page, latest);
            }));
        });
    }

    private static IReadOnlyList<ClientWorkspaceModule> VisibleModulesForPage(PageViewModel page) => page switch
    {
        BankingViewModel => [ClientWorkspaceModule.Banking, ClientWorkspaceModule.LedgerMapping, ClientWorkspaceModule.Masters],
        CashEntryViewModel => [ClientWorkspaceModule.Cash, ClientWorkspaceModule.Masters],
        PurchaseImportViewModel => [ClientWorkspaceModule.Purchase, ClientWorkspaceModule.Masters],
        SalesImportViewModel => [ClientWorkspaceModule.Sales],
        JournalViewModel => [ClientWorkspaceModule.Journal, ClientWorkspaceModule.Gst, ClientWorkspaceModule.Masters],
        GstReconciliationViewModel => [ClientWorkspaceModule.Gst],
        MasterCentreViewModel => [ClientWorkspaceModule.Masters],
        StockMasterViewModel => [ClientWorkspaceModule.Stock],
        TaxCreditReconciliationViewModel => [ClientWorkspaceModule.TaxCredit, ClientWorkspaceModule.Masters],
        AccountingStatementViewModel => [ClientWorkspaceModule.Statements],
        ActionCenterViewModel => [ClientWorkspaceModule.Actions],
        _ => Array.Empty<ClientWorkspaceModule>()
    };

    private static bool SnapshotHasModuleData(ClientWorkspaceSnapshot snapshot, ClientWorkspaceModule module) => module switch
    {
        ClientWorkspaceModule.Banking => snapshot.BankAccounts.Count > 0 || snapshot.BankTransactions.Count > 0,
        ClientWorkspaceModule.LedgerMapping => snapshot.BankLedgerMappings.Count > 0,
        ClientWorkspaceModule.Cash => snapshot.CashEntries.Count > 0,
        ClientWorkspaceModule.Purchase => snapshot.Purchases.Count > 0,
        ClientWorkspaceModule.Sales => snapshot.Sales.Count > 0,
        ClientWorkspaceModule.Journal => snapshot.Journals.Count > 0,
        ClientWorkspaceModule.Gst => snapshot.GstReturns.Count > 0 || snapshot.GstLedgerPeriods.Count > 0 || snapshot.GstReconciliation.Count > 0,
        ClientWorkspaceModule.Masters => snapshot.Masters.Count > 0,
        ClientWorkspaceModule.Stock => snapshot.StockItems.Count > 0 || snapshot.StockUnits.Count > 0,
        ClientWorkspaceModule.Statements => snapshot.StatementMasters.Count > 0 || snapshot.LedgerTotals.Count > 0,
        ClientWorkspaceModule.Actions => snapshot.OpenActions.Count > 0,
        ClientWorkspaceModule.TaxCredit => snapshot.TaxCreditRows.Count > 0,
        _ => false
    };

    private void WarmCurrentWorkspaceModule(ClientWorkspaceSnapshot snapshot, ClientWorkspaceModule module)
    {
        switch (module)
        {
            case ClientWorkspaceModule.Banking:
            case ClientWorkspaceModule.LedgerMapping:
            case ClientWorkspaceModule.Cash:
                _bankingViewModel.WarmFromPreparedSnapshot(snapshot, module);
                break;
            case ClientWorkspaceModule.Purchase:
                _purchaseViewModel.WarmFromPreparedSnapshot(snapshot);
                break;
            case ClientWorkspaceModule.Sales:
                _salesViewModel.WarmFromPreparedSnapshot(snapshot);
                break;
            case ClientWorkspaceModule.Journal:
                _journalViewModel.WarmFromPreparedSnapshot(snapshot);
                break;
            case ClientWorkspaceModule.Gst:
                _gstViewModel.WarmFromPreparedSnapshot(snapshot);
                _journalViewModel.WarmGstDependenciesFromPreparedSnapshot(snapshot);
                break;
            case ClientWorkspaceModule.Masters:
                _masterViewModel.WarmFromPreparedSnapshot(snapshot);
                _bankingViewModel.WarmFromPreparedSnapshot(snapshot, module);
                _journalViewModel.WarmMasterDependenciesFromPreparedSnapshot(snapshot);
                _purchaseViewModel.WarmMasterDependenciesFromPreparedSnapshot(snapshot);
                break;
            case ClientWorkspaceModule.Stock:
                _stockMasterViewModel.WarmFromPreparedSnapshot(snapshot);
                break;
            case ClientWorkspaceModule.Statements:
                _balanceSheetViewModel.WarmFromPreparedSnapshot(snapshot);
                _profitAndLossViewModel.WarmFromPreparedSnapshot(snapshot);
                break;
            case ClientWorkspaceModule.Actions:
                _actionCenterViewModel.WarmFromPreparedSnapshot(snapshot);
                break;
        }
    }

    private void QueueWorkspaceNavigationRefresh()
    {
        if (!_accountingPresentationActive) return;
        var version = Interlocked.Increment(ref _workspaceNavigationRefreshVersion);
        _ = Task.Run(async () =>
        {
            await Task.Delay(140).ConfigureAwait(false);
            if (version != Volatile.Read(ref _workspaceNavigationRefreshVersion)) return;
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is null || !_accountingPresentationActive) return;
            await dispatcher.InvokeAsync(() =>
            {
                if (!_accountingPresentationActive) return;
                try { RebuildWorkspaceNavigation(SelectedNavigationItem?.Title); }
                catch (Exception exception)
                {
                    PipelineRuntimeDiagnostics.NavigationFailed("Sidebar refresh", exception);
                    ApplicationState = "Navigation refresh failed; saved data is unchanged. See navigation diagnostics.";
                }
            }, DispatcherPriority.Background);
        });
    }

    private void OnAccountingLiveCacheChanged(object? sender, AccountingLiveChange change)
    {
        // Consolidated readback follows actual committed branch/parent module
        // changes, never the 5-second Tally link/status notification.
        var openClient = _clientContext.CurrentClient;
        // Six accounting transaction & statutory areas appear in this
        // consolidated totals view. Master/Stock/Settings/Tally authority
        // notifications must never cause a page readback or visible redraw.
        if ((change.Area is AccountingLiveArea.Banking or AccountingLiveArea.Cash or
             AccountingLiveArea.Purchase or AccountingLiveArea.Sales or
             AccountingLiveArea.Journal or AccountingLiveArea.Gst) &&
            CurrentPage is ConsolidatedBranchDashboardViewModel consolidated &&
            openClient is not null && openClient.Id == consolidated.ParentClientId &&
            openClient.FinancialYear.Equals(change.FinancialYear, StringComparison.OrdinalIgnoreCase))
        {
            var isParentSource = change.ClientId == openClient.Id;
            var isVerifiedBranchSource = !isParentSource &&
                _privateBranchAccounts.FindByChild(change.ClientId)?.ParentClientId == openClient.Id;
            if (isParentSource || isVerifiedBranchSource)
            {
                var dispatcher = System.Windows.Application.Current?.Dispatcher;
                if (dispatcher is not null)
                    _ = dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (ReferenceEquals(CurrentPage, consolidated) &&
                            _clientContext.CurrentClient?.Id == openClient.Id)
                            consolidated.RefreshAfterCommittedAccountingChange();
                    }), DispatcherPriority.Background);
            }
        }

        if ((change.Area is AccountingLiveArea.Banking or AccountingLiveArea.Cash or
             AccountingLiveArea.Journal or AccountingLiveArea.Masters) &&
            CurrentPage is BranchDivisionsViewModel branchDivisions &&
            openClient is not null &&
            openClient.FinancialYear.Equals(change.FinancialYear, StringComparison.OrdinalIgnoreCase))
        {
            var openFamily = _branchDivisionEngine.GetBranchFamily(openClient.Id);
            if (openFamily is not null &&
                (change.ClientId == openFamily.ParentClientId ||
                 openFamily.Branches.Any(b => b.ClientId == change.ClientId)))
            {
                var dispatcher = System.Windows.Application.Current?.Dispatcher;
                if (dispatcher is not null)
                    _ = dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (ReferenceEquals(CurrentPage, branchDivisions) &&
                            _clientContext.CurrentClient?.Id == openClient.Id &&
                            !branchDivisions.IsCounterpartModalOpen &&
                            !branchDivisions.IsBusy)
                            branchDivisions.PrepareForDisplay();
                    }), DispatcherPriority.Background);
            }
        }

        if (change.Area == AccountingLiveArea.Masters &&
            openClient is not null && openClient.Id == change.ClientId &&
            openClient.FinancialYear.Equals(change.FinancialYear, StringComparison.OrdinalIgnoreCase) &&
            ShouldFlushPartyMetadataForMasterChange(change.Reason))
        {
            _ = FlushPendingPartyMetadataUpdatesForChangeAsync(openClient);
        }

        // Fix118: Stock Master edits are live accounting authority. Re-normalize already
        // imported Purchase/Sales inventory rows from their original values; never require
        // the user to reimport a workbook just to apply an Item/Unit/Profile correction.
        if (change.Area == AccountingLiveArea.StockMasters &&
            !change.Reason.StartsWith("Live Stock Master projection completed", StringComparison.OrdinalIgnoreCase))
        {
            var client = _clientContext.CurrentClient;
            var company = client is not null && client.Id == change.ClientId
                ? (string.IsNullOrWhiteSpace(client.LegalName) ? client.ClientName : client.LegalName)
                : string.Empty;
            _stockMasterLiveProjectionService.Queue(change.ClientId, change.FinancialYear, company, change.Reason);
        }

        // The Audit window is a projection over the same committed accounting authority.
        // Notify it immediately; the Audit ViewModel coalesces/dispatches refresh work.
        SharedAuthorityChanged?.Invoke(this, EventArgs.Empty);

        // ClientWorkspaceStateCache subscribes directly to the committed-change hub.
        // This ViewModel only handles presentation and Stock reprojection; it must not
        // duplicate invalidation or make background authority depend on the open page.

    }

    private static bool ShouldFlushPartyMetadataForMasterChange(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return true;
        return !reason.StartsWith("Live Tally party metadata flush", StringComparison.OrdinalIgnoreCase) &&
               !reason.StartsWith("Tally connected", StringComparison.OrdinalIgnoreCase) &&
               !reason.StartsWith("Manual refresh", StringComparison.OrdinalIgnoreCase) &&
               !reason.StartsWith("Startup Tally", StringComparison.OrdinalIgnoreCase) &&
               !reason.StartsWith("Initial authority", StringComparison.OrdinalIgnoreCase) &&
               !reason.StartsWith("Post-write Tally", StringComparison.OrdinalIgnoreCase) &&
               !reason.Contains("Tally authority", StringComparison.OrdinalIgnoreCase) &&
               !reason.Contains("Tally ALTERID", StringComparison.OrdinalIgnoreCase) &&
               !reason.Contains("master change(s)", StringComparison.OrdinalIgnoreCase);
    }

    private async Task FlushPendingPartyMetadataUpdatesForChangeAsync(ClientProfile client)
    {
        try
        {
            var flushed = await _tallyCoordinator.FlushPendingPartyMetadataUpdatesIfConnectedAsync(client);
            if (flushed > 0)
                _liveChangeHub.Publish(client.Id, client.FinancialYear, AccountingLiveArea.Masters,
                    $"Live Tally party metadata flush completed ({flushed})");
        }
        catch
        {
            // Pending updates remain queued and will retry on next Tally sync pulse.
        }
    }

    private async Task OpenPartyLedgerMappingShortcutAsync(string? defaultModule)
    {
        var client = _clientContext.CurrentClient;
        if (client is null) return;

        var normalizedModule = string.Equals(defaultModule, GstAccountLedgerModules.Sales, StringComparison.OrdinalIgnoreCase)
            ? GstAccountLedgerModules.Sales
            : GstAccountLedgerModules.Purchase;
        var fy = client.FinancialYear;
        var company = !string.IsNullOrWhiteSpace(client.LegalName)
            ? client.LegalName
            : (!string.IsNullOrWhiteSpace(client.TradeName) ? client.TradeName : client.ClientName);

        var masters = _masterRepository.Get(client.Id, fy, includeArchived: false).ToArray();
        var gstRepo = new SqliteGstAccountLedgerMappingRepository();
        gstRepo.Initialize();
        var savedProfile = gstRepo.GetProfile(client.Id, fy, normalizedModule);
        var purchaseRows = normalizedModule == GstAccountLedgerModules.Purchase
            ? _purchaseRecordRepository.GetRecords(client.Id, fy).ToArray()
            : null;
        var salesRows = normalizedModule == GstAccountLedgerModules.Sales
            ? _salesRecordRepository.GetRecords(client.Id, fy).ToArray()
            : null;
        var linkedTallyCompany = _tallyRepository.GetLinkForClient(client.Id)?.CompanyName;
        var partyRepo = SqlitePartyLedgerMappingRepository.FromConnectionString(_masterRepository.ConnectionString);
        var partyBuild = PartyLedgerConsolidationService.BuildPartyMappingRows(
            client.Id,
            fy,
            normalizedModule,
            masters,
            purchaseRows: purchaseRows,
            salesRows: salesRows,
            linkedTallyCompany: linkedTallyCompany,
            partyMappingRepository: partyRepo);

        var window = new GstAccountLedgerMappingWindow(
            normalizedModule,
            company,
            fy,
            masters,
            savedProfile,
            purchaseRows: purchaseRows,
            salesRows: salesRows,
            linkedTallyCompany: linkedTallyCompany,
            partyRows: partyBuild.Rows,
            startOnPartyTab: true)
        {
            Owner = System.Windows.Application.Current?.MainWindow
        };

        if (window.ShowDialog() != true) return;

        try
        {
            if (window.SaveRulesForFutureImports)
            {
                var resultProfile = window.ResultProfile;
                if (resultProfile.HasRules ||
                    resultProfile.Settings.SplitLocalInterstate ||
                    resultProfile.Settings.UseCommonBusinessLedger ||
                    resultProfile.Settings.UseCommonTaxLedgers)
                    gstRepo.SaveProfile(client.Id, fy, resultProfile);
                else
                    gstRepo.ClearProfile(client.Id, fy, normalizedModule);
            }

            if (window.HasPartyMappingChanges)
            {
                await PartyLedgerConsolidationService.ApplyAsync(
                    client,
                    normalizedModule,
                    window.PartyDecisions,
                    window.PartyConsolidationOptions,
                    _masterRepository,
                    purchaseRepository: normalizedModule == GstAccountLedgerModules.Purchase ? _purchaseRecordRepository : null,
                    salesRepository: normalizedModule == GstAccountLedgerModules.Sales ? _salesRecordRepository : null,
                    tallyCoordinator: _tallyCoordinator,
                    partyMappingRepository: partyRepo);
                _ledgerTotalService.Invalidate(client.Id, fy);
                await _refreshCoordinator.RefreshAsync(client);
                _liveChangeHub.Publish(client.Id, fy, AccountingLiveArea.Masters, $"{normalizedModule} party ledger mapping updated");
                _liveChangeHub.Publish(
                    client.Id,
                    fy,
                    normalizedModule == GstAccountLedgerModules.Purchase ? AccountingLiveArea.Purchase : AccountingLiveArea.Sales,
                    $"{normalizedModule} party ledger mapping applied");
                ApplicationState = $"Applied {normalizedModule} Party Ledger Mapping for {company}.";
            }
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(ex.Message, "Party Ledger Mapping", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }
    }


    public void NotifyAutomationConfigurationChanged()
    {
        ApplicationState = "Automation Folder link updated.";
        _clientsViewModel.RefreshFromExternalChange();
        if (HasActiveWorkspace)
            RebuildWorkspaceNavigation(SelectedNavigationItem?.Title);
    }

    private void OnAutomationClientRegistryChanged(object? sender, EventArgs e)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null) return;
        if (dispatcher.CheckAccess())
        {
            _clientsViewModel.RefreshFromExternalChange();
            RefreshTopWorkspaceSelectors();
            return;
        }

        _ = dispatcher.BeginInvoke(new Action(() =>
        {
            _clientsViewModel.RefreshFromExternalChange();
            RefreshTopWorkspaceSelectors();
        }));
    }

    private void ReleasePageForNavigation(PageViewModel? page)
    {
        var client = _clientContext.CurrentClient;
        if (page is not null && client is not null)
            _workspaceStateCache.CheckpointPresentationClose(client.Id, client.FinancialYear, VisibleModulesForPage(page));

        switch (page)
        {
            case FinanceControlCenterViewModel finance:
                finance.CheckpointPresentationClose();
                finance.SetPresentationActive(false);
                break;
            case PurchaseImportViewModel purchase:
                purchase.ReleaseForNavigation();
                break;
            case JournalViewModel journal:
                journal.ReleaseForNavigation();
                break;
            case GstReconciliationViewModel gst:
                gst.ReleaseForNavigation();
                break;
            case LedgerVerificationViewModel lv:
                lv.ReleaseForNavigation();
                break;
        }
    }

    private void SchedulePageTransition(PageViewModel? previousPage, PageViewModel? page)
    {
        if (page is null) return;
        var generation = Interlocked.Increment(ref _navigationPrepareGeneration);
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            ReleasePageForNavigation(previousPage);
            PreparePageForDisplay(page);
            return;
        }

        // R8 Repair 12: when the page-level presentation is already current, there is
        // nothing left to coalesce. Reuse it immediately instead of imposing the 90 ms
        // settle delay on every normal module click.
        var currentClient = _clientContext.CurrentClient;
        if (currentClient is not null && IsPagePresentationPrepared(page, currentClient))
        {
            ReleasePageForNavigation(previousPage);
            PreparePageForDisplay(page);
            return;
        }

        // Give the requested module's missing cache streams priority as soon
        // as the view changes. This signal does not load SQLite on the WPF
        // thread; the existing cache workers perform preparation independently.
        // Heavy hidden-page presentation warming remains at ApplicationIdle.
        if (currentClient is not null)
            foreach (var module in VisibleModulesForPage(page))
                if (!_workspaceStateCache.IsModuleReady(currentClient.Id, currentClient.FinancialYear, module))
                    _workspaceStateCache.EnsureModulePrepared(
                        currentClient.Id, currentClient.FinancialYear, module);

        // WPF first paints the new page, then ContextIdle prepares its binding.
        // A dispatcher-generation check coalesces rapid navigation without an
        // unconditional 90ms sleep / Task.Run on EVERY module click.
        _ = dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
        {
            if (generation != Volatile.Read(ref _navigationPrepareGeneration) ||
                !ReferenceEquals(CurrentPage, page)) return;
            try
            {
                if (!ReferenceEquals(previousPage, CurrentPage)) ReleasePageForNavigation(previousPage);
                PreparePageForDisplay(page);
            }
            catch (Exception exception)
            {
                PipelineRuntimeDiagnostics.NavigationFailed(page.GetType().Name, exception);
                ApplicationState = $"Could not prepare {page.Title}: {exception.Message}";
            }
        }));
    }

    private void PreparePageForDisplay(PageViewModel? page)
    {
        var client = _clientContext.CurrentClient;
        IReadOnlyList<ClientWorkspaceModule> visibleModules = page is null ? Array.Empty<ClientWorkspaceModule>() : VisibleModulesForPage(page);
        if (page is not null && client is not null && visibleModules.Count > 0 &&
            !IsPagePresentationPrepared(page, client) &&
            visibleModules.All(module => _workspaceStateCache.IsModuleReady(client.Id, client.FinancialYear, module)) &&
            _workspaceStateCache.TryGetModulesForPresentation(client.Id, client.FinancialYear, visibleModules, out var preparedSnapshot))
            WarmVisiblePageFromSnapshot(page, preparedSnapshot);

        if (page is not null && client is not null)
        {
            foreach (var module in VisibleModulesForPage(page))
                if (!_workspaceStateCache.IsModuleReady(client.Id, client.FinancialYear, module))
                    _workspaceStateCache.EnsureModulePrepared(client.Id, client.FinancialYear, module);
        }

        switch (page)
        {
            case DashboardViewModel:
                _dashboardViewModel.RefreshAccountingOverviewAfterExternalChange();
                break;
            case ConsolidatedBranchDashboardViewModel:
                if (client is not null)
                    QueueConsolidatedSourcePreviewWarm(client);
                break;
            case ConsolidatedTallyImportViewModel:
                // This page embeds the SAME prepared Dashboard Tally panel.
                // Starting full branch XML preparation automatically here ran
                // the original synchronous SQLite/source-fingerprint setup on
                // the WPF dispatcher and could make tab navigation Not Responding.
                // Reuse the existing preview; only an explicit Generate/Import
                // command may prepare source XML from this import tab.
                break;
            case PurchaseImportViewModel:
                _purchaseViewModel.PrepareForDisplay();
                break;
            case SalesImportViewModel:
                _salesViewModel.PrepareForDisplay();
                break;
            case BankingViewModel:
                _bankingViewModel.PrepareForDisplay();
                break;
            case CashEntryViewModel:
                _bankingViewModel.PrepareForDisplay();
                break;
            case MasterCentreViewModel:
                _masterViewModel.PrepareForDisplay();
                break;
            case StockMasterViewModel:
                _stockMasterViewModel.PrepareForDisplay();
                break;
            case FixedAssetsViewModel:
                _fixedAssetsViewModel.PrepareForDisplay();
                break;
            case JournalViewModel:
                _journalViewModel.PrepareForDisplay();
                break;
            case AccountingStatementViewModel accountingStatementViewModel:
                accountingStatementViewModel.PrepareForDisplay();
                break;
            case FinancialStatementsViewModel financialStatementsViewModel:
                financialStatementsViewModel.PrepareForDisplay();
                break;
            case GstReconciliationViewModel gstReconciliationViewModel:
                gstReconciliationViewModel.PrepareForDisplay();
                break;
            case TaxCreditReconciliationViewModel taxCreditReconciliationViewModel:
                taxCreditReconciliationViewModel.PrepareForDisplay();
                break;
            case LedgerVerificationViewModel ledgerVerificationViewModel:
                ledgerVerificationViewModel.PrepareForDisplay();
                break;
            case FinanceControlCenterViewModel:
                _financeControlCenterViewModel.PrepareForDisplay();
                break;
            case MobileLinkViewModel mobileLinkViewModel:
                mobileLinkViewModel.PrepareForDisplay();
                break;
            case ActionCenterViewModel:
            {
                // Fix32/Fix38: normal Action Center navigation is cache-first. Reuse the
                // already-resolved current client; do not shadow it or reload merely because
                // the page became visible.
                if (client is null)
                {
                    _actionCenterViewModel.Refresh();
                    break;
                }
                if (_workspaceStateCache.IsModuleReady(client.Id, client.FinancialYear, ClientWorkspaceModule.Actions) &&
                    _workspaceStateCache.TryGetModulesForPresentation(client.Id, client.FinancialYear, new[] { ClientWorkspaceModule.Actions }, out var snapshot))
                    _actionCenterViewModel.WarmFromPreparedSnapshot(snapshot);
                else
                    _workspaceStateCache.EnsureModulePrepared(client.Id, client.FinancialYear, ClientWorkspaceModule.Actions);
                break;
            }
            case NotificationCenterViewModel notificationCenterViewModel:
                notificationCenterViewModel.Refresh();
                break;
            case RemoteAssistViewModel remoteAssistViewModel:
                remoteAssistViewModel.Refresh();
                break;
        }
    }

    private int _shutdownStarted;

    private static void TryShutdown(Action action)
    {
        try { action(); }
        catch (Exception exception) { App.WriteShutdownDiagnostic("Workspace cleanup error: " + exception); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0) return;
        // Stop Tally polling and cancel its HTTP client before draining caches or
        // disposing presentations. A failure in another service must not skip this.
        _tallyCoordinator.Changed -= OnTallyCoordinatorChanged;
        TryShutdown(() => _tallyClientViewModel.Dispose());
        TryShutdown(() => _mobileLinkViewModel.Dispose());
        TryShutdown(() => _ledgerVerificationViewModel.Dispose());
        TryShutdown(() => _branchDivisionsViewModel.Dispose());
        App.WriteShutdownDiagnostic("Stopping Tally connection timers and HTTP requests.");
        TryShutdown(() => _tallyCoordinator.Dispose());
        App.WriteShutdownDiagnostic("Tally coordinator disposal completed.");
        TryShutdown(() => _profileSyncCancellation?.Cancel());
        TryShutdown(() => _profileSyncCancellation?.Dispose());
        TryShutdown(() => _clientsViewModel.StopMobileAccessRefresh());
        _clientsViewModel.WorkspaceOpenRequested -= OnClientWorkspaceOpenRequested;
        _actionCenterViewModel.ActionAvailabilityChanged -= OnActionAvailabilityChanged;
        _automationService.ActionRequiredChanged -= OnActionAvailabilityChanged;
        _automationService.ClientRegistryChanged -= OnAutomationClientRegistryChanged;
        _workspaceStateCache.ModuleReady -= OnWorkspaceModuleReady;
        _workspaceStateCache.ModuleAuthoritativeReady -= OnWorkspaceModuleAuthoritativeReady;
        _workspaceStateCache.ModuleFailed -= OnWorkspaceModuleFailed;
        TryShutdown(() => _stockMasterLiveProjectionService.Dispose());
        _liveChangeHub.Changed -= OnAccountingLiveCacheChanged;
        TryShutdown(() => _dashboardViewModel.Dispose());
        TryShutdown(() => _financeControlCenterViewModel.Dispose());
        TryShutdown(() => _settingsViewModel?.Dispose());
        _teamViewModel.PropertyChanged -= OnTeamViewModelPropertyChanged;
        TryShutdown(() => _teamViewModel.Dispose());
        TryShutdown(() => _workViewModel.Dispose());
        TryShutdown(() => _administrationViewModel?.Dispose());
        TryShutdown(() => _remoteAssistViewModel?.Dispose());
        App.WriteShutdownDiagnostic("Draining prepared workspace cache.");
        TryShutdown(() => _workspaceStateCache.Dispose());
        App.WriteShutdownDiagnostic("Workspace cache disposal completed.");
    }

    private static bool HasProfileDifference(
        ClientProfile before,
        ClientProfile after) =>
        !before.LegalName.Equals(after.LegalName, StringComparison.Ordinal) ||
        !before.TradeName.Equals(after.TradeName, StringComparison.Ordinal) ||
        !before.Pan.Equals(after.Pan, StringComparison.Ordinal) ||
        !before.State.Equals(after.State, StringComparison.Ordinal) ||
        !before.GstProfileSourceType.Equals(after.GstProfileSourceType, StringComparison.Ordinal) ||
        !before.GstProfileSourcePath.Equals(after.GstProfileSourcePath, StringComparison.Ordinal) ||
        !before.LatestGstr3bPeriod.Equals(after.LatestGstr3bPeriod, StringComparison.Ordinal) ||
        !before.LatestGstr3bPeriodEndKey.Equals(after.LatestGstr3bPeriodEndKey, StringComparison.Ordinal) ||
        !before.LatestGstr3bArn.Equals(after.LatestGstr3bArn, StringComparison.Ordinal) ||
        !before.LatestGstr3bArnDate.Equals(after.LatestGstr3bArnDate, StringComparison.Ordinal);
}
