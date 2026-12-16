using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using AccountingAutomationHub.Application.Sales;
using AccountingAutomationHub.Desktop.Models;
using AccountingAutomationHub.Infrastructure.Imports;
using AccountingAutomationHub.Infrastructure.Sales;

namespace AccountingAutomationHub.Desktop.Views;

public partial class SalesHeaderMappingWindow : Window, INotifyPropertyChanged
{
    private readonly ISalesManualImportService _manualImportService;
    private readonly string _sourcePath;
    private string _gstTreatment = "Auto - Keep Source Tax Columns";
    private string _taxColumnMode = "Single Tax Amount Column";
    private string _validationText = string.Empty;
    private string _detectionText = string.Empty;
    private string _selectedSheetName = string.Empty;
    private string _headerRowText = "1";
    private string _dataStartRowText = "2";
    private bool _suppressLayoutDefaults;
    private string _lastScannedSheet = string.Empty;
    private int _lastScannedHeaderRow;
    private bool _isB2cs;
    private bool _hasRateBuckets;
    private readonly Dictionary<string, string> _keyToDisplay = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _displayToKey = new(StringComparer.OrdinalIgnoreCase);

    public SalesHeaderMappingWindow(SalesManualInspection inspection, string gstTreatment = "AUTO", string taxColumnMode = "SINGLE")
        : this(new SalesManualImportService(), inspection.SourcePath, inspection, gstTreatment, taxColumnMode)
    {
    }

    public SalesHeaderMappingWindow(
        ISalesManualImportService manualImportService,
        string sourcePath,
        SalesManualInspection inspection,
        string gstTreatment = "AUTO",
        string taxColumnMode = "SINGLE",
        bool preserveInitialMapping = false)
    {
        _manualImportService = manualImportService;
        _sourcePath = sourcePath;

        InitializeComponent();
        DataContext = this;

        var options = new List<string> { string.Empty };
        foreach (var key in SalesManualFieldCatalog.TargetFields)
        {
            var display = SalesManualFieldCatalog.DisplayName(key);
            if (_displayToKey.ContainsKey(display))
                display = $"{display} ({key})";
            _keyToDisplay[key] = display;
            _displayToKey[display] = key;
            options.Add(display);
        }
        TargetFields = new[] { string.Empty }.Concat(SalesManualFieldCatalog.TargetFields).ToArray();
        TargetFieldOptions = options;

        ApplyInspection(inspection);

        _gstTreatment = gstTreatment.StartsWith("LOCAL", StringComparison.OrdinalIgnoreCase)
            ? GstTreatments[1]
            : gstTreatment.StartsWith("INTER", StringComparison.OrdinalIgnoreCase)
                ? GstTreatments[2]
                : GstTreatments[0];
        _taxColumnMode = taxColumnMode.StartsWith("DOUBLE", StringComparison.OrdinalIgnoreCase) ? TaxColumnModes[1] : TaxColumnModes[0];
        ValidationText = preserveInitialMapping
            ? "Loaded saved Sales format profile. Edit only what changed."
            : "Review this Sales format once. Auto GST Treatment preserves your Excel's IGST / CGST / SGST split automatically.";
    }

    public ObservableCollection<SalesHeaderMappingRow> Rows { get; } = [];
    public IReadOnlyList<string> TargetFields { get; }
    public IReadOnlyList<string> TargetFieldOptions { get; }
    public IReadOnlyList<string> AvailableSheets { get; private set; } = [];
    public IReadOnlyList<string> HiddenSheets { get; private set; } = [];
    public string HeaderSignature { get; private set; } = string.Empty;
    public IReadOnlyList<string> GstTreatments { get; } =
    [
        "Auto - Keep Source Tax Columns",
        "Local - Force CGST and SGST",
        "Interstate - Force IGST"
    ];
    public IReadOnlyList<string> TaxColumnModes { get; } = ["Single Tax Amount Column", "Double Tax Amount Columns"];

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
    public string DetectionText { get => _detectionText; private set { _detectionText = value; OnPropertyChanged(nameof(DetectionText)); } }
    public string GstTreatment { get => _gstTreatment; set { _gstTreatment = value; OnPropertyChanged(nameof(GstTreatment)); } }
    public string TaxColumnMode { get => _taxColumnMode; set { _taxColumnMode = value; OnPropertyChanged(nameof(TaxColumnMode)); } }
    public string ValidationText { get => _validationText; private set { _validationText = value; OnPropertyChanged(nameof(ValidationText)); } }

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

    public string GstTreatmentCode => GstTreatment.StartsWith("Local", StringComparison.OrdinalIgnoreCase)
        ? "LOCAL"
        : GstTreatment.StartsWith("Inter", StringComparison.OrdinalIgnoreCase)
            ? "INTERSTATE"
            : "AUTO";
    public string TaxColumnModeCode => TaxColumnMode.StartsWith("Double", StringComparison.OrdinalIgnoreCase) ? "DOUBLE" : "SINGLE";

    public event PropertyChangedEventHandler? PropertyChanged;

    private string KeyToDisplay(string key) =>
        _keyToDisplay.TryGetValue(key, out var display) ? display : SalesManualFieldCatalog.DisplayName(key);

    private string DisplayToKey(string display) =>
        _displayToKey.TryGetValue(display, out var key)
            ? key
            : SalesManualFieldCatalog.TargetFields.FirstOrDefault(item => item.Equals(display, StringComparison.OrdinalIgnoreCase)) ?? string.Empty;

    private void ApplyInspection(SalesManualInspection inspection)
    {
        _suppressLayoutDefaults = true;
        try
        {
            _isB2cs = inspection.IsB2cs || inspection.DetectedMode.Equals("B2CS", StringComparison.OrdinalIgnoreCase);
            _hasRateBuckets = inspection.HasRateBuckets;
            AvailableSheets = inspection.AvailableSheets;
            HiddenSheets = inspection.HiddenSheets;
            OnPropertyChanged(nameof(AvailableSheets));
            OnPropertyChanged(nameof(HiddenSheets));

            SelectedSheetName = inspection.SheetName;
            HeaderRowText = Math.Max(1, inspection.HeaderRow).ToString(CultureInfo.InvariantCulture);
            DataStartRowText = Math.Max(Math.Max(1, inspection.HeaderRow) + 1, inspection.DataStartRow).ToString(CultureInfo.InvariantCulture);
            HeaderSignature = inspection.HeaderSignature;
            var unmappedImportantList = (inspection.UnmappedImportantHeaders ?? [])
                .Where(header => !string.IsNullOrWhiteSpace(header))
                .ToArray();
            var unmappedImportantSet = new HashSet<string>(
                unmappedImportantList,
                StringComparer.OrdinalIgnoreCase);
            DetectionText = !string.IsNullOrWhiteSpace(inspection.DetectionMessage)
                ? inspection.DetectionMessage
                : "Review detected headers and sample values before importing.";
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
                var builtIn = SalesManualFieldCatalog.ResolveBuiltInOnly(header);
                Rows.Add(new SalesHeaderMappingRow
                {
                    KeyToDisplay = KeyToDisplay,
                    DisplayToKey = DisplayToKey,
                    SourceColumn = ImportHeaderMappingCatalog.GetExcelColumnLabel(index + 1),
                    SourceHeader = header,
                    SampleValue = sample ?? string.Empty,
                    TargetField = target ?? string.Empty,
                    Rule = string.IsNullOrWhiteSpace(target)
                        ? unmappedImportantSet.Contains(header)
                            ? "Important GST / POS column — select a field before importing"
                            : "Unmapped — choose a field only if this column is needed"
                        : target.Equals(builtIn, StringComparison.OrdinalIgnoreCase)
                            ? "Existing built-in mapping"
                            : "Saved / global mapping"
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
        if (AvailableSheets.Count > 0 && string.IsNullOrWhiteSpace(SelectedSheetName))
        {
            ValidationText = "Choose the worksheet containing the Sales Register.";
            return false;
        }
        if (headerRow <= 0)
        {
            ValidationText = "Header Row must be a positive row number.";
            return false;
        }
        if (dataStartRow <= headerRow)
        {
            ValidationText = "Data Start Row must be below Header Row.";
            return false;
        }
        return true;
    }

    private bool RescanSelection(bool showSuccess = true)
    {
        if (string.IsNullOrWhiteSpace(_sourcePath)) return true;
        if (!ValidateLayout(out var headerRow, out var dataStartRow)) return false;

        try
        {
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
                    : $"Headers rebuilt from '{inspection.SheetName}' row {inspection.HeaderRow:N0}. Map required columns and click Import.";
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
        if (string.IsNullOrWhiteSpace(_sourcePath) || AvailableSheets.Count == 0) return false;
        if (!ValidateLayout(out var headerRow, out _)) return true;
        return !string.Equals(_lastScannedSheet, SelectedSheetName, StringComparison.OrdinalIgnoreCase) ||
               _lastScannedHeaderRow != headerRow;
    }

    private bool ValidateMapping()
    {
        if (!ValidateLayout(out _, out _)) return false;

        var targets = Rows.Select(row => row.TargetField).Where(value => !string.IsNullOrWhiteSpace(value)).ToArray();
        var duplicate = targets.GroupBy(value => value, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
        {
            ValidationText = $"'{KeyToDisplay(duplicate.Key)}' is mapped more than once. Keep only the intended source column.";
            return false;
        }
        var set = targets.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!set.Contains("DocumentDate")) { ValidationText = "Map Invoice / Note Date before importing."; return false; }
        if (!set.Contains("DocumentNumber") && !_isB2cs) { ValidationText = "Map Invoice / Note Number before importing."; return false; }
        if (!set.Contains("DocumentValue") && !set.Contains("TaxableValue") && !set.Contains("ItemAmount") && !_hasRateBuckets)
        {
            ValidationText = "Map at least one amount field: Invoice Value, Taxable Value or Item Amount.";
            return false;
        }
        ValidationText = "Mapping is valid. Optional fields are imported only when present.";
        return true;
    }

    private static int? ParsePositive(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) && result > 0
            ? result
            : null;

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
    private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; Close(); }
    private void OnPropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
