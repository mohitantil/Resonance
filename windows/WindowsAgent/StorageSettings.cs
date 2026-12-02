using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace WindowsAgent
{
    /// <summary>
    /// Manages application storage settings including customizable download paths,
    /// notification mirroring toggles, and DPAPI-protected identity keypairs.
    /// </summary>
    public class StorageSettings
    {
        private readonly string _settingsFilePath;
        private readonly string _deviceIdFilePath;
        private readonly string _lastIpFilePath;
        private readonly string _displayNameFilePath;
        private readonly string _notificationsEnabledFilePath;
        private readonly string _appDataDir;
        private readonly string _identityKeyFilePath;
        private readonly object _identityLock = new();
        private (string PublicSpkiBase64, string PrivatePkcs8Base64)? _cachedIdentityKeyPair;
        private bool _notificationsEnabled = true;

        private string _downloadFolder;
        private string _deviceId;
        private string? _lastConnectedIp;
        private string _displayName = "";

        public string AppDataDirectory => _appDataDir;

        public string DisplayName
        {
            get => string.IsNullOrWhiteSpace(_displayName) ? Environment.MachineName : _displayName;
            set
            {
                var v = (value ?? "").Trim();
                if (_displayName != v)
                {
                    _displayName = v;
                    try { File.WriteAllText(_displayNameFilePath, v); } catch { }
                }
            }
        }

        public event Action<bool>? NotificationsEnabledChanged;

        public bool NotificationsEnabled
        {
            get => _notificationsEnabled;
            set
            {
                if (_notificationsEnabled != value)
                {
                    _notificationsEnabled = value;
                    try { File.WriteAllText(_notificationsEnabledFilePath, value ? "true" : "false"); } catch { }
                    NotificationsEnabledChanged?.Invoke(value);
                }
            }
        }

        public string DeviceId => _deviceId;
        public string? LastConnectedIp
        {
            get => _lastConnectedIp;
            set
            {
                if (_lastConnectedIp != value)
                {
                    _lastConnectedIp = value;
                    try
                    {
                        if (!string.IsNullOrWhiteSpace(value))
                            File.WriteAllText(_lastIpFilePath, value.Trim());
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"StorageSettings: Error saving last IP: {ex.Message}");
                    }
                }
            }
        }

        public event Action<string>? DownloadPathChanged;

        public string DownloadFolder
        {
            get => _downloadFolder;
            set
            {
                if (_downloadFolder != value && !string.IsNullOrWhiteSpace(value))
                {
                    _downloadFolder = value;
                    Directory.CreateDirectory(_downloadFolder);
                    SaveSettings();
                    DownloadPathChanged?.Invoke(_downloadFolder);
                }
            }
        }

        public StorageSettings(string? baseDirOverride = null, string? appDataDirOverride = null)
        {
            var baseDir = string.IsNullOrWhiteSpace(baseDirOverride)
                ? AppDomain.CurrentDomain.BaseDirectory
                : baseDirOverride;
            Directory.CreateDirectory(baseDir);

            _appDataDir = string.IsNullOrWhiteSpace(appDataDirOverride)
                ? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "DeviceSync")
                : appDataDirOverride;
            Directory.CreateDirectory(_appDataDir);

            _settingsFilePath = Path.Combine(baseDir, "settings.txt");
            _deviceIdFilePath = Path.Combine(baseDir, "device_id.txt");
            _lastIpFilePath = Path.Combine(baseDir, "last_ip.txt");
            _displayNameFilePath = Path.Combine(baseDir, "display_name.txt");
            _notificationsEnabledFilePath = Path.Combine(baseDir, "notifications_enabled.txt");
            _identityKeyFilePath = Path.Combine(_appDataDir, "identity.dat");

            var defaultFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads", "SyncDevice");

            _downloadFolder = defaultFolder;
            _deviceId = Guid.NewGuid().ToString(); // default

            LoadSettings(defaultFolder);
            Directory.CreateDirectory(_downloadFolder);
        }

        private void LoadSettings(string defaultFolder)
        {
            try
            {
                if (File.Exists(_settingsFilePath))
                {
                    var saved = File.ReadAllText(_settingsFilePath).Trim();
                    if (!string.IsNullOrWhiteSpace(saved) && Directory.Exists(Path.GetPathRoot(saved)))
                    {
                        _downloadFolder = saved;
                    }
                }

                if (File.Exists(_deviceIdFilePath))
                {
                    var savedId = File.ReadAllText(_deviceIdFilePath).Trim();
                    if (!string.IsNullOrWhiteSpace(savedId))
                    {
                        _deviceId = savedId;
                    }
                }
                else
                {
                    // Save the newly generated one
                    File.WriteAllText(_deviceIdFilePath, _deviceId);
                }

                if (File.Exists(_displayNameFilePath))
                {
                    var dn = File.ReadAllText(_displayNameFilePath).Trim();
                    if (!string.IsNullOrWhiteSpace(dn)) _displayName = dn;
                }

                if (File.Exists(_lastIpFilePath))
                {
                    var savedIp = File.ReadAllText(_lastIpFilePath).Trim();
                    if (!string.IsNullOrWhiteSpace(savedIp))
                    {
                        _lastConnectedIp = savedIp;
                    }
                }

                if (File.Exists(_notificationsEnabledFilePath))
                {
                    var flag = File.ReadAllText(_notificationsEnabledFilePath).Trim();
                    if (bool.TryParse(flag, out bool parsed))
                        _notificationsEnabled = parsed;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"StorageSettings: Error reading settings: {ex.Message}");
                _downloadFolder = defaultFolder;
            }
        }

        private void SaveSettings()
        {
            try
            {
                File.WriteAllText(_settingsFilePath, _downloadFolder);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"StorageSettings: Error saving settings: {ex.Message}");
            }
        }

        public (string PublicSpkiBase64, string PrivatePkcs8Base64) GetOrCreateIdentityKeyPair()
        {
            lock (_identityLock)
            {
                if (_cachedIdentityKeyPair.HasValue)
                    return _cachedIdentityKeyPair.Value;

                if (File.Exists(_identityKeyFilePath))
                {
                    try
                    {
                        var encrypted = File.ReadAllBytes(_identityKeyFilePath);
                        var plainBytes = DpapiUnprotect(encrypted);
                        var lines = Encoding.UTF8.GetString(plainBytes).Split('\n');
                        if (lines.Length >= 2 &&
                            !string.IsNullOrWhiteSpace(lines[0]) &&
                            !string.IsNullOrWhiteSpace(lines[1]))
                        {
                            _cachedIdentityKeyPair = (lines[0].Trim(), lines[1].Trim());
                            return _cachedIdentityKeyPair.Value;
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"StorageSettings: Failed loading DPAPI identity key, regenerating: {ex.Message}");
                    }
                }

                var generated = SessionCrypto.GenerateIdentityKeyPair();
                try
                {
                    Directory.CreateDirectory(_appDataDir);
                    var payload = Encoding.UTF8.GetBytes($"{generated.PublicSpkiBase64}\n{generated.PrivatePkcs8Base64}");
                    var protectedBytes = DpapiProtect(payload);
                    File.WriteAllBytes(_identityKeyFilePath, protectedBytes);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"StorageSettings: Failed persisting DPAPI identity key: {ex.Message}");
                }

                _cachedIdentityKeyPair = generated;
                return generated;
            }
        }

        public string GetOwnIdentityFingerprint()
        {
            var (pub, _) = GetOrCreateIdentityKeyPair();
            return SessionCrypto.ComputeIdentityFingerprint(pub);
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DataBlob
        {
            public int cbData;
            public IntPtr pbData;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(
            ref DataBlob pDataIn,
            string? szDataDescr,
            IntPtr pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            int dwFlags,
            out DataBlob pDataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(
            ref DataBlob pDataIn,
            IntPtr ppszDataDescr,
            IntPtr pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            int dwFlags,
            out DataBlob pDataOut);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);

        private static byte[] DpapiProtect(byte[] data)
        {
            var inBlob = new DataBlob { cbData = data.Length, pbData = Marshal.AllocHGlobal(data.Length) };
            var outBlob = default(DataBlob);
            try
            {
                Marshal.Copy(data, 0, inBlob.pbData, data.Length);
                if (!CryptProtectData(ref inBlob, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0x01 /* CRYPTPROTECT_UI_FORBIDDEN */, out outBlob))
                    throw new InvalidOperationException($"CryptProtectData failed: {Marshal.GetLastWin32Error()}");
                var result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, result.Length);
                return result;
            }
            finally
            {
                Marshal.FreeHGlobal(inBlob.pbData);
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            }
        }

        private static byte[] DpapiUnprotect(byte[] encryptedData)
        {
            var inBlob = new DataBlob { cbData = encryptedData.Length, pbData = Marshal.AllocHGlobal(encryptedData.Length) };
            var outBlob = default(DataBlob);
            try
            {
                Marshal.Copy(encryptedData, 0, inBlob.pbData, encryptedData.Length);
                if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0x01 /* CRYPTPROTECT_UI_FORBIDDEN */, out outBlob))
                    throw new InvalidOperationException($"CryptUnprotectData failed: {Marshal.GetLastWin32Error()}");
                var result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, result.Length);
                return result;
            }
            finally
            {
                Marshal.FreeHGlobal(inBlob.pbData);
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            }
        }

        /// <summary>
        /// Opens a modern folder picker dialog (.NET 9 WPF native OpenFolderDialog).
        /// </summary>
        public bool BrowseAndSelectFolder(System.Windows.Window owner)
        {
            try
            {
                var dialog = new OpenFolderDialog
                {
                    Title = "Select Folder for Received Files",
                    InitialDirectory = Directory.Exists(_downloadFolder) ? _downloadFolder : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    Multiselect = false
                };

                if (dialog.ShowDialog(owner) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
                {
                    DownloadFolder = dialog.FolderName;
                    return true;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"StorageSettings: OpenFolderDialog error: {ex.Message}");
            }
            return false;
        }

        /// <summary>
        /// Opens the download folder in Windows File Explorer.
        /// </summary>
        public void OpenInExplorer()
        {
            try
            {
                Directory.CreateDirectory(_downloadFolder);
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{_downloadFolder}\"",
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"StorageSettings: Could not open explorer: {ex.Message}");
            }
        }
    }
}
