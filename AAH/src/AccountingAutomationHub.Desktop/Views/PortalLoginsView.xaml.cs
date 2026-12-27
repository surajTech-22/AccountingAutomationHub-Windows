using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using AccountingAutomationHub.Desktop.ViewModels;

namespace AccountingAutomationHub.Desktop.Views;

public partial class PortalLoginsView : UserControl
{
    private PortalLoginsViewModel? _viewModel;
    private bool _syncingPassword;

    public PortalLoginsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Unloaded += (_, _) => UnhookViewModel();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        UnhookViewModel();
        if (e.NewValue is PortalLoginsViewModel vm)
        {
            _viewModel = vm;
            vm.PropertyChanged += OnViewModelPropertyChanged;
            SyncPasswordBoxesFromViewModel();
        }
    }

    private void UnhookViewModel()
    {
        if (_viewModel is null) return;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel = null;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PortalLoginsViewModel.GstPassword) or nameof(PortalLoginsViewModel.IncomeTaxPassword) or null)
            SyncPasswordBoxesFromViewModel();
    }

    private void SyncPasswordBoxesFromViewModel()
    {
        if (_viewModel is null || _syncingPassword) return;
        _syncingPassword = true;
        try
        {
            if (!string.Equals(GstPasswordBox.Password, _viewModel.GstPassword, StringComparison.Ordinal))
                GstPasswordBox.Password = _viewModel.GstPassword ?? string.Empty;
            if (!string.Equals(ItPasswordBox.Password, _viewModel.IncomeTaxPassword, StringComparison.Ordinal))
                ItPasswordBox.Password = _viewModel.IncomeTaxPassword ?? string.Empty;
        }
        finally
        {
            _syncingPassword = false;
        }
    }

    private void GstPasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null || _syncingPassword) return;
        _syncingPassword = true;
        try { _viewModel.GstPassword = GstPasswordBox.Password; }
        finally { _syncingPassword = false; }
    }

    private void ItPasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null || _syncingPassword) return;
        _syncingPassword = true;
        try { _viewModel.IncomeTaxPassword = ItPasswordBox.Password; }
        finally { _syncingPassword = false; }
    }

    private void PasswordReveal_Changed(object sender, RoutedEventArgs e)
    {
        if (_viewModel is { CanManagePortalCredentials: false })
        {
            GstPasswordRevealToggle.IsChecked = false;
            ItPasswordRevealToggle.IsChecked = false;
            return;
        }
        var showGst = GstPasswordRevealToggle.IsChecked == true;
        GstPasswordBox.Visibility = showGst ? Visibility.Collapsed : Visibility.Visible;
        GstPasswordRevealBox.Visibility = showGst ? Visibility.Visible : Visibility.Collapsed;
        GstPasswordRevealToggle.Content = showGst ? "Hide" : "Show";
        GstVerifiedSecretMasked.Visibility = showGst ? Visibility.Collapsed : Visibility.Visible;
        GstVerifiedSecretPlain.Visibility = showGst ? Visibility.Visible : Visibility.Collapsed;

        var showIt = ItPasswordRevealToggle.IsChecked == true;
        ItPasswordBox.Visibility = showIt ? Visibility.Collapsed : Visibility.Visible;
        ItPasswordRevealBox.Visibility = showIt ? Visibility.Visible : Visibility.Collapsed;
        ItPasswordRevealToggle.Content = showIt ? "Hide" : "Show";
        ItVerifiedSecretMasked.Visibility = showIt ? Visibility.Collapsed : Visibility.Visible;
        ItVerifiedSecretPlain.Visibility = showIt ? Visibility.Visible : Visibility.Collapsed;
    }
}
