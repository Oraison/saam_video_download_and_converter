using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using SaamYouTubeDownloader.Models;

namespace SaamYouTubeDownloader.Services;

public sealed record AppUpdateInfo(bool HasUpdate, string? LatestVersion, string? DownloadUrl, string? Message);

public sealed class UpdateService
{
    private static readonly HttpClient ApiHttp = CreateClient(TimeSpan.FromSeconds(15));
    private static readonly HttpClient DownloadHttp = CreateClient(TimeSpan.FromMinutes(5));

    private static HttpClient CreateClient(TimeSpan timeout)
    {
        var client = new HttpClient { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SaamMediaTool-Updater/1.0");
        return client;
    }

    public static void CleanupOldUpdateAsync()
    {
        var currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe))
            return;

        var oldExe = currentExe + ".old";
        if (!File.Exists(oldExe))
            return;

        _ = Task.Run(async () =>
        {
            for (var i = 0; i < 6; i++)
            {
                try
                {
                    File.Delete(oldExe);
                    break;
                }
                catch
                {
                    await Task.Delay(500);
                }
            }
        });
    }

    public async Task<AppUpdateInfo> CheckLatestReleaseAsync(CancellationToken ct)
    {
        var url = $"https://api.github.com/repos/{AppConstants.GithubRepo}/releases/latest";
        using var response = await ApiHttp.GetAsync(url, ct);

        if (response.StatusCode == HttpStatusCode.Forbidden)
            throw new InvalidOperationException("GitHub API 요청 한도를 초과했습니다. 잠시 후 다시 시도해 주세요.");

        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var root = doc.RootElement;

        var latestVersion = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() : null;
        if (!MediaUtils.IsNewerVersion(latestVersion, AppConstants.AppVersion))
            return new AppUpdateInfo(false, latestVersion, null, "이미 최신 버전입니다.");

        string? downloadUrl = null;
        if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsEl.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
                if (!string.IsNullOrEmpty(name) && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    downloadUrl = asset.TryGetProperty("browser_download_url", out var urlEl) ? urlEl.GetString() : null;
                    break;
                }
            }
        }

        if (string.IsNullOrEmpty(downloadUrl))
            return new AppUpdateInfo(false, latestVersion, null, "최신 버전이 릴리즈되었으나 .exe 파일이 없습니다.");

        return new AppUpdateInfo(true, latestVersion, downloadUrl, null);
    }

    public async Task DownloadAndApplyUpdateAsync(
        string downloadUrl,
        IProgress<(double Percent, string Status)>? progress,
        CancellationToken ct)
    {
        var currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe) || !currentExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("실행 파일(.exe) 경로를 확인할 수 없어 업데이트할 수 없습니다.");

        // dotnet.exe 호스트(디버그 실행) 덮어쓰기 방지
        if (Path.GetFileName(currentExe).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("개발(dotnet run) 환경에서는 자체 업데이트를 실행할 수 없습니다.\n배포 빌드(.exe) 환경에서 실행해 주세요.");

        var exeDir = Path.GetDirectoryName(currentExe)!;
        if (!MediaUtils.IsDirWritable(exeDir))
            throw new UnauthorizedAccessException("현재 설치된 폴더에 쓰기 권한이 없어 자동 업데이트할 수 없습니다.\n쓰기 가능한 폴더로 옮기거나 관리자 권한으로 실행해 주세요.");

        var (ok, freeMb) = MediaUtils.HasEnoughDiskSpace(exeDir, 150L * 1024 * 1024);
        if (!ok)
            throw new IOException($"설치 폴더의 디스크 여유 공간이 부족합니다. (현재 약 {freeMb}MB)");

        var newExe = currentExe + ".new";
        var oldExe = currentExe + ".old";

        try
        {
            using var response = await DownloadHttp.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength ?? -1L;
            await using (var contentStream = await response.Content.ReadAsStreamAsync(ct))
            await using (var fileStream = new FileStream(newExe, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                var buffer = new byte[65536];
                long downloaded = 0;
                int bytesRead;
                while ((bytesRead = await contentStream.ReadAsync(buffer, ct)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct);
                    downloaded += bytesRead;

                    if (totalBytes > 0)
                    {
                        var pct = Math.Clamp((downloaded * 100.0) / totalBytes, 0.0, 100.0);
                        progress?.Report((pct, $"프로그램 업데이트 중... {pct:F1}%"));
                    }
                    else
                    {
                        progress?.Report((0, $"프로그램 업데이트 중... ({downloaded / 1024} KB)"));
                    }
                }

                if (downloaded <= 0 || (totalBytes > 0 && downloaded != totalBytes))
                    throw new IOException("다운로드된 업데이트 파일이 불완전합니다.");
            }

            if (File.Exists(oldExe))
            {
                try { File.Delete(oldExe); } catch { }
            }

            File.Move(currentExe, oldExe);
            try
            {
                File.Move(newExe, currentExe);
            }
            catch (Exception renameEx)
            {
                // 백신 잠금 등으로 새 파일 배치 실패 시 기존 파일 즉시 복구
                if (!File.Exists(currentExe) && File.Exists(oldExe))
                {
                    try { File.Move(oldExe, currentExe); } catch { }
                }

                throw new IOException(
                    $"새 버전 파일 교체에 실패했습니다(백신 실시간 검사에 의해 잠겼을 수 있습니다): {renameEx.Message}",
                    renameEx);
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = currentExe,
                UseShellExecute = true,
                WorkingDirectory = exeDir
            });
        }
        catch
        {
            try { if (File.Exists(newExe)) File.Delete(newExe); } catch { }
            throw;
        }
    }
}
