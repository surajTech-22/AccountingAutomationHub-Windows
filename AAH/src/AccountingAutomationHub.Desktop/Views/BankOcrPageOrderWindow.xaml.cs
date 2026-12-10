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

    public string FilePath { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public string ScanLabel { get; init; } = string.Empty;
    public string FileKindBadge { get; init; } = "IMG";
    public ImageSource? Thumbnail { get; init; }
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
    }
}
