# 사암교회 미디어 툴 (`saam_youtube_downloader`)

유튜브 영상 다운로드 + MP4(H.264/AAC) 자동 최적화 및 PC 동영상 변환을 지원하는 Windows 데스크톱 앱입니다.

## 주요 특징 (C# / .NET 10 WPF)
- **빠른 네이티브 실행**: PyInstaller 임시 압축 해제 없이 즉시 실행되며 백신 오탐 위험을 최소화했습니다.
- **가벼운 외부 엔진 관리**: `yt-dlp.exe`와 `ffmpeg.exe`를 앱 외부(`%LOCALAPPDATA%\SaamMediaTool\tools\` 또는 실행 파일 옆 폴더)에서 관리합니다.
  - 실행 파일 옆에 도구 파일이 있으면 오프라인에서도 즉시 사용합니다.
  - 도구 파일이 없으면 최초 실행 시 자동으로 다운로드하여 설치합니다.
  - `[엔진 업데이트]` 결과가 영구 보존됩니다.
- **호환성 높은 MP4 인코딩**: 홀수 해상도 자동 보정, 8-bit `yuv420p`, `+faststart`, 호환 불가 자막/데이터 스트림 제외.
- **안전한 자동 업데이트**: GitHub Releases 기반 버전 비교, 다운로드 무결성 검증, 교체 실패 시 자동 롤백.

## 빌드 및 실행
```powershell
# 실행
dotnet run --project src\SaamYouTubeDownloader\SaamYouTubeDownloader.csproj

# 테스트 실행
dotnet run --project tests\SaamYouTubeDownloader.Tests\SaamYouTubeDownloader.Tests.csproj

# 단일 실행 파일(.exe) 배포 빌드 (Windows 64-bit, .NET 런타임 내장)
dotnet publish src\SaamYouTubeDownloader\SaamYouTubeDownloader.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o dist
```

## 자동 릴리즈 배포 (GitHub Actions)
버전 태그(`v*`)를 푸시하면 GitHub Actions(`.github/workflows/release.yml`)가 Windows 환경에서 자동으로 테스트·단일 `.exe` 빌드 후 GitHub Releases에 업로드합니다.

```powershell
git tag v1.1.0
git push origin v1.1.0
```

또는 GitHub 저장소의 **Actions → Build and Release (Windows x64) → Run workflow**에서 버전 태그를 입력해 수동으로 실행할 수도 있습니다.

로컬에서 직접 배포할 경우:
```powershell
.\auto_release.ps1
# 또는
python auto_release.py
```
