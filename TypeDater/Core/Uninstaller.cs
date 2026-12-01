using System.Diagnostics;
using System.Text;
using Microsoft.Win32;

namespace TypeDater.Core
{
    public static class Uninstaller
    {
        private const string RegistryPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Typedeaf.TypeDitor";
        private const string HelperPrefix = "TypeDater-uninstall-";

        public static void Register(string installDirectory, string version)
        {
            if (!OperatingSystem.IsWindows()) return;

            var directory = Path.GetFullPath(installDirectory);
            var executable = Path.Combine(directory, AppState.TypeDaterExeName);
            using var key = Registry.LocalMachine.CreateSubKey(RegistryPath)
                ?? throw new InvalidOperationException("Could not register the TypeDitor uninstaller.");
            key.SetValue("DisplayName", "TypeDitor");
            key.SetValue("DisplayVersion", version);
            key.SetValue("Publisher", "Typedeaf");
            key.SetValue("InstallLocation", directory);
            key.SetValue("DisplayIcon", Path.Combine(directory, AppState.TypeDitorExeName));
            key.SetValue("UninstallString", $"\"{executable}\" --uninstall");
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }

        public static void ValidateDirectory(string directory)
        {
            var fullPath = Path.GetFullPath(directory);
            var root = Path.GetPathRoot(fullPath);
            if (string.Equals(Path.TrimEndingDirectorySeparator(fullPath), Path.TrimEndingDirectorySeparator(root!), PathComparison)
                || !File.Exists(Path.Combine(fullPath, AppState.TypeDitorExeName))
                || !File.Exists(Path.Combine(fullPath, Manifest.FileName)))
            {
                throw new InvalidOperationException($"'{fullPath}' is not a valid TypeDitor installation.");
            }
        }

        public static bool StartHelper(string installDirectory, Logger logger)
        {
            var self = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate TypeDater.");
            if (File.Exists(Path.Combine(installDirectory, "TypeDater.deps.json")))
                throw new InvalidOperationException("Uninstall requires the single-file TypeDater release.");

            var helperDirectory = Path.Combine(Path.GetTempPath(), HelperPrefix + Guid.NewGuid().ToString("N"));
            if (IsInside(helperDirectory, installDirectory))
                throw new InvalidOperationException("The temporary directory must be outside the installation folder.");
            Directory.CreateDirectory(helperDirectory);
            try
            {
                var helper = Path.Combine(helperDirectory, AppState.TypeDaterExeName);
                File.Copy(self, helper);
                var start = new ProcessStartInfo { FileName = helper, WorkingDirectory = helperDirectory, UseShellExecute = false };
                start.ArgumentList.Add("--uninstall");
                start.ArgumentList.Add("--uninstall-directory");
                start.ArgumentList.Add(Path.GetFullPath(installDirectory));
                start.ArgumentList.Add("--uninstall-parent");
                start.ArgumentList.Add(Environment.ProcessId.ToString());
                if (Process.Start(start) == null) throw new InvalidOperationException("Could not start the uninstaller.");
                return true;
            }
            catch
            {
                Directory.Delete(helperDirectory, recursive: true);
                throw;
            }
        }

        public static void WaitForParent(string[] args)
        {
            var index = Array.IndexOf(args, "--uninstall-parent");
            if (index < 0 || index + 1 >= args.Length || !int.TryParse(args[index + 1], out var pid))
                throw new ArgumentException("Invalid uninstall helper parent process.");
            try
            {
                using var process = Process.GetProcessById(pid);
                process.WaitForExit();
            }
            catch (ArgumentException)
            {
                // The original process has already exited.
            }
        }

        public static void CleanupHelper(string directory, Logger logger)
        {
            var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            if (!string.Equals(Path.GetDirectoryName(fullPath), temp, PathComparison)
                || !Path.GetFileName(fullPath).StartsWith(HelperPrefix, StringComparison.Ordinal))
            {
                logger.Log($"Refusing to clean up an unexpected helper directory: {fullPath}");
                return;
            }

            var script = $"Wait-Process -Id {Environment.ProcessId} -ErrorAction SilentlyContinue; Remove-Item -LiteralPath '{Quote(fullPath)}' -Recurse -Force";
            try
            {
                var start = PowerShell(script);
                start.UseShellExecute = false;
                start.CreateNoWindow = true;
                if (Process.Start(start) == null) throw new InvalidOperationException("Could not start helper cleanup.");
            }
            catch (Exception e)
            {
                logger.Log(e, "starting uninstall helper cleanup");
            }
        }

        public static void Uninstall(string directory, Logger logger)
        {
            directory = Path.GetFullPath(directory);
            ValidateDirectory(directory);
            foreach (var process in Process.GetProcessesByName("TypeDitor"))
            {
                using (process)
                {
                    var executable = process.MainModule?.FileName;
                    if (executable != null && string.Equals(Path.GetFullPath(executable),
                            Path.Combine(directory, AppState.TypeDitorExeName), PathComparison))
                        throw new InvalidOperationException("Close TypeDitor before uninstalling it.");
                }
            }

            RemoveShortcuts(directory, logger);
            RemoveTyperPath(directory);
            Directory.Delete(directory, recursive: true);
            if (OperatingSystem.IsWindows())
            {
                using var key = Registry.LocalMachine.OpenSubKey(RegistryPath);
                var registeredDirectory = key?.GetValue("InstallLocation") as string;
                if (registeredDirectory != null && SamePath(registeredDirectory, directory))
                    Registry.LocalMachine.DeleteSubKeyTree(RegistryPath);
            }
        }

        private static void RemoveShortcuts(string directory, Logger logger)
        {
            var executable = Path.Combine(directory, AppState.TypeDitorExeName);
            if (OperatingSystem.IsWindows())
            {
                var folders = new[] { Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) };
                foreach (var folder in folders)
                {
                    var shortcut = Path.Combine(folder, "TypeDitor.lnk");
                    if (!File.Exists(shortcut)) continue;
                    var script = $"$ErrorActionPreference='Stop'; $s=(New-Object -ComObject WScript.Shell).CreateShortcut('{Quote(shortcut)}'); if ($s.TargetPath -eq '{Quote(executable)}') {{ Remove-Item -LiteralPath '{Quote(shortcut)}' -Force }}";
                    var result = new ProcessRunner(logger).Run("powershell", PowerShell(script).ArgumentList).GetAwaiter().GetResult();
                    if (!result.Success) throw new InvalidOperationException($"Could not remove shortcut '{shortcut}': {result.Error}");
                }
            }
            else
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                foreach (var folder in new[] { Path.Combine(home, ".local", "share", "applications"), Path.Combine(home, "Desktop") })
                {
                    var path = Path.Combine(folder, "typeditor.desktop");
                    if (File.Exists(path) && File.ReadAllLines(path).Contains($"Exec=\"{executable}\""))
                        File.Delete(path);
                }
            }
        }

        private static void RemoveTyperPath(string directory)
        {
            var typer = Path.Combine(directory, "typer");
            if (OperatingSystem.IsWindows())
            {
                foreach (var target in new[] { EnvironmentVariableTarget.Machine, EnvironmentVariableTarget.User })
                {
                    var value = Environment.GetEnvironmentVariable("TYPER_PATH", target);
                    if (value != null && SamePath(value, typer))
                        Environment.SetEnvironmentVariable("TYPER_PATH", null, target);
                }
            }
            else
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                foreach (var profile in new[] { Path.Combine(home, ".bashrc"), Path.Combine(home, ".profile") })
                {
                    if (!File.Exists(profile)) continue;
                    var lines = File.ReadAllLines(profile).ToList();
                    var export = $"export TYPER_PATH=\"{typer}\"";
                    var alias = $"alias typer=\"{Path.Combine(typer, "typer.sh")}\"";
                    var changed = false;
                    for (var i = lines.Count - 1; i >= 0; i--)
                    {
                        if (lines[i] != "# Added by TypeDater") continue;
                        var end = i + 1;
                        while (end < lines.Count && (lines[end] == export || lines[end] == alias)) end++;
                        if (end > i + 1)
                        {
                            lines.RemoveRange(i, end - i);
                            changed = true;
                        }
                    }
                    if (changed) File.WriteAllLines(profile, lines);
                }
            }
        }

        private static ProcessStartInfo PowerShell(string script)
        {
            var start = new ProcessStartInfo { FileName = "powershell" };
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-NonInteractive");
            start.ArgumentList.Add("-EncodedCommand");
            start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
            return start;
        }

        private static string Quote(string value) => value.Replace("'", "''");
        private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        private static bool SamePath(string first, string second) =>
            string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)), PathComparison);
        private static bool IsInside(string path, string directory) =>
            Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar, PathComparison);
    }
}
