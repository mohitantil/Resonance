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
        private const string ShortcutFileName = "Send via DeviceSync.lnk";
        private const string LegacyShortcutFileName = "Send to Android (DeviceSync).lnk";

        private static string GetSendToFolder() => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft", "Windows", "SendTo");

        private static (string TargetPath, string Arguments, string WorkingDir) ResolveLaunchSpec()
        {
            var currentExe = Process.GetCurrentProcess().MainModule?.FileName;
            var entryDll = Assembly.GetEntryAssembly()?.Location;

            if (!string.IsNullOrEmpty(currentExe) &&
                Path.GetFileNameWithoutExtension(currentExe).Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrEmpty(entryDll) &&
                File.Exists(entryDll))
            {
                return (
                    currentExe,
                    $"\"{entryDll}\"",
                    Path.GetDirectoryName(entryDll) ?? AppDomain.CurrentDomain.BaseDirectory
                );
            }

            var targetPath = (!string.IsNullOrEmpty(currentExe) && File.Exists(currentExe))
                ? currentExe
                : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "WindowsAgent.exe");
            var workingDir = Path.GetDirectoryName(targetPath) ?? AppDomain.CurrentDomain.BaseDirectory;
            return (targetPath, "", workingDir);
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
