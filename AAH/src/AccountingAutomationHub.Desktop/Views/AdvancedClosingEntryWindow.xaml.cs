using System;
using System.Collections.Generic;
using System.Linq;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using AccountingAutomationHub.Desktop.Models;
using AccountingAutomationHub.Application.Clients;
using AccountingAutomationHub.Desktop.Services;
using AccountingAutomationHub.Domain.Banking;
using AccountingAutomationHub.Domain.Clients;
using AccountingAutomationHub.Domain.Journals;
using AccountingAutomationHub.Infrastructure.Accounting;
using AccountingAutomationHub.Infrastructure.Banking;
using AccountingAutomationHub.Infrastructure.Gst;
using AccountingAutomationHub.Infrastructure.Journals;
using AccountingAutomationHub.Infrastructure.Masters;

namespace AccountingAutomationHub.Desktop.Views;

public partial class AdvancedClosingEntryWindow : Window
{
    private readonly ClientProfile _client;
    private readonly LedgerTotalService _ledgerTotals;
    private readonly SqliteBankingRepository _banking;
    private readonly SqliteJournalRepository _journals;
    private readonly SqliteMasterRepository _masters;
    private readonly IClientPreferenceRepository _clientPreferences;
    private readonly AccountingLiveChangeHub _liveChangeHub;
    private readonly Action _refreshAfterCreate;
    private readonly AdvancedClosingEntryPlanner _planner;
    private IReadOnlyList<string> _allLedgers = [];
    private bool _allMasterLedgersLoaded;
    private readonly List<AdvancedClosingLedgerRow> _rows;
    private readonly HashSet<string>? _initialScopedLedgerNames;
    private readonly ICollectionView _view;
    private readonly Dictionary<string, int?> _manualSplitOverrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _loadedSplitPreferenceKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _loadedOppositeLedgerPreferences = new(StringComparer.OrdinalIgnoreCase);
    private AdvancedClosingExistingSnapshot? _existingGeneratedSnapshot;
    private bool _loading = true;

    public AdvancedClosingEntryWindow(
        ClientProfile client,
        LedgerTotalService ledgerTotals,
        SqliteBankingRepository banking,
        SqliteJournalRepository journals,
        SqliteMasterRepository masters,
        IClientPreferenceRepository clientPreferences,
        AccountingLiveChangeHub liveChangeHub,
        Action refreshAfterCreate,
        IReadOnlyCollection<string>? eligibleLedgerNames = null,
        IReadOnlyCollection<string>? preselectedLedgerNames = null,
        TallyAuthorityLedgerBookBuilder.TallyAuthorityLedgerBook? tallyLedgerBook = null,
        IReadOnlyCollection<string>? allBalanceSheetLedgerNames = null)
    {
        InitializeComponent();
        _client = client;
        _ledgerTotals = ledgerTotals;
        _banking = banking;
        _journals = journals;
        _masters = masters;
        _clientPreferences = clientPreferences;
        _liveChangeHub = liveChangeHub;
        _refreshAfterCreate = refreshAfterCreate;
        _planner = new AdvancedClosingEntryPlanner(ledgerTotals, banking, journals, tallyLedgerBook);
        _loading = true;

        var authorityLabel = _planner.IsUsingTallyAuthority
            ? $"Linked to Tally Balance Sheet ({tallyLedgerBook!.VoucherCount:N0} synced vouchers)"
            : "Linked to AAH Books Balance Sheet";
        ClientCaption.Text = $"{(string.IsNullOrWhiteSpace(client.TradeName) ? client.ClientName : client.TradeName)}  •  FY {client.FinancialYear}  •  {authorityLabel}";
        MethodBox.SelectedIndex = 0;
        var (_, fyTo) = AdvancedClosingEntryPlanner.FinancialYearRange(client.FinancialYear);
        ManualDatePicker.SelectedDate = fyTo;

        // Fix32: do not query the full Master repository just to paint a Cash-mode
        // Closure window. The active ledger list comes from the prepared Balance Sheet cache;
        // the complete Master ledger list is loaded only if Journal mode actually needs it.
        LoadClientSpecificSettings(fyTo);

        var initialScoped = eligibleLedgerNames is null
            ? null
            : eligibleLedgerNames.Where(name => !string.IsNullOrWhiteSpace(name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fullBalanceSheetPool = allBalanceSheetLedgerNames is { Count: > 0 }
            ? allBalanceSheetLedgerNames.Where(name => !string.IsNullOrWhiteSpace(name)).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : initialScoped;
        if (fullBalanceSheetPool is not null && initialScoped is not null)
        {
            foreach (var name in initialScoped) fullBalanceSheetPool.Add(name);
        }

        // Keep initial selection scoped only when user actually highlighted a subset of Balance Sheet ledgers,
        // while keeping the full Balance Sheet pool loaded so "Include Opposite Side / All" works instantly.
        _initialScopedLedgerNames = preselectedLedgerNames is { Count: > 0 } && initialScoped is { Count: > 0 }
            ? initialScoped
            : null;
        ShowAllLedgersBox.Visibility = _initialScopedLedgerNames is not null ? Visibility.Visible : Visibility.Collapsed;
        ShowAllLedgersBox.IsChecked = _initialScopedLedgerNames is null || IsCombinedYearEndMode;

        _rows = _planner.BuildLedgerRows(client.Id, client.FinancialYear)
            .Where(row => fullBalanceSheetPool is null || fullBalanceSheetPool.Contains(row.LedgerName))
            .ToList();
        _allLedgers = _rows.Select(row => row.LedgerName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        DefaultOppositeLedgerBox.ItemsSource = _allLedgers;
        var preselected = preselectedLedgerNames is null
            ? null
            : preselectedLedgerNames.Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var row in _rows)
        {
            // Fix26 R3: apply constructor-time preselection before subscribing to
            // PropertyChanged. In Fix26/R1/R2, IsSelected fired Row_PropertyChanged
            // while _view was still uninitialized; UpdateSelectionCaption then
            // called LINQ Cast on that null view and threw ArgumentNullException
            // (Parameter 'source') only when a ledger was preselected.
            if (preselected?.Contains(row.LedgerName) == true) row.IsSelected = true;
            row.PropertyChanged += Row_PropertyChanged;
        }
        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.Filter = FilterRow;
        LedgerGrid.ItemsSource = _view;

        var groups = new[] { "All Groups" }
            .Concat(_rows.Select(row => row.GroupName).Where(group => group.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(group => group, StringComparer.OrdinalIgnoreCase))
            .ToArray();
        GroupFilterBox.ItemsSource = groups;
        GroupFilterBox.SelectedIndex = 0;
        // Use the same application-wide Search / Advanced Filter authority as the
        // other accounting grids. This restores field suggestions, symbol operators
        // (> < >= <= = !=), comma-AND search, sort commands and Clear Sort & Filter.
        SearchFilterBar.Attach(LedgerGrid);
        SearchFilterBar.RefreshFields();
        SearchFilterBar.SearchApplied += (_, _) => Dispatcher.BeginInvoke(new Action(UpdateSelectionCaption), System.Windows.Threading.DispatcherPriority.Background);
        StatusText.Text = "Cache-first Closure ready. Cash mode is closability-gated (Debtor Dr -> Sales Receipt; Creditor Cr -> Purchase Payment); Journal mode remains source-voucher driven irrespective of closing balance. Space toggles highlighted rows. Maximum Amount is per day; blank means unlimited.";
        _loading = false;
        UpdateMethodUi();
        JournalDefaultPanel.Visibility = IsJournalMode ? Visibility.Visible : Visibility.Collapsed;
        CashModeHint.Visibility = IsJournalMode ? Visibility.Collapsed : Visibility.Visible;
        if (IsJournalMode) EnsureAllLedgersLoaded();
        UpdateSelectionCaption();
        var firstPreselected = _rows.FirstOrDefault(row => row.IsSelected);
        if (firstPreselected is not null)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                LedgerGrid.SelectedItem = firstPreselected;
                LedgerGrid.ScrollIntoView(firstPreselected);
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    private string PreferenceKey(string suffix) =>
        $"AdvancedClosure:{_client.FinancialYear.Trim()}:{suffix}";

    private string LedgerPreferenceKey(string ledgerName, string suffix) =>
        PreferenceKey($"Ledger:{ledgerName.Trim()}:{suffix}");

    private string SplitPreferenceKey(string identity) => PreferenceKey($"Split:{identity}");

    private string ReadPreference(string key)
    {
        try { return _clientPreferences.Get(_client.Id, key)?.Trim() ?? string.Empty; }
        catch { return string.Empty; }
    }

    private void WritePreference(string key, string value)
    {
        try { _clientPreferences.Set(_client.Id, key, value ?? string.Empty); }
        catch { /* A preference write must never block accounting work. */ }
    }

    private void LoadClientSpecificSettings(DateTime fyTo)
    {
        // Fix27: every Advanced Closure setting is scoped by ClientId in the
        // ClientPreferences table and by Financial Year in the preference key.
        var savedMethod = ReadPreference(PreferenceKey("Method"));
        if (savedMethod.Length > 0)
        {
            foreach (var item in MethodBox.Items.OfType<ComboBoxItem>())
            {
                if (!string.Equals(item.Content?.ToString()?.Trim(), savedMethod, StringComparison.OrdinalIgnoreCase)) continue;
                MethodBox.SelectedItem = item;
                break;
            }
        }

        var savedDate = ReadPreference(PreferenceKey("ManualDate"));
        var (fyFrom, rangeTo) = AdvancedClosingEntryPlanner.FinancialYearRange(_client.FinancialYear);
        if (DateTime.TryParseExact(savedDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate) &&
            parsedDate.Date >= fyFrom && parsedDate.Date <= rangeTo)
            ManualDatePicker.SelectedDate = parsedDate.Date;
        else
            ManualDatePicker.SelectedDate = fyTo;

        MaximumAmountBox.Text = ReadPreference(PreferenceKey("MaximumPerDay"));
        var entryMode = ReadPreference(PreferenceKey("EntryMode"));
        if (entryMode.Equals("Journal", StringComparison.OrdinalIgnoreCase)) JournalMode.IsChecked = true;
        else CashMode.IsChecked = true;
        DefaultOppositeLedgerBox.Text = ReadPreference(PreferenceKey("DefaultOppositeLedger"));
        var combinePref = ReadPreference(PreferenceKey("CombineYearEndSingleEntry"));
        CombineYearEndSingleEntryBox.IsChecked = combinePref.Equals("True", StringComparison.OrdinalIgnoreCase);
    }

    private void PersistCommonSettings()
    {
        if (_loading) return;
        WritePreference(PreferenceKey("Method"), SelectedMethod);
        WritePreference(PreferenceKey("ManualDate"), (ManualDatePicker.SelectedDate ?? AdvancedClosingEntryPlanner.FinancialYearRange(_client.FinancialYear).To).Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        WritePreference(PreferenceKey("MaximumPerDay"), MaximumAmountBox.Text?.Trim() ?? string.Empty);
        WritePreference(PreferenceKey("EntryMode"), IsJournalMode ? "Journal" : "Cash");
        WritePreference(PreferenceKey("DefaultOppositeLedger"), DefaultOppositeLedgerBox.Text?.Trim() ?? string.Empty);
        WritePreference(PreferenceKey("CombineYearEndSingleEntry"), CombineYearEndSingleEntryBox.IsChecked == true ? "True" : "False");
    }

    private void PersistLedgerSettings(AdvancedClosingLedgerRow row)
    {
        WritePreference(LedgerPreferenceKey(row.LedgerName, "OppositeLedger"), row.OppositeLedger);
        foreach (var bucket in row.Buckets)
        {
            if (!_manualSplitOverrides.ContainsKey(bucket.Identity)) continue;
            WritePreference(SplitPreferenceKey(bucket.Identity), bucket.ManualSplitCount.HasValue ? bucket.ManualSplitCount.Value.ToString(CultureInfo.InvariantCulture) : "AUTO");
        }
    }

    private void LoadPersistedSplitOverrides(AdvancedClosingLedgerRow row)
    {
        foreach (var bucket in row.Buckets)
        {
            if (_manualSplitOverrides.ContainsKey(bucket.Identity) || !_loadedSplitPreferenceKeys.Add(bucket.Identity)) continue;
            var saved = ReadPreference(SplitPreferenceKey(bucket.Identity));
            if (saved.Equals("AUTO", StringComparison.OrdinalIgnoreCase))
            {
                _manualSplitOverrides[bucket.Identity] = null;
                continue;
            }
            if (int.TryParse(saved, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) && count > 0)
                _manualSplitOverrides[bucket.Identity] = count;
        }
    }

    private string SelectedMethod => (MethodBox.SelectedItem as ComboBoxItem)?.Content?.ToString()?.Trim() ?? "Year End";
    private bool IsJournalMode => JournalMode.IsChecked == true;
    private bool IsYearEndMethod => SelectedMethod.Equals("Year End", StringComparison.OrdinalIgnoreCase);
    private bool IsCombinedYearEndMode => IsYearEndMethod && CombineYearEndSingleEntryBox?.IsChecked == true;

    private void Row_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Constructor-time population/preselection must never touch _view before
        // CollectionViewSource has been created. Normal user selection updates run
        // after _loading is cleared.
        if (_loading) return;
        if (e.PropertyName == nameof(AdvancedClosingLedgerRow.IsSelected)) UpdateSelectionCaption();
    }

    private bool FilterRow(object value)
    {
        if (value is not AdvancedClosingLedgerRow row) return false;
        if (_initialScopedLedgerNames is not null &&
            ShowAllLedgersBox?.IsChecked != true &&
            !_initialScopedLedgerNames.Contains(row.LedgerName) &&
            !row.IsSelected)
        {
            return false;
        }
        var group = GroupFilterBox?.SelectedItem?.ToString()?.Trim() ?? "All Groups";
        if (!group.Equals("All Groups", StringComparison.OrdinalIgnoreCase) &&
            !row.GroupName.Equals(group, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var side = (SideFilterBox?.SelectedItem as ComboBoxItem)?.Content?.ToString()?.Trim() ?? "All Sides";
        if (side.Equals("Dr Closing", StringComparison.OrdinalIgnoreCase))
            return row.ClosingBalance > 0.005m;
        if (side.Equals("Cr Closing", StringComparison.OrdinalIgnoreCase))
            return row.ClosingBalance < -0.005m;
        return true;
    }

    private void GroupFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        RefreshLedgerViewSafely();
        UpdateSelectionCaption();
    }

    private void SideFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        RefreshLedgerViewSafely();
        UpdateSelectionCaption();
    }

    private void ShowAllLedgers_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        RefreshLedgerViewSafely();
        UpdateSelectionCaption();
    }

    private void CombineYearEndSingleEntry_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (IsCombinedYearEndMode && _initialScopedLedgerNames is not null && ShowAllLedgersBox.IsChecked != true)
            ShowAllLedgersBox.IsChecked = true;
        UpdateMethodUi();
        PersistCommonSettings();
        MarkPlansForRefresh();
        UpdateSelectionCaption();
    }

    private void CommitPendingGridEdit()
    {
        if (LedgerGrid is null) return;
        try { LedgerGrid.CommitEdit(DataGridEditingUnit.Cell, true); } catch { }
        try { LedgerGrid.CommitEdit(DataGridEditingUnit.Row, true); } catch { }
        if (_view is IEditableCollectionView editable)
        {
            try { if (editable.IsAddingNew) editable.CommitNew(); } catch { }
            try { if (editable.IsEditingItem) editable.CommitEdit(); } catch { }
        }
    }

    private void RefreshLedgerViewSafely()
    {
        if (_view is null) return;
        CommitPendingGridEdit();
        try { _view.Refresh(); }
        catch (InvalidOperationException)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                CommitPendingGridEdit();
                try { _view.Refresh(); } catch { }
                UpdateSelectionCaption();
            }), System.Windows.Threading.DispatcherPriority.Background);
        }
    }

    private void PlanSetting_Changed(object sender, EventArgs e)
    {
        if (_loading) return;
        UpdateMethodUi();
        PersistCommonSettings();
        MarkPlansForRefresh();
    }

    private void EntryMode_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || JournalDefaultPanel is null) return;
        JournalDefaultPanel.Visibility = IsJournalMode ? Visibility.Visible : Visibility.Collapsed;
        CashModeHint.Visibility = IsJournalMode ? Visibility.Collapsed : Visibility.Visible;
        if (IsJournalMode)
        {
            EnsureAllLedgersLoaded();
            foreach (var row in _rows.Where(item => item.IsSelected)) EnsureOppositeLedgerPreferenceLoaded(row);
        }
        UpdateMethodUi();
        PersistCommonSettings();
        UpdateSelectionCaption();
    }

    private void UpdateMethodUi()
    {
        if (ManualDatePicker is null) return;
        ManualDatePicker.IsEnabled = SelectedMethod.Equals("Manual Date", StringComparison.OrdinalIgnoreCase);
        if (CombineYearEndPanel is not null)
            CombineYearEndPanel.Visibility = IsYearEndMethod ? Visibility.Visible : Visibility.Collapsed;
        if (MaximumAmountBox is not null)
            MaximumAmountBox.IsEnabled = !IsCombinedYearEndMode;
        if (CombineYearEndHint is not null)
        {
            CombineYearEndHint.Text = IsJournalMode
                ? "Combines all selected Dr & Cr closing ledgers into 1 single Year-End Journal on 31-Mar. Opposite-side ledgers offset each other; only any net difference posts to the Balancing Ledger (none needed if Dr = Cr)."
                : "Combines all selected Dr & Cr closing ledgers into 1 single Year-End Cash Payment (if Dr > Cr) or Receipt (if Cr > Dr) on 31-Mar with 1 net Cash line. If Dr = Cr (0.00 net Cash), auto-posts as 1 balanced Journal.";
        }
        UpdateCombinedBalancePreview();
    }

    private void MaximumAmountBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (!TryMaximumAmount(out _, showError: true)) return;
        PersistCommonSettings();
        MarkPlansForRefresh();
    }

    private void RefreshExistingGeneratedSnapshot() =>
        _existingGeneratedSnapshot = _planner.LoadExistingGeneratedSnapshot(_client.Id, _client.FinancialYear);

    private AdvancedClosingExistingSnapshot EnsureExistingGeneratedSnapshot()
    {
        _existingGeneratedSnapshot ??= _planner.LoadExistingGeneratedSnapshot(_client.Id, _client.FinancialYear);
        return _existingGeneratedSnapshot;
    }

    private void EnsureAllLedgersLoaded()
    {
        if (_allMasterLedgersLoaded) return;
        var masterLedgers = (_masters.Get(_client.Id, _client.FinancialYear, includeArchived: false) ?? [])
            .Where(item => item.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase) && !item.IsArchived && !string.IsNullOrWhiteSpace(item.Name))
            .Select(item => item.Name.Trim());
        _allLedgers = masterLedgers.Concat(_allLedgers)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(item => item, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        DefaultOppositeLedgerBox.ItemsSource = _allLedgers;
        _allMasterLedgersLoaded = true;
    }

    private void EnsureOppositeLedgerPreferenceLoaded(AdvancedClosingLedgerRow row)
    {
        if (!_loadedOppositeLedgerPreferences.Add(row.LedgerName)) return;
        row.OppositeLedger = ReadPreference(LedgerPreferenceKey(row.LedgerName, "OppositeLedger"));
    }

    private bool TryMaximumAmount(out decimal? maximum, bool showError)
    {
        maximum = null;
        var text = MaximumAmountBox.Text?.Trim() ?? string.Empty;
        if (text.Length == 0) return true;
        if (!decimal.TryParse(text, NumberStyles.Number, CultureInfo.CurrentCulture, out var value) &&
            !decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out value))
        {
            if (showError) MessageBox.Show(this, "Enter a valid Maximum Amount or leave it blank for no limit.", "Closure Entry", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        value = Math.Round(value, 2, MidpointRounding.AwayFromZero);
        if (value < 0.01m)
        {
            if (showError) MessageBox.Show(this, "Maximum Amount must be at least 0.01, or blank for no limit.", "Closure Entry", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        maximum = value;
        return true;
    }

    private DateTime? SelectedManualDate()
    {
        if (!SelectedMethod.Equals("Manual Date", StringComparison.OrdinalIgnoreCase)) return null;
        return ManualDatePicker.SelectedDate?.Date;
    }

    private void LedgerGrid_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Space || sender is not DataGrid grid) return;
        var highlighted = AccountingAutomationHub.Desktop.Behaviors.DataGridCellSelectionBehavior.GetSelectedOrCellItems<AdvancedClosingLedgerRow>(grid);
        if (highlighted.Length == 0) return;
        var select = highlighted.Any(row => !row.IsSelected);
        foreach (var row in highlighted) row.IsSelected = select;
        UpdateSelectionCaption();
        e.Handled = true;
    }

    private void SelectAllHeader_Click(object sender, RoutedEventArgs e)
    {
        var select = (sender as CheckBox)?.IsChecked == true;
        foreach (var item in _view.Cast<object>().OfType<AdvancedClosingLedgerRow>())
            item.IsSelected = select;
        if (!select) LedgerGrid.UnselectAll();
        UpdateSelectionCaption();
    }

    private void SelectFiltered_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _view.Cast<object>().OfType<AdvancedClosingLedgerRow>()) item.IsSelected = true;
        UpdateSelectionCaption();
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _rows) item.IsSelected = false;
        LedgerGrid.UnselectAll();
        UpdateSelectionCaption();
    }

    private void UpdateSelectionCaption()
    {
        if (SelectionCaption is null || _view is null || _rows is null) return;
        SelectionCaption.Text = $"{_rows.Count(row => row.IsSelected):N0} selected • {_view.Cast<object>().Count():N0} visible";
        UpdateCombinedBalancePreview();
    }

    private string ResolveCashCommonLedger()
    {
        try
        {
            var settings = _banking.GetCashSettings(_client.Id, _client.FinancialYear);
            if (!string.IsNullOrWhiteSpace(settings.DefaultCommonLedger))
                return settings.DefaultCommonLedger.Trim();
        }
        catch { }
        return "Cash";
    }

    private AdvancedClosingCombinedBuilder.CombinedClosurePlan BuildCurrentCombinedPlan(IReadOnlyList<AdvancedClosingLedgerRow> selectedRows)
    {
        var (_, fyTo) = AdvancedClosingEntryPlanner.FinancialYearRange(_client.FinancialYear);
        var balancingLedger = IsJournalMode
            ? (DefaultOppositeLedgerBox?.Text?.Trim() ?? string.Empty)
            : ResolveCashCommonLedger();
        var candidates = selectedRows.Select(row =>
        {
            var live = _planner.GetLiveSnapshot(_client.Id, _client.FinancialYear, row.LedgerName, fyTo);
            var closing = live?.ClosingBalance ?? row.ClosingBalance;
            return new AdvancedClosingCombinedBuilder.CombinedClosureCandidate(row.LedgerName, row.GroupName, closing);
        }).ToArray();
        return AdvancedClosingCombinedBuilder.BuildPlan(
            _client.Id, _client.FinancialYear, fyTo, IsJournalMode, balancingLedger, candidates);
    }

    private void UpdateCombinedBalancePreview()
    {
        if (_rows is null || CombinedBalanceBar is null || CombinedBalanceSummaryText is null || CombinedVoucherBadge is null)
            return;
        if (!IsCombinedYearEndMode)
        {
            CombinedBalanceBar.Visibility = Visibility.Collapsed;
            return;
        }

        CombinedBalanceBar.Visibility = Visibility.Visible;
        var selected = _rows.Where(r => r.IsSelected).ToArray();
        if (selected.Length == 0)
        {
            CombinedBalanceSummaryText.Text = "Select ledgers from either or both sides (Dr & Cr closing) to preview the single combined Year-End auto-balanced entry.";
            CombinedVoucherBadge.Text = "1 Combined Voucher";
            return;
        }

        var plan = BuildCurrentCombinedPlan(selected);
        var drCount = plan.Legs.Count(l => l.DrCr == "Dr");
        var crCount = plan.Legs.Count(l => l.DrCr == "Cr");
        var balancingTarget = IsJournalMode
            ? (string.IsNullOrWhiteSpace(DefaultOppositeLedgerBox.Text) ? "<choose Balancing Ledger>" : DefaultOppositeLedgerBox.Text.Trim())
            : ResolveCashCommonLedger();

        if (plan.Legs.Count == 0)
        {
            CombinedBalanceSummaryText.Text = $"0 closable ledgers selected ({plan.Skipped.Count:N0} skipped as zero/Cash/Bank).";
            CombinedVoucherBadge.Text = "Nothing to close";
            return;
        }

        var balanceText = !plan.NeedsBalancingLedger
            ? "AUTO-BALANCED (0.00 diff — no balancing line needed)"
            : $"Net Auto-Balance: {plan.BalancingAmount:N2} {plan.BalancingDrCr} → {balancingTarget}";
        var skippedNote = plan.Skipped.Count > 0 ? $"  •  {plan.Skipped.Count:N0} skipped" : string.Empty;
        CombinedBalanceSummaryText.Text =
            $"{plan.Legs.Count:N0} ledger(s) ({drCount} Dr, {crCount} Cr)  •  Reverse Dr: {plan.TotalDr:N2}  |  Reverse Cr: {plan.TotalCr:N2}  •  {balanceText}{skippedNote}";
        CombinedVoucherBadge.Text = $"1 {plan.EffectiveVoucherType} Voucher";
    }

    private void DefaultOppositeLedgerBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        PersistCommonSettings();
        UpdateCombinedBalancePreview();
    }

    private void DefaultOppositeLedgerBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        PersistCommonSettings();
        UpdateCombinedBalancePreview();
    }

    private void ApplyOppositeToSelected_Click(object sender, RoutedEventArgs e)
    {
        var ledger = DefaultOppositeLedgerBox.Text?.Trim() ?? string.Empty;
        if (ledger.Length == 0)
        {
            MessageBox.Show(this, "Select or enter a Journal opposite ledger first.", "Closure Entry", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        foreach (var row in _rows.Where(row => row.IsSelected && !row.LedgerName.Equals(ledger, StringComparison.OrdinalIgnoreCase)))
        {
            row.OppositeLedger = ledger;
            PersistLedgerSettings(row);
        }
        PersistCommonSettings();
    }

    private void PreviewSelected_Click(object sender, RoutedEventArgs e)
    {
        if (!ValidatePlanningInputs()) return;
        var selected = _rows.Where(row => row.IsSelected).ToArray();
        if (selected.Length == 0)
        {
            MessageBox.Show(this, "Select one or more ledgers first.", "Closure Entry", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (IsCombinedYearEndMode)
        {
            PreviewCombinedYearEnd(selected);
            return;
        }
        RefreshExistingGeneratedSnapshot();
        foreach (var row in selected) ReplanRow(row);
        var entries = selected.Sum(row => row.PlannedEntryCount);
        var amount = selected.Sum(row => row.PlannedAmount);
        StatusText.Text = $"Preview ready: {selected.Length:N0} ledger(s), {entries:N0} new reverse entr{(entries == 1 ? "y" : "ies")}, {amount:N2} total planned. Use Details on any ledger to inspect or change its split count.";
    }

    private void PreviewCombinedYearEnd(AdvancedClosingLedgerRow[] selected)
    {
        var plan = BuildCurrentCombinedPlan(selected);
        var legMap = plan.Legs.ToDictionary(l => l.LedgerName, StringComparer.OrdinalIgnoreCase);
        var skipMap = plan.Skipped.ToDictionary(s => s.LedgerName, s => s.Reason, StringComparer.OrdinalIgnoreCase);
        foreach (var row in selected)
        {
            row.Buckets.Clear();
            if (legMap.TryGetValue(row.LedgerName, out var leg))
            {
                row.PlannedEntryCount = 1;
                row.PlannedAmount = leg.Amount;
                row.Status = $"Combined {plan.EffectiveVoucherType}: {leg.Amount:N2} {leg.DrCr}";
            }
            else
            {
                row.PlannedEntryCount = 0;
                row.PlannedAmount = 0m;
                row.Status = skipMap.TryGetValue(row.LedgerName, out var reason) ? $"Skipped - {reason}" : "Zero closing";
            }
            row.NotifyPlanChanged();
        }
        UpdateCombinedBalancePreview();
        StatusText.Text = string.IsNullOrEmpty(plan.Error)
            ? $"Combined Year-End preview ready: 1 {plan.EffectiveVoucherType} voucher covering {plan.Legs.Count:N0} ledger(s) (Dr {plan.TotalDr:N2} | Cr {plan.TotalCr:N2} | {(plan.NeedsBalancingLedger ? $"Auto-balance {plan.BalancingAmount:N2} {plan.BalancingDrCr}" : "Self-balanced 0.00")})."
            : plan.Error;
    }

    private void Details_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AdvancedClosingLedgerRow row) return;
        if (!ValidatePlanningInputs()) return;
        EnsureExistingGeneratedSnapshot();
        if (IsJournalMode)
        {
            EnsureAllLedgersLoaded();
            EnsureOppositeLedgerPreferenceLoaded(row);
        }
        ReplanRow(row);
        var popup = new AdvancedClosingEntryDetailsWindow(row, IsJournalMode, _allLedgers, ReplanRow) { Owner = this };
        popup.ShowDialog();
        PersistLedgerSettings(row);
    }

    private void ReplanRow(AdvancedClosingLedgerRow row)
    {
        if (!TryMaximumAmount(out var maximum, showError: false)) return;

        // Preserve any manual change made in the Details popup before rebuilding the
        // bucket collection, then merge Client+FY persisted split settings for buckets
        // that have not yet been seen in this window.
        foreach (var bucket in row.Buckets)
            if (bucket.ManualSplitCount.HasValue || _manualSplitOverrides.ContainsKey(bucket.Identity))
                _manualSplitOverrides[bucket.Identity] = bucket.ManualSplitCount;

        var existingSnapshot = EnsureExistingGeneratedSnapshot();
        _planner.PlanLedger(_client.Id, _client.FinancialYear, row, SelectedMethod, SelectedManualDate(), maximum, existingSnapshot, cashMode: !IsJournalMode);
        LoadPersistedSplitOverrides(row);
        if (row.Buckets.Any(bucket => _manualSplitOverrides.ContainsKey(bucket.Identity)))
            _planner.ReplanBucketCounts(_client.Id, _client.FinancialYear, row, SelectedMethod, SelectedManualDate(), maximum, _manualSplitOverrides, existingSnapshot, cashMode: !IsJournalMode);

        foreach (var bucket in row.Buckets)
            if (bucket.ManualSplitCount.HasValue || _manualSplitOverrides.ContainsKey(bucket.Identity))
                _manualSplitOverrides[bucket.Identity] = bucket.ManualSplitCount;
    }

    private bool ValidatePlanningInputs()
    {
        if (!IsCombinedYearEndMode && !TryMaximumAmount(out _, showError: true)) return false;
        if (SelectedMethod.Equals("Manual Date", StringComparison.OrdinalIgnoreCase))
        {
            if (!ManualDatePicker.SelectedDate.HasValue)
            {
                MessageBox.Show(this, "Select the Manual Closing Date.", "Closure Entry", MessageBoxButton.OK, MessageBoxImage.Information);
                return false;
            }
            var (from, to) = AdvancedClosingEntryPlanner.FinancialYearRange(_client.FinancialYear);
            var date = ManualDatePicker.SelectedDate.Value.Date;
            if (date < from || date > to)
            {
                MessageBox.Show(this, "The Manual Closing Date is outside the selected Financial Year.", "Closure Entry", MessageBoxButton.OK, MessageBoxImage.Information);
                return false;
            }
        }
        return true;
    }

    private void MarkPlansForRefresh()
    {
        foreach (var row in _rows)
        {
            row.Buckets.Clear();
            row.PlannedAmount = 0m;
            row.PlannedEntryCount = 0;
            row.Status = Math.Abs(row.ClosingBalance) < 0.005m ? "Zero closing" : "Ready";
            row.NotifyPlanChanged();
        }
    }

    private void CreateSelected_Click(object sender, RoutedEventArgs e)
    {
        if (!ValidatePlanningInputs()) return;
        PersistCommonSettings();
        var selected = _rows.Where(row => row.IsSelected).ToArray();
        if (selected.Length == 0)
        {
            MessageBox.Show(this, "Select one or more ledgers first.", "Closure Entry", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (IsCombinedYearEndMode)
        {
            CreateCombinedYearEndEntry(selected);
            return;
        }

        RefreshExistingGeneratedSnapshot();
        foreach (var row in selected) ReplanRow(row);
        // Fix36: one ledger/source planning conflict must not block every other safe selected
        // ledger. Unsafe rows are skipped from this Create pass; their Details source panel can
        // be used to uncheck the problem source voucher and replan independently.
        var planningConflictRows = selected
            .Where(row => row.Status.StartsWith("Review", StringComparison.OrdinalIgnoreCase) ||
                          row.Buckets.Any(bucket => bucket.Status.StartsWith("Cannot", StringComparison.OrdinalIgnoreCase) ||
                                                    bucket.Status.StartsWith("Review", StringComparison.OrdinalIgnoreCase)))
            .ToHashSet();
        foreach (var row in planningConflictRows)
            row.Status = "Skipped - Closure planning conflict; review Details/source selection.";

        if (IsJournalMode)
        {
            var defaultOpposite = DefaultOppositeLedgerBox.Text?.Trim() ?? string.Empty;
            foreach (var row in selected.Where(row => !planningConflictRows.Contains(row) && !row.Status.StartsWith("Skipped", StringComparison.OrdinalIgnoreCase)))
            {
                EnsureOppositeLedgerPreferenceLoaded(row);
                if (string.IsNullOrWhiteSpace(row.OppositeLedger)) row.OppositeLedger = defaultOpposite;
                if (string.IsNullOrWhiteSpace(row.OppositeLedger))
                {
                    MessageBox.Show(this, $"Select an opposite Journal Ledger for '{row.LedgerName}'. You can set a default at the top or override it from Details.", "Closure Entry", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                if (row.OppositeLedger.Equals(row.LedgerName, StringComparison.OrdinalIgnoreCase))
                {
                    MessageBox.Show(this, $"The opposite Journal Ledger for '{row.LedgerName}' must be different from the ledger being reversed.", "Closure Entry", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
            }
        }

        var newEntries = selected
            .Where(row => !planningConflictRows.Contains(row) && !row.Status.StartsWith("Skipped", StringComparison.OrdinalIgnoreCase))
            .SelectMany(row => row.Buckets.SelectMany(bucket => bucket.Entries.Where(entry => !entry.Existing).Select(entry => (Row: row, Bucket: bucket, Entry: entry))))
            .ToArray();
        if (newEntries.Length == 0)
        {
            MessageBox.Show(this, "There are no safe new reverse entries to create. Review Details/source selection for skipped ledgers, or the selected closure buckets are already generated/have nothing to close.", "Closure Entry", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var plannedTotal = Math.Round(newEntries.Sum(item => item.Entry.Amount), 2, MidpointRounding.AwayFromZero);
        var activeLedgerCount = newEntries.Select(item => item.Row.LedgerName).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var skippedLedgerCount = selected.Count(row => row.Status.StartsWith("Skipped", StringComparison.OrdinalIgnoreCase));
        var confirmation = MessageBox.Show(this,
            $"Create {newEntries.Length:N0} reverse entr{(newEntries.Length == 1 ? "y" : "ies")} for {activeLedgerCount:N0} closable ledger(s)?\n\nMethod: {SelectedMethod}\nEntry Type: {(IsJournalMode ? "Journal" : "Cash")}\nPlanned Amount: {plannedTotal:N2}\nSkipped by safety: {skippedLedgerCount:N0} ledger(s)\nMaximum / Day: {(string.IsNullOrWhiteSpace(MaximumAmountBox.Text) ? "No limit" : MaximumAmountBox.Text.Trim())}",
            "Create Closure Entries", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirmation != MessageBoxResult.Yes) return;

        try
        {
            var created = IsJournalMode ? CreateJournalEntries(newEntries) : CreateCashEntries(newEntries);
            _ledgerTotals.Invalidate(_client.Id, _client.FinancialYear);
            _refreshAfterCreate();
            RefreshExistingGeneratedSnapshot();
            foreach (var row in selected) ReplanRow(row);
            StatusText.Text = $"Created {created:N0} Advanced Closure reverse entr{(created == 1 ? "y" : "ies")}. Existing deterministic split identities were skipped.";
            MessageBox.Show(this, $"Created {created:N0} closure entr{(created == 1 ? "y" : "ies")} successfully.", "Closure Entry", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, $"Advanced Closure Entry stopped.\n\n{exception.Message}", "Closure Entry", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void CreateCombinedYearEndEntry(AdvancedClosingLedgerRow[] selected)
    {
        var (_, fyTo) = AdvancedClosingEntryPlanner.FinancialYearRange(_client.FinancialYear);
        var cashService = new CashEntryService(_banking, _masters);
        var cashSettings = !IsJournalMode ? cashService.EnsureSettings(_client.Id, _client.FinancialYear) : null;
        var balancingLedger = IsJournalMode
            ? (DefaultOppositeLedgerBox.Text?.Trim() ?? string.Empty)
            : (cashSettings?.DefaultCommonLedger?.Trim() ?? string.Empty);

        var candidates = selected.Select(row =>
        {
            var live = _planner.GetLiveSnapshot(_client.Id, _client.FinancialYear, row.LedgerName, fyTo);
            var closing = live?.ClosingBalance ?? row.ClosingBalance;
            return new AdvancedClosingCombinedBuilder.CombinedClosureCandidate(row.LedgerName, row.GroupName, closing);
        }).ToArray();

        var plan = AdvancedClosingCombinedBuilder.BuildPlan(
            _client.Id, _client.FinancialYear, fyTo, IsJournalMode, balancingLedger, candidates);
        PreviewCombinedYearEnd(selected);

        if (!string.IsNullOrEmpty(plan.Error))
        {
            MessageBox.Show(this, plan.Error, "Combined Year-End Closure", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var balanceDesc = !plan.NeedsBalancingLedger
            ? "Self-balanced (0.00 difference — no balancing line needed)"
            : $"{balancingLedger}: {plan.BalancingAmount:N2} {plan.BalancingDrCr}";
        var confirmText =
            $"Create 1 combined Year-End {plan.EffectiveVoucherType} voucher on {fyTo:dd.MM.yyyy}?\n\n" +
            $"Ledgers included: {plan.Legs.Count:N0} ({plan.Legs.Count(l => l.DrCr == "Dr")} Dr legs, {plan.Legs.Count(l => l.DrCr == "Cr")} Cr legs)\n" +
            $"Reverse Dr Total: {plan.TotalDr:N2}\n" +
            $"Reverse Cr Total: {plan.TotalCr:N2}\n" +
            $"Auto-Balance Line: {balanceDesc}\n" +
            $"Skipped: {plan.Skipped.Count:N0} ledger(s)";
        if (MessageBox.Show(this, confirmText, "Create Combined Year-End Closure", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        try
        {
            if (!plan.UsesCashNetting)
            {
                var voucher = AdvancedClosingCombinedBuilder.BuildJournalVoucher(
                    _client.Id, _client.FinancialYear, fyTo, plan, balancingLedger, Environment.UserName);
                var existingRuns = (_journals.GetVouchers(_client.Id, _client.FinancialYear) ?? [])
                    .Select(v => v.SourceRunId)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (existingRuns.Contains(voucher.SourceRunId))
                {
                    MessageBox.Show(this, "This exact combined Year-End Journal voucher already exists.", "Combined Year-End Closure", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                _journals.SaveVoucher(voucher);
                foreach (var line in voucher.Lines)
                    _planner.RecordSessionAdjustment(line.LedgerName, line.DrCr == "Dr" ? line.Amount : -line.Amount);
                _liveChangeHub.Publish(_client.Id, _client.FinancialYear, AccountingLiveArea.Journal, "Combined Year-End multi-ledger closure journal");
            }
            else
            {
                var groupJobId = $"{AdvancedClosingCombinedBuilder.CombinedCashJobPrefix}{plan.DeterministicToken}";
                var allExistingCash = _banking.GetCashEntries(_client.Id, _client.FinancialYear) ?? [];
                var existingSameGroup = allExistingCash
                    .Where(c => c.SourceJobId.Equals(groupJobId, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (existingSameGroup.Length >= plan.Legs.Count &&
                    existingSameGroup.All(c => c.Status.Equals("Ready", StringComparison.OrdinalIgnoreCase)))
                {
                    MessageBox.Show(this, "This exact combined Year-End Cash closure voucher already exists.", "Combined Year-End Closure", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                // Validate ALL rows BEFORE saving any row (atomic all-or-nothing so a single
                // failing ledger can never leave a half-saved combined cash batch in CashEntries).
                var cashRows = AdvancedClosingCombinedBuilder.BuildCashRecords(
                    _client.Id, _client.FinancialYear, fyTo, plan, balancingLedger, Environment.UserName);
                var validationErrors = new List<string>();
                foreach (var cashRow in cashRows)
                {
                    var preview = cashService.ValidateAndSave(cashRow, cashSettings!, save: false);
                    if (!preview.Status.Equals("Ready", StringComparison.OrdinalIgnoreCase))
                        validationErrors.Add($"{cashRow.EntryLedger}: {preview.Status}");
                }
                if (validationErrors.Count > 0)
                {
                    var summary = string.Join("\n", validationErrors.Take(10));
                    if (validationErrors.Count > 10)
                        summary += $"\n… and {validationErrors.Count - 10:N0} more.";
                    throw new InvalidOperationException(summary);
                }

                // Self-heal any incomplete/failed partial combined cash batches (e.g. from an earlier
                // interrupted run) before saving the validated full batch.
                var brokenPartialIds = allExistingCash
                    .Where(c => c.SourceJobId.StartsWith(AdvancedClosingCombinedBuilder.CombinedCashJobPrefix, StringComparison.OrdinalIgnoreCase))
                    .GroupBy(c => c.SourceJobId, StringComparer.OrdinalIgnoreCase)
                    .Where(g => g.Key.Equals(groupJobId, StringComparison.OrdinalIgnoreCase) ||
                                g.Any(r => !r.Status.Equals("Ready", StringComparison.OrdinalIgnoreCase)))
                    .SelectMany(g => g.Select(r => r.Id))
                    .Where(id => id > 0)
                    .Distinct()
                    .ToArray();
                if (brokenPartialIds.Length > 0)
                    _banking.DeleteCashEntries(_client.Id, _client.FinancialYear, brokenPartialIds);

                foreach (var cashRow in cashRows)
                {
                    var saved = cashService.ValidateAndSave(cashRow, cashSettings!, save: true);
                    if (!saved.Status.Equals("Ready", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"{cashRow.EntryLedger}: {saved.Status}");
                }
                foreach (var leg in plan.Legs)
                    _planner.RecordSessionAdjustment(leg.LedgerName, leg.DrCr == "Dr" ? leg.Amount : -leg.Amount);
                if (plan.NeedsBalancingLedger)
                    _planner.RecordSessionAdjustment(balancingLedger, plan.BalancingDrCr == "Dr" ? plan.BalancingAmount : -plan.BalancingAmount);
                _liveChangeHub.Publish(_client.Id, _client.FinancialYear, AccountingLiveArea.Cash, "Combined Year-End multi-ledger closure cash voucher");
            }

            _ledgerTotals.Invalidate(_client.Id, _client.FinancialYear);
            _refreshAfterCreate();
            RefreshExistingGeneratedSnapshot();
            foreach (var row in selected)
            {
                var live = _planner.GetLiveSnapshot(_client.Id, _client.FinancialYear, row.LedgerName);
                if (live is not null)
                {
                    row.OpeningBalance = live.OpeningBalance;
                    row.TotalDebit = live.TotalDebit;
                    row.TotalCredit = live.TotalCredit;
                    row.ClosingBalance = live.ClosingBalance;
                    row.MovementCount = live.MovementCount;
                }
                row.PlannedEntryCount = 0;
                row.PlannedAmount = 0m;
                row.Status = Math.Abs(row.ClosingBalance) < 0.005m ? "Closing already zero" : "Updated";
                row.NotifyPlanChanged();
            }
            UpdateSelectionCaption();

            var tallyHint = _planner.IsUsingTallyAuthority
                ? "\n\nExport to Tally (Dashboard → Export to Tally) to sync this voucher into Tally and refresh the Tally Linked Balance Sheet (or switch Balance Sheet source to 'AAH Books' to inspect immediately)."
                : string.Empty;
            StatusText.Text = $"Created 1 combined Year-End {plan.EffectiveVoucherType} voucher covering {plan.Legs.Count:N0} ledger(s).";
            MessageBox.Show(this, $"Created 1 combined Year-End {plan.EffectiveVoucherType} voucher for {plan.Legs.Count:N0} ledger(s) successfully.{tallyHint}", "Combined Year-End Closure", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, $"Combined Year-End Closure stopped.\n\n{exception.Message}", "Combined Year-End Closure", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private int CreateCashEntries((AdvancedClosingLedgerRow Row, AdvancedClosingVoucherBucket Bucket, AdvancedClosingPlannedEntry Entry)[] items)
    {
        var service = new CashEntryService(_banking, _masters);
        var settings = service.EnsureSettings(_client.Id, _client.FinancialYear);
        var cashLedger = settings.DefaultCommonLedger.Trim();
        if (cashLedger.Length == 0) throw new InvalidOperationException("Cash Ledger could not be resolved from Cash Entry settings.");
        var existingJobs = (_banking.GetCashEntries(_client.Id, _client.FinancialYear) ?? [])
            .Where(item => item.SourceRunId.StartsWith(AdvancedClosingEntryPlanner.SourcePrefix, StringComparison.OrdinalIgnoreCase))
            .Select(item => item.SourceRunId + "|" + item.SourceJobId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var (fyFrom, fyTo) = AdvancedClosingEntryPlanner.FinancialYearRange(_client.FinancialYear);
        var transactionDateMode = SelectedMethod.Equals("As Per Transaction Dates", StringComparison.OrdinalIgnoreCase);
        var created = 0;

        // Fix34 final-create safety gate. Planning already applies the same rule, but creation
        // re-reads the live cached ledger immediately before saving so a stale/intervening change
        // cannot turn a valid Receipt into a same-side Credit-to-Credit or Payment into Debit-to-Debit.
        foreach (var ledgerItems in items.GroupBy(item => item.Row.LedgerName, StringComparer.OrdinalIgnoreCase))
        {
            var groupItems = ledgerItems.ToArray();
            var row = groupItems[0].Row;
            if (IsCashOrBankGroup(row.GroupName))
            {
                row.Status = $"Skipped - Cash mode cannot close {row.GroupName} against Cash.";
                continue;
            }

            var live = _planner.GetLiveSnapshot(_client.Id, _client.FinancialYear, row.LedgerName);
            var liveClosing = Math.Round(live?.ClosingBalance ?? row.ClosingBalance, 2, MidpointRounding.AwayFromZero);
            if (!AdvancedClosingEntryPlanner.TryGetCashClosureSafety(
                    row.GroupName, liveClosing, out var requiredSourceType, out var requiredReverseDrCr, out var safetyReason))
            {
                row.Status = safetyReason;
                continue;
            }

            if (transactionDateMode && groupItems.Any(item => !item.Bucket.VoucherType.Equals(requiredSourceType, StringComparison.OrdinalIgnoreCase)))
            {
                row.Status = $"Skipped - Closure safety conflict: Cash mode requires {requiredSourceType} source vouchers for this ledger.";
                continue;
            }
            if (groupItems.Any(item => !item.Entry.DrCr.Equals(requiredReverseDrCr, StringComparison.OrdinalIgnoreCase)))
            {
                row.Status = $"Skipped - Closure safety conflict: live {row.GroupName} balance permits {requiredReverseDrCr} reverse only.";
                continue;
            }
            if (transactionDateMode && groupItems.Any(item => item.Entry.SourceDate.HasValue && item.Entry.Date.Date < item.Entry.SourceDate.Value.Date))
            {
                row.Status = "Skipped - Closure safety conflict: a planned Cash reverse predates its own source voucher.";
                continue;
            }
            if (groupItems.Any(item => item.Entry.Date.Date < fyFrom || item.Entry.Date.Date > fyTo))
            {
                row.Status = "Skipped - Closure safety conflict: planned Cash date is outside the Financial Year.";
                continue;
            }

            var groupTotal = Math.Round(groupItems.Sum(item => item.Entry.Amount), 2, MidpointRounding.AwayFromZero);
            if (groupTotal > Math.Abs(liveClosing) + 0.005m)
            {
                row.Status = $"Skipped - Closure safety conflict: planned Cash {groupTotal:N2} exceeds live closing {Math.Abs(liveClosing):N2}.";
                continue;
            }

            foreach (var item in groupItems)
            {
                var jobId = $"SPLIT-{item.Entry.Sequence:D3}";
                if (!existingJobs.Add(item.Bucket.Identity + "|" + jobId)) continue;
                var amount = Math.Round(item.Entry.Amount, 2, MidpointRounding.AwayFromZero);
                var dr = item.Entry.DrCr.Equals("Dr", StringComparison.OrdinalIgnoreCase);
                var entry = new CashEntryRecord
                {
                    ClientId = _client.Id,
                    FinancialYear = _client.FinancialYear,
                    EntryDate = item.Entry.Date.Date,
                    EntryLedger = item.Row.LedgerName,
                    CommonLedger = cashLedger,
                    MappedMasterLedger = item.Row.LedgerName,
                    Narration = AdvancedClosingEntryPlanner.BuildSimpleCashNarration(item.Entry.DrCr),
                    Debit = dr ? amount : 0m,
                    Credit = dr ? 0m : amount,
                    SingleAmount = amount,
                    SingleDrCr = dr ? "Dr" : "Cr",
                    WorkflowStatus = "Ready",
                    Status = "Ready",
                    EntryId = $"ACLOSE-{item.Bucket.Token}-{item.Entry.Sequence:D3}",
                    ReferenceNumber = AdvancedClosingEntryPlanner.BuildCompactCashReference(item.Bucket, item.Entry.Sequence, item.Entry.DrCr),
                    SourceRunId = item.Bucket.Identity,
                    SourceJobId = jobId,
                    CreatedBy = Environment.UserName,
                    IsUserEdited = true,
                    UpdatedUtc = DateTime.UtcNow
                };
                var saved = service.ValidateAndSave(entry, settings);
                if (!saved.Status.Equals("Ready", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"{item.Row.LedgerName}: {saved.Status}");
                _planner.RecordSessionAdjustment(item.Row.LedgerName, dr ? amount : -amount);
                created++;
            }
        }
        if (created > 0) _liveChangeHub.Publish(_client.Id, _client.FinancialYear, AccountingLiveArea.Cash, "Advanced Closure Entry cash reverse entries");
        return created;
    }

    private int CreateJournalEntries((AdvancedClosingLedgerRow Row, AdvancedClosingVoucherBucket Bucket, AdvancedClosingPlannedEntry Entry)[] items)
    {
        var existingJobs = (_journals.GetVouchers(_client.Id, _client.FinancialYear) ?? [])
            .Where(item => item.SourceRunId.StartsWith(AdvancedClosingEntryPlanner.SourcePrefix, StringComparison.OrdinalIgnoreCase))
            .Select(item => item.SourceRunId + "|" + item.SourceJobId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var created = 0;
        var (fyFrom, fyTo) = AdvancedClosingEntryPlanner.FinancialYearRange(_client.FinancialYear);
        var transactionDateMode = SelectedMethod.Equals("As Per Transaction Dates", StringComparison.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (transactionDateMode &&
                !item.Bucket.VoucherType.Equals("Sales", StringComparison.OrdinalIgnoreCase) &&
                !item.Bucket.VoucherType.Equals("Purchase", StringComparison.OrdinalIgnoreCase))
            {
                item.Row.Status = "Skipped - Journal transaction-date closure accepts Sales/Purchase source vouchers only.";
                continue;
            }
            if (item.Entry.SourceDate.HasValue && item.Entry.Date.Date < item.Entry.SourceDate.Value.Date)
            {
                item.Row.Status = "Skipped - Closure safety conflict: planned Journal reverse predates its own source voucher.";
                continue;
            }
            if (item.Entry.Date.Date < fyFrom || item.Entry.Date.Date > fyTo)
            {
                item.Row.Status = "Skipped - Closure safety conflict: planned Journal date is outside the Financial Year.";
                continue;
            }
            var jobId = $"SPLIT-{item.Entry.Sequence:D3}";
            if (!existingJobs.Add(item.Bucket.Identity + "|" + jobId)) continue;
            var amount = Math.Round(item.Entry.Amount, 2, MidpointRounding.AwayFromZero);
            var selectedDr = item.Entry.DrCr.Equals("Dr", StringComparison.OrdinalIgnoreCase);
            var date = item.Entry.Date.Date;
            var periodKey = GstJournalGenerationService.PeriodKey(date, "Monthly");
            var voucher = new JournalVoucher
            {
                ClientId = _client.Id,
                FinancialYear = _client.FinancialYear,
                PeriodKey = periodKey,
                PeriodLabel = GstJournalGenerationService.PeriodLabel(periodKey, "Monthly"),
                VoucherDate = date,
                VoucherNumber = $"ACLOSE-{item.Bucket.Token}-{item.Entry.Sequence:D3}",
                VoucherType = "Journal",
                Narration = BuildNarration(item.Row, item.Bucket),
                GenerationMode = "Manual",
                WorkflowStatus = "Ready",
                ReferenceNumber = item.Bucket.VoucherType,
                SourceRunId = item.Bucket.Identity,
                SourceJobId = jobId,
                CreatedBy = Environment.UserName,
                IsUserEdited = true,
                CreatedUtc = DateTime.UtcNow,
                UpdatedUtc = DateTime.UtcNow,
                Lines =
                [
                    new JournalLine { LineNumber = 1, LedgerName = item.Row.LedgerName, Amount = amount, DrCr = selectedDr ? "Dr" : "Cr", LineRole = "Advanced Closing" },
                    new JournalLine { LineNumber = 2, LedgerName = item.Row.OppositeLedger, Amount = amount, DrCr = selectedDr ? "Cr" : "Dr", LineRole = "Advanced Closing Opposite" }
                ]
            };
            _journals.SaveVoucher(voucher);
            _planner.RecordSessionAdjustment(item.Row.LedgerName, selectedDr ? amount : -amount);
            _planner.RecordSessionAdjustment(item.Row.OppositeLedger, selectedDr ? -amount : amount);
            created++;
        }
        if (created > 0) _liveChangeHub.Publish(_client.Id, _client.FinancialYear, AccountingLiveArea.Journal, "Advanced Closure Entry journal reverse entries");
        return created;
    }

    private string BuildNarration(AdvancedClosingLedgerRow row, AdvancedClosingVoucherBucket bucket) =>
        $"Advanced closure - {SelectedMethod} - {row.LedgerName} - {bucket.VoucherType}";

    private static bool IsCashOrBankGroup(string? group) =>
        group is not null && (group.Equals("Cash-in-Hand", StringComparison.OrdinalIgnoreCase) || group.Equals("Cash-in-hand", StringComparison.OrdinalIgnoreCase) || group.Equals("Bank Accounts", StringComparison.OrdinalIgnoreCase));
}
