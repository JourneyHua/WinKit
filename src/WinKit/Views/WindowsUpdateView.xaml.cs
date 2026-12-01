using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using WinKit.ViewModels;

namespace WinKit.Views;

public partial class WindowsUpdateView : UserControl
{
    public WindowsUpdateView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is INotifyPropertyChanged oldModel)
                PropertyChangedEventManager.RemoveHandler(oldModel, UpdateSizeColumn, nameof(WindowsUpdateViewModel.HasInstalledSizes));
            if (e.NewValue is INotifyPropertyChanged newModel)
                PropertyChangedEventManager.AddHandler(newModel, UpdateSizeColumn, nameof(WindowsUpdateViewModel.HasInstalledSizes));
            UpdateSizeColumn(this, new PropertyChangedEventArgs(nameof(WindowsUpdateViewModel.HasInstalledSizes)));
        };
    }

    private void UpdateSizeColumn(object? sender, PropertyChangedEventArgs e)
        => SizeColumn.Visibility = DataContext is WindowsUpdateViewModel { HasInstalledSizes: true }
            ? Visibility.Visible : Visibility.Collapsed;
}
