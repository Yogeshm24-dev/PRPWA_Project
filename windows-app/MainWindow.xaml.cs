using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using LiveCamHost.Models;
using LiveCamHost.Services;
using LiveCamHost.ViewModels;

namespace LiveCamHost;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private SerialMonitorWindow? _serialWindow;

    public MainWindow()
    {
        InitializeComponent();
        _viewModel = new MainViewModel(Dispatcher);
        DataContext = _viewModel;

        UiScrollHelper.AttachAutoScroll(
            _viewModel.LogLines,
            LogListBox,
            () => true,
            Dispatcher);

        UiScrollHelper.IsolateBringIntoView(EpisodesGrid);

        UiScrollHelper.AttachAutoScroll(
            _viewModel.FilteredSerialMonitorEntries,
            SerialMonitorListBox,
            () => _viewModel.SerialMonitorAutoScroll,
            Dispatcher);

        Loaded += async (_, _) => await _viewModel.InitializeAsync();
        Closing += MainWindow_Closing;
    }

    private async void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        _serialWindow?.Close();
        await _viewModel.DisposeAsync();
    }

    private void ToggleSimpleView_Click(object sender, RoutedEventArgs e) => _viewModel.IsSimpleView = true;
    private void ToggleDetailedView_Click(object sender, RoutedEventArgs e) => _viewModel.IsSimpleView = false;

    private async void ToggleHost_Click(object sender, RoutedEventArgs e) => await _viewModel.ToggleHostServerAsync();
    private async void ToggleStream_Click(object sender, RoutedEventArgs e) => await _viewModel.ToggleStreamPauseAsync();
    private void OpenWebpage_Click(object sender, RoutedEventArgs e) => _viewModel.OpenWebpageInBrowser();
    private void CopyUrl_Click(object sender, RoutedEventArgs e) => _viewModel.CopyShareUrl();
    private void Snapshot_Click(object sender, RoutedEventArgs e) => _viewModel.SaveSnapshot();
    private async void SortNow_Click(object sender, RoutedEventArgs e) => await _viewModel.SortNowAsync();

    private void OpenSerialMonitorWindow_Click(object sender, RoutedEventArgs e)
    {
        if (_serialWindow is { IsVisible: true })
        {
            if (_serialWindow.WindowState == WindowState.Minimized)
            {
                _serialWindow.WindowState = WindowState.Normal;
            }
            _serialWindow.Activate();
            return;
        }

        _serialWindow = new SerialMonitorWindow(_viewModel) { Owner = this };
        _serialWindow.Closed += (_, _) => _serialWindow = null;
        _serialWindow.Show();
    }

    private void SelectSerialTab_Click(object sender, RoutedEventArgs e) => _viewModel.IsSerialMonitorTab = true;
    private void SelectLogsTab_Click(object sender, RoutedEventArgs e) => _viewModel.IsSerialMonitorTab = false;

    private async void SerialCommandBox_KeyDown(object sender, KeyEventArgs e)
    {
        await UiScrollHelper.HandleSerialInputKeyDownAsync(_viewModel, e);
    }

    private async void SerialSend_Click(object sender, RoutedEventArgs e)
    {
        await _viewModel.ExecuteSerialCommandAsync();
    }

    private async void SerialQuickCmd_Click(object sender, RoutedEventArgs e)
    {
        await UiScrollHelper.SendQuickCommandFromSenderAsync(_viewModel, sender);
    }

    private void CopySerial_Click(object sender, RoutedEventArgs e)
    {
        UiScrollHelper.CopySerialLogToClipboard(_viewModel);
    }

    private void ClearSerial_Click(object sender, RoutedEventArgs e) => _viewModel.ClearSerialMonitor();

    private void InnerScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        UiScrollHelper.BubbleMouseWheelToParent(sender, e);
    }

    private async void ApplyNames_Click(object sender, RoutedEventArgs e) => await _viewModel.ApplyHostNamesAsync();
    private async void ApplyCamParams_Click(object sender, RoutedEventArgs e) => await _viewModel.ApplyCameraParametersAsync();
    private async void ApplySecurity_Click(object sender, RoutedEventArgs e) => await _viewModel.ApplySecurityAsync();

    private async void RefreshPorts_Click(object sender, RoutedEventArgs e) => await _viewModel.RefreshDevicesAndAutoConnectAsync();
    private async void ConnectUsb_Click(object sender, RoutedEventArgs e) => await _viewModel.ConnectEspSerialAsync();
    private async void DisconnectUsb_Click(object sender, RoutedEventArgs e) => await _viewModel.DisconnectEspSerialAsync();
    private async void ResetEsp_Click(object sender, RoutedEventArgs e) => await _viewModel.ResetEspAsync();
    private async void ProbeChip_Click(object sender, RoutedEventArgs e) => await _viewModel.ProbeEspChipAsync();
    private async void FlashFirmware_Click(object sender, RoutedEventArgs e) => await _viewModel.FlashGatewayFirmwareAsync();
    private void SwitchToWindowsCam_Click(object sender, RoutedEventArgs e) => _viewModel.SwitchToWindowsUsbCamera();

    private async void JogNeg10_Click(object sender, RoutedEventArgs e) => await _viewModel.JogAsync(-10);
    private async void JogNeg1_Click(object sender, RoutedEventArgs e) => await _viewModel.JogAsync(-1);
    private async void JogPos1_Click(object sender, RoutedEventArgs e) => await _viewModel.JogAsync(1);
    private async void JogPos10_Click(object sender, RoutedEventArgs e) => await _viewModel.JogAsync(10);

    private async void SaveDry_Click(object sender, RoutedEventArgs e) => await _viewModel.SaveBinAsync(0);
    private async void SaveWet_Click(object sender, RoutedEventArgs e) => await _viewModel.SaveBinAsync(1);
    private async void SaveMetal_Click(object sender, RoutedEventArgs e) => await _viewModel.SaveBinAsync(2);

    private async void GotoDry_Click(object sender, RoutedEventArgs e) => await _viewModel.GotoBinAsync(0);
    private async void GotoWet_Click(object sender, RoutedEventArgs e) => await _viewModel.GotoBinAsync(1);
    private async void GotoMetal_Click(object sender, RoutedEventArgs e) => await _viewModel.GotoBinAsync(2);

    private async void OpenLid_Click(object sender, RoutedEventArgs e) => await _viewModel.SetLidOpenAsync(true);
    private async void CloseLid_Click(object sender, RoutedEventArgs e) => await _viewModel.SetLidOpenAsync(false);
    private async void RainBaseline_Click(object sender, RoutedEventArgs e) => await _viewModel.CaptureRainBaselineAsync();
    private async void ToggleMonitor_Click(object sender, RoutedEventArgs e) => await _viewModel.ToggleMonitorAsync();
    private async void ResetBins_Click(object sender, RoutedEventArgs e) => await _viewModel.ResetBinsAsync();

    private void CaptureCamBaseline_Click(object sender, RoutedEventArgs e) => _viewModel.CaptureEmptyCamBaseline();
    private void AnalyzeFrameNow_Click(object sender, RoutedEventArgs e) => _viewModel.AnalyzeCurrentFrameDryRun();

    private void TrainReplay_Click(object sender, RoutedEventArgs e) => _viewModel.TrainReplayNow();
    private void ResetRl_Click(object sender, RoutedEventArgs e) => _viewModel.ResetRlPolicy();
    private async void SyncGitRl_Click(object sender, RoutedEventArgs e) => await _viewModel.SyncRlGitAsync();

    private void FeedbackCorrect_Click(object sender, RoutedEventArgs e) => _viewModel.MarkSelectedEpisodeCorrect();
    private void FeedbackDry_Click(object sender, RoutedEventArgs e) => _viewModel.CorrectSelectedEpisode(WasteClass.Dry);
    private void FeedbackWet_Click(object sender, RoutedEventArgs e) => _viewModel.CorrectSelectedEpisode(WasteClass.Wet);
    private void FeedbackMetal_Click(object sender, RoutedEventArgs e) => _viewModel.CorrectSelectedEpisode(WasteClass.Metal);

    private void ClearLogs_Click(object sender, RoutedEventArgs e) => _viewModel.ClearLogs();
}
