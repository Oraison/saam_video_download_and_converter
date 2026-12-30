namespace SaamYouTubeDownloader.Models;

public static class AppConstants
{
    public const string AppName = "saam_youtube_downloader";
    public const string AppTitle = "사암교회 미디어 툴";
    public const string AppVersion = "v1.1.0";
    public const string GithubRepo = "Oraison/saam_video_download_and_converter";
    public const string AppDataDirName = "SaamMediaTool";
    public const string UrlPlaceholder = "유튜브 링크를 붙여넣으세요";

    public const long MinFreeDiskBytes = 300L * 1024 * 1024; // 300 MB

    public const string YtDlpDownloadUrl = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";
    public const string FfmpegZipDownloadUrl = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip";

    public static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".avi", ".mkv", ".mov", ".flv", ".wmv",
        ".webm", ".ts", ".m4v", ".mpg", ".mpeg", ".mts", ".m2ts", ".3gp", ".ogv"
    };

    public static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };
}
