using System.Windows.Controls;
using System.Windows.Input;
using AccountingAutomationHub.Desktop.ViewModels;

namespace AccountingAutomationHub.Desktop.Views;

public partial class BranchDivisionsView : UserControl
{
    public BranchDivisionsView()
    {
        InitializeComponent();
    }

    public bool FocusSearchBox(string? searchText = null)
    {
        if (searchText is not null)
            SearchBox.Text = searchText;
        SearchBox.Focus();
        SearchBox.SelectAll();
        return true;
    }

    private void TransactionsGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (TransactionsGrid.SelectedItem is BranchTransactionRowViewModel row &&
            DataContext is BranchDivisionsViewModel vm &&
            vm.OpenViewDetailCommand.CanExecute(row))
        {
            vm.OpenViewDetailCommand.Execute(row);
        }
    }
}
