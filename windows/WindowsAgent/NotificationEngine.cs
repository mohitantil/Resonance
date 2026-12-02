using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;
using Newtonsoft.Json.Linq;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace WindowsAgent
{
    public sealed record SanitizedNotification(
        string Key,
        string PackageName,
        string SafeTag,
        string SafePkgTag,
        string AppName,
        string Title,
        string Text,
        long Timestamp,
        string TimeDisplay);

    public sealed class NotificationHistoryItem
    {
        public string Key { get; init; } = "";
        public string AppName { get; init; } = "";
        public string Title { get; init; } = "";
        public string Text { get; init; } = "";
        public string TimeDisplay { get; init; } = "";
        public long Timestamp { get; init; }
        public string CopyPayload => string.IsNullOrWhiteSpace(BodyWithTitle) ? Title : BodyWithTitle;
        private string BodyWithTitle => string.IsNullOrWhiteSpace(Title) ? Text : (string.IsNullOrWhiteSpace(Text) ? Title : $"{Title}: {Text}");
    }

    public interface INotificationPresenter
    {
        bool TryShowWinRtToast(SanitizedNotification item, string? cachedIconPath, Action onFailedFallback);
        void DismissWinRtToast(string safeTag);
        void ClearAllWinRtToasts();
        void ShowFallbackBanner(SanitizedNotification item, byte[]? iconBytes);
        void DismissFallbackBanner(string key);
        void CloseAllFallbackBanners();
    }

    internal sealed class WindowsDesktopToastPresenter : INotificationPresenter
    {
        private readonly bool _aumidReady;

        public WindowsDesktopToastPresenter(bool aumidReady)
        {
            _aumidReady = aumidReady;
        }

        public bool TryShowWinRtToast(SanitizedNotification item, string? cachedIconPath, Action onFailedFallback)
        {
            if (!_aumidReady) return false;
            // Start Menu newly written .lnk requires short Explorer indexing warm-up window
            var createdUtc = ShellIntegration.StartMenuShortcutCreatedUtc;
            if (createdUtc.HasValue && (DateTimeOffset.UtcNow - createdUtc.Value).TotalSeconds < 3.5)
                return false;

            try
            {
                var notifier = ToastNotificationManager.CreateToastNotifier(ShellIntegration.AppUserModelId);
                if (notifier.Setting != NotificationSetting.Enabled)
                    return false;

                var xmlStr = NotificationEngine.BuildToastXml(item, cachedIconPath);
                var doc = new XmlDocument();
                doc.LoadXml(xmlStr);

                var toast = new ToastNotification(doc)
                {
                    Tag = item.SafeTag,
                    Group = NotificationEngine.ToastGroup
                };
                toast.Failed += (_, _) => onFailedFallback();
                notifier.Show(toast);
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"WinRT Toast dispatch failed: {ex.Message}");
                return false;
            }
        }

        public void DismissWinRtToast(string safeTag)
        {
            try
            {
                ToastNotificationManager.History.Remove(safeTag, NotificationEngine.ToastGroup, ShellIntegration.AppUserModelId);
            }
            catch { }
        }

        public void ClearAllWinRtToasts()
        {
            try
            {
                ToastNotificationManager.History.Clear(ShellIntegration.AppUserModelId);
            }
            catch { }
        }

        public void ShowFallbackBanner(SanitizedNotification item, byte[]? iconBytes) =>
            ToastBannerWindow.ShowOrReplaceBanner(item.Key, item.AppName, item.Title, item.Text, iconBytes);

        public void DismissFallbackBanner(string key) => ToastBannerWindow.DismissByKey(key);

        public void CloseAllFallbackBanners() => ToastBannerWindow.CloseAll();
    }

    /// <summary>
    /// RAM-only notification mirroring engine for Windows: sanitizes incoming Android notifications,
    /// renders native WinRT desktop toasts or non-activating WPF fallback banners, manages bounded in-memory
    /// icon cache (wiped on exit), and exposes a volatile drawer list.
    /// </summary>
    public class NotificationEngine
    {
        public const string ToastGroup = "devicesync";
        public const int MaxHistoryItems = 50;
        public const int MaxCachedIcons = 50;
        public const int MaxIconBytes = 64 * 1024;

        private readonly StorageSettings _storageSettings;
        private readonly string _iconCacheDir;
        private readonly object _lock = new();
        private readonly List<NotificationHistoryItem> _items = new();
        private readonly Dictionary<string, byte[]> _iconMemoryCache = new();
        private readonly LinkedList<string> _iconLruOrder = new();
        private readonly Func<INotificationPresenter> _presenterFactory;

        private INotificationPresenter? _presenter;
        private int _unreadCount;
        private bool _exiting;

        public event Action? HistoryChanged;

        public int UnreadCount
        {
            get { lock (_lock) return _unreadCount; }
        }

        public NotificationEngine(StorageSettings storageSettings, INotificationPresenter? customPresenter = null)
        {
            _storageSettings = storageSettings;
            _iconCacheDir = Path.Combine(_storageSettings.AppDataDirectory, "icon_cache");
            _presenterFactory = customPresenter != null
                ? () => customPresenter
                : () => new WindowsDesktopToastPresenter(
                    File.Exists(ShellIntegration.GetStartMenuShortcutPath()));

            // Sweep any leftover icon cache directory from an ungraceful prior shutdown
            try
            {
                if (Directory.Exists(_iconCacheDir))
                    Directory.Delete(_iconCacheDir, recursive: true);
            }
            catch { }
        }

        private INotificationPresenter Presenter => _presenter ??= _presenterFactory();

        public IReadOnlyList<NotificationHistoryItem> GetHistorySnapshot()
        {
            lock (_lock) return _items.ToList();
        }

        public void MarkDrawerRead()
        {
            bool changed;
            lock (_lock)
            {
                changed = _unreadCount != 0;
                _unreadCount = 0;
            }
            if (changed) HistoryChanged?.Invoke();
        }

        public void ClearDrawer()
        {
            lock (_lock)
            {
                _items.Clear();
                _unreadCount = 0;
            }
            HistoryChanged?.Invoke();
        }

        public static string ComputeSafeTag(string key)
        {
            var hex = SessionCrypto.Sha256Hex(key);
            return hex[..Math.Min(32, hex.Length)];
        }

        public static string ComputeSafePkgTag(string packageName)
        {
            var hex = SessionCrypto.Sha256Hex(packageName);
            return hex[..Math.Min(16, hex.Length)];
        }

        /// <summary>
        /// Strips XML 1.0 illegal control characters and unpaired UTF-16 surrogates cleanly,
        /// leaving Unicode emojis/surrogate pairs intact before XML escaping.
        /// </summary>
        public static string SanitizeXmlText(string? input, int maxCodeUnits = 500)
        {
            if (string.IsNullOrEmpty(input)) return "";
            var sb = new StringBuilder(Math.Min(input.Length, maxCodeUnits));
            foreach (var rune in input.EnumerateRunes())
            {
                int v = rune.Value;
                bool validXml10 = v == 0x9 || v == 0xA || v == 0xD ||
                                  (v >= 0x20 && v <= 0xD7FF) ||
                                  (v >= 0xE000 && v <= 0xFFFD) ||
                                  (v >= 0x10000 && v <= 0x10FFFF);
                if (!validXml10 || v == 0x7F) continue;
                if (rune == Rune.ReplacementChar && input.IndexOf('\uFFFD') < 0) continue;

                var runeStr = rune.ToString();
                if (sb.Length + runeStr.Length > maxCodeUnits) break;
                sb.Append(runeStr);
            }
            return SecurityElement.Escape(sb.ToString()) ?? "";
        }

        public static string BuildToastXml(SanitizedNotification item, string? cachedIconPath)
        {
            var escapedApp = SanitizeXmlText(item.AppName, 80);
            var escapedTitle = SanitizeXmlText(item.Title, 160);
            var escapedText = SanitizeXmlText(item.Text, 400);

            var imageTag = "";
            if (!string.IsNullOrWhiteSpace(cachedIconPath) && File.Exists(cachedIconPath))
            {
                var uri = new Uri(cachedIconPath).AbsoluteUri;
                imageTag = $"<image placement=\"appLogoOverride\" hint-crop=\"circle\" src=\"{SecurityElement.Escape(uri)}\"/>";
            }

            return $"""
                <toast duration="short">
                  <visual>
                    <binding template="ToastGeneric">
                      {imageTag}
                      <text>{escapedTitle}</text>
                      <text>{escapedText}</text>
                      <text placement="attribution">{escapedApp}</text>
                    </binding>
                  </visual>
                </toast>
                """;
        }

        public void OnNotificationReceived(JObject obj)
        {
            var key = obj["key"]?.ToString();
            if (string.IsNullOrWhiteSpace(key)) return;

            var pkg = obj["packageName"]?.ToString() ?? "unknown";
            var appName = (obj["appName"]?.ToString() ?? pkg).Trim();
            var title = (obj["title"]?.ToString() ?? "").Trim();
            var text = (obj["text"]?.ToString() ?? "").Trim();
            if (string.IsNullOrEmpty(title) && string.IsNullOrEmpty(text)) return;

            long timestamp;
            try
            {
                timestamp = obj["timestamp"]?.Value<long?>() ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }
            catch
            {
                timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }
            if (timestamp < 0 || timestamp > 4102444800000L)
                timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            var iconB64 = obj["iconBase64"]?.ToString();
            var timeDisplay = DateTimeOffset.FromUnixTimeMilliseconds(timestamp).LocalDateTime.ToString("HH:mm");

            var sanitized = new SanitizedNotification(
                Key: key,
                PackageName: pkg,
                SafeTag: ComputeSafeTag(key),
                SafePkgTag: ComputeSafePkgTag(pkg),
                AppName: string.IsNullOrEmpty(appName) ? pkg : appName,
                Title: string.IsNullOrEmpty(title) ? appName : title,
                Text: text,
                Timestamp: timestamp,
                TimeDisplay: timeDisplay);

            byte[]? iconBytes;
            string? diskIconPath = null;
            lock (_lock)
            {
                if (_exiting) return;
                iconBytes = CacheAndGetIconBytesLocked(sanitized.SafePkgTag, iconB64);

                int idx = _items.FindIndex(x => x.Key == key);
                if (idx >= 0) _items.RemoveAt(idx);
                _items.Insert(0, new NotificationHistoryItem
                {
                    Key = key,
                    AppName = sanitized.AppName,
                    Title = sanitized.Title,
                    Text = sanitized.Text,
                    Timestamp = timestamp,
                    TimeDisplay = timeDisplay
                });
                while (_items.Count > MaxHistoryItems)
                    _items.RemoveAt(_items.Count - 1);

                _unreadCount++;
                if (_storageSettings.NotificationsEnabled)
                {
                    diskIconPath = EnsureIconFileOnDiskLocked(sanitized.SafePkgTag, iconBytes);
                }
            }

            HistoryChanged?.Invoke();

            if (!_storageSettings.NotificationsEnabled)
                return;

            bool shownWinRt = Presenter.TryShowWinRtToast(
                sanitized,
                diskIconPath,
                () =>
                {
                    lock (_lock) { if (_exiting) return; }
                    Presenter.ShowFallbackBanner(sanitized, iconBytes);
                });

            if (!shownWinRt)
            {
                lock (_lock) { if (_exiting) return; }
                Presenter.ShowFallbackBanner(sanitized, iconBytes);
            }
        }

        public void OnNotificationDismissed(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return;
            var safeTag = ComputeSafeTag(key);
            Presenter.DismissWinRtToast(safeTag);
            Presenter.DismissFallbackBanner(key);
            // Drawer history item intentionally retained until Clear or Windows exit
        }

        public void ClearOnExit()
        {
            lock (_lock)
            {
                _exiting = true;
                _items.Clear();
                _iconMemoryCache.Clear();
                _iconLruOrder.Clear();
                _unreadCount = 0;
                try
                {
                    if (Directory.Exists(_iconCacheDir))
                        Directory.Delete(_iconCacheDir, recursive: true);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"NotificationEngine: Icon cache exit cleanup skipped: {ex.Message}");
                }
            }

            Presenter.ClearAllWinRtToasts();
            Presenter.CloseAllFallbackBanners();
            HistoryChanged?.Invoke();
        }

        private byte[]? CacheAndGetIconBytesLocked(string safePkgTag, string? iconBase64)
        {
            if (!string.IsNullOrWhiteSpace(iconBase64))
            {
                try
                {
                    var raw = Convert.FromBase64String(iconBase64);
                    if (IsValidPng(raw))
                    {
                        _iconLruOrder.Remove(safePkgTag);
                        _iconLruOrder.AddLast(safePkgTag);
                        _iconMemoryCache[safePkgTag] = raw;

                        while (_iconLruOrder.Count > MaxCachedIcons)
                        {
                            var oldest = _iconLruOrder.First!.Value;
                            _iconLruOrder.RemoveFirst();
                            _iconMemoryCache.Remove(oldest);
                            TryDeleteIconFile(oldest);
                        }
                        return raw;
                    }
                }
                catch { }
            }

            if (_iconMemoryCache.TryGetValue(safePkgTag, out var existing))
            {
                _iconLruOrder.Remove(safePkgTag);
                _iconLruOrder.AddLast(safePkgTag);
                return existing;
            }
            return null;
        }

        private static bool IsValidPng(byte[] bytes)
        {
            return bytes.Length >= 16 &&
                   bytes.Length <= MaxIconBytes &&
                   bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
                   bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A;
        }

        private string? EnsureIconFileOnDiskLocked(string safePkgTag, byte[]? bytes)
        {
            if (bytes == null) return null;
            try
            {
                Directory.CreateDirectory(_iconCacheDir);
                var path = Path.Combine(_iconCacheDir, $"{safePkgTag}.png");
                if (!File.Exists(path))
                    File.WriteAllBytes(path, bytes);
                return path;
            }
            catch
            {
                return null;
            }
        }

        private void TryDeleteIconFile(string safePkgTag)
        {
            try
            {
                var path = Path.Combine(_iconCacheDir, $"{safePkgTag}.png");
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }
    }
}
