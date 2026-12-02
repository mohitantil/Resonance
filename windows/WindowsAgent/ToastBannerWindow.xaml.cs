using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WindowsAgent
{
    /// <summary>
    /// Non-activating bottom-right WPF push banner shown when WinRT Toast dispatch
    /// is unindexed, suppressed, or unavailable. Renders icons straight from RAM with zero disk I/O.
    /// </summary>
    public partial class ToastBannerWindow : Window
    {
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;

        private static readonly List<ToastBannerWindow> ActiveBanners = new();

        private readonly string _notificationKey;
        private readonly DispatcherTimer _autoCloseTimer;

        [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
        private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
        private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
        private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
        private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        public string NotificationKey => _notificationKey;

        public ToastBannerWindow(string key, string appName, string title, string text, byte[]? iconPngBytes)
        {
            InitializeComponent();
            _notificationKey = key;

            AppHeaderText.Text = $"{appName} \u00B7 DeviceSync";
            TitleText.Text = title;
            BodyText.Text = text;

            if (iconPngBytes != null && iconPngBytes.Length > 0)
            {
                try
                {
                    using var ms = new MemoryStream(iconPngBytes);
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.StreamSource = ms;
                    bmp.EndInit();
                    bmp.Freeze();
                    AppIconImage.Source = bmp;
                }
                catch { }
            }

            SourceInitialized += (_, _) => ApplyNoActivateWindowStyle();
            Loaded += (_, _) => RepositionAllBanners();
            Closed += (_, _) =>
            {
                _autoCloseTimer?.Stop();
                ActiveBanners.Remove(this);
                RepositionAllBanners();
            };

            _autoCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _autoCloseTimer.Tick += (_, _) => Close();
            _autoCloseTimer.Start();
        }

        private void ApplyNoActivateWindowStyle()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            if (IntPtr.Size == 8)
            {
                var ex = GetWindowLongPtr64(hwnd, GWL_EXSTYLE).ToInt64();
                SetWindowLongPtr64(hwnd, GWL_EXSTYLE, new IntPtr(ex | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW));
            }
            else
            {
                var ex = GetWindowLong32(hwnd, GWL_EXSTYLE);
                SetWindowLong32(hwnd, GWL_EXSTYLE, ex | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
            }
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

        public static void ShowOrReplaceBanner(string key, string appName, string title, string text, byte[]? iconBytes)
        {
            if (Application.Current?.Dispatcher == null) return;
            Application.Current.Dispatcher.BeginInvoke(() =>
            {
                for (int i = ActiveBanners.Count - 1; i >= 0; i--)
                {
                    if (ActiveBanners[i]._notificationKey == key)
                    {
                        try { ActiveBanners[i].Close(); } catch { }
                    }
                }

                while (ActiveBanners.Count >= 3)
                {
                    try { ActiveBanners[0].Close(); } catch { break; }
                }

                var win = new ToastBannerWindow(key, appName, title, text, iconBytes);
                ActiveBanners.Add(win);
                win.Show();
                RepositionAllBanners();
            });
        }

        public static void DismissByKey(string key)
        {
            if (string.IsNullOrEmpty(key) || Application.Current?.Dispatcher == null) return;
            Application.Current.Dispatcher.BeginInvoke(() =>
            {
                for (int i = ActiveBanners.Count - 1; i >= 0; i--)
                {
                    if (ActiveBanners[i]._notificationKey == key)
                    {
                        try { ActiveBanners[i].Close(); } catch { }
                    }
                }
            });
        }

        public static void CloseAll()
        {
            if (Application.Current?.Dispatcher == null) return;
            void CloseAction()
            {
                foreach (var win in ActiveBanners.ToArray())
                {
                    try { win.Close(); } catch { }
                }
                ActiveBanners.Clear();
            }

            if (Application.Current.Dispatcher.CheckAccess()) CloseAction();
            else Application.Current.Dispatcher.Invoke(CloseAction);
        }

        private static void RepositionAllBanners()
        {
            var area = SystemParameters.WorkArea;
            double bottomY = area.Bottom - 12;
            for (int i = ActiveBanners.Count - 1; i >= 0; i--)
            {
                var win = ActiveBanners[i];
                double height = win.ActualHeight > 0 ? win.ActualHeight : 96;
                win.Left = area.Right - win.Width - 12;
                win.Top = bottomY - height;
                bottomY -= (height + 8);
            }
        }
    }
}
