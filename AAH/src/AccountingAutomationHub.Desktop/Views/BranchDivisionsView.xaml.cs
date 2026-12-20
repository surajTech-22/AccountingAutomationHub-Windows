using System.Windows.Controls;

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
}
