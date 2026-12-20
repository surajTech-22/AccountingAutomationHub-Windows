using System.Windows.Controls;
using AccountingAutomationHub.Desktop.ViewModels;

namespace AccountingAutomationHub.Desktop.Views;

public partial class LedgerVerificationView : UserControl
{
    public LedgerVerificationView()
    {
        InitializeComponent();
    }

    public bool FocusSearchBox(string? searchText = null)
    {
        TextBox? target = null;

        if (DataContext is LedgerVerificationViewModel { IsActionModalOpen: true })
        {
            if (CounterLedgerSearchBox is { IsVisible: true, IsEnabled: true, IsReadOnly: false })
                target = CounterLedgerSearchBox;
        }
        else if (LineSearchBox is { IsVisible: true, IsEnabled: true, IsReadOnly: false })
        {
            target = LineSearchBox;
        }
        else if (PartySearchBox is { IsVisible: true, IsEnabled: true, IsReadOnly: false })
        {
            target = PartySearchBox;
        }

        if (target is null)
            return false;

        if (searchText is not null)
            target.Text = searchText;

        target.Focus();
        target.SelectAll();
        return true;
    }
}
