using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;

namespace WindowsAgent;

/// <summary>
/// Application entry point and service container.
/// Supports single-instance mutex and IPC for SendTo right-click context menu actions.
/// </summary>
public partial class App : Application
{
    private static Mutex? _instanceMutex;
    private static CancellationTokenSource _ipcCancel = new();

    // Shared services — initialized once, used across the app
    public static StorageSettings StorageSettings { get; } = new StorageSettings();
    public static ClipboardDatabase Database { get; } = new ClipboardDatabase();
    public static ClipboardSyncEngine SyncEngine { get; } = new ClipboardSyncEngine(Database, StorageSettings);
    public static NotificationEngine NotificationEngine { get; } = new NotificationEngine(StorageSettings);
    public static FileDownloader FileDownloader { get; } = new FileDownloader(StorageSettings, Database);
    public static FileUploader FileUploader { get; } = new FileUploader(Database);
    public static PeerServer PeerServer { get; } = new PeerServer(Database, StorageSettings, SyncEngine);
    public static NetworkMonitor Monitor { get; } = new NetworkMonitor(SyncEngine);
    public static TransferQueue TransferQueue { get; } = new TransferQueue();

    protected override void OnStartup(StartupEventArgs e)
    {
        // Check single-instance mutex
        _instanceMutex = new Mutex(true, ShellIntegration.MutexName, out bool isFirstInstance);

        if (!isFirstInstance)
        {
            // Another instance is already running
            if (e.Args.Length > 0)
            {
                // Send file paths to the running instance via Named Pipe
                ShellIntegration.SendToPrimaryInstance(e.Args);
            }
            // Exit secondary instance
            Shutdown();
            return;
        }

        base.OnStartup(e);
        DisableBackgroundPowerThrottling();
        ShellIntegration.EnsureStartMenuAumidShortcut(StorageSettings.AppDataDirectory);

        PeerServer.NotificationReceived += NotificationEngine.OnNotificationReceived;
        PeerServer.NotificationDismissedReceived += NotificationEngine.OnNotificationDismissed;
        SyncEngine.NotificationReceived += NotificationEngine.OnNotificationReceived;
        SyncEngine.NotificationDismissedReceived += NotificationEngine.OnNotificationDismissed;

        // Wire immediate download on WebSocket file notification
        SyncEngine.FilesAvailableReceived += () =>
        {
            _ = FileDownloader.FetchAndEnqueuePendingTransfersAsync(TransferQueue);
        };

        // Start IPC server to receive files from right-click context menu
        ShellIntegration.StartIpcServer(files =>
        {
            Dispatcher.Invoke(() =>
            {
                TransferQueue.EnqueueUploads(files);
            });
        }, _ipcCancel.Token);

        // Start symmetric peer server on TCP 7777 + background network monitor
        PeerServer.Start();
        Monitor.Start();

        // Process any files or folders passed at startup (e.g. right-click SendTo)
        if (e.Args.Length > 0)
        {
            var validPaths = e.Args.Where(p => File.Exists(p) || Directory.Exists(p)).ToArray();
            if (validPaths.Length > 0)
                TransferQueue.EnqueueUploads(validPaths);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        PeerServer.NotificationReceived -= NotificationEngine.OnNotificationReceived;
        PeerServer.NotificationDismissedReceived -= NotificationEngine.OnNotificationDismissed;
        SyncEngine.NotificationReceived -= NotificationEngine.OnNotificationReceived;
        SyncEngine.NotificationDismissedReceived -= NotificationEngine.OnNotificationDismissed;

        _ipcCancel.Cancel();
        Monitor.Stop();
        PeerServer.Stop();
        _ = SyncEngine.DisconnectAsync();
        NotificationEngine.ClearOnExit();
        _instanceMutex?.ReleaseMutex();
        base.OnExit(e);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(
        IntPtr hProcess,
        int processInformationClass,
        ref ProcessPowerThrottlingState processInformation,
        int processInformationSize);

    private static void DisableBackgroundPowerThrottling()
    {
        try
        {
            var state = new ProcessPowerThrottlingState
            {
                Version = 1,
                ControlMask = 0x1, // PROCESS_POWER_THROTTLING_EXECUTION_SPEED
                StateMask = 0x0    // Disable throttling so minimized heartbeats stay accurate
            };
            SetProcessInformation(Process.GetCurrentProcess().Handle, 4, ref state, Marshal.SizeOf<ProcessPowerThrottlingState>());
        }
        catch { }
    }
}
