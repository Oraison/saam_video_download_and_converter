using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using SaamYouTubeDownloader.Models;
using SaamYouTubeDownloader.Services;

namespace SaamYouTubeDownloader;

public partial class MainWindow : Window
{
    private static readonly SolidColorBrush BrushNeutral = new(Color.FromRgb(0x33, 0x41, 0x55));
    private static readonly SolidColorBrush BrushActive = new(Color.FromRgb(0x1D, 0x4E, 0xD8));
    private static readonly SolidColorBrush BrushSuccess = new(Color.FromRgb(0x15, 0x80, 0x3D));
    private static readonly SolidColorBrush BrushError = new(Color.FromRgb(0xDC, 0x26, 0x26));
    private static readonly SolidColorBrush BrushDropDefaultBg = new(Color.FromRgb(0xF8, 0xFA, 0xFC));
    private static readonly SolidColorBrush BrushDropDefaultBorder = new(Color.FromRgb(0xCB, 0xD5, 0xE1));
    private static readonly SolidColorBrush BrushDropHoverBg = new(Color.FromRgb(0xEF, 0xF6, 0xFF));
    private static readonly SolidColorBrush BrushDropHoverBorder = new(Color.FromRgb(0x3B, 0x82, 0xF6));
    private static readonly SolidColorBrush BrushDropReadyBg = new(Color.FromRgb(0xDC, 0xFC, 0xE7));
    private static readonly SolidColorBrush BrushDropReadyBorder = new(Color.FromRgb(0x22, 0xC5, 0x5E));

    private readonly ToolManager _toolManager = new();
    private readonly MediaProcessService _processService = new();
    private readonly UpdateService _updateService = new();

    private string _inputFilePath = string.Empty;
    private string _outputFilePath = string.Empty;
    private bool _isBusy;
    private CancellationTokenSource? _activeCts;

    public MainWindow()
    {
        InitializeComponent();
        Title = AppConstants.AppTitle;
        LblAppVersion.Text = $"앱: {AppConstants.AppVersion}";
        LoadWindowIcon();
        Loaded += async (_, _) => await RefreshEngineVersionAsync();
    }

    private void LoadWindowIcon()
    {
        try
        {
            Icon = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/app_icon.ico", UriKind.Absolute));
        }
        catch
        {
            // 아이콘 로드 실패 시 기본 아이콘 사용
        }
    }

    private void UrlTextBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        UrlPlaceholderText.Visibility = string.IsNullOrEmpty(UrlTextBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void SetBusy(bool busy, bool allowCancel = true)
    {
        _isBusy = busy;
        BtnYoutube.IsEnabled = !busy;
        BtnConvert.IsEnabled = !busy;
        BtnBrowse.IsEnabled = !busy;
        BtnAppUpdate.IsEnabled = !busy;
        BtnEngineUpdate.IsEnabled = !busy;
        UrlTextBox.IsEnabled = !busy;

        BtnCancel.Visibility = busy && allowCancel ? Visibility.Visible : Visibility.Collapsed;
        BtnCancel.IsEnabled = busy && allowCancel;
        if (busy)
            BtnOpenFolder.Visibility = Visibility.Collapsed;
    }

    private void SetStatus(string text, SolidColorBrush color, double? progressValue = null)
    {
        LblStatus.Text = text;
        LblStatus.Foreground = color;
        if (progressValue is { } v)
            ProgressBarControl.Value = Math.Clamp(v, 0.0, 100.0);
    }

    private IProgress<(double Percent, string Status)> CreateUiProgress()
    {
        return new Progress<(double Percent, string Status)>(update =>
        {
            SetStatus(update.Status, BrushActive, update.Percent);
        });
    }

    private void ResetDropZoneVisual()
    {
        DropZoneBorder.Background = BrushDropDefaultBg;
        DropZoneBorder.BorderBrush = BrushDropDefaultBorder;
        DropZoneText.Text = "📁 창 어디에든 동영상 파일을 드래그 앤 드롭하세요";
    }

    private async Task RefreshEngineVersionAsync()
    {
        var ytDlpPath = _toolManager.FindYtDlpPath();
        if (ytDlpPath is null)
        {
            LblEngineVersion.Text = "엔진 자동 설치 대기";
            return;
        }

        var version = await _processService.GetYtDlpVersionAsync(ytDlpPath, CancellationToken.None);
        LblEngineVersion.Text = string.IsNullOrEmpty(version) ? "버전 확인 불가" : $"현재 v.{version}";
    }

    // ==========================================
    // 1. 유튜브 다운로드 & 자동 변환
    // ==========================================
    private async void BtnYoutube_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
            return;

        var rawInput = UrlTextBox.Text.Trim();
        if (string.IsNullOrEmpty(rawInput))
        {
            MessageBox.Show(this, "유튜브 링크를 입력해주세요.", "입력 오류", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var url = MediaUtils.ExtractUrl(rawInput);
        if (!MediaUtils.IsHttpUrl(url))
        {
            MessageBox.Show(this, "올바른 유튜브 URL(http:// 또는 https://)을 입력해주세요.", "입력 오류", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var folderDialog = new OpenFolderDialog
        {
            Title = "최종 저장할 폴더 선택"
        };
        if (folderDialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(folderDialog.FolderName))
            return;

        var saveDir = folderDialog.FolderName;
        if (!MediaUtils.IsDirWritable(saveDir))
        {
            MessageBox.Show(this, "선택한 저장 폴더에 쓰기 권한이 없습니다.\n다른 폴더를 선택해 주세요.", "권한 오류", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var (tempOk, tempFreeMb) = MediaUtils.HasEnoughDiskSpace(Path.GetTempPath());
        if (!tempOk)
        {
            MessageBox.Show(
                this,
                $"임시 폴더(C 드라이브 등)의 여유 공간이 부족합니다. (현재 약 {tempFreeMb}MB)\n최소 300MB 이상의 여유 공간을 확보해 주세요.",
                "디스크 공간 부족",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return;
        }

        var (destOk, destFreeMb) = MediaUtils.HasEnoughDiskSpace(saveDir);
        if (!destOk)
        {
            MessageBox.Show(
                this,
                $"선택한 저장 폴더의 여유 공간이 부족합니다. (현재 약 {destFreeMb}MB)\n최소 300MB 이상의 여유 공간을 확보해 주세요.",
                "디스크 공간 부족",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return;
        }

        _activeCts?.Dispose();
        _activeCts = new CancellationTokenSource();
        var ct = _activeCts.Token;
        var progress = CreateUiProgress();

        SetBusy(true);
        SetStatus("유튜브 다운로드 준비 중...", BrushActive, 0);

        var tempDir = Path.Combine(Path.GetTempPath(), $"saam_yt_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var ytDlpPath = await _toolManager.EnsureYtDlpAsync(progress, ct);
            var ffmpegPath = await _toolManager.EnsureFfmpegAsync(progress, ct);
            _ = RefreshEngineVersionAsync();

            SetStatus("영상 정보 가져오는 중...", BrushActive, 0);
            var metadata = await _processService.FetchYouTubeMetadataAsync(ytDlpPath, url, ct);

            if (metadata.IsLive)
                throw new InvalidOperationException("현재 실시간 스트리밍 진행 중인 영상은 다운로드할 수 없습니다.");

            var safeTitle = MediaUtils.SanitizeFilename(metadata.Title, saveDir, ".mp4");

            SetStatus("다운로드 시작 중...", BrushActive, 0);
            var downloadedFile = await _processService.DownloadYouTubeToTempAsync(ytDlpPath, ffmpegPath, url, tempDir, progress, ct);

            SetStatus("다운로드 완료! 최적화 변환 중...", BrushActive, 0);
            var finalOutputPath = Path.Combine(saveDir, $"{safeTitle}.mp4");
            _inputFilePath = downloadedFile;
            _outputFilePath = finalOutputPath;

            var encodeResult = await _processService.EncodeToMp4Async(ffmpegPath, downloadedFile, finalOutputPath, "인코딩 중...", progress, ct);

            if (encodeResult.Success)
            {
                SetStatus("🎉 다운로드 및 변환 완료!", BrushSuccess, 100);
                BtnOpenFolder.Visibility = Visibility.Visible;
            }
            else
            {
                var reason = MediaUtils.FormatFfmpegError(encodeResult.OutputTail);
                SetStatus("❌ 변환 과정에서 오류 발생", BrushError);
                var tail = encodeResult.OutputTail.Length > 350 ? encodeResult.OutputTail[^350..] : encodeResult.OutputTail;
                MessageBox.Show(this, $"{reason}\n\n상세 로그:\n{tail}", "변환 오류", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        catch (OperationCanceledException)
        {
            SetStatus("작업이 취소되었습니다.", BrushNeutral, 0);
        }
        catch (Exception ex)
        {
            var guide = MediaUtils.FormatYouTubeError(ex.Message);
            var detail = ex.Message.Length > 350 ? ex.Message[..350] : ex.Message;
            SetStatus("❌ 다운로드 실패", BrushError);
            MessageBox.Show(this, $"{guide}\n\n상세 오류:\n{detail}", "다운로드 오류", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            SetBusy(false);
            ResetDropZoneVisual();
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
                // 임시 폴더 정리 실패 시 무시
            }
        }
    }

    // ==========================================
    // 2. 로컬 동영상 선택 / 드래그 앤 드롭 / 변환
    // ==========================================
    private void Window_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (_isBusy || !e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        e.Effects = DragDropEffects.Copy;
        DropZoneBorder.Background = BrushDropHoverBg;
        DropZoneBorder.BorderBrush = BrushDropHoverBorder;
        e.Handled = true;
    }

    private void Window_DragLeave(object sender, DragEventArgs e)
    {
        if (_isBusy)
            return;

        if (!string.IsNullOrEmpty(_inputFilePath))
        {
            DropZoneBorder.Background = BrushDropReadyBg;
            DropZoneBorder.BorderBrush = BrushDropReadyBorder;
        }
        else
        {
            ResetDropZoneVisual();
        }
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (_isBusy || !e.Data.GetDataPresent(DataFormats.FileDrop))
            return;

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0)
        {
            ResetDropZoneVisual();
            return;
        }

        if (files.Length > 1)
        {
            MessageBox.Show(this, "한 번에 하나의 파일만 변환할 수 있습니다.\n첫 번째 파일만 선택합니다.", "안내", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        ProcessSelectedFile(files[0]);
    }

    private void BtnBrowse_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
            return;

        var dialog = new OpenFileDialog
        {
            Title = "동영상 파일 선택",
            Filter = "동영상 파일|*.mp4;*.avi;*.mkv;*.mov;*.flv;*.wmv;*.webm;*.ts;*.m4v;*.mpg;*.mpeg;*.mts;*.m2ts;*.3gp;*.ogv|모든 파일|*.*"
        };

        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FileName))
        {
            ProcessSelectedFile(dialog.FileName);
        }
    }

    private void ProcessSelectedFile(string filePath)
    {
        if (_isBusy)
            return;

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            ResetDropZoneVisual();
            MessageBox.Show(this, "폴더가 아닌 유효한 동영상 파일을 선택해 주세요.", "파일 오류", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var ext = Path.GetExtension(filePath);
        if (!string.IsNullOrEmpty(ext) && !AppConstants.VideoExtensions.Contains(ext))
        {
            var res = MessageBox.Show(
                this,
                $"선택한 파일({Path.GetFileName(filePath)})은 일반적인 동영상 확장자가 아닙니다.\n계속 진행하시겠습니까?",
                "확장자 확인",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes)
            {
                ResetDropZoneVisual();
                return;
            }
        }

        var dirName = Path.GetDirectoryName(filePath) ?? Environment.CurrentDirectory;
        var baseName = Path.GetFileName(filePath);
        var nameWithoutExt = Path.GetFileNameWithoutExtension(filePath);

        string targetDir;
        if (!MediaUtils.IsDirWritable(dirName))
        {
            var folderDialog = new OpenFolderDialog
            {
                Title = "원본 폴더에 쓰기 권한이 없습니다. 변환된 파일을 저장할 폴더를 선택하세요"
            };
            if (folderDialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(folderDialog.FolderName))
            {
                ResetDropZoneVisual();
                return;
            }
            if (!MediaUtils.IsDirWritable(folderDialog.FolderName))
            {
                ResetDropZoneVisual();
                MessageBox.Show(this, "선택한 저장 폴더에도 쓰기 권한이 없습니다.", "권한 오류", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            targetDir = folderDialog.FolderName;
        }
        else
        {
            targetDir = dirName;
        }

        var safeBase = MediaUtils.SanitizeFilename($"converted_{nameWithoutExt}", targetDir, ".mp4");
        var newFileName = $"{safeBase}.mp4";
        var outputPath = Path.Combine(targetDir, newFileName);

        if (string.Equals(Path.GetFullPath(filePath), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase))
        {
            newFileName = $"{safeBase}_out.mp4";
            outputPath = Path.Combine(targetDir, newFileName);
        }

        _inputFilePath = filePath;
        _outputFilePath = outputPath;

        LblInput.Text = $"원본: {baseName}";
        LblInput.ToolTip = filePath;
        LblInput.Foreground = BrushNeutral;

        LblOutput.Text = $"출력: {newFileName}";
        LblOutput.ToolTip = outputPath;
        LblOutput.Foreground = BrushActive;

        DropZoneBorder.Background = BrushDropReadyBg;
        DropZoneBorder.BorderBrush = BrushDropReadyBorder;
        DropZoneText.Text = "✅ 파일 인식 완료!\n아래 [변환 시작] 버튼을 눌러주세요.";

        SetStatus("대기 중", BrushNeutral, 0);
        BtnOpenFolder.Visibility = Visibility.Collapsed;
    }

    private async void BtnConvert_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
            return;

        if (string.IsNullOrWhiteSpace(_inputFilePath) || !File.Exists(_inputFilePath))
        {
            MessageBox.Show(this, "먼저 변환할 동영상 파일을 넣어주세요.", "입력 오류", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var outDir = Path.GetDirectoryName(_outputFilePath);
        if (string.IsNullOrEmpty(outDir) || !MediaUtils.IsDirWritable(outDir))
        {
            MessageBox.Show(this, "출력 폴더에 쓰기 권한이 없습니다.", "권한 오류", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var (ok, freeMb) = MediaUtils.HasEnoughDiskSpace(outDir);
        if (!ok)
        {
            MessageBox.Show(
                this,
                $"출력 폴더의 여유 공간이 부족합니다. (현재 약 {freeMb}MB)\n최소 300MB 이상의 여유 공간을 확보해 주세요.",
                "디스크 공간 부족",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return;
        }

        var inputPath = _inputFilePath;
        var outputPath = _outputFilePath;

        _activeCts?.Dispose();
        _activeCts = new CancellationTokenSource();
        var ct = _activeCts.Token;
        var progress = CreateUiProgress();

        SetBusy(true);
        SetStatus("영상 정보 분석 중...", BrushActive, 0);

        try
        {
            var ffmpegPath = await _toolManager.EnsureFfmpegAsync(progress, ct);
            var result = await _processService.EncodeToMp4Async(ffmpegPath, inputPath, outputPath, "인코딩 중...", progress, ct);

            if (result.Success)
            {
                SetStatus("🎉 변환 완료! (100%)", BrushSuccess, 100);
                BtnOpenFolder.Visibility = Visibility.Visible;
            }
            else
            {
                var reason = MediaUtils.FormatFfmpegError(result.OutputTail);
                SetStatus("❌ 변환 실패", BrushError);
                var tail = result.OutputTail.Length > 350 ? result.OutputTail[^350..] : result.OutputTail;
                MessageBox.Show(this, $"{reason}\n\n상세 로그:\n{tail}", "변환 실패", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        catch (OperationCanceledException)
        {
            SetStatus("변환이 취소되었습니다.", BrushNeutral, 0);
        }
        catch (Exception ex)
        {
            SetStatus($"오류 발생: {ex.Message}", BrushError);
            MessageBox.Show(this, $"변환 중 오류가 발생했습니다:\n{ex.Message}", "오류", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
            ResetDropZoneVisual();
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        if (!_isBusy)
            return;

        BtnCancel.IsEnabled = false;
        SetStatus("작업 취소 중...", BrushNeutral);
        _activeCts?.Cancel();
        _processService.KillActiveProcess();
    }

    private void BtnOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_outputFilePath) && File.Exists(_outputFilePath))
        {
            var normPath = Path.GetFullPath(_outputFilePath);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{normPath}\"",
                UseShellExecute = true
            });
        }
        else
        {
            MessageBox.Show(this, "파일을 찾을 수 없습니다.", "오류", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ==========================================
    // 3. 엔진 업데이트 (yt-dlp)
    // ==========================================
    private async void BtnEngineUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
            return;

        var confirm = MessageBox.Show(
            this,
            "최신 버전의 유튜브 다운로드 엔진(yt-dlp)을 확인/업데이트합니다.\n계속하시겠습니까?",
            "업데이트 확인",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
            return;

        _activeCts?.Dispose();
        _activeCts = new CancellationTokenSource();
        var ct = _activeCts.Token;
        var progress = CreateUiProgress();

        SetBusy(true);
        SetStatus("엔진 업데이트 확인 중...", BrushActive, 0);

        try
        {
            var existing = _toolManager.FindYtDlpPath();
            if (existing is null)
            {
                await _toolManager.EnsureYtDlpAsync(progress, ct);
                SetStatus("대기 중", BrushNeutral, 100);
                MessageBox.Show(this, "최신 버전의 유튜브 다운로드 엔진을 설치했습니다.", "설치 완료", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var result = await _processService.UpdateYtDlpAsync(existing, ct);
            if (result.Success)
            {
                var msg = result.OutputTail.Contains("is up to date", StringComparison.OrdinalIgnoreCase)
                    ? "엔진이 이미 최신 버전입니다."
                    : result.OutputTail.Contains("Updated yt-dlp to", StringComparison.OrdinalIgnoreCase)
                        ? "엔진이 성공적으로 업데이트되었습니다."
                        : string.IsNullOrWhiteSpace(result.OutputTail)
                            ? "엔진 업데이트가 완료되었습니다."
                            : result.OutputTail;

                MessageBox.Show(this, msg, "업데이트 완료", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                MessageBox.Show(this, $"엔진 업데이트 중 오류가 발생했습니다:\n\n{result.OutputTail}", "업데이트 오류", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        catch (OperationCanceledException)
        {
            SetStatus("엔진 업데이트가 취소되었습니다.", BrushNeutral, 0);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"엔진 업데이트 실패:\n{ex.Message}", "오류", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
            SetStatus("대기 중", BrushNeutral, 0);
            await RefreshEngineVersionAsync();
        }
    }

    // ==========================================
    // 4. 프로그램 자체 업데이트 (GitHub Releases)
    // ==========================================
    private async void BtnAppUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
            return;

        _activeCts?.Dispose();
        _activeCts = new CancellationTokenSource();
        var ct = _activeCts.Token;
        var progress = CreateUiProgress();

        SetBusy(true);
        SetStatus("업데이트 확인 중...", BrushActive, 0);

        try
        {
            var updateInfo = await _updateService.CheckLatestReleaseAsync(ct);
            if (!updateInfo.HasUpdate || string.IsNullOrEmpty(updateInfo.DownloadUrl))
            {
                MessageBox.Show(this, updateInfo.Message ?? "이미 최신 버전입니다.", "업데이트", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var confirm = MessageBox.Show(
                this,
                $"새로운 버전({updateInfo.LatestVersion})이 있습니다.\n지금 업데이트하시겠습니까?",
                "업데이트 발견",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes)
                return;

            SetStatus("프로그램 다운로드 중...", BrushActive, 0);
            await _updateService.DownloadAndApplyUpdateAsync(updateInfo.DownloadUrl, progress, ct);
            Application.Current.Shutdown();
        }
        catch (OperationCanceledException)
        {
            SetStatus("업데이트가 취소되었습니다.", BrushNeutral, 0);
        }
        catch (HttpRequestException ex)
        {
            MessageBox.Show(this, $"업데이트 서버에 연결할 수 없습니다.\n인터넷 또는 방화벽 설정을 확인해 주세요.\n\n{ex.Message}", "네트워크 오류", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"업데이트 처리 중 문제 발생:\n{ex.Message}", "오류", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
            SetStatus("대기 중", BrushNeutral, 0);
        }
    }

    // ==========================================
    // 5. 종료 시 진행 중인 작업 정리
    // ==========================================
    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_isBusy)
            return;

        var res = MessageBox.Show(
            this,
            "현재 작업이 진행 중입니다.\n작업을 중단하고 프로그램을 종료하시겠습니까?",
            "종료 확인",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (res != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }

        _activeCts?.Cancel();
        _processService.KillActiveProcess();
    }
}
