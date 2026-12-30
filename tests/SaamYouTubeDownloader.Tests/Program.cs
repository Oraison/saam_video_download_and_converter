using System.Diagnostics;
using System.IO;
using SaamYouTubeDownloader.Services;

void Assert(bool condition, string message)
{
    if (!condition)
        throw new Exception($"ASSERTION FAILED: {message}");
}

Console.WriteLine("Running SaamYouTubeDownloader unit & integration tests...");

// 1. Version comparison
Assert(MediaUtils.IsNewerVersion("v1.0.3", "v1.0.2"), "v1.0.3 > v1.0.2");
Assert(MediaUtils.IsNewerVersion("v1.10.0", "v1.2.9"), "v1.10.0 > v1.2.9");
Assert(!MediaUtils.IsNewerVersion("v1.0.2", "v1.0.3"), "v1.0.2 not > v1.0.3");
Assert(!MediaUtils.IsNewerVersion("v1.0.2", "v1.0.2"), "equal versions");
Assert(MediaUtils.IsNewerVersion("v2.0", "v1.9.9"), "v2.0 > v1.9.9");

// 2. URL extraction & validation
Assert(MediaUtils.ExtractUrl("https://youtu.be/abc123") == "https://youtu.be/abc123", "direct url");
Assert(MediaUtils.ExtractUrl("설교 영상 https://www.youtube.com/watch?v=abc&list=PL123.") == "https://www.youtube.com/watch?v=abc&list=PL123", "shared text url");
Assert(MediaUtils.IsHttpUrl("https://youtube.com/watch?v=123"), "valid https");
Assert(!MediaUtils.IsHttpUrl("not-a-url"), "invalid url");

// 3. Filename sanitization
var tmpDir = Path.GetTempPath();
Assert(MediaUtils.SanitizeFilename("롤에 새로운 상점이 추가됩니다.", tmpDir) == "롤에 새로운 상점이 추가됩니다", "trailing dot");
Assert(MediaUtils.SanitizeFilename("CON", tmpDir) == "_CON", "reserved CON");
Assert(MediaUtils.SanitizeFilename("aux", tmpDir) == "_aux", "reserved aux");
Assert(MediaUtils.SanitizeFilename("a/b\\c:d*e?f\"g<h>i|j\n\t", tmpDir) == "abcdefghij", "invalid chars");
Assert(MediaUtils.SanitizeFilename("???...", tmpDir) == "youtube_video", "fallback title");
var longSanitized = MediaUtils.SanitizeFilename(new string('가', 300), tmpDir);
Assert(Path.Combine(tmpDir, longSanitized + ".mp4").Length <= 240, "MAX_PATH cap");

// 4. yt-dlp progress parser
var p1 = MediaUtils.ParseYtDlpProgress("[download]  45.2% of   50.00MiB at    2.50MiB/s ETA 00:18");
Assert(p1 is { Percent: 45.2, Speed: "2.50MiB/s", Eta: "00:18" }, $"p1 mismatch: {p1}");

var p2 = MediaUtils.ParseYtDlpProgress("[download] 100% of   50.00MiB in 00:00:20 at 2.50MiB/s");
Assert(p2 is { Percent: 100.0, Speed: "2.50MiB/s", Eta: null }, $"p2 mismatch: {p2}");

var p3 = MediaUtils.ParseYtDlpProgress("[download]   0.5% of ~  10.00MiB at  Unknown B/s ETA Unknown");
Assert(p3 is { Percent: 0.5, Speed: null, Eta: null }, $"p3 mismatch: {p3}");

Assert(MediaUtils.ParseYtDlpProgress("[info] Downloading 1 format(s)") is null, "non-progress line");

// 5. FFmpeg time/duration parser
Assert(Math.Abs(MediaUtils.ParseFfmpegDurationSeconds("  Duration: 01:02:03.50, start: 0.000000") - 3723.5) < 0.001, "duration parse");
var t1 = MediaUtils.ParseFfmpegTimeSeconds("frame=  120 fps= 60 q=28.0 size= 512kB time=00:00:12.34 bitrate= 340.0kbits/s");
Assert(t1 is not null && Math.Abs(t1.Value - 12.34) < 0.001, "time parse");

// 6. Writability & disk space
Assert(MediaUtils.IsDirWritable(tmpDir), "temp dir writable");
var (diskOk, freeMb) = MediaUtils.HasEnoughDiskSpace(tmpDir, 1024);
Assert(diskOk && freeMb > 0, "disk space check");

// 7. Error formatting
Assert(MediaUtils.FormatYouTubeError("ERROR: Sign in to confirm you're not a bot").Contains("봇 확인"), "yt bot msg");
Assert(MediaUtils.FormatYouTubeError("Unable to resolve host").Contains("네트워크"), "yt net msg");
Assert(MediaUtils.FormatFfmpegError("output.mp4: Permission denied").Contains("쓰기 권한"), "ffmpeg perm msg");

// 8. ToolManager seed-copy & live process checks
var testToolsDir = Path.Combine(tmpDir, $"saam_tools_test_{Guid.NewGuid():N}");
var testWorkDir = Path.Combine(tmpDir, $"saam_work_test_{Guid.NewGuid():N}");
Directory.CreateDirectory(testWorkDir);

try
{
    static string? FindRepoBinary(string name)
    {
        var cur = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 6 && cur is not null; i++, cur = cur.Parent)
        {
            var p = Path.Combine(cur.FullName, name);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    var toolManager = new ToolManager(testToolsDir);
    var ytDlp = toolManager.FindYtDlpPath() ?? FindRepoBinary("yt-dlp.exe");
    var ffmpeg = toolManager.FindFfmpegPath() ?? FindRepoBinary("ffmpeg.exe");
    var procService = new MediaProcessService();

    if (ytDlp is not null && File.Exists(ytDlp))
    {
        var version = await procService.GetYtDlpVersionAsync(ytDlp, CancellationToken.None);
        Assert(!string.IsNullOrWhiteSpace(version), $"yt-dlp version retrieved: {version}");
        Console.WriteLine($"  yt-dlp version: {version}");
    }
    else
    {
        Console.WriteLine("  [SKIP] yt-dlp.exe not present in environment (expected on clean CI runner)");
    }

    if (ffmpeg is not null && File.Exists(ffmpeg))
    {
        // Generate a 1-second odd-resolution (321x241) MKV source and encode via MediaProcessService
        var srcMkv = Path.Combine(testWorkDir, "odd_source.mkv");
        var outMp4 = Path.Combine(testWorkDir, "odd_output.mp4");

        var genPsi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        foreach (var arg in new[] { "-y", "-f", "lavfi", "-i", "color=c=blue:s=321x241:d=1", "-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo", "-t", "1", "-c:v", "ffv1", "-c:a", "pcm_s16le", srcMkv })
            genPsi.ArgumentList.Add(arg);

        using (var genProc = Process.Start(genPsi)!)
        {
            var genErr = await genProc.StandardError.ReadToEndAsync();
            await genProc.WaitForExitAsync();
            Assert(genProc.ExitCode == 0 && File.Exists(srcMkv), $"synthetic odd MKV created (exit={genProc.ExitCode}): {genErr}");
        }

        var progressReports = 0;
        var progress = new Progress<(double Percent, string Status)>(_ => Interlocked.Increment(ref progressReports));
        var encodeOutcome = await procService.EncodeToMp4Async(ffmpeg, srcMkv, outMp4, "테스트 인코딩 중...", progress, CancellationToken.None);
        Assert(encodeOutcome.Success, $"EncodeToMp4Async failed: {encodeOutcome.OutputTail}");
        Assert(File.Exists(outMp4) && new FileInfo(outMp4).Length > 0, "encoded mp4 exists and non-empty");
        Console.WriteLine($"  FFmpeg odd-resolution encode OK ({new FileInfo(outMp4).Length} bytes, progress callbacks: {progressReports})");
    }
    else
    {
        Console.WriteLine("  [SKIP] ffmpeg.exe not present in environment (expected on clean CI runner)");
    }
}
finally
{
    try { if (Directory.Exists(testToolsDir)) Directory.Delete(testToolsDir, recursive: true); } catch { }
    try { if (Directory.Exists(testWorkDir)) Directory.Delete(testWorkDir, recursive: true); } catch { }
}

Console.WriteLine("ALL_CSHARP_TESTS_PASSED");
