using System.Windows;
using System.Windows.Input;
using LiveCamHost.Services;
using LiveCamHost.ViewModels;

namespace LiveCamHost;

public partial class SerialMonitorWindow : Window
{
    private readonly MainViewModel _viewModel;

    public SerialMonitorWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;

        UiScrollHelper.AttachAutoScroll(
            _viewModel.FilteredSerialMonitorEntries,
            SerialMonitorListBox,
            () => _viewModel.SerialMonitorAutoScroll,
            Dispatcher);
    }

    private async void SerialCommandBox_KeyDown(object sender, KeyEventArgs e)
    {
        await UiScrollHelper.HandleSerialInputKeyDownAsync(_viewModel, e);
    }

    private async void SerialSend_Click(object sender, RoutedEventArgs e)
    {
        await _viewModel.ExecuteSerialCommandAsync();
    }

    private async void QuickCmd_Click(object sender, RoutedEventArgs e)
    {
        await UiScrollHelper.SendQuickCommandFromSenderAsync(_viewModel, sender);
    }

    private void CopySerial_Click(object sender, RoutedEventArgs e)
    {
        UiScrollHelper.CopySerialLogToClipboard(_viewModel);
    }

    private void ClearSerial_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.ClearSerialMonitor();
    }
}
