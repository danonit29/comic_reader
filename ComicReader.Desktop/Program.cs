using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using ComicReader.Desktop.Services;
using ComicReader.Services;

namespace ComicReader;

/// <summary>
/// Application entry point configuring the cross-platform Avalonia host and Skia renderer.
/// </summary>
internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        InitializeDesktopVersionAndUpdater();
        App.NativePdfRendererFactory = static () => new WindowsNativePdfRenderer();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    private static void InitializeDesktopVersionAndUpdater()
    {
        Assembly? entryAsm = Assembly.GetEntryAssembly();
        string rawVer = entryAsm?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? entryAsm?.GetName().Version?.ToString(3)
            ?? "1.3.2";

        int plusIdx = rawVer.IndexOf('+');
        if (plusIdx > 0)
        {
            rawVer = rawVer[..plusIdx];
        }

        Version currentVersion = UpdateService.ParseVersionString(rawVer);
        string normalizedVer = currentVersion.ToString(3);
        App.CurrentAppVersion = normalizedVer;

        try
        {
            string appDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "ComicReader");
            Directory.CreateDirectory(appDataDir);
            string versionMarkerPath = Path.Combine(appDataDir, "desktop_version.txt");

            if (File.Exists(versionMarkerPath))
            {
                string previousRaw = File.ReadAllText(versionMarkerPath).Trim();
                Version previousVersion = UpdateService.ParseVersionString(previousRaw);
                if (currentVersion > previousVersion)
                {
                    App.JustUpdatedToVersion = $"v{normalizedVer}";
                }
            }

            File.WriteAllText(versionMarkerPath, normalizedVer);
        }
        catch
        {
            // Ignore non-fatal marker read/write errors
        }

        App.InstallDesktopUpdateAsync = InstallDesktopUpdateAsync;
    }

    private static Task<bool> InstallDesktopUpdateAsync(string downloadedPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(downloadedPath) || !File.Exists(downloadedPath))
            {
                return Task.FromResult(false);
            }

            string? currentExePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(currentExePath) || !File.Exists(currentExePath))
            {
                return Task.FromResult(false);
            }

            string appDir = Path.GetDirectoryName(currentExePath) ?? AppContext.BaseDirectory;
            string currentExeName = Path.GetFileName(currentExePath);
            string tempWorkDir = Path.Combine(Path.GetTempPath(), "ComicReaderUpdate");
            Directory.CreateDirectory(tempWorkDir);

            string? singleExeSource = null;
            string? extractedDir = null;

            if (downloadedPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                singleExeSource = downloadedPath;
            }
            else if (downloadedPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                extractedDir = Path.Combine(tempWorkDir, "extracted");
                if (Directory.Exists(extractedDir))
                {
                    Directory.Delete(extractedDir, recursive: true);
                }

                ZipFile.ExtractToDirectory(downloadedPath, extractedDir, overwriteFiles: true);

                // Ensure the extracted primary .exe matches the current executable filename if renamed
                string expectedExeInExtract = Path.Combine(extractedDir, currentExeName);
                if (!File.Exists(expectedExeInExtract))
                {
                    string[] exes = Directory.GetFiles(extractedDir, "*.exe", SearchOption.TopDirectoryOnly);
                    if (exes.Length == 0)
                    {
                        return Task.FromResult(false);
                    }
                    File.Move(exes[0], expectedExeInExtract, overwrite: true);
                }
            }
            else
            {
                return Task.FromResult(false);
            }

            string cmdPath = Path.Combine(tempWorkDir, "apply_update.cmd");
            int pid = Environment.ProcessId;
            string scriptContent = BuildUpdaterBatchScript(
                pid,
                currentExePath,
                appDir,
                singleExeSource,
                extractedDir,
                downloadedPath);

            File.WriteAllText(cmdPath, scriptContent);

            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/C \"\"{cmdPath}\"\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = tempWorkDir
            };

            Process? launched = Process.Start(psi);
            if (launched is null)
            {
                return Task.FromResult(false);
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                {
                    desktop.Shutdown();
                }
                else
                {
                    Environment.Exit(0);
                }
            });

            return Task.FromResult(true);
        }
        catch
        {
            return Task.FromResult(false);
        }
    }

    private static string BuildUpdaterBatchScript(
        int pid,
        string targetExePath,
        string appDir,
        string? singleExeSource,
        string? extractedDir,
        string downloadedPath)
    {
        string backupPath = targetExePath + ".bak";
        string escapedTarget = targetExePath.Replace("\"", string.Empty);
        string escapedBackup = backupPath.Replace("\"", string.Empty);
        string escapedAppDir = appDir.TrimEnd('\\').Replace("\"", string.Empty);
        string escapedDownload = downloadedPath.Replace("\"", string.Empty);

        string applyBlock = singleExeSource is not null
            ? $@"copy /Y ""{singleExeSource.Replace("\"", string.Empty)}"" ""{escapedTarget}"" >NUL"
            : $@"xcopy /E /Y /I ""{extractedDir!.Replace("\"", string.Empty)}\*"" ""{escapedAppDir}\"" >NUL";

        string cleanupBlock = extractedDir is not null
            ? $@"rd /S /Q ""{extractedDir.Replace("\"", string.Empty)}"" >NUL 2>&1"
            : string.Empty;

        string findPidFilter = "\",\\\"" + pid + "\\\",\"";

        return $@"@echo off
setlocal
set ""PID={pid}""
:wait_pid
tasklist /FI ""PID eq %PID%"" /FO CSV /NH 2>NUL | findstr /C:{findPidFilter} >NUL
if ""%ERRORLEVEL%""==""0"" (
    ping -n 2 127.0.0.1 >NUL
    goto wait_pid
)
ping -n 2 127.0.0.1 >NUL

set /a RETRY=0
:backup_loop
if exist ""{escapedTarget}"" (
    move /Y ""{escapedTarget}"" ""{escapedBackup}"" >NUL 2>&1
    if errorlevel 1 (
        set /a RETRY+=1
        if %RETRY% LSS 8 (
            ping -n 2 127.0.0.1 >NUL
            goto backup_loop
        )
        goto finish
    )
)

{applyBlock}
if errorlevel 1 (
    if exist ""{escapedBackup}"" move /Y ""{escapedBackup}"" ""{escapedTarget}"" >NUL 2>&1
    goto finish
)

if exist ""{escapedBackup}"" del /F /Q ""{escapedBackup}"" >NUL 2>&1
start """" ""{escapedTarget}""

:finish
del /F /Q ""{escapedDownload}"" >NUL 2>&1
{cleanupBlock}
(goto) 2>nul & del ""%~f0""
";
    }
}
