using System.Windows.Controls;
using AccountingAutomationHub.Desktop.Behaviors;
using AccountingAutomationHub.Desktop.ViewModels;

namespace AccountingAutomationHub.Desktop.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        MappingHeaderFieldsGrid.SelectedCellsChanged += (_, _) => SyncMappingFieldSelection();
    }

    private void MappingHeaderFields_SelectionChanged(object sender, SelectionChangedEventArgs e) => SyncMappingFieldSelection();

    private void SyncMappingFieldSelection()
    {
        if (DataContext is SettingsViewModel viewModel)
            viewModel.SetMappingFieldSelection(DataGridCellSelectionBehavior.GetSelectedOrCellItems<SettingsHeaderFieldRow>(MappingHeaderFieldsGrid));
    }
}
