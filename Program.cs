using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.ComponentModel;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ChromiumLauncher
{
    internal static class Program
    {
        private static Dictionary<string, string> Config;
        private static string IniPath;
        private static string LogPath;
        private static bool IsDebugMode = false;

        private static void Log(string message)
        {
            if (!IsDebugMode) return;

            try
            {
                string logMessage = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}";
                File.AppendAllText(LogPath, logMessage);
            }
            catch { /* Silently ignore logging failures */ }
        }

        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            try
            {
                // Force the working directory to the executable's location immediately
                Environment.CurrentDirectory = AppDomain.CurrentDomain.BaseDirectory;

                // Initialize paths and config early
                Config = new Dictionary<string, string>();
                IniPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "chrlauncher.ini");
                LogPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "debug.log");
                
                LoadConfig();

                // Check INI for debug mode instead of args
                IsDebugMode = Config.GetValueOrDefault("Debug", "false").Equals("true", StringComparison.OrdinalIgnoreCase);

                if (IsDebugMode)
                {
                    Log("===============================================================");
                    Log("Application Started. Debug mode enabled via INI.");
                }

                string rawBinDir = Config.GetValueOrDefault("ChromiumDirectory", ".\\bin");
                string binDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, rawBinDir)));
                
                string exeName = Config.GetValueOrDefault("ChromiumBinary", "chrome.exe");
                string exePath = Path.Combine(binDir, exeName);

                string updateUrl = Config.GetValueOrDefault("ChromiumUpdateUrl", "");
                string cmdLine = Config.GetValueOrDefault("ChromiumCommandLine", "");
                string targetArch = Config.GetValueOrDefault("ChromiumArchitecture", "x64");
                bool enableWidevine = Config.GetValueOrDefault("ChromiumEnableWidevine", "false").Equals("true", StringComparison.OrdinalIgnoreCase);
                
                long lastCheck = long.Parse(Config.GetValueOrDefault("ChromiumLastCheck", "0"));
                int checkPeriodDays = int.Parse(Config.GetValueOrDefault("ChromiumCheckPeriod", "2"));

                Log($"Resolved paths -> BinDir: '{binDir}', ExePath: '{exePath}'");

                bool isExeMissing = !File.Exists(exePath);
                string widevineDir = Path.Combine(binDir, "WidevineCdm");
                bool isWidevineMissing = enableWidevine && !Directory.Exists(widevineDir);

                bool shouldCheckUpdate = checkPeriodDays == -1 || 
                    (checkPeriodDays > 0 && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - lastCheck > (checkPeriodDays * 86400));
                bool isExeInUse = IsChromiumRunning(binDir, exeName);

                Log($"Update conditions -> Missing Exe: {isExeMissing}, Missing Widevine: {isWidevineMissing}, ShouldCheck: {shouldCheckUpdate}, IsExeInUse: {isExeInUse}");

                // Trigger update check if needed
                if ((shouldCheckUpdate || isExeMissing || isWidevineMissing) && !isExeInUse)
                {
                    using var updateMutex = new Mutex(false, GetUpdateMutexName(binDir));
                    bool hasMutex = false;
                    try
                    {
                        try
                        {
                            hasMutex = updateMutex.WaitOne(0);
                        }
                        catch (AbandonedMutexException)
                        {
                            hasMutex = true;
                        }

                        if (!hasMutex)
                        {
                            Log("Another launcher instance is already updating this directory. Skipping update check.");
                        }
                        else
                        {
                            if (!IsChromiumRunning(binDir, exeName) && (shouldCheckUpdate || isExeMissing))
                            {
                                Log($"Initiating async update check... (Force Download: {isExeMissing})");
                                CheckAndUpdateAsync(updateUrl, binDir, exeName, isExeMissing).GetAwaiter().GetResult();
                            }

                            // Check and update Widevine CDM if enabled and browser is not running
                            if (enableWidevine && !IsChromiumRunning(binDir, exeName))
                            {
                                DownloadWidevineDirectlyAsync(binDir, exeName, targetArch).GetAwaiter().GetResult();
                            }
                        }
                    }
                    finally
                    {
                        if (hasMutex) updateMutex.ReleaseMutex();
                    }
                }

                // Final safety check: abort if we still don't have an executable
                if (!File.Exists(exePath))
                {
                    Log("Executable is missing after update phase. Aborting launch.");
                    return; 
                }

                Log("Preparing to launch Chromium...");
                LaunchChromium(exePath, cmdLine, args);
            }
            catch (Exception ex)
            {
                Log($"FATAL ERROR in Main: {ex.Message}\n{ex.StackTrace}");
                MessageBox.Show($"A fatal error occurred. Check debug.log for details.\n\n{ex.Message}", "Launcher Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            
            Log("Application Exiting.");
        }

        static void LoadConfig()
        {
            if (!File.Exists(IniPath)) return;

            var lines = File.ReadAllLines(IniPath);
            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith("#")) continue;
                
                var parts = line.Split('=', 2);
                if (parts.Length == 2)
                {
                    Config[parts[0].Trim()] = parts[1].Trim();
                }
            }
        }

        static void UpdateLastCheckTime()
        {
            if (!File.Exists(IniPath)) return;

            long currentTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var lines = File.ReadAllLines(IniPath).ToList();
            
            bool found = false;
            for (int i = 0; i < lines.Count; i++)
            {
                if (lines[i].StartsWith("ChromiumLastCheck="))
                {
                    lines[i] = $"ChromiumLastCheck={currentTimestamp}";
                    found = true;
                    break;
                }
            }

            if (!found) lines.Add($"ChromiumLastCheck={currentTimestamp}");
            
            File.WriteAllLines(IniPath, lines);
            Log($"Updated ChromiumLastCheck to {currentTimestamp}");
        }

        static async Task CheckAndUpdateAsync(string updateUrl, string binDir, string exeName, bool forceDownload)
        {
            try
            {
                string downloadUrl = null;
                long newTimestamp = 0;
                string version = "Unknown";

                using var client = new HttpClient();
                // GitHub API requires a User-Agent header
                client.DefaultRequestHeaders.UserAgent.ParseAdd("ChromiumLauncher/1.0");

                if (!string.IsNullOrEmpty(updateUrl))
                {
                    Log($"Using custom Update URL: {updateUrl}");
                    string response = await client.GetStringAsync(updateUrl);
                    
                    var apiData = response.Split(';')
                        .Select(p => p.Split('=', 2))
                        .Where(p => p.Length == 2)
                        .ToDictionary(p => p[0].Trim(), p => p[1].Trim());

                    if (apiData.TryGetValue("download", out downloadUrl) && 
                        apiData.TryGetValue("timestamp", out string newTimestampStr))
                    {
                        newTimestamp = long.Parse(newTimestampStr);
                        version = apiData.GetValueOrDefault("version", "Unknown");
                    }
                }
                else
                {
                    // Built-in GitHub API fetcher
                    string targetArch = Config.GetValueOrDefault("ChromiumArchitecture", "x64");
                    string githubApi = "https://api.github.com/repos/ungoogled-software/ungoogled-chromium-windows/releases";
                    Log($"Using built-in GitHub fetcher for architecture: {targetArch}");

                    string response = await client.GetStringAsync(githubApi);
                    using var doc = JsonDocument.Parse(response);
                    
                    foreach (var release in doc.RootElement.EnumerateArray())
                    {
                        var assets = release.GetProperty("assets");
                        JsonElement? targetAsset = null;
                        
                        foreach (var asset in assets.EnumerateArray())
                        {
                            string assetName = asset.GetProperty("name").GetString();
                            if (assetName != null && assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && assetName.Contains(targetArch, StringComparison.OrdinalIgnoreCase))
                            {
                                targetAsset = asset;
                                break;
                            }
                        }

                        if (targetAsset.HasValue)
                        {
                            downloadUrl = targetAsset.Value.GetProperty("browser_download_url").GetString();
                            
                            if (release.TryGetProperty("published_at", out JsonElement pubAt))
                            {
                                if (DateTimeOffset.TryParse(pubAt.GetString(), out DateTimeOffset publishedDate))
                                {
                                    newTimestamp = publishedDate.ToUnixTimeSeconds();
                                }
                            }

                            string releaseName = release.GetProperty("name").GetString() ?? "";
                            var match = Regex.Match(releaseName, @"(\d+\.\d+\.\d+\.\d+)");
                            if (match.Success) version = match.Groups[1].Value;
                            
                            Log($"Found GitHub Release: Version {version}, Timestamp {newTimestamp}");
                            break; // Stop looking, we found the newest compatible release
                        }
                    }
                }

                if (!string.IsNullOrEmpty(downloadUrl) && newTimestamp > 0)
                {
                    long currentLastCheck = long.Parse(Config.GetValueOrDefault("ChromiumLastCheck", "0"));

                    if (forceDownload || newTimestamp > currentLastCheck)
                    {
                        Log($"Downloading version ({version})...");
                        bool installed = await ShowDownloadUiAndInstall(downloadUrl, version, binDir, exeName);
                        if (installed)
                        {
                            UpdateLastCheckTime();
                        }
                        else
                        {
                            Log("Chromium update was skipped, cancelled, or failed. ChromiumLastCheck was not updated.");
                        }
                    }
                    else
                    {
                        Log("No new Chromium update available based on timestamp.");
                    }
                }
                else
                {
                    Log("Failed to parse valid download URL or timestamp from the update source.");
                }
            }
            catch (Exception ex) 
            { 
                Log($"Network/Update API check failed: {ex.Message}");
                
                if (forceDownload)
                {
                    MessageBox.Show($"Failed to connect to the update server to download the browser.\n\nPlease check your internet connection.\n\nError: {ex.Message}", "Network Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        static Task<bool> ShowDownloadUiAndInstall(string downloadUrl, string version, string binDir, string exeName)
        {
            using var cts = new CancellationTokenSource();
            bool skipped = false;
            bool installed = false;
            bool isInstalling = false;
            bool isCompleted = false;
            string tempZipFile = Path.Combine(Path.GetTempPath(), $"chromium_update_{Guid.NewGuid():N}.zip");

            using var form = new Form
            {
                Text = "chrlauncher updater",
                Size = new Size(400, 160),
                StartPosition = FormStartPosition.CenterScreen,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false
            };

            var lbl = new Label { Text = $"Downloading version {version}...", AutoSize = true, Location = new Point(20, 20) };
            var pbar = new ProgressBar { Location = new Point(20, 50), Size = new Size(340, 25), Style = ProgressBarStyle.Continuous };
            var btnSkip = new Button { Text = "Skip", Location = new Point(285, 85) };

            btnSkip.Click += (s, e) =>
            {
                if (isInstalling || skipped) return;
                Log("User clicked Skip.");
                skipped = true;
                btnSkip.Enabled = false;
                lbl.Text = "Cancelling...";
                cts.Cancel();
            };

            form.FormClosing += (s, e) =>
            {
                if (!isCompleted)
                {
                    e.Cancel = true;
                    if (!isInstalling && !skipped)
                    {
                        Log("User closed updater window.");
                        skipped = true;
                        btnSkip.Enabled = false;
                        lbl.Text = "Cancelling...";
                        cts.Cancel();
                    }
                }
            };

            form.Controls.Add(lbl);
            form.Controls.Add(pbar);
            form.Controls.Add(btnSkip);

            form.Shown += async (s, e) =>
            {
                try
                {
                    using var client = new HttpClient();
                    using var response = await client.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                    
                    response.EnsureSuccessStatusCode();
                    long? totalBytes = response.Content.Headers.ContentLength;

                    using (var contentStream = await response.Content.ReadAsStreamAsync(cts.Token))
                    using (var fileStream = new FileStream(tempZipFile, FileMode.Create, FileAccess.Write, FileShare.None, 8192, true))
                    {
                        var buffer = new byte[8192];
                        long totalRead = 0;

                        while (!cts.Token.IsCancellationRequested)
                        {
                            int read = await contentStream.ReadAsync(buffer, 0, buffer.Length, cts.Token);
                            if (read == 0) break;

                            await fileStream.WriteAsync(buffer, 0, read, cts.Token);
                            totalRead += read;

                            if (totalBytes.HasValue && totalBytes.Value > 0)
                            {
                                int percentage = (int)Math.Clamp((totalRead * 100) / totalBytes.Value, 0, 100);
                                pbar.Value = percentage;
                            }
                        }
                    }

                    if (!skipped && !cts.Token.IsCancellationRequested)
                    {
                        isInstalling = true;
                        btnSkip.Enabled = false;
                        lbl.Text = "Extracting and installing...";
                        pbar.Style = ProgressBarStyle.Marquee;
                        
                        installed = await Task.Run(() => InstallUpdate(tempZipFile, binDir, exeName, form));
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) 
                { 
                    Log($"Download/Install failed: {ex.Message}");
                    MessageBox.Show(form, "Update failed: " + ex.Message, "Download Error", MessageBoxButtons.OK, MessageBoxIcon.Error); 
                }
                finally 
                { 
                    try
                    {
                        if (File.Exists(tempZipFile)) File.Delete(tempZipFile);
                    }
                    catch { }

                    isCompleted = true;
                    if (!form.IsDisposed) form.Close(); 
                }
            };

            Application.Run(form);
            return Task.FromResult(installed);
        }

        static bool InstallUpdate(string zipPath, string binDir, string exeName, Form ownerForm)
        {
            string normalizedBinDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(binDir));
            string? parentDir = Path.GetDirectoryName(normalizedBinDir);
            string stagingBaseDir = !string.IsNullOrEmpty(parentDir) ? parentDir : Path.GetTempPath();
            Directory.CreateDirectory(stagingBaseDir);

            string tempExtractDir = Path.Combine(stagingBaseDir, $".chrlauncher_extract_{Guid.NewGuid():N}");
            string? backupDir = null;
            bool swapped = false;

            try
            {
                ZipFile.ExtractToDirectory(zipPath, tempExtractDir);

                var extractedDirs = Directory.GetDirectories(tempExtractDir);
                var extractedFiles = Directory.GetFiles(tempExtractDir);
                string sourceDir = (extractedDirs.Length == 1 && extractedFiles.Length == 0) ? extractedDirs[0] : tempExtractDir;

                swapped = SwapDirectoryWithLockHandling(sourceDir, normalizedBinDir, normalizedBinDir, exeName, stagingBaseDir, ownerForm, out backupDir);
                if (!swapped) return false;

                if (backupDir != null)
                {
                    string oldWidevineDir = Path.Combine(backupDir, "WidevineCdm");
                    if (Directory.Exists(oldWidevineDir))
                    {
                        Log("Restoring WidevineCdm folder to new bin directory...");
                        string restoredWidevineDir = Path.Combine(normalizedBinDir, "WidevineCdm");
                        if (Directory.Exists(restoredWidevineDir)) Directory.Delete(restoredWidevineDir, true);
                        MoveDirectorySafe(oldWidevineDir, restoredWidevineDir);
                    }
                }

                return true;
            }
            finally
            {
                if (swapped && backupDir != null && Directory.Exists(normalizedBinDir))
                {
                    try
                    {
                        if (Directory.Exists(backupDir)) Directory.Delete(backupDir, true);
                    }
                    catch (Exception ex)
                    {
                        Log($"Warning: Could not delete backup directory '{backupDir}': {ex.Message}");
                    }
                }

                try
                {
                    if (Directory.Exists(tempExtractDir)) Directory.Delete(tempExtractDir, true);
                }
                catch (Exception ex)
                {
                    Log($"Warning: Could not delete temp extract directory '{tempExtractDir}': {ex.Message}");
                }
            }
        }

        static bool SwapDirectoryWithLockHandling(
            string sourceDir,
            string targetDir,
            string lockCheckBinDir,
            string exeName,
            string stagingBaseDir,
            Form ownerForm,
            out string? backupDir)
        {
            backupDir = null;

            while (true)
            {
                if (IsChromiumRunning(lockCheckBinDir, exeName))
                {
                    Log("Chromium is running while attempting to install update. Prompting user.");
                    if (!PromptRetryLockedInstall(ownerForm, "Chromium is currently running.\n\nPlease close all browser windows and click Retry to finish installing the update, or Cancel to postpone it."))
                    {
                        Log("Update installation cancelled by user because browser is running.");
                        return false;
                    }
                    continue;
                }

                try
                {
                    if (Directory.Exists(targetDir))
                    {
                        backupDir = Path.Combine(stagingBaseDir, $".chrlauncher_backup_{Guid.NewGuid():N}");
                        Directory.Move(targetDir, backupDir);
                    }

                    try
                    {
                        MoveDirectorySafe(sourceDir, targetDir);
                    }
                    catch
                    {
                        if (backupDir != null && Directory.Exists(backupDir) && !Directory.Exists(targetDir))
                        {
                            try { Directory.Move(backupDir, targetDir); } catch { }
                        }
                        throw;
                    }

                    return true;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    if (!Directory.Exists(targetDir) && backupDir != null && Directory.Exists(backupDir))
                    {
                        throw;
                    }

                    backupDir = null;
                    Log($"Directory swap blocked by file lock or access error: {ex.Message}");
                    if (!PromptRetryLockedInstall(ownerForm, $"Browser files are currently locked and cannot be replaced ({ex.Message}).\n\nPlease close all browser windows and click Retry to finish installing the update, or Cancel to postpone it."))
                    {
                        Log("Update installation cancelled by user due to locked files.");
                        return false;
                    }
                }
            }
        }

        static bool PromptRetryLockedInstall(Form ownerForm, string message)
        {
            DialogResult result = DialogResult.Cancel;
            if (!ownerForm.IsDisposed && ownerForm.IsHandleCreated)
            {
                ownerForm.Invoke((Action)(() =>
                {
                    result = MessageBox.Show(
                        ownerForm,
                        message,
                        "Browser Running",
                        MessageBoxButtons.RetryCancel,
                        MessageBoxIcon.Warning);
                }));
            }
            else
            {
                result = MessageBox.Show(
                    message,
                    "Browser Running",
                    MessageBoxButtons.RetryCancel,
                    MessageBoxIcon.Warning);
            }
            return result == DialogResult.Retry;
        }

        static void MoveDirectorySafe(string sourceDir, string destDir)
        {
            string? sourceRoot = Path.GetPathRoot(Path.GetFullPath(sourceDir));
            string? destRoot = Path.GetPathRoot(Path.GetFullPath(destDir));

            if (string.Equals(sourceRoot, destRoot, StringComparison.OrdinalIgnoreCase))
            {
                Directory.Move(sourceDir, destDir);
                return;
            }

            Directory.CreateDirectory(destDir);
            foreach (string dirPath in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
            {
                Directory.CreateDirectory(dirPath.Replace(sourceDir, destDir));
            }
            foreach (string filePath in Directory.GetFiles(sourceDir, "*.*", SearchOption.AllDirectories))
            {
                File.Move(filePath, filePath.Replace(sourceDir, destDir));
            }
            Directory.Delete(sourceDir, true);
        }

        static string GetUpdateMutexName(string binDir)
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(binDir.ToUpperInvariant()));
            return $"Local\\ChromiumLauncher_Update_{Convert.ToHexString(hash)[..16]}";
        }
        
        static async Task DownloadWidevineDirectlyAsync(string binDir, string exeName, string targetArch)
        {
            try
            {
                Log($"Checking Mozilla's Widevine tracker for ({targetArch}) updates...");
                using var client = new HttpClient();
                client.DefaultRequestHeaders.UserAgent.ParseAdd("ChromiumLauncher/1.0");

                // Map target architecture to Mozilla's platform keys
                string platformKey = "WINNT_x86_64-msvc"; // Default x64
                if (targetArch.Equals("arm64", StringComparison.OrdinalIgnoreCase) || targetArch.Equals("aarch64", StringComparison.OrdinalIgnoreCase))
                {
                    platformKey = "WINNT_aarch64-msvc-aarch64";
                }
                else if (targetArch.Equals("x86", StringComparison.OrdinalIgnoreCase) || targetArch.Equals("ia32", StringComparison.OrdinalIgnoreCase) || targetArch.Equals("win32", StringComparison.OrdinalIgnoreCase))
                {
                    platformKey = "WINNT_x86-msvc";
                }

                string jsonUrl = "https://raw.githubusercontent.com/mozilla-firefox/firefox/main/toolkit/content/gmp-sources/widevinecdm.json";
                string json = await client.GetStringAsync(jsonUrl);
                using var doc = JsonDocument.Parse(json);
                
                // Extract the parent module to get the version correctly
                var widevineModule = doc.RootElement
                    .GetProperty("vendors")
                    .GetProperty("gmp-widevinecdm");

                var platforms = widevineModule.GetProperty("platforms");

                if (!platforms.TryGetProperty(platformKey, out JsonElement platformData))
                {
                    Log($"Error: Platform key '{platformKey}' not found in Widevine JSON tracker.");
                    return;
                }

                string downloadUrl = platformData.GetProperty("fileUrl").GetString();
                string remoteVersion = widevineModule.GetProperty("version").GetString();

                if (string.IsNullOrEmpty(downloadUrl) || string.IsNullOrEmpty(remoteVersion))
                {
                    Log("Failed to locate Widevine download URL or version in JSON.");
                    return;
                }

                // Check local installed version
                string widevineDir = Path.Combine(binDir, "WidevineCdm");
                string manifestPath = Path.Combine(widevineDir, "manifest.json");

                if (File.Exists(manifestPath))
                {
                    try
                    {
                        string manifestJson = File.ReadAllText(manifestPath);
                        using var manifestDoc = JsonDocument.Parse(manifestJson);
                        if (manifestDoc.RootElement.TryGetProperty("version", out JsonElement localVerElem))
                        {
                            if (localVerElem.GetString() == remoteVersion)
                            {
                                Log($"Widevine is already up to date (Version {remoteVersion}). Skipping download.");
                                return;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Log($"Failed to parse existing Widevine manifest.json: {ex.Message}. Proceeding with fresh download.");
                    }
                }

                Log($"Downloading Widevine update (Version {remoteVersion}) from: {downloadUrl}");
                
                // --- UI Download Logic ---
                using var cts = new CancellationTokenSource();
                bool skipped = false;
                bool isInstalling = false;
                bool isCompleted = false;

                using var form = new Form
                {
                    Text = "Widevine Updater",
                    Size = new Size(400, 160),
                    StartPosition = FormStartPosition.CenterScreen,
                    FormBorderStyle = FormBorderStyle.FixedDialog,
                    MaximizeBox = false,
                    MinimizeBox = false
                };

                var lbl = new Label { Text = $"Downloading Widevine {remoteVersion}...", AutoSize = true, Location = new Point(20, 20) };
                var pbar = new ProgressBar { Location = new Point(20, 50), Size = new Size(340, 25), Style = ProgressBarStyle.Continuous };
                var btnSkip = new Button { Text = "Skip", Location = new Point(285, 85) };

                btnSkip.Click += (s, e) =>
                {
                    if (isInstalling || skipped) return;
                    Log("User clicked Skip for Widevine.");
                    skipped = true;
                    btnSkip.Enabled = false;
                    lbl.Text = "Cancelling...";
                    cts.Cancel();
                };

                form.FormClosing += (s, e) =>
                {
                    if (!isCompleted)
                    {
                        e.Cancel = true;
                        if (!isInstalling && !skipped)
                        {
                            Log("User closed Widevine updater window.");
                            skipped = true;
                            btnSkip.Enabled = false;
                            lbl.Text = "Cancelling...";
                            cts.Cancel();
                        }
                    }
                };

                form.Controls.Add(lbl);
                form.Controls.Add(pbar);
                form.Controls.Add(btnSkip);

                form.Shown += async (s, e) =>
                {
                    try
                    {
                        using var dlClient = new HttpClient();
                        using var response = await dlClient.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                        response.EnsureSuccessStatusCode();
                        long? totalBytes = response.Content.Headers.ContentLength;

                        using var contentStream = await response.Content.ReadAsStreamAsync(cts.Token);
                        using var ms = new MemoryStream(); // Download into memory

                        var buffer = new byte[8192];
                        long totalRead = 0;

                        while (!cts.Token.IsCancellationRequested)
                        {
                            int read = await contentStream.ReadAsync(buffer, 0, buffer.Length, cts.Token);
                            if (read == 0) break;

                            await ms.WriteAsync(buffer, 0, read, cts.Token);
                            totalRead += read;

                            if (totalBytes.HasValue && totalBytes.Value > 0)
                            {
                                int percentage = (int)Math.Clamp((totalRead * 100) / totalBytes.Value, 0, 100);
                                pbar.Value = percentage;
                            }
                        }

                        if (!skipped && !cts.Token.IsCancellationRequested)
                        {
                            isInstalling = true;
                            btnSkip.Enabled = false;
                            lbl.Text = "Extracting Widevine payload...";
                            pbar.Style = ProgressBarStyle.Marquee;
                            
                            await Task.Run(() => 
                            {
                                byte[] crxBytes = ms.ToArray();
                                int zipStart = -1;

                                // Locate ZIP header signature (PK\x03\x04 or 50 4B 03 04)
                                for (int i = 0; i < crxBytes.Length - 3; i++)
                                {
                                    if (crxBytes[i] == 0x50 && crxBytes[i + 1] == 0x4B && crxBytes[i + 2] == 0x03 && crxBytes[i + 3] == 0x04)
                                    {
                                        zipStart = i;
                                        break;
                                    }
                                }

                                if (zipStart == -1)
                                {
                                    Log("Failed to locate ZIP signature within CRX3 payload.");
                                    return;
                                }

                                Directory.CreateDirectory(binDir);
                                string tempZip = Path.Combine(Path.GetTempPath(), $"widevine_payload_{Guid.NewGuid():N}.zip");
                                string widevineStagingDir = Path.Combine(binDir, $".widevine_staging_{Guid.NewGuid():N}");
                                string? widevineBackupDir = null;
                                bool swapped = false;

                                try
                                {
                                    using (var fs = new FileStream(tempZip, FileMode.Create))
                                    {
                                        fs.Write(crxBytes, zipStart, crxBytes.Length - zipStart);
                                    }

                                    ZipFile.ExtractToDirectory(tempZip, widevineStagingDir);
                                    swapped = SwapDirectoryWithLockHandling(widevineStagingDir, widevineDir, binDir, exeName, binDir, form, out widevineBackupDir);
                                    if (swapped)
                                    {
                                        Log($"Widevine CDM ({targetArch}) updated successfully to version {remoteVersion}.");
                                    }
                                }
                                finally
                                {
                                    try
                                    {
                                        if (File.Exists(tempZip)) File.Delete(tempZip);
                                    }
                                    catch { }

                                    if (swapped && widevineBackupDir != null && Directory.Exists(widevineDir))
                                    {
                                        try
                                        {
                                            if (Directory.Exists(widevineBackupDir)) Directory.Delete(widevineBackupDir, true);
                                        }
                                        catch { }
                                    }

                                    try
                                    {
                                        if (Directory.Exists(widevineStagingDir)) Directory.Delete(widevineStagingDir, true);
                                    }
                                    catch { }
                                }
                            });
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        Log($"Widevine payload download/extraction failed: {ex.Message}");
                        MessageBox.Show(form, "Widevine Update failed: " + ex.Message, "Download Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                    finally
                    {
                        isCompleted = true;
                        if (!form.IsDisposed) form.Close();
                    }
                };

                Application.Run(form);
            }
            catch (Exception ex)
            {
                Log($"Widevine download/update failed: {ex.Message}");
            }
        }

        static void LaunchChromium(string exePath, string cmdLine, string[] args)
        {
            var formattedArgs = args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a);
            string passedArgs = string.Join(" ", formattedArgs);
            string finalArguments = $"{cmdLine} {passedArgs}".Trim();
            
            Log($"Starting Process: {exePath}");
            Log($"Arguments: {finalArguments}");

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = finalArguments,
                    WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory, 
                    UseShellExecute = false
                });
            }
            catch (Exception ex)
            {
                Log($"Failed to start process: {ex.Message}");
                MessageBox.Show($"Failed to launch browser:\n{ex.Message}", "Launch Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        static bool IsChromiumRunning(string binDirectory, string exeName)
        {
            if (!Directory.Exists(binDirectory)) return false;

            string fullBinDir = Path.GetFullPath(binDirectory);
            string normalizedBinDir = fullBinDir.EndsWith(Path.DirectorySeparatorChar)
                ? fullBinDir
                : fullBinDir + Path.DirectorySeparatorChar;
            string exeFullPath = Path.GetFullPath(Path.Combine(fullBinDir, exeName));

            Process[] processes = Process.GetProcesses();
            try
            {
                foreach (Process p in processes)
                {
                    try
                    {
                        string? processPath = p.MainModule?.FileName;
                        if (!string.IsNullOrEmpty(processPath) &&
                            (processPath.StartsWith(normalizedBinDir, StringComparison.OrdinalIgnoreCase) ||
                             processPath.Equals(exeFullPath, StringComparison.OrdinalIgnoreCase)))
                        {
                            return true;
                        }
                    }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }
                }
            }
            finally
            {
                foreach (Process p in processes)
                {
                    p.Dispose();
                }
            }

            return false;
        }
    }
}
