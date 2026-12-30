using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace SaamYouTubeDownloader.Services;

public sealed record VideoMetadata(string Title, bool IsLive);
public sealed record ProcessOutcome(bool Success, int ExitCode, string OutputTail);

public sealed class MediaProcessService
{
    private readonly object _procLock = new();
    private Process? _activeProcess;

    public void KillActiveProcess()
    {
        Process? proc;
        lock (_procLock)
        {
            proc = _activeProcess;
            _activeProcess = null;
        }

        TerminateSafely(proc);
    }

    private void SetActiveProcess(Process? proc)
    {
        lock (_procLock)
        {
            _activeProcess = proc;
        }
    }

    private static void TerminateSafely(Process? proc)
    {
        if (proc is null)
            return;

        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch
        {
            // 이미 종료되었거나 권한 제한 시 무시
        }
    }

    public async Task<string?> GetYtDlpVersionAsync(string ytDlpPath, CancellationToken ct)
    {
        var psi = CreateHiddenProcessStartInfo(ytDlpPath);
        psi.ArgumentList.Add("--version");

        using var proc = new Process { StartInfo = psi };
        proc.Start();

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
            var stdout = (await stdoutTask).Trim();
            _ = await stderrTask;
            return proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(stdout) ? stdout : null;
        }
        catch
        {
            TerminateSafely(proc);
            return null;
        }
    }

    public async Task<ProcessOutcome> UpdateYtDlpAsync(string ytDlpPath, CancellationToken ct)
    {
        var psi = CreateHiddenProcessStartInfo(ytDlpPath);
        psi.ArgumentList.Add("-U");

        using var proc = new Process { StartInfo = psi };
        proc.Start();
        SetActiveProcess(proc);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(2));

        try
        {
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);

            var combined = (await stdoutTask) + "\n" + (await stderrTask);
            return new ProcessOutcome(proc.ExitCode == 0, proc.ExitCode, combined.Trim());
        }
        catch (OperationCanceledException)
        {
            TerminateSafely(proc);
            throw;
        }
        finally
        {
            SetActiveProcess(null);
        }
    }

    public async Task<VideoMetadata> FetchYouTubeMetadataAsync(string ytDlpPath, string url, CancellationToken ct)
    {
        var psi = CreateHiddenProcessStartInfo(ytDlpPath);
        psi.ArgumentList.Add("--no-playlist");
        psi.ArgumentList.Add("--playlist-items");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("--print-json");
        psi.ArgumentList.Add("--skip-download");
        psi.ArgumentList.Add("--no-warnings");
        psi.ArgumentList.Add(url);

        using var proc = new Process { StartInfo = psi };
        proc.Start();
        SetActiveProcess(proc);

        try
        {
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);

            var stdout = await stdoutTask;
            var stderr = await stderrTask;

            if (proc.ExitCode != 0)
                throw new InvalidOperationException($"영상 정보를 가져오지 못했습니다: {stderr.Trim()}");

            foreach (var rawLine in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                if (line.Length == 0)
                    continue;

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (doc.RootElement.ValueKind != JsonValueKind.Object)
                        continue;

                    var title = doc.RootElement.TryGetProperty("title", out var titleEl) && titleEl.ValueKind == JsonValueKind.String
                        ? titleEl.GetString() ?? "youtube_video"
                        : "youtube_video";

                    var isLive = doc.RootElement.TryGetProperty("is_live", out var liveEl)
                        && liveEl.ValueKind == JsonValueKind.True;

                    return new VideoMetadata(title, isLive);
                }
                catch (JsonException)
                {
                    // 다음 줄 시도
                }
            }

            throw new InvalidOperationException("영상 정보(JSON)를 파싱할 수 없습니다.");
        }
        catch (OperationCanceledException)
        {
            TerminateSafely(proc);
            throw;
        }
        finally
        {
            SetActiveProcess(null);
        }
    }

    public async Task<string> DownloadYouTubeToTempAsync(
        string ytDlpPath,
        string ffmpegPath,
        string url,
        string tempDir,
        IProgress<(double Percent, string Status)>? progress,
        CancellationToken ct)
    {
        var tempOutputTemplate = Path.Combine(tempDir, "temp_video.%(ext)s");

        var psi = CreateHiddenProcessStartInfo(ytDlpPath);
        psi.ArgumentList.Add("--no-playlist");
        psi.ArgumentList.Add("--playlist-items");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("bestvideo+bestaudio/best");
        psi.ArgumentList.Add("--ffmpeg-location");
        psi.ArgumentList.Add(ffmpegPath);
        psi.ArgumentList.Add("--progress");
        psi.ArgumentList.Add("--newline");
        psi.ArgumentList.Add("--no-warnings");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add(tempOutputTemplate);
        psi.ArgumentList.Add(url);

        var outputTail = new Queue<string>(40);
        var tailLock = new object();

        using var proc = new Process { StartInfo = psi };
        proc.Start();
        SetActiveProcess(proc);

        try
        {
            var readStdout = Task.Run(async () =>
            {
                while (await proc.StandardOutput.ReadLineAsync(ct) is { } line)
                {
                    RecordLine(outputTail, tailLock, line, 40);
                    var parsed = MediaUtils.ParseYtDlpProgress(line);
                    if (parsed is { } p)
                    {
                        var details = new List<string>(2);
                        if (!string.IsNullOrEmpty(p.Speed)) details.Add(p.Speed);
                        if (!string.IsNullOrEmpty(p.Eta)) details.Add($"ETA {p.Eta}");
                        var suffix = details.Count > 0 ? $" ({string.Join(' ', details)})" : string.Empty;
                        progress?.Report((p.Percent, $"다운로드 중... {p.Percent:F1}%{suffix}"));
                    }
                }
            }, ct);

            var readStderr = Task.Run(async () =>
            {
                while (await proc.StandardError.ReadLineAsync(ct) is { } line)
                {
                    RecordLine(outputTail, tailLock, line, 40);
                }
            }, ct);

            await Task.WhenAll(readStdout, readStderr, proc.WaitForExitAsync(ct));

            if (proc.ExitCode != 0)
            {
                string log;
                lock (tailLock) log = string.Join(Environment.NewLine, outputTail);
                throw new InvalidOperationException($"다운로드 실패 (코드: {proc.ExitCode}):\n{log}");
            }

            var downloadedFiles = Directory.EnumerateFiles(tempDir, "temp_video.*")
                .Where(f => !f.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
                         && !f.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase)
                         && !f.EndsWith(".temp", StringComparison.OrdinalIgnoreCase)
                         && !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                .Select(f => new FileInfo(f))
                .Where(fi => fi.Exists && fi.Length > 0)
                .OrderByDescending(fi => fi.Length)
                .ToList();

            if (downloadedFiles.Count == 0)
                throw new FileNotFoundException("다운로드된 임시 파일을 찾을 수 없습니다.");

            return downloadedFiles[0].FullName;
        }
        catch (OperationCanceledException)
        {
            TerminateSafely(proc);
            throw;
        }
        finally
        {
            SetActiveProcess(null);
        }
    }

    public async Task<double> GetVideoDurationAsync(string ffmpegPath, string inputPath, CancellationToken ct)
    {
        var psi = CreateHiddenProcessStartInfo(ffmpegPath, redirectStdout: false);
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(inputPath);

        using var proc = new Process { StartInfo = psi };
        proc.Start();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

        try
        {
            var stderr = await proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);
            return MediaUtils.ParseFfmpegDurationSeconds(stderr);
        }
        catch
        {
            TerminateSafely(proc);
            return 0;
        }
    }

    public async Task<ProcessOutcome> EncodeToMp4Async(
        string ffmpegPath,
        string inputPath,
        string outputPath,
        string statusPrefix,
        IProgress<(double Percent, string Status)>? progress,
        CancellationToken ct)
    {
        if (!File.Exists(ffmpegPath))
            return new ProcessOutcome(false, -1, "ffmpeg.exe 파일을 찾을 수 없습니다.");
        if (!File.Exists(inputPath))
            return new ProcessOutcome(false, -1, "원본 동영상 파일이 존재하지 않습니다.");

        var totalDuration = await GetVideoDurationAsync(ffmpegPath, inputPath, ct);

        var psi = CreateHiddenProcessStartInfo(ffmpegPath, redirectStdout: false);
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(inputPath);
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("0:V:0");
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("0:a:0?");
        psi.ArgumentList.Add("-sn");
        psi.ArgumentList.Add("-dn");
        psi.ArgumentList.Add("-vf");
        psi.ArgumentList.Add("scale=trunc(iw/2)*2:trunc(ih/2)*2");
        psi.ArgumentList.Add("-c:v");
        psi.ArgumentList.Add("libx264");
        psi.ArgumentList.Add("-pix_fmt");
        psi.ArgumentList.Add("yuv420p");
        psi.ArgumentList.Add("-preset");
        psi.ArgumentList.Add("fast");
        psi.ArgumentList.Add("-crf");
        psi.ArgumentList.Add("23");
        psi.ArgumentList.Add("-c:a");
        psi.ArgumentList.Add("aac");
        psi.ArgumentList.Add("-b:a");
        psi.ArgumentList.Add("192k");
        psi.ArgumentList.Add("-movflags");
        psi.ArgumentList.Add("+faststart");
        psi.ArgumentList.Add(outputPath);

        var stderrTail = new Queue<string>(25);
        using var proc = new Process { StartInfo = psi };
        proc.Start();
        SetActiveProcess(proc);

        try
        {
            while (await proc.StandardError.ReadLineAsync(ct) is { } line)
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    if (stderrTail.Count >= 25) stderrTail.Dequeue();
                    stderrTail.Enqueue(line.Trim());
                }

                if (totalDuration > 0)
                {
                    var currentTime = MediaUtils.ParseFfmpegTimeSeconds(line);
                    if (currentTime is { } secs)
                    {
                        var pct = Math.Clamp((secs / totalDuration) * 100.0, 0.0, 100.0);
                        progress?.Report((pct, $"{statusPrefix} {pct:F1}%"));
                    }
                }
            }

            await proc.WaitForExitAsync(ct);
            return new ProcessOutcome(proc.ExitCode == 0, proc.ExitCode, string.Join(Environment.NewLine, stderrTail));
        }
        catch (OperationCanceledException)
        {
            TerminateSafely(proc);
            // 중단된 불완전 출력 파일 정리
            try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
            throw;
        }
        finally
        {
            SetActiveProcess(null);
        }
    }

    private static ProcessStartInfo CreateHiddenProcessStartInfo(string fileName, bool redirectStdout = true)
    {
        return new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = redirectStdout,
            RedirectStandardError = true,
            StandardOutputEncoding = redirectStdout ? Encoding.UTF8 : null,
            StandardErrorEncoding = Encoding.UTF8
        };
    }

    private static void RecordLine(Queue<string> queue, object lockObj, string line, int maxLines)
    {
        lock (lockObj)
        {
            if (queue.Count >= maxLines)
                queue.Dequeue();
            queue.Enqueue(line);
        }
    }
}
