using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AccountingAutomationHub.Desktop.Views;

public sealed class BankOcrPageOrderItem : INotifyPropertyChanged
{
    private int _orderIndex;
    private bool _include = true;
    private string _filePath = string.Empty;
    private string _fileName = string.Empty;
    private ImageSource? _thumbnail;

    public int OrderIndex
    {
        get => _orderIndex;
        set
        {
            if (_orderIndex == value) return;
            _orderIndex = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PageBadge));
        }
    }

    public bool Include
    {
        get => _include;
        set
        {
            if (_include == value) return;
            _include = value;
            OnPropertyChanged();
        }
    }

    public string FilePath
    {
        get => _filePath;
        set
        {
            if (string.Equals(_filePath, value, StringComparison.Ordinal)) return;
            _filePath = value ?? string.Empty;
            OnPropertyChanged();
        }
    }

    public string FileName
    {
        get => _fileName;
        set
        {
            if (string.Equals(_fileName, value, StringComparison.Ordinal)) return;
            _fileName = value ?? string.Empty;
            OnPropertyChanged();
        }
    }

    public string ScanLabel { get; init; } = string.Empty;
    public string FileKindBadge { get; init; } = "IMG";

    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (ReferenceEquals(_thumbnail, value)) return;
            _thumbnail = value;
            OnPropertyChanged();
        }
    }

    public string PageBadge => $"Page {OrderIndex}";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public partial class BankOcrPageOrderWindow : Window
{
    public ObservableCollection<BankOcrPageOrderItem> Items { get; } = [];
    public IReadOnlyList<string> OrderedIncludedPaths { get; private set; } = [];

    public BankOcrPageOrderWindow(IEnumerable<(string FilePath, string ScanLabel)> pages)
    {
        InitializeComponent();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var idx = 1;
        foreach (var (filePath, scanLabel) in pages)
        {
            if (string.IsNullOrWhiteSpace(filePath)) continue;
            var full = Path.GetFullPath(filePath);
            if (!seen.Add(full)) continue;

            var ext = Path.GetExtension(full).ToLowerInvariant();
            var isPdf = ext == ".pdf";
            Items.Add(new BankOcrPageOrderItem
            {
                OrderIndex = idx++,
                FilePath = full,
                FileName = Path.GetFileName(full),
                ScanLabel = scanLabel ?? string.Empty,
                FileKindBadge = isPdf ? "PDF" : "IMG",
                Thumbnail = isPdf ? null : TryLoadThumbnail(full),
                Include = true
            });
        }

        PagesListBox.ItemsSource = Items;
        if (Items.Count > 0) PagesListBox.SelectedIndex = 0;
        RefreshUiState();
    }

    public static IReadOnlyList<string> BuildOrderedIncludedPaths(IEnumerable<BankOcrPageOrderItem> items) =>
        items
            .Where(item => item.Include && !string.IsNullOrWhiteSpace(item.FilePath))
            .Select(item => item.FilePath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static ImageSource? TryLoadThumbnail(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.UriSource = new Uri(path, UriKind.Absolute);
            bitmap.DecodePixelWidth = 100;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    private void MoveUp_Click(object sender, RoutedEventArgs e)
    {
        var idx = PagesListBox.SelectedIndex;
        if (idx <= 0 || idx >= Items.Count) return;
        Items.Move(idx, idx - 1);
        Reindex();
        PagesListBox.SelectedIndex = idx - 1;
        RefreshUiState();
    }

    private void MoveDown_Click(object sender, RoutedEventArgs e)
    {
        var idx = PagesListBox.SelectedIndex;
        if (idx < 0 || idx >= Items.Count - 1) return;
        Items.Move(idx, idx + 1);
        Reindex();
        PagesListBox.SelectedIndex = idx + 1;
        RefreshUiState();
    }

    private void IncludeAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in Items) item.Include = true;
        RefreshUiState();
    }

    private void ExcludeAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in Items) item.Include = false;
        RefreshUiState();
    }

    private void IncludeCheckBox_Changed(object sender, RoutedEventArgs e) => RefreshUiState();

    private void PagesListBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) =>
        RefreshUiState();

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        OrderedIncludedPaths = [];
        DialogResult = false;
    }

    private void Send_Click(object sender, RoutedEventArgs e)
    {
        OrderedIncludedPaths = BuildOrderedIncludedPaths(Items);
        DialogResult = OrderedIncludedPaths.Count > 0;
    }

    private void Reindex()
    {
        for (var i = 0; i < Items.Count; i++)
            Items[i].OrderIndex = i + 1;
    }

    private void RefreshUiState()
    {
        var included = Items.Count(x => x.Include);
        SelectionSummaryText.Text = $"{included} of {Items.Count} page(s) selected for Bank OCR";
        SendButton.IsEnabled = included > 0;
        var idx = PagesListBox.SelectedIndex;
        MoveUpButton.IsEnabled = idx > 0;
        MoveDownButton.IsEnabled = idx >= 0 && idx < Items.Count - 1;
        var selectedItem = idx >= 0 && idx < Items.Count ? Items[idx] : null;
        RotateButton.IsEnabled = selectedItem is not null &&
                                 !selectedItem.FileKindBadge.Equals("PDF", StringComparison.OrdinalIgnoreCase);
    }

    private void RotateClockwise_Click(object sender, RoutedEventArgs e)
    {
        if (PagesListBox.SelectedItem is not BankOcrPageOrderItem item) return;
        if (item.FileKindBadge.Equals("PDF", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            var rotatedDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Accounting Automation Hub", "BankOCR", "Rotated");
            Directory.CreateDirectory(rotatedDir);
            var ext = Path.GetExtension(item.FilePath).ToLowerInvariant();
            var isPng = ext == ".png";
            var outPath = Path.Combine(rotatedDir, $"{Guid.NewGuid():N}{(isPng ? ".png" : ".jpg")}");

            var src = new BitmapImage();
            src.BeginInit();
            src.UriSource = new Uri(item.FilePath, UriKind.Absolute);
            src.CacheOption = BitmapCacheOption.OnLoad;
            src.EndInit();
            src.Freeze();

            var transformed = new TransformedBitmap(src, new RotateTransform(90));
            transformed.Freeze();
            BitmapEncoder encoder = isPng ? new PngBitmapEncoder() : new JpegBitmapEncoder { QualityLevel = 95 };
            encoder.Frames.Add(BitmapFrame.Create(transformed));
            using (var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None))
                encoder.Save(fs);

            item.FilePath = outPath;
            item.Thumbnail = TryLoadThumbnail(outPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not rotate page image: {ex.Message}", "Rotate Page", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
