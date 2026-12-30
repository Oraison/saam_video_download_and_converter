using System.IO;
using System.Text.RegularExpressions;
using SaamYouTubeDownloader.Models;

namespace SaamYouTubeDownloader.Services;

public readonly record struct YtDlpProgress(double Percent, string? Speed, string? Eta);

public static partial class MediaUtils
{
    [GeneratedRegex(@"\d+")]
    private static partial Regex DigitsRegex();

    [GeneratedRegex(@"https?://\S+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"[\x00-\x1f\x7f\\/*?:""<>|]")]
    private static partial Regex InvalidFileCharsRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();

    [GeneratedRegex(@"\[download\]\s+(\d+(?:\.\d+)?)%\s+of\b")]
    private static partial Regex YtDlpPercentRegex();

    [GeneratedRegex(@"\bat\s+(\S+/s)")]
    private static partial Regex YtDlpSpeedRegex();

    [GeneratedRegex(@"\bETA\s+(\S+)")]
    private static partial Regex YtDlpEtaRegex();

    [GeneratedRegex(@"Duration:\s*(\d{2}):(\d{2}):(\d{2}\.\d+)")]
    private static partial Regex FfmpegDurationRegex();

    [GeneratedRegex(@"time=(\d{2}):(\d{2}):(\d{2}\.\d+)")]
    private static partial Regex FfmpegTimeRegex();

    public static int[] ParseVersion(string? versionStr)
    {
        if (string.IsNullOrWhiteSpace(versionStr))
            return [];

        return DigitsRegex()
            .Matches(versionStr)
            .Select(m => int.TryParse(m.Value, out var n) ? n : 0)
            .ToArray();
    }

    public static bool IsNewerVersion(string? latestVersion, string? currentVersion)
    {
        if (string.IsNullOrWhiteSpace(latestVersion))
            return false;

        var latest = ParseVersion(latestVersion);
        var current = ParseVersion(currentVersion);

        if (latest.Length == 0 || current.Length == 0)
            return !string.Equals(latestVersion.Trim(), currentVersion?.Trim(), StringComparison.OrdinalIgnoreCase);

        var maxLen = Math.Max(latest.Length, current.Length);
        for (var i = 0; i < maxLen; i++)
        {
            var l = i < latest.Length ? latest[i] : 0;
            var c = i < current.Length ? current[i] : 0;
            if (l != c)
                return l > c;
        }

        return false;
    }

    public static string ExtractUrl(string? rawText)
    {
        var text = (rawText ?? string.Empty).Trim();
        var match = UrlRegex().Match(text);
        if (match.Success)
            return match.Value.TrimEnd('.', ',', ')', '>', ']', '"', '\'');

        return text;
    }

    public static bool IsHttpUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    public static string SanitizeFilename(string? title, string saveDir, string extension = ".mp4", int maxFullPath = 240)
    {
        var safe = InvalidFileCharsRegex().Replace(title ?? string.Empty, string.Empty);
        safe = MultiSpaceRegex().Replace(safe, " ").Trim().TrimEnd('.');

        if (string.IsNullOrEmpty(safe))
            safe = "youtube_video";

        if (AppConstants.WindowsReservedNames.Contains(safe))
            safe = "_" + safe;

        var fullDir = Path.GetFullPath(string.IsNullOrWhiteSpace(saveDir) ? "." : saveDir);
        var maxNameLen = Math.Max(10, maxFullPath - fullDir.Length - 1 - extension.Length);
        if (safe.Length > maxNameLen)
        {
            safe = safe[..maxNameLen].TrimEnd(' ', '.');
            if (string.IsNullOrEmpty(safe))
                safe = "youtube_video";
        }

        return safe;
    }

    public static YtDlpProgress? ParseYtDlpProgress(string? line)
    {
        if (string.IsNullOrEmpty(line))
            return null;

        var pctMatch = YtDlpPercentRegex().Match(line);
        if (!pctMatch.Success || !double.TryParse(pctMatch.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var pct))
            return null;

        pct = Math.Clamp(pct, 0.0, 100.0);

        var speedMatch = YtDlpSpeedRegex().Match(line);
        var etaMatch = YtDlpEtaRegex().Match(line);

        var speed = speedMatch.Success ? speedMatch.Groups[1].Value : null;
        var eta = etaMatch.Success ? etaMatch.Groups[1].Value : null;
        if (string.Equals(eta, "unknown", StringComparison.OrdinalIgnoreCase))
            eta = null;

        return new YtDlpProgress(pct, speed, eta);
    }

    public static double ParseFfmpegDurationSeconds(string? stderrText)
    {
        if (string.IsNullOrEmpty(stderrText))
            return 0;

        var match = FfmpegDurationRegex().Match(stderrText);
        return match.Success ? ParseHmsGroups(match) : 0;
    }

    public static double? ParseFfmpegTimeSeconds(string? line)
    {
        if (string.IsNullOrEmpty(line))
            return null;

        var match = FfmpegTimeRegex().Match(line);
        return match.Success ? ParseHmsGroups(match) : null;
    }

    private static double ParseHmsGroups(Match match)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var hours = double.Parse(match.Groups[1].Value, inv);
        var minutes = double.Parse(match.Groups[2].Value, inv);
        var seconds = double.Parse(match.Groups[3].Value, inv);
        return (hours * 3600.0) + (minutes * 60.0) + seconds;
    }

    public static bool IsDirWritable(string dirPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(dirPath) || !Directory.Exists(dirPath))
                return false;

            var probeFile = Path.Combine(dirPath, $".write_test_{Guid.NewGuid():N}.tmp");
            using (var fs = new FileStream(probeFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
                fs.WriteByte(0);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public static (bool Ok, long FreeMb) HasEnoughDiskSpace(string path, long minBytes = AppConstants.MinFreeDiskBytes)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root))
                return (true, -1);

            var drive = new DriveInfo(root);
            var freeBytes = drive.AvailableFreeSpace;
            return (freeBytes >= minBytes, freeBytes / (1024 * 1024));
        }
        catch
        {
            return (true, -1);
        }
    }

    public static string FormatFfmpegError(string? stderrText)
    {
        var lower = (stderrText ?? string.Empty).ToLowerInvariant();
        if (lower.Contains("permission denied"))
            return "저장 폴더에 쓰기 권한이 없거나 출력 파일이 다른 프로그램에서 열려 있습니다.";
        if (lower.Contains("no space left on device"))
            return "디스크 여유 공간이 부족합니다.";
        if (lower.Contains("matches no streams") || lower.Contains("does not contain any stream"))
            return "비디오 스트림이 없는 파일이거나 지원되지 않는 형식입니다.";
        if (lower.Contains("invalid data found"))
            return "손상된 파일이거나 동영상이 아닌 파일입니다.";

        return "변환 중 오류가 발생했습니다. (코덱·권한·파일 손상 여부 확인 필요)";
    }

    public static string FormatYouTubeError(string? errText)
    {
        var lower = (errText ?? string.Empty).ToLowerInvariant();
        if (lower.Contains("sign in to confirm") || lower.Contains("not a bot"))
            return "유튜브에서 봇 확인(로그인)을 요구하여 다운로드가 차단되었습니다.\n잠시 후 다시 시도하거나 다른 네트워크에서 시도해 주세요.";
        if (lower.Contains("private video") || lower.Contains("members-only") || lower.Contains("sign in to view") || lower.Contains("age"))
            return "비공개·회원 전용·연령 제한 영상은 로그인 없이 다운로드할 수 없습니다.";
        if (lower.Contains("video unavailable") || lower.Contains("has been removed"))
            return "삭제되었거나 현재 지역에서 시청할 수 없는 영상입니다.";
        if (lower.Contains("unable to resolve") || lower.Contains("getaddrinfo") || lower.Contains("timed out") || lower.Contains("connection"))
            return "네트워크 연결에 실패했습니다.\n인터넷 연결 상태나 방화벽·프록시 설정을 확인해 주세요.";
        if (lower.Contains("javascript") || lower.Contains("deno") || lower.Contains("nsig") || lower.Contains("n challenge"))
            return "유튜브 보안 정책 변경으로 다운로드에 실패했습니다.\n우측 하단의 [엔진 업데이트]를 시도하거나 Deno/Node.js 설치가 필요할 수 있습니다.";

        return "유튜브 영상 다운로드에 실패했습니다.\n우측 하단의 [엔진 업데이트] 버튼을 눌러 최신 버전으로 업데이트한 후 다시 시도해 주세요.";
    }
}
