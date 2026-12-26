using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AppleMusicLyrics.Services;

public sealed record UpdateCheckResult(
    string Status, // "idle" | "checking" | "up-to-date" | "available" | "downloading" | "installing" | "error"
    string CurrentVersion,
    string? LatestVersion,
    string? ReleaseNotes,
    string? PublishedAt,
    string? DownloadUrl,
    string? Sha256,
    string? ReleasePageUrl,
    int ProgressPercent,
    string Message
);

/// <summary>
/// v1.5 GitHub Releases Auto-Update Service:
///   - Fetches fixed manifest `releases/latest/download/latest.json` (with fallback to GitHub Releases API).
///   - Supports silent background check ~4.5s after entering main view (never crashes or toasts on offline).
///   - Streams new single-file `.exe` with real-time progress %, verifies SHA-256 checksum when provided,
///     and hands off to a hidden self-cleaning updater script to replace the running executable and relaunch.
/// </summary>
public sealed class UpdateService
{
    public const string RepoUrl = "https://github.com/SANAE518/apple-music-desktop-lyrics";
    public const string LatestManifestUrl = "https://github.com/SANAE518/apple-music-desktop-lyrics/releases/latest/download/latest.json";
    public const string LatestApiUrl = "https://api.github.com/repos/SANAE518/apple-music-desktop-lyrics/releases/latest";
    public const string ReleasesPageUrl = "https://github.com/SANAE518/apple-music-desktop-lyrics/releases/latest";

    private readonly HttpClient _http;
    private readonly SemaphoreSlim _opLock = new(1, 1);
    private UpdateCheckResult _lastResult;

    public event Action<UpdateCheckResult>? StateChanged;
    public UpdateCheckResult LastResult => _lastResult;

    public UpdateService(HttpClient http)
    {
        _http = http;
        _lastResult = new UpdateCheckResult(
            Status: "idle",
            CurrentVersion: AppLogger.AppVersion,
            LatestVersion: null,
            ReleaseNotes: null,
            PublishedAt: null,
            DownloadUrl: null,
            Sha256: null,
            ReleasePageUrl: ReleasesPageUrl,
            ProgressPercent: 0,
            Message: $"当前版本 v{AppLogger.AppVersion}"
        );
    }

    private void Publish(UpdateCheckResult result)
    {
        _lastResult = result;
        StateChanged?.Invoke(result);
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(bool silent, CancellationToken ct)
    {
        if (!await _opLock.WaitAsync(0, ct))
            return _lastResult;

        try
        {
            string currentVer = AppLogger.AppVersion;
            if (!silent)
            {
                Publish(_lastResult with
                {
                    Status = "checking",
                    CurrentVersion = currentVer,
                    ProgressPercent = 0,
                    Message = "正在检查 GitHub 最新版本…"
                });
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));
            var token = timeoutCts.Token;

            var manifest = await TryFetchLatestManifestAsync(token)
                           ?? await TryFetchGithubLatestReleaseApiAsync(token);

            if (manifest is null)
            {
                if (silent)
                {
                    // Silent mode: quietly return to idle without disturbing the user offline
                    var quiet = _lastResult with
                    {
                        Status = "idle",
                        CurrentVersion = currentVer,
                        Message = $"当前版本 v{currentVer}"
                    };
                    Publish(quiet);
                    return quiet;
                }

                var err = new UpdateCheckResult(
                    Status: "error",
                    CurrentVersion: currentVer,
                    LatestVersion: null,
                    ReleaseNotes: null,
                    PublishedAt: null,
                    DownloadUrl: null,
                    Sha256: null,
                    ReleasePageUrl: ReleasesPageUrl,
                    ProgressPercent: 0,
                    Message: "暂时无法连接 GitHub 检查更新，请检查网络或稍后重试"
                );
                Publish(err);
                return err;
            }

            if (IsNewerVersion(manifest.Version, currentVer))
            {
                var avail = new UpdateCheckResult(
                    Status: "available",
                    CurrentVersion: currentVer,
                    LatestVersion: manifest.Version,
                    ReleaseNotes: manifest.Notes,
                    PublishedAt: manifest.PubDate,
                    DownloadUrl: manifest.DownloadUrl,
                    Sha256: manifest.Sha256,
                    ReleasePageUrl: manifest.ReleasePageUrl ?? ReleasesPageUrl,
                    ProgressPercent: 0,
                    Message: $"发现新版本 v{manifest.Version}"
                );
                Publish(avail);
                return avail;
            }

            var upToDate = new UpdateCheckResult(
                Status: "up-to-date",
                CurrentVersion: currentVer,
                LatestVersion: manifest.Version,
                ReleaseNotes: manifest.Notes,
                PublishedAt: manifest.PubDate,
                DownloadUrl: manifest.DownloadUrl,
                Sha256: manifest.Sha256,
                ReleasePageUrl: manifest.ReleasePageUrl ?? ReleasesPageUrl,
                ProgressPercent: 0,
                Message: $"当前已是最新版本（v{currentVer}）"
            );
            Publish(upToDate);
            return upToDate;
        }
        catch (Exception ex)
        {
            AppLogger.Log($"UpdateService.CheckForUpdatesAsync warning: {ex.Message}");
            if (silent)
            {
                return _lastResult;
            }
            var err = _lastResult with
            {
                Status = "error",
                ProgressPercent = 0,
                Message = "检查更新失败，请检查网络连接或前往 GitHub 手动查看"
            };
            Publish(err);
            return err;
        }
        finally
        {
            _opLock.Release();
        }
    }

    /// <summary>
    /// Downloads the latest executable with progress reporting, validates SHA-256 when available,
    /// spawns a hidden replacement & relaunch script, and returns true so the host can exit cleanly.
    /// </summary>
    public async Task<bool> DownloadAndInstallAsync(CancellationToken ct)
    {
        if (!await _opLock.WaitAsync(0, ct))
            return false;

        string? downloadedTempPath = null;
        try
        {
            var current = _lastResult;
            if (string.IsNullOrWhiteSpace(current.DownloadUrl))
            {
                Publish(current with
                {
                    Status = "error",
                    Message = "未找到安装包下载地址，请前往 GitHub Releases 手动下载"
                });
                return false;
            }

            string currentExePath = Environment.ProcessPath ?? string.Empty;
            if (string.IsNullOrWhiteSpace(currentExePath)
                || !currentExePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(currentExePath).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            {
                Publish(current with
                {
                    Status = "error",
                    Message = "开发运行模式下不支持原地替换，请前往 GitHub Releases 下载正式版"
                });
                return false;
            }

            Publish(current with
            {
                Status = "downloading",
                ProgressPercent = 0,
                Message = $"正在下载 v{current.LatestVersion}（0%）…"
            });

            string updateDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AppleMusicLyrics",
                "updates"
            );
            Directory.CreateDirectory(updateDir);
            downloadedTempPath = Path.Combine(updateDir, $"AppleMusicLyrics-{current.LatestVersion ?? "latest"}.exe.download");
            if (File.Exists(downloadedTempPath)) File.Delete(downloadedTempPath);

            using var req = new HttpRequestMessage(HttpMethod.Get, current.DownloadUrl);
            req.Headers.TryAddWithoutValidation("Accept", "application/octet-stream");
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                Publish(current with
                {
                    Status = "error",
                    ProgressPercent = 0,
                    Message = $"下载更新失败（HTTP {(int)resp.StatusCode}），请稍后重试或前往 GitHub 下载"
                });
                return false;
            }

            long totalBytes = resp.Content.Headers.ContentLength ?? -1;
            long received = 0;
            int lastReportedPct = -1;
            var lastReportAt = DateTime.UtcNow;

            await using (var remoteStream = await resp.Content.ReadAsStreamAsync(ct))
            await using (var fs = new FileStream(downloadedTempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                byte[] buffer = new byte[65536];
                int read;
                while ((read = await remoteStream.ReadAsync(buffer, ct)) > 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                    received += read;

                    int pct = totalBytes > 0
                        ? Math.Clamp((int)Math.Round(received * 100.0 / totalBytes), 0, 99)
                        : Math.Min(95, (int)(received / (1024 * 1024)));

                    if (pct != lastReportedPct && (DateTime.UtcNow - lastReportAt).TotalMilliseconds >= 90)
                    {
                        lastReportedPct = pct;
                        lastReportAt = DateTime.UtcNow;
                        Publish(current with
                        {
                            Status = "downloading",
                            ProgressPercent = pct,
                            Message = $"正在下载 v{current.LatestVersion}（{pct}%）…"
                        });
                    }
                }
            }

            // Integrity verification (SHA-256)
            if (!string.IsNullOrWhiteSpace(current.Sha256))
            {
                Publish(current with
                {
                    Status = "downloading",
                    ProgressPercent = 100,
                    Message = "正在校验更新包 SHA-256 完整性…"
                });

                string actualHash;
                await using (var verifyFs = File.OpenRead(downloadedTempPath))
                {
                    byte[] hashBytes = await SHA256.HashDataAsync(verifyFs, ct);
                    actualHash = Convert.ToHexString(hashBytes).ToLowerInvariant();
                }

                string expectedHash = current.Sha256.Trim().ToLowerInvariant();
                if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(downloadedTempPath); } catch { }
                    Publish(current with
                    {
                        Status = "error",
                        ProgressPercent = 0,
                        Message = "更新包完整性校验未通过，已中止安装"
                    });
                    return false;
                }
            }

            Publish(current with
            {
                Status = "installing",
                ProgressPercent = 100,
                Message = $"校验通过，正在安装 v{current.LatestVersion} 并自动重启…"
            });

            // Launch detached self-cleaning replacement script
            string scriptPath = Path.Combine(updateDir, "apply-update.cmd");
            int currentPid = Environment.ProcessId;
            string script =
                "@echo off\r\n" +
                "chcp 65001 >nul\r\n" +
                $"set \"TARGET={currentExePath}\"\r\n" +
                $"set \"SOURCE={downloadedTempPath}\"\r\n" +
                "set /a TRIES=0\r\n" +
                ":waitloop\r\n" +
                $"tasklist /FI \"PID eq {currentPid}\" 2>nul | find \"{currentPid}\" >nul\r\n" +
                "if not errorlevel 1 (\r\n" +
                "  timeout /t 1 /nobreak >nul\r\n" +
                "  set /a TRIES+=1\r\n" +
                "  if %TRIES% LSS 20 goto waitloop\r\n" +
                ")\r\n" +
                "move /Y \"%SOURCE%\" \"%TARGET%\" >nul 2>&1\r\n" +
                "if errorlevel 1 (\r\n" +
                "  copy /Y \"%SOURCE%\" \"%TARGET%\" >nul 2>&1\r\n" +
                "  del /F /Q \"%SOURCE%\" >nul 2>&1\r\n" +
                ")\r\n" +
                "start \"\" \"%TARGET%\"\r\n" +
                "del /F /Q \"%~f0\" >nul 2>&1\r\n";

            await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(false), ct);

            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"\"{scriptPath}\"\"",
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                UseShellExecute = false
            });

            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Log($"UpdateService.DownloadAndInstallAsync error: {ex.Message}");
            try
            {
                if (!string.IsNullOrWhiteSpace(downloadedTempPath) && File.Exists(downloadedTempPath))
                    File.Delete(downloadedTempPath);
            }
            catch { }
            Publish(_lastResult with
            {
                Status = "error",
                ProgressPercent = 0,
                Message = $"下载或安装更新失败：{ex.Message}"
            });
            return false;
        }
        finally
        {
            _opLock.Release();
        }
    }

    private sealed record RemoteManifest(
        string Version,
        string? Notes,
        string? PubDate,
        string? DownloadUrl,
        string? Sha256,
        string? ReleasePageUrl
    );

    private async Task<RemoteManifest?> TryFetchLatestManifestAsync(CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestManifestUrl);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            string json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string? version = root.TryGetProperty("version", out var vEl) ? vEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(version)) return null;

            string? notes = root.TryGetProperty("notes", out var nEl) ? nEl.GetString() : null;
            string? pubDate = root.TryGetProperty("pub_date", out var dEl) ? dEl.GetString() : null;
            string? sha256 = root.TryGetProperty("sha256", out var sEl) ? sEl.GetString() : null;
            string? url = root.TryGetProperty("url", out var uEl) ? uEl.GetString() : null;
            string? pageUrl = root.TryGetProperty("release_page", out var pEl) ? pEl.GetString() : ReleasesPageUrl;

            // Also support Tauri-style `platforms["windows-x86_64"].url`
            if (string.IsNullOrWhiteSpace(url)
                && root.TryGetProperty("platforms", out var plats)
                && plats.ValueKind == JsonValueKind.Object)
            {
                foreach (string key in new[] { "windows-x86_64", "windows-x64", "win-x64" })
                {
                    if (plats.TryGetProperty(key, out var pObj) && pObj.ValueKind == JsonValueKind.Object)
                    {
                        if (pObj.TryGetProperty("url", out var pu) && !string.IsNullOrWhiteSpace(pu.GetString()))
                            url = pu.GetString();
                        if (string.IsNullOrWhiteSpace(sha256) && pObj.TryGetProperty("sha256", out var ps))
                            sha256 = ps.GetString();
                        break;
                    }
                }
            }

            return new RemoteManifest(NormalizeVersion(version), notes, pubDate, url, sha256, pageUrl);
        }
        catch
        {
            return null;
        }
    }

    private async Task<RemoteManifest?> TryFetchGithubLatestReleaseApiAsync(CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestApiUrl);
            req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            string json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string? tag = root.TryGetProperty("tag_name", out var tEl) ? tEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(tag)) return null;

            string? notes = root.TryGetProperty("body", out var bEl) ? bEl.GetString() : null;
            string? pubDate = root.TryGetProperty("published_at", out var dEl) ? dEl.GetString() : null;
            string? htmlUrl = root.TryGetProperty("html_url", out var hEl) ? hEl.GetString() : ReleasesPageUrl;

            string? exeUrl = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";
                    if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        exeUrl = asset.TryGetProperty("browser_download_url", out var du) ? du.GetString() : null;
                        break;
                    }
                }
            }

            return new RemoteManifest(NormalizeVersion(tag), notes, pubDate, exeUrl, null, htmlUrl);
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizeVersion(string raw)
        => raw.Trim().TrimStart('v', 'V');

    public static bool IsNewerVersion(string remoteRaw, string localRaw)
    {
        if (Version.TryParse(NormalizeVersion(remoteRaw), out var rVer)
            && Version.TryParse(NormalizeVersion(localRaw), out var lVer))
        {
            return rVer > lVer;
        }
        return false;
    }
}
