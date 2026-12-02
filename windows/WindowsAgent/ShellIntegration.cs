using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace WindowsAgent
{
    /// <summary>
    /// Handles Windows Shell integration (SendTo context menu) and Single-Instance Named Pipe IPC.
    /// </summary>
    public static class ShellIntegration
    {
        public const string PipeName = "DeviceSyncWindowsAgentPipe";
        public const string MutexName = "DeviceSyncWindowsAgentMutex";
        public const string AppUserModelId = "DeviceSync.WindowsAgent";
        private const string ShortcutFileName = "Send via DeviceSync.lnk";
        private const string LegacyShortcutFileName = "Send to Android (DeviceSync).lnk";
        private const string StartMenuShortcutFileName = "DeviceSync.lnk";

        internal static DateTimeOffset? StartMenuShortcutCreatedUtc { get; private set; }

        private static string GetSendToFolder() => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft", "Windows", "SendTo");

        internal static string GetStartMenuShortcutPath() => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft", "Windows", "Start Menu", "Programs", StartMenuShortcutFileName);

        internal static (string TargetPath, string Arguments, string WorkingDir) ResolveLaunchSpec(
            string? currentExeOverride = null,
            string? entryDllOverride = null)
        {
            var currentExe = currentExeOverride ?? Process.GetCurrentProcess().MainModule?.FileName;
            var entryDll = entryDllOverride ?? Assembly.GetEntryAssembly()?.Location;

            if (!string.IsNullOrEmpty(currentExe) &&
                Path.GetFileNameWithoutExtension(currentExe).Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrEmpty(entryDll) &&
                (entryDllOverride != null || File.Exists(entryDll)))
            {
                return (
                    currentExe,
                    $"\"{entryDll}\"",
                    Path.GetDirectoryName(entryDll) ?? AppDomain.CurrentDomain.BaseDirectory
                );
            }

            var targetPath = (!string.IsNullOrEmpty(currentExe) && (currentExeOverride != null || File.Exists(currentExe)))
                ? currentExe
                : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "WindowsAgent.exe");
            var workingDir = Path.GetDirectoryName(targetPath) ?? AppDomain.CurrentDomain.BaseDirectory;
            return (targetPath, "", workingDir);
        }

        [DllImport("shell32.dll", SetLastError = true)]
        private static extern int SetCurrentProcessExplicitAppUserModelID([MarshalAs(UnmanagedType.LPWStr)] string appId);

        [DllImport("ole32.dll")]
        private static extern int PropVariantClear(ref PropVariant pvar);

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct PropVariant
        {
            [FieldOffset(0)] public ushort vt;
            [FieldOffset(8)] public IntPtr pointerValue;

            public static PropVariant FromString(string value) => new()
            {
                vt = 31, // VT_LPWSTR
                pointerValue = Marshal.StringToCoTaskMemUni(value)
            };
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct PropertyKey
        {
            public Guid fmtid;
            public uint pid;
        }

        [ComImport]
        [Guid("00021401-0000-0000-C000-000000000046")]
        private class CShellLink { }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("000214F9-0000-0000-C000-000000000046")]
        private interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
            void GetIDList(out IntPtr ppidl);
            void SetIDList(IntPtr pidl);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
            void GetHotkey(out short pwHotkey);
            void SetHotkey(short wHotkey);
            void GetShowCmd(out int piShowCmd);
            void SetShowCmd(int iShowCmd);
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
            void Resolve(IntPtr hwnd, uint fFlags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
        }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("0000010b-0000-0000-C000-000000000046")]
        private interface IPersistFile
        {
            void GetClassID(out Guid pClassID);
            [PreserveSig] int IsDirty();
            void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
            void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
            void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
            void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
        }

        [ComImport]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
        private interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint cProps);
            [PreserveSig] int GetAt(uint iProp, out PropertyKey pkey);
            [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant pv);
            [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant pv);
            [PreserveSig] int Commit();
        }

        private static string? EnsureExtractedAppIcon(string? appDataDir)
        {
            try
            {
                var baseIcon = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "app.ico");
                var targetDir = string.IsNullOrWhiteSpace(appDataDir)
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeviceSync")
                    : appDataDir;
                Directory.CreateDirectory(targetDir);
                var targetIcon = Path.Combine(targetDir, "app.ico");
                if (File.Exists(targetIcon) && new FileInfo(targetIcon).Length > 0)
                    return targetIcon;

                if (File.Exists(baseIcon))
                {
                    File.Copy(baseIcon, targetIcon, overwrite: true);
                    return targetIcon;
                }

                if (System.Windows.Application.Current != null)
                {
                    var res = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/app.ico"));
                    if (res?.Stream != null)
                    {
                        using var s = res.Stream;
                        using var fs = File.Create(targetIcon);
                        s.CopyTo(fs);
                        return targetIcon;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ShellIntegration: Failed extracting app.ico: {ex.Message}");
            }
            return null;
        }

        /// <summary>
        /// Sets the process AUMID and creates/verifies the Start Menu shortcut with PKEY_AppUserModel_ID
        /// via in-process C# COM (zero PowerShell, WDAC-safe).
        /// </summary>
        public static bool EnsureStartMenuAumidShortcut(string? appDataDir = null)
        {
            try
            {
                SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
            }
            catch { }

            object? linkObj = null;
            try
            {
                var shortcutPath = GetStartMenuShortcutPath();
                Directory.CreateDirectory(Path.GetDirectoryName(shortcutPath)!);

                var (targetPath, arguments, workingDir) = ResolveLaunchSpec();
                var iconPath = EnsureExtractedAppIcon(appDataDir);
                var appUserModelKey = new PropertyKey
                {
                    fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"),
                    pid = 5
                };

                bool existedBefore = File.Exists(shortcutPath);
                linkObj = new CShellLink();
                var shellLink = (IShellLinkW)linkObj;
                var persistFile = (IPersistFile)linkObj;

                if (existedBefore)
                {
                    try
                    {
                        persistFile.Load(shortcutPath, 0 /* STGM_READ */);
                        var pathSb = new StringBuilder(1024);
                        var argsSb = new StringBuilder(1024);
                        shellLink.GetPath(pathSb, pathSb.Capacity, IntPtr.Zero, 0);
                        shellLink.GetArguments(argsSb, argsSb.Capacity);

                        var storeRead = (IPropertyStore)linkObj;
                        var pvRead = default(PropVariant);
                        string existingAumid = "";
                        try
                        {
                            storeRead.GetValue(ref appUserModelKey, out pvRead);
                            if (pvRead.vt == 31 && pvRead.pointerValue != IntPtr.Zero)
                                existingAumid = Marshal.PtrToStringUni(pvRead.pointerValue) ?? "";
                        }
                        finally
                        {
                            PropVariantClear(ref pvRead);
                        }

                        if (string.Equals(pathSb.ToString().Trim(), targetPath.Trim(), StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(argsSb.ToString().Trim(), arguments.Trim(), StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(existingAumid.Trim(), AppUserModelId, StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                    catch { }
                }

                shellLink.SetPath(targetPath);
                shellLink.SetArguments(arguments);
                shellLink.SetWorkingDirectory(workingDir);
                shellLink.SetDescription("DeviceSync");
                if (!string.IsNullOrEmpty(iconPath) && File.Exists(iconPath))
                {
                    shellLink.SetIconLocation(iconPath, 0);
                }

                var propStore = (IPropertyStore)linkObj;
                var pvWrite = PropVariant.FromString(AppUserModelId);
                try
                {
                    propStore.SetValue(ref appUserModelKey, ref pvWrite);
                    propStore.Commit();
                }
                finally
                {
                    PropVariantClear(ref pvWrite);
                }

                persistFile.Save(shortcutPath, true);
                StartMenuShortcutCreatedUtc = DateTimeOffset.UtcNow;
                return File.Exists(shortcutPath);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ShellIntegration: Failed creating Start Menu AUMID shortcut: {ex.Message}");
                return false;
            }
            finally
            {
                if (linkObj != null && Marshal.IsComObject(linkObj))
                {
                    try { Marshal.FinalReleaseComObject(linkObj); } catch { }
                }
            }
        }

        /// <summary>
        /// Registers a shortcut in the user's SendTo folder (%APPDATA%\Microsoft\Windows\SendTo).
        /// Supports both direct WindowsAgent.exe and portable dotnet.exe + WindowsAgent.dll (WDAC-safe).
        /// </summary>
        public static bool RegisterSendToShortcut()
        {
            try
            {
                var sendToPath = GetSendToFolder();
                Directory.CreateDirectory(sendToPath);
                var shortcutLocation = Path.Combine(sendToPath, ShortcutFileName);
                var legacyLocation = Path.Combine(sendToPath, LegacyShortcutFileName);

                var (targetPath, arguments, workingDir) = ResolveLaunchSpec();
                var iconPath = Path.Combine(workingDir, "app.ico");
                var escShortcut = shortcutLocation.Replace("'", "''");
                var escTarget = targetPath.Replace("'", "''");
                var escArgs = arguments.Replace("'", "''");
                var escDir = workingDir.Replace("'", "''");
                var iconLine = File.Exists(iconPath) ? $"$s.IconLocation = '{iconPath.Replace("'", "''")}'; " : "";

                var psCommand = $"$s = (New-Object -ComObject WScript.Shell).CreateShortcut('{escShortcut}'); " +
                                $"$s.TargetPath = '{escTarget}'; " +
                                $"$s.Arguments = '{escArgs}'; " +
                                $"$s.WorkingDirectory = '{escDir}'; " +
                                iconLine +
                                $"$s.Description = 'Send files via DeviceSync'; " +
                                $"$s.Save()";

                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -NonInteractive -Command \"{psCommand}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false
                };

                using var process = Process.Start(psi);
                process?.WaitForExit(3000);

                if (File.Exists(shortcutLocation) && File.Exists(legacyLocation))
                {
                    try { File.Delete(legacyLocation); } catch { }
                }
                return File.Exists(shortcutLocation);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ShellIntegration: Failed to register SendTo shortcut: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Checks whether the SendTo shortcut exists and points to the active executable/arguments.
        /// </summary>
        public static bool IsSendToRegistered()
        {
            var shortcutLocation = Path.Combine(GetSendToFolder(), ShortcutFileName);
            if (!File.Exists(shortcutLocation)) return false;

            object? shell = null;
            object? shortcut = null;
            try
            {
                var shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return true;

                shell = Activator.CreateInstance(shellType);
                if (shell == null) return true;

                shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, [shortcutLocation]);
                if (shortcut == null) return false;

                var scType = shortcut.GetType();
                var actualTarget = (scType.InvokeMember("TargetPath", BindingFlags.GetProperty, null, shortcut, null) as string ?? "").Trim();
                var actualArgs = (scType.InvokeMember("Arguments", BindingFlags.GetProperty, null, shortcut, null) as string ?? "").Trim();
                var (expectedTarget, expectedArgs, _) = ResolveLaunchSpec();

                return string.Equals(actualTarget, expectedTarget.Trim(), StringComparison.OrdinalIgnoreCase) &&
                       string.Equals(actualArgs, expectedArgs.Trim(), StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return true;
            }
            finally
            {
                if (shortcut != null && Marshal.IsComObject(shortcut)) try { Marshal.FinalReleaseComObject(shortcut); } catch { }
                if (shell != null && Marshal.IsComObject(shell)) try { Marshal.FinalReleaseComObject(shell); } catch { }
            }
        }

        public static void StartIpcServer(Action<string[]> onFilesReceived, CancellationToken ct)
        {
            Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        using var pipeServer = new NamedPipeServerStream(
                            PipeName,
                            PipeDirection.In,
                            NamedPipeServerStream.MaxAllowedServerInstances,
                            PipeTransmissionMode.Byte,
                            PipeOptions.Asynchronous);

                        await pipeServer.WaitForConnectionAsync(ct);

                        using var reader = new StreamReader(pipeServer, Encoding.UTF8);
                        var content = await reader.ReadToEndAsync(ct);

                        var files = content.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
                        if (files.Length > 0)
                        {
                            onFilesReceived(files);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"ShellIntegration: IPC Server loop error: {ex.Message}");
                        await Task.Delay(1000, ct);
                    }
                }
            }, ct);
        }

        public static bool SendToPrimaryInstance(string[] args)
        {
            try
            {
                using var pipeClient = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
                pipeClient.Connect(1500);

                using var writer = new StreamWriter(pipeClient, Encoding.UTF8);
                foreach (var arg in args)
                {
                    if (File.Exists(arg) || Directory.Exists(arg))
                    {
                        writer.WriteLine(arg);
                    }
                }
                writer.Flush();
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ShellIntegration: Could not connect to primary instance: {ex.Message}");
                return false;
            }
        }
    }
}
