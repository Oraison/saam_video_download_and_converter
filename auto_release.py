import os
import re
import shutil
import subprocess
import sys


APP_NAME = "saam_youtube_downloader"
CSPROJ_PATH = os.path.join("src", "SaamYouTubeDownloader", "SaamYouTubeDownloader.csproj")
CONSTANTS_PATH = os.path.join("src", "SaamYouTubeDownloader", "Models", "AppConstants.cs")
DIST_DIR = "dist"


def check_prerequisites():
    for path in (CSPROJ_PATH, CONSTANTS_PATH, "app_icon.ico"):
        if not os.path.exists(path):
            print(f"[!] 필수 파일이 없습니다: {path}")
            sys.exit(1)

    for tool in ("dotnet", "gh"):
        if shutil.which(tool) is None:
            print(f"[!] 필수 도구 '{tool}'이(가) PATH에 설치되어 있지 않습니다.")
            sys.exit(1)


def update_version_in_code(new_version):
    # 1) AppConstants.cs 내부 AppVersion 갱신 (예: "v1.0.3")
    with open(CONSTANTS_PATH, "r", encoding="utf-8") as f:
        content = f.read()

    new_content, count = re.subn(
        r'AppVersion\s*=\s*"[^"]+"',
        f'AppVersion = "{new_version}"',
        content,
        count=1,
    )
    if count == 0:
        print(f"[!] {CONSTANTS_PATH}에서 AppVersion 정의를 찾지 못했습니다.")
        sys.exit(1)

    with open(CONSTANTS_PATH, "w", encoding="utf-8") as f:
        f.write(new_content)

    # 2) .csproj <Version> 갱신 (앞의 'v' 제거)
    numeric_version = new_version.lstrip("vV")
    with open(CSPROJ_PATH, "r", encoding="utf-8") as f:
        csproj = f.read()

    new_csproj, count2 = re.subn(
        r"<Version>[^<]+</Version>",
        f"<Version>{numeric_version}</Version>",
        csproj,
        count=1,
    )
    if count2 > 0:
        with open(CSPROJ_PATH, "w", encoding="utf-8") as f:
            f.write(new_csproj)

    print(f"[*] 버전이 '{new_version}'으로 자동 수정되었습니다.")


def main():
    print("=" * 55)
    print("🚀 C# WPF 앱 빌드 & GitHub 자동 배포 스크립트")
    print("=" * 55)

    check_prerequisites()

    new_version = input("\n1. 릴리즈할 새 버전을 입력하세요 (예: v1.0.3) : ").strip()
    if not re.match(r"^v\d+\.\d+\.\d+([.-][0-9A-Za-z]+)*$", new_version):
        print("[!] 버전 형식이 올바르지 않습니다. 'v1.0.3' 형식으로 입력해 주세요.")
        sys.exit(1)

    release_note = input("2. 이번 업데이트의 핵심 내용을 입력하세요 : ").strip()
    if not release_note:
        release_note = f"{new_version} 업데이트"

    update_version_in_code(new_version)

    exe_path = os.path.join(DIST_DIR, f"{APP_NAME}.exe")
    if os.path.exists(exe_path):
        os.remove(exe_path)

    print("\n[*] .NET 단일 실행 파일(win-x64, self-contained) 빌드를 시작합니다...")
    build_cmd = [
        "dotnet", "publish", CSPROJ_PATH,
        "-c", "Release",
        "-r", "win-x64",
        "--self-contained", "true",
        "-p:PublishSingleFile=true",
        "-p:IncludeNativeLibrariesForSelfExtract=true",
        "-p:EnableCompressionInSingleFile=true",
        "-p:DebugType=None",
        "-p:DebugSymbols=false",
        "-o", DIST_DIR,
    ]
    build_result = subprocess.run(build_cmd)

    if build_result.returncode != 0 or not os.path.exists(exe_path):
        print(f"\n[!] 빌드 실패 (종료 코드: {build_result.returncode}). 업로드를 중단합니다.")
        sys.exit(1)

    print(f"\n[*] GitHub에 '{new_version}' 릴리즈를 생성하고 파일을 업로드합니다...")
    gh_cmd = [
        "gh", "release", "create",
        new_version,
        exe_path,
        "--title", f"{new_version} - {release_note}",
        "--notes", release_note,
    ]
    result = subprocess.run(gh_cmd)

    if result.returncode == 0:
        print("\n[+] 🎉 배포 성공! 새 버전이 GitHub에 업로드되었습니다.")
    else:
        print("\n[!] 업로드 실패. GitHub CLI(gh) 로그인 상태를 확인하세요 (gh auth status).")
        sys.exit(result.returncode)


if __name__ == "__main__":
    main()
