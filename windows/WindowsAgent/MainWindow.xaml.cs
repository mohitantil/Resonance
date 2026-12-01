using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace WindowsAgent;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    private readonly ClipboardListener _clipboardListener;
    private readonly ObservableCollection<ClipboardDisplayItem> _clipboardItems = new();
    private readonly ObservableCollection<TransferDisplayItem> _transferItems = new();
    private readonly ObservableCollection<AvailableDeviceDisplayItem> _availableDevices = new();
    private readonly ObservableCollection<TrustedDeviceDisplayItem> _trustedDevices = new();

    private PeerApprovalRequest? _pendingApproval;
    private System.Windows.Threading.DispatcherTimer? _snackbarTimer;

    private static readonly SolidColorBrush BrushGreen       = CreateFrozenBrush(0xA6, 0xE3, 0xA1);
    private static readonly SolidColorBrush BrushYellow      = CreateFrozenBrush(0xF9, 0xE2, 0xAF);
    private static readonly SolidColorBrush BrushRed         = CreateFrozenBrush(0xF3, 0x8B, 0xA8);
    private static readonly SolidColorBrush BrushBlue        = CreateFrozenBrush(0x89, 0xB4, 0xFA);
    private static readonly SolidColorBrush BrushMuted       = CreateFrozenBrush(0xA6, 0xAD, 0xC8);
    private static readonly SolidColorBrush BrushTabActive   = CreateFrozenBrush(0x45, 0x47, 0x5A);
    private static readonly SolidColorBrush BrushTabInactive = CreateFrozenBrush(0x31, 0x32, 0x44);

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public MainWindow()
    {
        InitializeComponent();

        _clipboardListener = new ClipboardListener();
        ClipboardList.ItemsSource = _clipboardItems;
        TransfersList.ItemsSource = _transferItems;
        AvailableDevicesList.ItemsSource = _availableDevices;
        TrustedDevicesList.ItemsSource = _trustedDevices;

        ActiveTransfersList.ItemsSource = App.TransferQueue.Items;
        App.TransferQueue.ActiveStateChanged += hasActive =>
            Dispatcher.BeginInvoke(() =>
                ActiveTransfersPanel.Visibility = hasActive ? Visibility.Visible : Visibility.Collapsed);
        App.TransferQueue.StatusChanged += OnStatusChanged;

        DownloadPathText.Text = App.StorageSettings.DownloadFolder;

        App.SyncEngine.StatusChanged += OnStatusChanged;
        App.Monitor.StatusChanged += OnStatusChanged;
        App.SyncEngine.ClipboardReceived += OnClipboardReceived;

        App.FileDownloader.StatusChanged += OnStatusChanged;
        App.FileDownloader.FileDownloaded += OnFileTransferCompleted;

        App.FileUploader.StatusChanged += OnStatusChanged;
        App.FileUploader.FileUploaded += OnFileTransferCompleted;

        App.PeerServer.StatusChanged += OnStatusChanged;
        App.PeerServer.FileReceived += OnFileTransferCompleted;
        App.PeerServer.FileSent += OnFileTransferCompleted;
        App.PeerServer.ClientsChanged += () => Dispatcher.BeginInvoke(() => OnStatusChanged(StatusText.Text));
        App.PeerServer.ApprovalRequested += OnPeerApprovalRequested;

        App.StorageSettings.DownloadPathChanged += path => Dispatcher.BeginInvoke(() => DownloadPathText.Text = path);

        Loaded += OnWindowLoaded;
        Closed += OnWindowClosed;
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        _clipboardListener.Start(this);
        _clipboardListener.ClipboardTextChanged += OnLocalClipboardChanged;

        if (ShellIntegration.IsSendToRegistered())
        {
            SendToMenuBtn.Content = "✓ Added to Right-Click";
            SendToMenuBtn.IsEnabled = false;
        }

        RefreshHistory();
        RefreshTransfers();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _clipboardListener.ClipboardTextChanged -= OnLocalClipboardChanged;
        _clipboardListener.Dispose();
    }

    // ─── Clipboard handlers ─────────────────────────────────────────────

    private async void OnLocalClipboardChanged(string text)
    {
        await App.SyncEngine.OnWindowsClipboardChangedAsync(text);
        _ = Dispatcher.BeginInvoke(RefreshHistory);
    }

    private void OnClipboardReceived(string content)
    {
        _ = Dispatcher.BeginInvoke(RefreshHistory);
    }

    private async void OnSendCurrentClipboardClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Clipboard.ContainsText())
            {
                var text = Clipboard.GetText();
                if (!string.IsNullOrEmpty(text))
                {
                    bool sent = await App.SyncEngine.SendClipboardTextAsync(text);
                    RefreshHistory();
                    ShowSnackbar(sent ? "Sent clipboard to peer ✓" : "No peer connected — saved locally", isSuccess: sent);
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Error sending clipboard: {ex.Message}");
        }
    }

    private async void OnManualClipboardSendClicked(object sender, RoutedEventArgs e)
    {
        var text = ManualClipboardInput.Text;
        if (!string.IsNullOrWhiteSpace(text))
        {
            bool sent = await App.SyncEngine.SendClipboardTextAsync(text);
            RefreshHistory();
            ManualClipboardInput.Clear();
            ShowSnackbar(sent ? "Sent to peer ✓" : "No peer connected — queued locally", isSuccess: sent);
        }
    }

    private void OnManualClipboardInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            OnManualClipboardSendClicked(sender, e);
        }
    }

    private async void OnClipboardItemDoubleClicked(object sender, MouseButtonEventArgs e)
    {
        if (ClipboardList.SelectedItem is ClipboardDisplayItem item)
        {
            await App.SyncEngine.SendClipboardTextAsync(item.Content);
            RefreshHistory();
        }
    }

    // ─── Navigation Tabs ────────────────────────────────────────────────

    private void OnTabClipboardClicked(object sender, RoutedEventArgs e)
    {
        ClipboardView.Visibility = Visibility.Visible;
        TransfersView.Visibility = Visibility.Collapsed;
        TabClipboardBtn.Background = BrushTabActive;
        TabTransfersBtn.Background = BrushTabInactive;
    }

    private void OnTabTransfersClicked(object sender, RoutedEventArgs e)
    {
        ClipboardView.Visibility = Visibility.Collapsed;
        TransfersView.Visibility = Visibility.Visible;
        TabTransfersBtn.Background = BrushTabActive;
        TabClipboardBtn.Background = BrushTabInactive;
        RefreshTransfers();
    }

    // ─── File Transfer Actions ──────────────────────────────────────────

    private void OnSelectFilesClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select Photos, Videos, or Documents to Send",
            Multiselect = true,
            Filter = "All Files (*.*)|*.*|Images|*.jpg;*.jpeg;*.png;*.webp;*.heic|Videos|*.mp4;*.mkv;*.mov;*.avi|Documents|*.pdf;*.docx;*.xlsx;*.pptx;*.txt;*.zip"
        };

        if (dialog.ShowDialog(this) == true && dialog.FileNames.Length > 0)
        {
            App.TransferQueue.EnqueueUploads(dialog.FileNames);
        }
    }

    private void OnChangeDownloadFolderClicked(object sender, RoutedEventArgs e)
    {
        App.StorageSettings.BrowseAndSelectFolder(this);
    }

    private void OnOpenDownloadFolderClicked(object sender, RoutedEventArgs e)
    {
        App.StorageSettings.OpenInExplorer();
    }

    private void OnRegisterSendToClicked(object sender, RoutedEventArgs e)
    {
        bool success = ShellIntegration.RegisterSendToShortcut();
        if (success)
        {
            SendToMenuBtn.Content = "✓ Added to Right-Click";
            SendToMenuBtn.IsEnabled = false;
            MessageBox.Show(
                "You can now right-click any file in Windows File Explorer -> 'Send to' -> 'Send via DeviceSync' to beam it instantly!",
                "DeviceSync Integration", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void OnTransferItemDoubleClicked(object sender, MouseButtonEventArgs e)
    {
        if (TransfersList.SelectedItem is TransferDisplayItem item && !string.IsNullOrWhiteSpace(item.LocalPath))
        {
            try
            {
                if (File.Exists(item.LocalPath))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = item.LocalPath,
                        UseShellExecute = true
                    });
                }
                else if (Directory.Exists(App.StorageSettings.DownloadFolder))
                {
                    App.StorageSettings.OpenInExplorer();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Could not open file: {ex.Message}");
            }
        }
    }

    // ─── Drag & Drop ────────────────────────────────────────────────────

    private void OnWindowDragEnter(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            DropOverlay.Visibility = Visibility.Visible;
            e.Effects = DragDropEffects.Copy;
        }
    }

    private void OnWindowDragLeave(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
    }

    private void OnWindowDrop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            var files = (string[]?)e.Data.GetData(DataFormats.FileDrop);
            if (files != null && files.Length > 0)
            {
                OnTabTransfersClicked(this, new RoutedEventArgs());
                App.TransferQueue.EnqueueUploads(files);
            }
        }
    }

    private void OnCancelTransferClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string id)
            App.TransferQueue.Cancel(id);
    }

    // ─── Progress & Event updates ─────────────────────────────────────────

    private void OnFileTransferCompleted(TransferEntry entry)
    {
        _ = Dispatcher.BeginInvoke(RefreshTransfers);
    }

    private void OnStatusChanged(string status)
    {
        _ = Dispatcher.BeginInvoke(() =>
        {
            StatusText.Text = status;

            bool clientConnected = App.SyncEngine.IsConnected;
            int serverClients = App.PeerServer?.ConnectedClientsCount ?? 0;

            if (clientConnected || serverClients > 0)
            {
                StatusDot.Fill = BrushGreen;
                DisconnectButton.Visibility = Visibility.Visible;

                if (clientConnected)
                {
                    var modeLabel = App.SyncEngine.IsHotspotMode ? "Hotspot Direct (Zero-Copy)" : "Shared Wi-Fi (AES-256-GCM)";
                    var peerLabel = App.SyncEngine.ConnectedPeerName ?? App.SyncEngine.ConnectedIp ?? "Peer";
                    DetailText.Text = $"Connected to {peerLabel} • {modeLabel}";

                    var connectedIp = App.SyncEngine.ConnectedIp;
                    if (!string.IsNullOrEmpty(connectedIp))
                        FooterText.Text = $"Connected to {connectedIp}:7777";
                }
                else
                {
                    var modeLabel = App.PeerServer!.AreAllClientsOnHotspot ? "Hotspot Direct" : "Shared Wi-Fi (AES-256-GCM)";
                    var peerSummary = App.PeerServer.PrimaryConnectedPeerSummary ?? $"{serverClients} peer(s)";
                    DetailText.Text = $"Hosting {peerSummary} • {modeLabel}";
                    FooterText.Text = $"Serving {serverClients} peer(s) on :7777";
                }
            }
            else if (status.Contains("Scanning") || status.Contains("Connecting") || status.Contains("found") || status.Contains("Waiting for "))
            {
                StatusDot.Fill = BrushYellow;
                DisconnectButton.Visibility = Visibility.Collapsed;
                DetailText.Text = status;
            }
            else
            {
                StatusDot.Fill = BrushRed;
                DisconnectButton.Visibility = Visibility.Collapsed;
                DetailText.Text = "Connect to hotspot or same Wi-Fi to begin";
                FooterText.Text = "Listening & scanning on port 7777...";
            }

            UpdateEncryptionStatus();
        });
    }

    private async void DisconnectButton_Click(object sender, RoutedEventArgs e)
    {
        await App.SyncEngine.ManualDisconnectAllAsync();
    }

    private void RefreshHistory()
    {
        var items = App.Database.GetAllItems();
        _clipboardItems.Clear();
        foreach (var item in items.Take(10))
        {
            var srcLabel = item.Source switch
            {
                "android" => "📱 Android",
                "windows" => "💻 Windows",
                _ => $"🔗 {item.Source}"
            };

            _clipboardItems.Add(new ClipboardDisplayItem
            {
                Content = item.Content,
                Source = srcLabel,
                TimeDisplay = DateTimeOffset.FromUnixTimeMilliseconds(item.Timestamp)
                    .LocalDateTime.ToString("HH:mm:ss")
            });
        }
    }

    private void RefreshTransfers()
    {
        var items = App.Database.GetAllTransfers();
        _transferItems.Clear();
        foreach (var item in items.Take(20))
        {
            var isSent = item.Direction == "sent";
            var icon = GetIcon(item.MimeType, item.FileName);

            _transferItems.Add(new TransferDisplayItem
            {
                FileName = item.FileName,
                FormattedSize = FormatBytes(item.FileSize),
                DirectionDisplay = isSent ? "↑ Sent to Peer" : "↓ Received",
                DirectionColor = isSent ? BrushBlue : BrushGreen,
                TimeDisplay = DateTimeOffset.FromUnixTimeMilliseconds(item.Timestamp)
                    .LocalDateTime.ToString("HH:mm:ss"),
                IconText = icon,
                LocalPath = item.LocalPath
            });
        }
    }

    private static string GetIcon(string mimeType, string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (mimeType.StartsWith("image/") || ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".heic" or ".gif") return "🖼️";
        if (mimeType.StartsWith("video/") || ext is ".mp4" or ".mkv" or ".mov" or ".avi") return "🎬";
        if (mimeType.StartsWith("audio/") || ext is ".mp3" or ".wav" or ".flac") return "🎵";
        if (mimeType.Contains("pdf") || ext == ".pdf") return "📕";
        if (mimeType.Contains("zip") || mimeType.Contains("rar") || ext is ".zip" or ".rar" or ".7z") return "📦";
        return "📄";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = { "B", "KB", "MB", "GB" };
        int digitGroups = (int)(Math.Log10(bytes) / Math.Log10(1024));
        digitGroups = Math.Clamp(digitGroups, 0, 3);
        return $"{bytes / Math.Pow(1024, digitGroups):F1} {units[digitGroups]}";
    }

    private void UpdateEncryptionStatus()
    {
        if (App.SyncEngine.IsEncrypted || (App.PeerServer?.ConnectedClientsCount ?? 0) > 0)
        {
            EncryptionStatusIcon.Text = "🔒";
            EncryptionStatusText.Text = "Encrypted session active (AES-256-GCM)";
            EncryptionStatusText.Foreground = BrushGreen;
        }
        else if (App.SyncEngine.IsConnected)
        {
            EncryptionStatusIcon.Text = "🔑";
            EncryptionStatusText.Text = "Key exchange in progress...";
            EncryptionStatusText.Foreground = BrushYellow;
        }
        else
        {
            EncryptionStatusIcon.Text = "🔓";
            EncryptionStatusText.Text = "Not connected";
            EncryptionStatusText.Foreground = BrushMuted;
        }
    }

    private void ShowSnackbar(string message, bool isSuccess = true)
    {
        _ = Dispatcher.BeginInvoke(() =>
        {
            SnackbarText.Text = message;
            SnackbarBanner.BorderBrush = isSuccess ? BrushGreen : BrushRed;
            SnackbarText.Foreground = isSuccess ? BrushGreen : BrushRed;
            SnackbarBanner.Visibility = Visibility.Visible;

            _snackbarTimer?.Stop();
            _snackbarTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(3.5)
            };
            _snackbarTimer.Tick += (_, _) =>
            {
                _snackbarTimer?.Stop();
                SnackbarBanner.Visibility = Visibility.Collapsed;
            };
            _snackbarTimer.Start();
        });
    }

    // ─── Available Devices Dialog ───────────────────────────────────────

    private void DiscoverButton_Click(object sender, RoutedEventArgs e)
    {
        AvailableDevicesOverlay.Visibility = Visibility.Visible;
        RunAvailableDevicesScan();
    }

    private void DiscoverRescan_Click(object sender, RoutedEventArgs e) => RunAvailableDevicesScan();

    private void DiscoverClose_Click(object sender, RoutedEventArgs e)
    {
        AvailableDevicesOverlay.Visibility = Visibility.Collapsed;
    }

    private async void RunAvailableDevicesScan()
    {
        _availableDevices.Clear();
        RescanDevicesBtn.IsEnabled = false;
        ScanningStatusText.Foreground = BrushMuted;
        ScanningStatusText.Text = "Scanning Wi-Fi & hotspot...";
        try
        {
            var peers = await App.Monitor.DiscoverPeersAsync();
            foreach (var p in peers)
            {
                var icon = p.Platform == "windows" ? "💻" : "📱";
                _availableDevices.Add(new AvailableDeviceDisplayItem
                {
                    Ip = p.Ip,
                    DisplayLabel = $"{icon} {p.Name}"
                });
            }
            ScanningStatusText.Text = peers.Count == 0
                ? "No peers found on the same network."
                : $"Found {peers.Count} device(s):";
        }
        finally
        {
            RescanDevicesBtn.IsEnabled = true;
        }
    }

    private async void AvailableDeviceConnect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string ip)
        {
            btn.IsEnabled = false;
            var prevContent = btn.Content;
            btn.Content = "Connecting...";
            RescanDevicesBtn.IsEnabled = false;
            ScanningStatusText.Foreground = BrushBlue;
            ScanningStatusText.Text = $"Connecting to {ip}...";

            try
            {
                var (ok, message) = await App.Monitor.ConnectDirectWithResultAsync(ip);
                AvailableDevicesOverlay.Visibility = Visibility.Collapsed;
                OnStatusChanged(StatusText.Text);
                ShowSnackbar(message, isSuccess: ok);
            }
            finally
            {
                btn.Content = prevContent;
                btn.IsEnabled = true;
                RescanDevicesBtn.IsEnabled = true;
            }
        }
    }

    // ─── Peer Server Approval Dialog ────────────────────────────────────

    private void OnPeerApprovalRequested(PeerApprovalRequest req)
    {
        Dispatcher.Invoke(() =>
        {
            _pendingApproval = req;
            var icon = req.Platform == "windows" ? "💻" : "📱";
            ApprovalPromptText.Text = $"Allow connection from {icon} {req.DeviceName}?\n\nApproving adds it to your Trusted Devices list.";
            ApprovalOverlay.Visibility = Visibility.Visible;
        });
    }

    private void ApprovalApprove_Click(object sender, RoutedEventArgs e)
    {
        ApprovalOverlay.Visibility = Visibility.Collapsed;
        _pendingApproval?.Decision.TrySetResult(true);
        _pendingApproval = null;
    }

    private void ApprovalDecline_Click(object sender, RoutedEventArgs e)
    {
        ApprovalOverlay.Visibility = Visibility.Collapsed;
        _pendingApproval?.Decision.TrySetResult(false);
        _pendingApproval = null;
    }

    // ─── Direct IP Dialog ───────────────────────────────────────────────

    private void DirectIpButton_Click(object sender, RoutedEventArgs e)
    {
        DirectIpInput.Text = App.StorageSettings?.LastConnectedIp ?? "";
        DirectIpOverlay.Visibility = Visibility.Visible;
        DirectIpInput.Focus();
        DirectIpInput.SelectAll();
    }

    private void DirectIpCancel_Click(object sender, RoutedEventArgs e)
    {
        DirectIpOverlay.Visibility = Visibility.Collapsed;
    }

    private async void DirectIpConnect_Click(object sender, RoutedEventArgs e)
    {
        var ip = DirectIpInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(ip)) return;

        DirectIpConnectButton.IsEnabled = false;
        DirectIpConnectButton.Content = "Connecting...";

        try
        {
            var (success, message) = await App.Monitor.ConnectDirectWithResultAsync(ip);
            DirectIpOverlay.Visibility = Visibility.Collapsed;
            OnStatusChanged(StatusText.Text);
            ShowSnackbar(message, isSuccess: success);
        }
        finally
        {
            DirectIpConnectButton.IsEnabled = true;
            DirectIpConnectButton.Content = "Connect";
        }
    }

    private void DirectIpInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) DirectIpConnect_Click(sender, e);
        else if (e.Key == Key.Escape) DirectIpCancel_Click(sender, e);
    }

    // ─── Settings Dialog ────────────────────────────────────────────────

    private void SettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        DeviceNameInput.Text = App.StorageSettings?.DisplayName ?? Environment.MachineName;
        SettingsDownloadPath.Text = App.StorageSettings?.DownloadFolder ?? "";
        RefreshTrustedDevices();
        SettingsOverlay.Visibility = Visibility.Visible;
        DeviceNameInput.Focus();
        DeviceNameInput.SelectAll();
    }

    private void RefreshTrustedDevices()
    {
        _trustedDevices.Clear();
        foreach (var d in App.Database.GetTrustedDevices())
        {
            var icon = d.Platform == "windows" ? "💻" : "📱";
            _trustedDevices.Add(new TrustedDeviceDisplayItem
            {
                DeviceId = d.DeviceId,
                DeviceName = $"{icon} {d.DeviceName}",
                MetaLabel = $"{d.Platform} • {d.DeviceId[..Math.Min(8, d.DeviceId.Length)]}..."
            });
        }
    }

    private async void RevokeTrustedDevice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string deviceId)
        {
            await App.PeerServer.RevokeAndDisconnectDeviceAsync(deviceId);
            if (App.SyncEngine.ConnectedPeerDeviceId == deviceId)
            {
                await App.SyncEngine.DisconnectAsync();
            }
            RefreshTrustedDevices();
        }
    }

    private void SettingsSave_Click(object sender, RoutedEventArgs e)
    {
        var name = DeviceNameInput.Text.Trim();
        if (!string.IsNullOrEmpty(name) && App.StorageSettings != null)
            App.StorageSettings.DisplayName = name;
        SettingsOverlay.Visibility = Visibility.Collapsed;
    }

    private void SettingsCancel_Click(object sender, RoutedEventArgs e)
    {
        SettingsOverlay.Visibility = Visibility.Collapsed;
    }
}

public class AvailableDeviceDisplayItem
{
    public string Ip { get; set; } = "";
    public string DisplayLabel { get; set; } = "";
}

public class TrustedDeviceDisplayItem
{
    public string DeviceId { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public string MetaLabel { get; set; } = "";
}

public class ClipboardDisplayItem
{
    public string Content { get; set; } = "";
    public string Source { get; set; } = "";
    public string TimeDisplay { get; set; } = "";
}

public class TransferDisplayItem
{
    public string FileName { get; set; } = "";
    public string FormattedSize { get; set; } = "";
    public string DirectionDisplay { get; set; } = "";
    public Brush DirectionColor { get; set; } = Brushes.White;
    public string TimeDisplay { get; set; } = "";
    public string IconText { get; set; } = "📄";
    public string? LocalPath { get; set; }
}
