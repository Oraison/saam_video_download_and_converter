$ErrorActionPreference = "Stop"

$AppName = "saam_youtube_downloader"
$CsprojPath = "src\SaamYouTubeDownloader\SaamYouTubeDownloader.csproj"
$ConstantsPath = "src\SaamYouTubeDownloader\Models\AppConstants.cs"
$DistDir = "dist"

Write-Host "======================================================="
Write-Host "🚀 C# WPF 앱 빌드 & GitHub 자동 배포 스크립트 (PowerShell)"
Write-Host "======================================================="

foreach ($tool in @("dotnet", "gh")) {
    if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) {
        Write-Error "필수 도구 '$tool'이(가) PATH에 설치되어 있지 않습니다."
        exit 1
    }
}

$NewVersion = (Read-Host "`n1. 릴리즈할 새 버전을 입력하세요 (예: v1.0.3)").Trim()
if ($NewVersion -notmatch '^v\d+\.\d+\.\d+([.-][0-9A-Za-z]+)*$') {
    Write-Error "버전 형식이 올바르지 않습니다. 'v1.0.3' 형식으로 입력해 주세요."
    exit 1
}

$ReleaseNote = (Read-Host "2. 이번 업데이트의 핵심 내용을 입력하세요").Trim()
if ([string]::IsNullOrWhiteSpace($ReleaseNote)) {
    $ReleaseNote = "$NewVersion 업데이트"
}

# 버전 자동 수정
$constants = Get-Content -Raw -Encoding UTF8 $ConstantsPath
$constants = $constants -replace 'AppVersion\s*=\s*"[^"]+"', "AppVersion = `"$NewVersion`""
Set-Content -Path $ConstantsPath -Value $constants -Encoding UTF8 -NoNewline

$numericVersion = $NewVersion.TrimStart('v', 'V')
$csproj = Get-Content -Raw -Encoding UTF8 $CsprojPath
$csproj = $csproj -replace '<Version>[^<]+</Version>', "<Version>$numericVersion</Version>"
Set-Content -Path $CsprojPath -Value $csproj -Encoding UTF8 -NoNewline

$ExePath = Join-Path $DistDir "$AppName.exe"
if (Test-Path $ExePath) {
    Remove-Item $ExePath -Force
}

Write-Host "`n[*] .NET 단일 실행 파일(win-x64, self-contained) 빌드를 시작합니다..."
& dotnet publish $CsprojPath `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $DistDir

if ($LASTEXITCODE -ne 0 -or -not (Test-Path $ExePath)) {
    Write-Error "빌드 실패 (종료 코드: $LASTEXITCODE). 업로드를 중단합니다."
    exit 1
}

Write-Host "`n[*] GitHub에 '$NewVersion' 릴리즈를 생성하고 파일을 업로드합니다..."
& gh release create $NewVersion $ExePath --title "$NewVersion - $ReleaseNote" --notes $ReleaseNote

if ($LASTEXITCODE -eq 0) {
    Write-Host "`n[+] 🎉 배포 성공! 새 버전이 GitHub에 업로드되었습니다."
} else {
    Write-Error "업로드 실패. 'gh auth status'로 로그인 상태를 확인하세요."
    exit $LASTEXITCODE
}
