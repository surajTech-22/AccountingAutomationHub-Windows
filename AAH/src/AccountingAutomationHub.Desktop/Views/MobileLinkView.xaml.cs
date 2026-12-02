using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using AccountingAutomationHub.Desktop.ViewModels;
using AccountingAutomationHub.Desktop.Services;

namespace AccountingAutomationHub.Desktop.Views;

public partial class MobileLinkView : UserControl
{
    public MobileLinkView()
    {
        InitializeComponent();
    }

    private void InfoButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        var message = button.Tag?.ToString()?.Trim();
        if (string.IsNullOrWhiteSpace(message)) return;
        TransientInfoPopupService.Show(button, "Information", message);
    }

    private void CopyPayload_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MobileLinkViewModel viewModel || string.IsNullOrWhiteSpace(viewModel.PayloadPreview))
            return;

        Clipboard.SetText(viewModel.PayloadPreview);
    }

    private void QueueListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (QueueListBox.SelectedItem is { } selected)
            QueueListBox.ScrollIntoView(selected);
    }

    private static T? FindVisualAncestor<T>(DependencyObject? start) where T : DependencyObject
    {
        var current = start;
        while (current is not null)
        {
            if (current is T match)
                return match;
            if (current is not Visual && current is not System.Windows.Media.Media3D.Visual3D)
                return null;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private static void CommitActiveEdits()
    {
        if (Keyboard.FocusedElement is not DependencyObject focused)
            return;

        if (focused is TextBox textBox)
            BindingOperations.GetBindingExpression(textBox, TextBox.TextProperty)?.UpdateSource();

        var combo = FindVisualAncestor<ComboBox>(focused);
        if (combo is not null)
            BindingOperations.GetBindingExpression(combo, ComboBox.TextProperty)?.UpdateSource();

        var grid = FindVisualAncestor<DataGrid>(focused);
        if (grid is not null)
        {
            grid.CommitEdit(DataGridEditingUnit.Cell, true);
            grid.CommitEdit(DataGridEditingUnit.Row, true);
        }
    }

    private void EnsureFocusInsideView()
    {
        if (Keyboard.FocusedElement is Visual focused && IsAncestorOf(focused))
            return;
        if (ReviewTabControl is not null)
            ReviewTabControl.Focus();
        else
            Focus();
    }

    private void MobileLinkView_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not MobileLinkViewModel vm)
            return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;

        if (mods == ModifierKeys.Control && key == Key.Enter)
        {
            CommitActiveEdits();
            if (vm.ConfirmAndNextCommand.CanExecute(null))
                vm.ConfirmAndNextCommand.Execute(null);
            EnsureFocusInsideView();
            e.Handled = true;
            return;
        }

        if ((mods == ModifierKeys.Alt && key == Key.R) ||
            (mods == (ModifierKeys.Control | ModifierKeys.Shift) && key == Key.R))
        {
            CommitActiveEdits();
            if (vm.RejectAndNextCommand.CanExecute(null))
                vm.RejectAndNextCommand.Execute(null);
            EnsureFocusInsideView();
            e.Handled = true;
            return;
        }

        if ((mods == ModifierKeys.Alt && (key == Key.N || key == Key.Down)) ||
            (mods == ModifierKeys.Control && key == Key.PageDown))
        {
            CommitActiveEdits();
            if (vm.NextInvoiceCommand.CanExecute(null))
                vm.NextInvoiceCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if ((mods == ModifierKeys.Alt && (key == Key.P || key == Key.Up)) ||
            (mods == ModifierKeys.Control && key == Key.PageUp))
        {
            CommitActiveEdits();
            if (vm.PrevInvoiceCommand.CanExecute(null))
                vm.PrevInvoiceCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (mods == ModifierKeys.Alt && key == Key.Left)
        {
            if (vm.PrevScanPageCommand.CanExecute(null))
                vm.PrevScanPageCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (mods == ModifierKeys.Alt && key == Key.Right)
        {
            if (vm.NextScanPageCommand.CanExecute(null))
                vm.NextScanPageCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (mods == ModifierKeys.Alt)
        {
            int? targetTab = key switch
            {
                Key.D1 or Key.NumPad1 => 0,
                Key.D2 or Key.NumPad2 => 1,
                Key.D3 or Key.NumPad3 => 2,
                Key.D4 or Key.NumPad4 => 3,
                _ => null
            };
            if (targetTab is int tabIndex && ReviewTabControl is not null)
            {
                ReviewTabControl.SelectedIndex = tabIndex;
                ReviewTabControl.Focus();
                e.Handled = true;
                return;
            }

            if (key == Key.A && ReviewTabControl is not null && ScanImageSubTabControl is not null)
            {
                ReviewTabControl.SelectedIndex = 1;
                ScanImageSubTabControl.SelectedIndex = 2;
                ScanImageSubTabControl.Focus();
                e.Handled = true;
                return;
            }

            if (key == Key.Q && QueueSearchBox is not null)
            {
                QueueSearchBox.Focus();
                QueueSearchBox.SelectAll();
                e.Handled = true;
            }
        }
    }
}
