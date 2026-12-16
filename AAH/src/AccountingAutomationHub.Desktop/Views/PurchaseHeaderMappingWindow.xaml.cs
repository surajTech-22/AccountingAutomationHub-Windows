using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using AccountingAutomationHub.Application.Purchases;
using AccountingAutomationHub.Desktop.Models;
using AccountingAutomationHub.Domain.Purchases;
using AccountingAutomationHub.Infrastructure.Imports;

namespace AccountingAutomationHub.Desktop.Views;

public partial class PurchaseHeaderMappingWindow : Window, INotifyPropertyChanged
{
    private readonly IPurchaseManualImportService _manualImportService;
    private readonly string _sourcePath;
    private string _validationText = string.Empty;
    private string _detectionText = string.Empty;
    private string _selectedSheetName = string.Empty;
    private string _headerRowText = "1";
    private string _dataStartRowText = "2";
    private bool _suppressLayoutDefaults;
    private string _lastScannedSheet = string.Empty;
    private int _lastScannedHeaderRow;
    private string _gstTreatment = PurchaseTreatmentPolicy.NotShownInTwoB;
    private readonly Dictionary<string, string> _keyToDisplay = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _displayToKey = new(StringComparer.OrdinalIgnoreCase);

    public PurchaseHeaderMappingWindow(
        IPurchaseManualImportService manualImportService,
        string sourcePath,
        PurchaseManualInspection inspection,
        string gstTreatment = PurchaseTreatmentPolicy.NotShownInTwoB,
        bool preserveInitialMapping = false)
    {
        _manualImportService = manualImportService;
        _sourcePath = sourcePath;

        InitializeComponent();
        DataContext = this;
        GstTreatment = PurchaseTreatmentPolicy.NormalizePurchaseTreatment(gstTreatment);
        var fields = ImportHeaderMappingCatalog.GetFields(ImportHeaderMappingCatalog.Purchase);
        var options = new List<string> { string.Empty };
        foreach (var field in fields)
        {
            var display = field.DisplayName;
            if (_displayToKey.ContainsKey(display))
                display = $"{display} ({field.Key})";
            _keyToDisplay[field.Key] = display;
            _displayToKey[display] = field.Key;
            options.Add(display);
        }
        TargetFields = new[] { string.Empty }
            .Concat(fields.Select(field => field.Key))
            .ToArray();
        TargetFieldOptions = options;

        ApplyInspection(inspection);
        ValidationText = preserveInitialMapping
            ? "Loaded saved Purchase format profile. Edit only what changed."
            : "Review this Purchase format once. Type in any target field box to search readable AAH Purchase headers. Confirmed mappings are saved once the import succeeds.";
    }

    public ObservableCollection<SalesHeaderMappingRow> Rows { get; } = [];
    public IReadOnlyList<string> TargetFields { get; }
    public IReadOnlyList<string> TargetFieldOptions { get; }
    public IReadOnlyList<string> AvailableSheets { get; private set; } = [];
    public IReadOnlyList<string> HiddenSheets { get; private set; } = [];
    public string HeaderSignature { get; private set; } = string.Empty;
    public IReadOnlyList<string> GstTreatmentOptions { get; } =
    [
        PurchaseTreatmentPolicy.NotShownInTwoB,
        PurchaseTreatmentPolicy.ShownInTwoB,
        PurchaseTreatmentPolicy.GstIncludedInCost
    ];

    public string GstTreatment
    {
        get => _gstTreatment;
        set
        {
            var normalized = PurchaseTreatmentPolicy.NormalizePurchaseTreatment(value);
            if (_gstTreatment.Equals(normalized, StringComparison.OrdinalIgnoreCase)) return;
            _gstTreatment = normalized;
            OnPropertyChanged(nameof(GstTreatment));
        }
    }


    public IReadOnlyDictionary<string, string> Mapping
    {
        get
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in Rows)
            {
                if (!string.IsNullOrWhiteSpace(row.SourceHeader))
                    result[row.SourceHeader] = row.TargetField ?? string.Empty;
            }
            return result;
        }
    }

    private string KeyToDisplay(string key) =>
        _keyToDisplay.TryGetValue(key, out var display)
            ? display
            : ImportHeaderMappingCatalog.FindField(ImportHeaderMappingCatalog.Purchase, key)?.DisplayName ?? key;

    private string DisplayToKey(string display) =>
        _displayToKey.TryGetValue(display, out var key)
            ? key
            : TargetFields.FirstOrDefault(item => item.Equals(display, StringComparison.OrdinalIgnoreCase)) ?? string.Empty;

    public string SelectedSheetName
    {
        get => _selectedSheetName;
        set
        {
            if (string.Equals(_selectedSheetName, value, StringComparison.Ordinal)) return;
            _selectedSheetName = value ?? string.Empty;
            OnPropertyChanged(nameof(SelectedSheetName));
        }
    }

    public string HeaderRowText
    {
        get => _headerRowText;
        set
        {
            var oldHeader = ParsePositive(_headerRowText);
            var dataWasDefault = oldHeader.HasValue && ParsePositive(_dataStartRowText) == oldHeader.Value + 1;
            _headerRowText = value ?? string.Empty;
            OnPropertyChanged(nameof(HeaderRowText));

            if (_suppressLayoutDefaults) return;
            var newHeader = ParsePositive(_headerRowText);
            if (newHeader.HasValue && (string.IsNullOrWhiteSpace(_dataStartRowText) || dataWasDefault))
                DataStartRowText = (newHeader.Value + 1).ToString(CultureInfo.InvariantCulture);
        }
    }

    public string DataStartRowText
    {
        get => _dataStartRowText;
        set
        {
            _dataStartRowText = value ?? string.Empty;
            OnPropertyChanged(nameof(DataStartRowText));
        }
    }

    public int HeaderRow => ParsePositive(HeaderRowText) ?? 0;
    public int DataStartRow => ParsePositive(DataStartRowText) ?? 0;

    public string DetectionText
    {
        get => _detectionText;
        private set
        {
            _detectionText = value;
            OnPropertyChanged(nameof(DetectionText));
        }
    }

    public string ValidationText
    {
        get => _validationText;
        private set
        {
            _validationText = value;
            OnPropertyChanged(nameof(ValidationText));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void ApplyInspection(PurchaseManualInspection inspection)
    {
        _suppressLayoutDefaults = true;
        try
        {
            AvailableSheets = inspection.AvailableSheets;
            HiddenSheets = inspection.HiddenSheets;
            OnPropertyChanged(nameof(AvailableSheets));
            OnPropertyChanged(nameof(HiddenSheets));

            SelectedSheetName = inspection.SheetName;
            HeaderRowText = Math.Max(1, inspection.HeaderRow).ToString(CultureInfo.InvariantCulture);
            DataStartRowText = Math.Max(inspection.HeaderRow + 1, inspection.DataStartRow).ToString(CultureInfo.InvariantCulture);
            HeaderSignature = inspection.HeaderSignature;
            var unmappedImportantList = (inspection.UnmappedImportantHeaders ?? [])
                .Where(header => !string.IsNullOrWhiteSpace(header))
                .ToArray();
            var unmappedImportantSet = new HashSet<string>(
                unmappedImportantList,
                StringComparer.OrdinalIgnoreCase);
            DetectionText = inspection.DetectionMessage +
                            (inspection.SelectedSheetIsHidden
                                ? " The selected worksheet is hidden in Excel; saving this profile explicitly authorizes this exact sheet for future Manual and Auto Import."
                                : string.Empty);
            if (unmappedImportantList.Length > 0)
            {
                ValidationText =
                    $"Unmapped GST/POS column(s): {string.Join(", ", unmappedImportantList)}. " +
                    "Map these columns before importing so GST taxes and Place of Supply import accurately.";
            }

            Rows.Clear();
            for (var index = 0; index < inspection.Headers.Count; index++)
            {
                var header = inspection.Headers[index];
                if (string.IsNullOrWhiteSpace(header)) continue;

                inspection.SuggestedMapping.TryGetValue(header, out var target);
                inspection.SampleValues.TryGetValue(header, out var sample);
                var builtIn = ImportHeaderMappingCatalog.ResolveBuiltIn(ImportHeaderMappingCatalog.Purchase, header);

                Rows.Add(new SalesHeaderMappingRow
                {
                    KeyToDisplay = KeyToDisplay,
                    DisplayToKey = DisplayToKey,
                    SourceColumn = ExcelColumnName(index + 1),
                    SourceHeader = header,
                    SampleValue = sample ?? string.Empty,
                    TargetField = target ?? string.Empty,
                    Rule = string.IsNullOrWhiteSpace(target)
                        ? unmappedImportantSet.Contains(header)
                            ? "Important GST / POS column — select a field before importing"
                            : "Unmapped — choose a field only if this column is needed"
                        : target.Equals(builtIn, StringComparison.OrdinalIgnoreCase)
                            ? "Detected from this header name"
                            : "Saved / global Purchase profile"
                });
            }

            _lastScannedSheet = inspection.SheetName;
            _lastScannedHeaderRow = inspection.HeaderRow;
        }
        finally
        {
            _suppressLayoutDefaults = false;
        }
    }

    private bool ValidateLayout(out int headerRow, out int dataStartRow)
    {
        headerRow = ParsePositive(HeaderRowText) ?? 0;
        dataStartRow = ParsePositive(DataStartRowText) ?? 0;
        if (string.IsNullOrWhiteSpace(SelectedSheetName))
        {
            ValidationText = "Choose the worksheet containing the Purchase Register.";
            return false;
        }
        if (headerRow <= 0)
        {
            ValidationText = "Header Row must be a positive row number.";
            return false;
        }
        if (dataStartRow <= headerRow)
        {
            ValidationText = "Data Start Row must be below Header Row. It defaults to Header Row + 1, but you can move it further down.";
            return false;
        }
        return true;
    }

    private bool RescanSelection(bool showSuccess = true)
    {
        if (!ValidateLayout(out var headerRow, out var dataStartRow)) return false;

        try
        {
            // Rescan means reset from the exact selected source row. It deliberately does
            // not merge old mappings or the edits currently shown in the grid.
            var inspection = _manualImportService.Inspect(
                _sourcePath,
                savedMapping: null,
                sheetName: SelectedSheetName,
                headerRow: headerRow,
                dataStartRow: dataStartRow);
            ApplyInspection(inspection);

            if (showSuccess)
            {
                ValidationText = inspection.IsComplete
                    ? $"Headers rebuilt from '{inspection.SheetName}' row {inspection.HeaderRow:N0}; data starts at row {inspection.DataStartRow:N0}."
                    : $"Headers rebuilt from '{inspection.SheetName}' row {inspection.HeaderRow:N0}. Unknown columns are blank; map only the fields you need.";
            }
            return true;
        }
        catch (Exception exception)
        {
            ValidationText = exception.Message;
            return false;
        }
    }

    private bool LayoutChangedSinceScan()
    {
        if (!ValidateLayout(out var headerRow, out var dataStartRow)) return true;
        // Data Start Row changes where invoice rows begin, not what the header means.
        // Do not erase the user's mapping just because they move the first data row.
        // Worksheet/Header Row changes still require a fresh rescan.
        return !string.Equals(_lastScannedSheet, SelectedSheetName, StringComparison.OrdinalIgnoreCase) ||
               _lastScannedHeaderRow != headerRow;
    }

    private bool ValidateMapping()
    {
        if (!ValidateLayout(out _, out _)) return false;

        var targets = Rows.Select(row => row.TargetField)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToArray();
        var duplicate = targets.GroupBy(value => value, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
        {
            ValidationText = $"'{KeyToDisplay(duplicate.Key)}' is mapped more than once. Keep only the intended source column.";
            return false;
        }

        var set = targets.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!set.Contains("InvoiceDate") && !set.Contains("NoteDate"))
        {
            ValidationText = "Map Invoice Date or Debit Note Date before importing.";
            return false;
        }
        if (!set.Contains("InvoiceNo") && !set.Contains("NoteNo"))
        {
            ValidationText = "Map Invoice Number or Debit Note Number before importing.";
            return false;
        }
        if (!set.Contains("SupplierName") && !set.Contains("GSTIN"))
        {
            ValidationText = "Map Supplier Name or Supplier GSTIN before importing.";
            return false;
        }
        if (!set.Contains("InvoiceValue") && !set.Contains("TaxableValue") && !set.Contains("ItemAmount") && !set.Contains("NoteValue"))
        {
            ValidationText = "Map at least one amount field: Invoice Value, Taxable Value, Item Amount or Debit Note Value.";
            return false;
        }

        ValidationText = $"Mapping is valid. Header row {HeaderRow:N0}; data starts at row {DataStartRow:N0}; default GST Treatment is '{GstTreatment}'. This exact profile will be shared by Manual Import and Auto Import.";
        return true;
    }

    private static int? ParsePositive(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) && result > 0
            ? result
            : null;

    private static string ExcelColumnName(int column)
    {
        if (column <= 0) return string.Empty;
        var value = column;
        var result = string.Empty;
        while (value > 0)
        {
            value--;
            result = (char)('A' + value % 26) + result;
            value /= 26;
        }
        return result;
    }

    private void Sheet_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressLayoutDefaults || !IsLoaded || string.IsNullOrWhiteSpace(SelectedSheetName)) return;
        RescanSelection(showSuccess: false);
    }

    private void Rescan_Click(object sender, RoutedEventArgs e) => RescanSelection();
    private void Validate_Click(object sender, RoutedEventArgs e) => ValidateMapping();

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        if (LayoutChangedSinceScan() && !RescanSelection()) return;
        if (!ValidateMapping()) return;
        DialogResult = true;
        Close();
    }

    private void ClearMapping_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: SalesHeaderMappingRow row })
            row.TargetField = string.Empty;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnPropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
