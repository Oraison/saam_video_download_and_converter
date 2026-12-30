using System.IO;
using System.IO.Compression;
using System.Net.Http;
using SaamYouTubeDownloader.Models;

namespace SaamYouTubeDownloader.Services;

public sealed class ToolManager
{
    private static readonly HttpClient Http = CreateHttpClient();

    public string ToolsDirectory { get; }

    public ToolManager(string? customToolsDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(customToolsDirectory))
        {
            ToolsDirectory = customToolsDirectory;
        }
        else
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
                localAppData = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            ToolsDirectory = Path.Combine(localAppData, AppConstants.AppDataDirName, "tools");
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SaamMediaTool/1.0");
        return client;
    }

    public string PersistentYtDlpPath => Path.Combine(ToolsDirectory, "yt-dlp.exe");
    public string PersistentFfmpegPath => Path.Combine(ToolsDirectory, "ffmpeg.exe");

    /// <summary>
    /// 기존에 설치된 yt-dlp.exe 경로를 찾음 (영구 폴더 -> 앱 옆 폴더 -> 상위 개발 폴더 -> PATH).
    /// 앱 옆 폴더에서 찾은 경우 쓰기 가능한 영구 폴더로 복사해 -U 업데이트가 영구 유지되도록 함.
    /// </summary>
    public string? FindYtDlpPath()
    {
        if (IsValidExe(PersistentYtDlpPath))
            return PersistentYtDlpPath;

        var localCandidate = FindLocalTool("yt-dlp.exe");
        if (localCandidate is not null)
        {
            // 가능하면 영구 폴더로 시드 복사하여 Program Files 등 읽기 전용 경로에서도 -U 가능하게 함
            if (TrySeedCopyToPersistent(localCandidate, PersistentYtDlpPath))
                return PersistentYtDlpPath;

            return localCandidate;
        }

        return FindOnPath("yt-dlp.exe");
    }

    /// <summary>
    /// 기존에 설치된 ffmpeg.exe 경로를 찾음 (영구 폴더 -> 앱 옆 폴더 -> 상위 개발 폴더 -> PATH).
    /// </summary>
    public string? FindFfmpegPath()
    {
        if (IsValidExe(PersistentFfmpegPath))
            return PersistentFfmpegPath;

        var localCandidate = FindLocalTool("ffmpeg.exe");
        if (localCandidate is not null)
            return localCandidate;

        return FindOnPath("ffmpeg.exe");
    }

    public async Task<string> EnsureYtDlpAsync(IProgress<(double Percent, string Status)>? progress, CancellationToken ct)
    {
        var existing = FindYtDlpPath();
        if (existing is not null)
            return existing;

        Directory.CreateDirectory(ToolsDirectory);
        var (ok, freeMb) = MediaUtils.HasEnoughDiskSpace(ToolsDirectory, 100L * 1024 * 1024);
        if (!ok)
            throw new IOException($"도구 설치 폴더의 디스크 여유 공간이 부족합니다. (현재 약 {freeMb}MB)");

        progress?.Report((0, "유튜브 엔진(yt-dlp) 최초 다운로드 중..."));
        var tmpPath = PersistentYtDlpPath + ".tmp";

        try
        {
            await DownloadFileAsync(AppConstants.YtDlpDownloadUrl, tmpPath, "유튜브 엔진 다운로드 중...", progress, ct);
            File.Move(tmpPath, PersistentYtDlpPath, overwrite: true);
            return PersistentYtDlpPath;
        }
        catch
        {
            TryDeleteFile(tmpPath);
            throw;
        }
    }

    public async Task<string> EnsureFfmpegAsync(IProgress<(double Percent, string Status)>? progress, CancellationToken ct)
    {
        var existing = FindFfmpegPath();
        if (existing is not null)
            return existing;

        Directory.CreateDirectory(ToolsDirectory);
        var (ok, freeMb) = MediaUtils.HasEnoughDiskSpace(ToolsDirectory, AppConstants.MinFreeDiskBytes);
        if (!ok)
            throw new IOException($"도구 설치 폴더의 디스크 여유 공간이 부족합니다. (현재 약 {freeMb}MB)");

        progress?.Report((0, "변환 엔진(FFmpeg) 최초 다운로드 중..."));
        var tmpZip = Path.Combine(ToolsDirectory, $"ffmpeg_{Guid.NewGuid():N}.zip");
        var tmpExe = PersistentFfmpegPath + ".tmp";

        try
        {
            await DownloadFileAsync(AppConstants.FfmpegZipDownloadUrl, tmpZip, "변환 엔진(FFmpeg) 다운로드 중...", progress, ct);
            progress?.Report((100, "변환 엔진(FFmpeg) 압축 해제 중..."));

            await Task.Run(() =>
            {
                using var archive = ZipFile.OpenRead(tmpZip);
                var entry = archive.Entries.FirstOrDefault(e =>
                    e.Name.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase) && e.Length > 0);
                if (entry is null)
                    throw new InvalidDataException("다운로드된 압축 파일에서 ffmpeg.exe를 찾을 수 없습니다.");

                entry.ExtractToFile(tmpExe, overwrite: true);
            }, ct);

            File.Move(tmpExe, PersistentFfmpegPath, overwrite: true);
            return PersistentFfmpegPath;
        }
        catch
        {
            TryDeleteFile(tmpExe);
            throw;
        }
        finally
        {
            TryDeleteFile(tmpZip);
        }
    }

    private static async Task DownloadFileAsync(
        string url,
        string destinationPath,
        string label,
        IProgress<(double Percent, string Status)>? progress,
        CancellationToken ct)
    {
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        var totalBytes = response.Content.Headers.ContentLength ?? -1L;
        await using var contentStream = await response.Content.ReadAsStreamAsync(ct);
        await using var fileStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);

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
                progress?.Report((pct, $"{label} {pct:F1}%"));
            }
            else
            {
                progress?.Report((0, $"{label} ({downloaded / 1024} KB)"));
            }
        }

        if (downloaded <= 0 || (totalBytes > 0 && downloaded != totalBytes))
            throw new IOException("다운로드된 도구 파일이 불완전합니다.");
    }

    private static string? FindLocalTool(string exeName)
    {
        // 1) 실행 파일과 같은 폴더
        var baseDir = AppContext.BaseDirectory;
        var direct = Path.Combine(baseDir, exeName);
        if (IsValidExe(direct))
            return direct;

        // 2) 실행 파일 하위 tools 폴더
        var subTools = Path.Combine(baseDir, "tools", exeName);
        if (IsValidExe(subTools))
            return subTools;

#if DEBUG
        // 3) 개발/디버그 실행 시에만 상위 디렉토리(레포 루트) 탐색 (최대 5단계)
        var current = new DirectoryInfo(baseDir);
        for (var i = 0; i < 5 && current?.Parent is not null; i++)
        {
            current = current.Parent;
            var candidate = Path.Combine(current.FullName, exeName);
            if (IsValidExe(candidate))
                return candidate;
        }
#endif

        return null;
    }

    private static string? FindOnPath(string exeName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
            return null;

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), exeName);
                if (IsValidExe(candidate))
                    return candidate;
            }
            catch
            {
                // 무시
            }
        }

        return null;
    }

    private bool TrySeedCopyToPersistent(string sourcePath, string destinationPath)
    {
        var tmp = destinationPath + ".tmp";
        try
        {
            Directory.CreateDirectory(ToolsDirectory);
            File.Copy(sourcePath, tmp, overwrite: true);
            File.Move(tmp, destinationPath, overwrite: true);
            return IsValidExe(destinationPath);
        }
        catch
        {
            TryDeleteFile(tmp);
            return false;
        }
    }

    private static bool IsValidExe(string path)
    {
        try
        {
            return File.Exists(path) && new FileInfo(path).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // 무시
        }
    }
}
