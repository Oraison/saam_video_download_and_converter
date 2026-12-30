import tkinter as tk
from tkinter import ttk, filedialog, messagebox
import collections
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.request
from tkinterdnd2 import TkinterDnD, DND_FILES

APP_VERSION = "v1.0.2"
GITHUB_REPO = "Oraison/saam_video_download_and_converter"  # GitHub '사용자명/저장소명' 형식
APP_DATA_DIR_NAME = "SaamMediaTool"
URL_PLACEHOLDER = "유튜브 링크를 붙여넣으세요"
MIN_FREE_DISK_BYTES = 300 * 1024 * 1024  # 300 MB

VIDEO_EXTENSIONS = (
    ".mp4", ".avi", ".mkv", ".mov", ".flv", ".wmv",
    ".webm", ".ts", ".m4v", ".mpg", ".mpeg", ".mts", ".m2ts", ".3gp", ".ogv",
)

WINDOWS_RESERVED_NAMES = {
    "CON", "PRN", "AUX", "NUL",
    *(f"COM{i}" for i in range(1, 10)),
    *(f"LPT{i}" for i in range(1, 10)),
}


def resource_path(relative_path):
    """PyInstaller 번들 또는 스크립트 기준 리소스 경로 반환."""
    if getattr(sys, 'frozen', False) and hasattr(sys, '_MEIPASS'):
        base_path = sys._MEIPASS
    else:
        base_path = os.path.dirname(os.path.abspath(__file__))
    return os.path.join(base_path, relative_path)


def get_yt_dlp_path():
    """
    --onefile 실행 환경에서도 yt-dlp.exe 업데이트(-U)가 영구 유지되도록
    쓰기 가능한 영구 경로(%LOCALAPPDATA%\\SaamMediaTool\\yt-dlp.exe)를 반환.
    """
    bundled_path = resource_path('yt-dlp.exe')
    if not getattr(sys, 'frozen', False):
        return bundled_path

    try:
        local_app_data = os.environ.get('LOCALAPPDATA') or os.path.expanduser('~')
        app_dir = os.path.join(local_app_data, APP_DATA_DIR_NAME)
        os.makedirs(app_dir, exist_ok=True)
        persistent_path = os.path.join(app_dir, 'yt-dlp.exe')

        if (not os.path.exists(persistent_path) or os.path.getsize(persistent_path) == 0) and os.path.exists(bundled_path):
            tmp_path = persistent_path + ".tmp"
            shutil.copy2(bundled_path, tmp_path)
            os.replace(tmp_path, persistent_path)

        if os.path.exists(persistent_path) and os.path.getsize(persistent_path) > 0:
            return persistent_path
    except Exception:
        pass

    return bundled_path


def get_hidden_startupinfo():
    if os.name == 'nt':
        startupinfo = subprocess.STARTUPINFO()
        startupinfo.dwFlags |= subprocess.STARTF_USESHOWWINDOW
        return startupinfo
    return None


def parse_version(version_str):
    nums = [int(n) for n in re.findall(r'\d+', version_str or "")]
    return tuple(nums)


def extract_url(raw_text):
    text = (raw_text or "").strip()
    match = re.search(r'https?://\S+', text)
    if match:
        return match.group(0).rstrip('.,)>]"\'')
    return text


def parse_yt_dlp_progress(line):
    """yt-dlp 진행률 출력에서 (percent, speed, eta)를 파싱."""
    pct_match = re.search(r'\[download\]\s+(\d+(?:\.\d+)?)%\s+of\b', line or "")
    if not pct_match:
        return None
    percent = min(max(float(pct_match.group(1)), 0.0), 100.0)
    speed_match = re.search(r'\bat\s+(\S+/s)', line)
    eta_match = re.search(r'\bETA\s+(\S+)', line)
    speed = speed_match.group(1) if speed_match else None
    eta = eta_match.group(1) if eta_match else None
    if eta and eta.lower() == "unknown":
        eta = None
    return percent, speed, eta


def sanitize_filename(title, save_dir, extension=".mp4", max_full_path=240):
    """Windows 파일명/경로 제약을 만족하는 안전한 파일명(확장자 제외) 생성."""
    safe = re.sub(r'[\x00-\x1f\x7f]', '', title or '')
    safe = re.sub(r'[\\/*?:"<>|]', '', safe)
    safe = re.sub(r'\s+', ' ', safe).strip().rstrip('.')

    if not safe:
        safe = "youtube_video"

    if safe.upper() in WINDOWS_RESERVED_NAMES:
        safe = f"_{safe}"

    max_name_len = max(10, max_full_path - len(os.path.abspath(save_dir)) - 1 - len(extension))
    if len(safe) > max_name_len:
        safe = safe[:max_name_len].rstrip(' .')
        if not safe:
            safe = "youtube_video"

    return safe


def is_dir_writable(dir_path):
    try:
        with tempfile.TemporaryFile(dir=dir_path):
            pass
        return True
    except Exception:
        return False


def has_enough_disk_space(path, min_bytes=MIN_FREE_DISK_BYTES):
    try:
        free_bytes = shutil.disk_usage(path).free
        return free_bytes >= min_bytes, free_bytes // (1024 * 1024)
    except Exception:
        return True, -1


def terminate_process_tree(proc):
    if proc is None or proc.poll() is not None:
        return
    try:
        if os.name == 'nt':
            subprocess.run(
                ['taskkill', '/F', '/T', '/PID', str(proc.pid)],
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                startupinfo=get_hidden_startupinfo(),
                timeout=5,
            )
        else:
            proc.terminate()
            proc.wait(timeout=3)
    except Exception:
        try:
            proc.kill()
        except Exception:
            pass


class VideoConverterApp:
    def __init__(self, root):
        self.root = root
        self.root.title("사암교회 미디어 툴")
        self.root.geometry("450x550")
        self.root.resizable(False, False)

        icon_path = resource_path('app_icon.ico')
        if os.path.exists(icon_path):
            try:
                self.root.iconbitmap(icon_path)
            except Exception:
                pass

        self.input_filepath = ""
        self.output_filepath = ""
        self.total_duration = 0
        self.is_busy = False
        self.is_closing = False
        self.current_process = None
        self._proc_lock = threading.Lock()

        self._cleanup_old_update()
        self._setup_ui()

        self.root.protocol("WM_DELETE_WINDOW", self.on_close)
        self.root.drop_target_register(DND_FILES)
        self.root.dnd_bind('<<Drop>>', self.handle_drop)

        # 시작 시 백그라운드에서 yt-dlp 버전 조회 (UI 블로킹 방지)
        threading.Thread(target=self._refresh_version_label_async, daemon=True).start()

    def _safe_after(self, func, *args):
        if self.is_closing:
            return
        try:
            self.root.after(0, func, *args)
        except tk.TclError:
            pass

    def _set_current_process(self, proc):
        with self._proc_lock:
            self.current_process = proc

    def on_close(self):
        if self.is_busy:
            if not messagebox.askyesno(
                "종료 확인",
                "현재 작업이 진행 중입니다.\n작업을 중단하고 프로그램을 종료하시겠습니까?"
            ):
                return

        self.is_closing = True
        with self._proc_lock:
            proc = self.current_process
            self.current_process = None
        terminate_process_tree(proc)

        try:
            self.root.destroy()
        except tk.TclError:
            pass

    def _cleanup_old_update(self):
        def cleanup():
            current_exe = sys.executable if getattr(sys, 'frozen', False) else sys.argv[0]
            old_exe = current_exe + ".old"
            if not os.path.exists(old_exe):
                return

            for _ in range(5):
                try:
                    os.remove(old_exe)
                    break
                except Exception:
                    time.sleep(0.5)

        threading.Thread(target=cleanup, daemon=True).start()

    def _setup_ui(self):
        # --- 1. 유튜브 다운로드 섹션 ---
        tk.Label(self.root, text="▶️ 유튜브 다운로드 & 자동 변환", font=("Arial", 11, "bold")).pack(pady=(15, 5))

        frame_yt = tk.Frame(self.root)
        frame_yt.pack(fill="x", padx=25)

        self.url_entry = tk.Entry(frame_yt, width=38)
        self.url_entry.pack(side="left", padx=(0, 5), ipady=3)
        self.url_entry.insert(0, URL_PLACEHOLDER)
        self.url_entry.bind(
            '<FocusIn>',
            lambda _args: self.url_entry.delete('0', 'end') if self.url_entry.get() == URL_PLACEHOLDER else None
        )

        self.btn_youtube = tk.Button(
            frame_yt, text="다운로드", command=self.start_youtube_download,
            bg="#FF0000", fg="white", font=("Arial", 9, "bold")
        )
        self.btn_youtube.pack(side="left")

        tk.Frame(self.root, height=1, bg="gray").pack(fill="x", padx=20, pady=15)

        # --- 2. PC 동영상 변환 섹션 ---
        tk.Label(self.root, text="🔄 PC 동영상 변환", font=("Arial", 11, "bold")).pack(pady=(5, 5))

        self.drop_zone = tk.Label(
            self.root,
            text="📁 창 어디에든 동영상 파일을 드래그 앤 드롭하세요",
            bg="#e0e0e0", width=45, height=3, relief="groove"
        )
        self.drop_zone.pack(pady=5)

        self.btn_browse = tk.Button(self.root, text="또는 파일 탐색기로 열기", command=self.select_input)
        self.btn_browse.pack(pady=5)

        self.lbl_input = tk.Label(self.root, text="원본: 선택된 파일 없음", fg="gray")
        self.lbl_input.pack()
        self.lbl_output = tk.Label(self.root, text="출력: (자동 지정됨)", fg="gray")
        self.lbl_output.pack(pady=5)

        # --- 3. 공통 상태 표시창 및 버튼 ---
        tk.Frame(self.root, height=1, bg="#e0e0e0").pack(fill="x", padx=20, pady=10)

        self.progress = ttk.Progressbar(self.root, orient="horizontal", length=350, mode="determinate")
        self.progress.pack(pady=(5, 5))

        self.lbl_status = tk.Label(self.root, text="대기 중", font=("Arial", 10))
        self.lbl_status.pack()

        self.btn_convert = tk.Button(
            self.root, text="변환 시작", command=self.start_conversion,
            bg="#4CAF50", fg="white", font=("Arial", 11, "bold")
        )
        self.btn_convert.pack(pady=(10, 5))

        self.btn_open_folder = tk.Button(
            self.root, text="📂 완료된 파일 열기", command=self.open_output_folder,
            bg="#2196F3", fg="white", font=("Arial", 10, "bold")
        )

        # --- 4. 업데이트 섹션 ---
        tk.Frame(self.root, height=1, bg="#e0e0e0").pack(fill="x", padx=20, pady=(15, 5))
        update_frame = tk.Frame(self.root)
        update_frame.pack(fill="x", padx=25, side="bottom", pady=(0, 15))

        self.btn_app_update = tk.Button(update_frame, text="프로그램 업데이트", command=self.check_app_update, relief="groove")
        self.btn_app_update.pack(side="left")
        self.app_version_label = tk.Label(update_frame, text=f"앱: {APP_VERSION}", font=("Arial", 9, "italic"), fg="gray")
        self.app_version_label.pack(side="left", padx=5)

        self.btn_update = tk.Button(update_frame, text="엔진 업데이트", command=self.start_yt_dlp_update, relief="groove")
        self.btn_update.pack(side="right")
        self.version_label = tk.Label(update_frame, text="버전 확인 중...", font=("Arial", 9, "italic"), fg="gray")
        self.version_label.pack(side="right", padx=5)

    # ==========================================
    # 코어 변환 로직 (H.264 / yuv420p 인코딩)
    # ==========================================
    def _execute_ffmpeg(self, input_path, output_path, status_prefix="변환 중..."):
        ffmpeg_exe_path = resource_path('ffmpeg.exe')
        if not os.path.exists(ffmpeg_exe_path):
            return False, "ffmpeg.exe 파일을 찾을 수 없습니다."

        if not os.path.isfile(input_path):
            return False, "원본 동영상 파일이 존재하지 않습니다."

        self.total_duration = self.get_video_duration(input_path)

        # 홀수 해상도 보정, 8bit yuv420p 호환성, MP4 호환 스트림 매핑, faststart 적용
        command = [
            ffmpeg_exe_path, '-y',
            '-i', input_path,
            '-map', '0:V:0',
            '-map', '0:a:0?',
            '-sn', '-dn',
            '-vf', 'scale=trunc(iw/2)*2:trunc(ih/2)*2',
            '-c:v', 'libx264',
            '-pix_fmt', 'yuv420p',
            '-preset', 'fast',
            '-crf', '23',
            '-c:a', 'aac',
            '-b:a', '192k',
            '-movflags', '+faststart',
            output_path
        ]

        stderr_tail = collections.deque(maxlen=25)
        process = subprocess.Popen(
            command,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.PIPE,
            encoding='utf-8',
            errors='ignore',
            startupinfo=get_hidden_startupinfo(),
            universal_newlines=True,
        )
        self._set_current_process(process)

        try:
            if process.stderr:
                for line in process.stderr:
                    if self.is_closing:
                        break
                    line_str = str(line or "").strip()
                    if line_str:
                        stderr_tail.append(line_str)
                    if self.total_duration > 0:
                        match = re.search(r"time=(\d{2}):(\d{2}):(\d{2}\.\d+)", line_str)
                        if match:
                            hours, minutes, seconds = map(float, match.groups())
                            current_time = (hours * 3600) + (minutes * 60) + seconds
                            percent = min(max((current_time / self.total_duration) * 100, 0.0), 100.0)
                            self._safe_after(self.update_progress_ui, percent, f"{status_prefix} {percent:.1f}%")

            process.wait()
            return process.returncode == 0, "\n".join(stderr_tail)
        finally:
            self._set_current_process(None)

    def _format_ffmpeg_error(self, stderr_text):
        lower = (stderr_text or "").lower()
        if "permission denied" in lower:
            return "저장 폴더에 쓰기 권한이 없거나 출력 파일이 다른 프로그램에서 열려 있습니다."
        if "no space left on device" in lower:
            return "디스크 여유 공간이 부족합니다."
        if "matches no streams" in lower or "does not contain any stream" in lower:
            return "비디오 스트림이 없는 파일이거나 지원되지 않는 형식입니다."
        if "invalid data found" in lower:
            return "손상된 파일이거나 동영상이 아닌 파일입니다."
        return "변환 중 오류가 발생했습니다. (코덱·권한·파일 손상 여부 확인 필요)"

    # ==========================================
    # 유튜브 다운로드 관련 로직
    # ==========================================
    def start_youtube_download(self):
        if self.is_busy:
            return

        raw_url = self.url_entry.get().strip()
        if not raw_url or raw_url == URL_PLACEHOLDER:
            messagebox.showwarning("입력 오류", "유튜브 링크를 입력해주세요.")
            return

        url = extract_url(raw_url)
        if not re.match(r'^https?://', url, re.IGNORECASE):
            messagebox.showwarning("입력 오류", "올바른 유튜브 URL(http:// 또는 https://)을 입력해주세요.")
            return

        save_dir = filedialog.askdirectory(title="최종 저장할 폴더 선택")
        if not save_dir:
            return

        if not is_dir_writable(save_dir):
            messagebox.showerror("권한 오류", "선택한 저장 폴더에 쓰기 권한이 없습니다.\n다른 폴더를 선택해 주세요.")
            return

        temp_ok, temp_free_mb = has_enough_disk_space(tempfile.gettempdir())
        if not temp_ok:
            messagebox.showerror(
                "디스크 공간 부족",
                f"임시 폴더(C 드라이브 등)의 여유 공간이 부족합니다. (현재 약 {temp_free_mb}MB)\n최소 300MB 이상의 여유 공간을 확보해 주세요."
            )
            return

        dest_ok, dest_free_mb = has_enough_disk_space(save_dir)
        if not dest_ok:
            messagebox.showerror(
                "디스크 공간 부족",
                f"선택한 저장 폴더의 여유 공간이 부족합니다. (현재 약 {dest_free_mb}MB)\n최소 300MB 이상의 여유 공간을 확보해 주세요."
            )
            return

        self._set_busy(True)
        self.progress['value'] = 0
        self.lbl_status.config(text="유튜브 다운로드 준비 중...", fg="blue")

        threading.Thread(target=self.run_youtube_download_and_convert, args=(url, save_dir), daemon=True).start()

    def _format_youtube_error(self, err_text):
        lower = (err_text or "").lower()
        if "sign in to confirm" in lower or "bot" in lower:
            return "유튜브에서 봇 확인(로그인)을 요구하여 다운로드가 차단되었습니다.\n잠시 후 다시 시도하거나 다른 네트워크에서 시도해 주세요."
        if "private video" in lower or "members-only" in lower or "sign in to view" in lower or "age" in lower:
            return "비공개·회원 전용·연령 제한 영상은 로그인 없이 다운로드할 수 없습니다."
        if "video unavailable" in lower or "has been removed" in lower:
            return "삭제되었거나 현재 지역에서 시청할 수 없는 영상입니다."
        if "unable to resolve" in lower or "getaddrinfo" in lower or "timed out" in lower or "connection" in lower:
            return "네트워크 연결에 실패했습니다.\n인터넷 연결 상태나 방화벽·프록시 설정을 확인해 주세요."
        if "javascript" in lower or "deno" in lower or "nsig" in lower or "n challenge" in lower:
            return "유튜브 보안 정책 변경으로 다운로드에 실패했습니다.\n우측 하단의 [엔진 업데이트]를 시도하거나 Deno/Node.js 설치가 필요할 수 있습니다."
        return "유튜브 영상 다운로드에 실패했습니다.\n우측 하단의 [엔진 업데이트] 버튼을 눌러 최신 버전으로 업데이트한 후 다시 시도해 주세요."

    def run_youtube_download_and_convert(self, url, save_dir):
        yt_dlp_path = get_yt_dlp_path()
        ffmpeg_path = resource_path('ffmpeg.exe')
        startupinfo = get_hidden_startupinfo()

        with tempfile.TemporaryDirectory() as temp_dir:
            try:
                if not os.path.exists(yt_dlp_path):
                    raise FileNotFoundError("yt-dlp.exe 파일을 찾을 수 없습니다.")
                if not os.path.exists(ffmpeg_path):
                    raise FileNotFoundError("ffmpeg.exe 파일을 찾을 수 없습니다.")

                # 1. 영상 메타데이터 JSON 조회 (--no-playlist, --playlist-items 1로 다중 JSON 오류 방지)
                self._safe_after(self.update_progress_ui, 0, "영상 정보 가져오는 중...")
                get_meta_command = [
                    yt_dlp_path,
                    '--no-playlist',
                    '--playlist-items', '1',
                    '--print-json',
                    '--skip-download',
                    '--no-warnings',
                    url,
                ]

                meta_proc = subprocess.Popen(
                    get_meta_command,
                    stdout=subprocess.PIPE,
                    stderr=subprocess.PIPE,
                    text=True,
                    encoding='utf-8',
                    errors='ignore',
                    startupinfo=startupinfo,
                )
                self._set_current_process(meta_proc)
                try:
                    meta_stdout, meta_stderr = meta_proc.communicate()
                finally:
                    self._set_current_process(None)

                if self.is_closing:
                    return

                if meta_proc.returncode != 0:
                    raise RuntimeError(f"영상 정보를 가져오지 못했습니다: {meta_stderr.strip()}")

                metadata = None
                for line in (meta_stdout or "").splitlines():
                    line = line.strip()
                    if not line:
                        continue
                    try:
                        metadata = json.loads(line)
                        break
                    except json.JSONDecodeError:
                        continue

                if not isinstance(metadata, dict):
                    raise RuntimeError("영상 정보(JSON)를 파싱할 수 없습니다.")

                if metadata.get('is_live'):
                    raise RuntimeError("현재 실시간 스트리밍 진행 중인 영상은 다운로드할 수 없습니다.")

                title = metadata.get('title', 'youtube_video')
                safe_title = sanitize_filename(title, save_dir, extension=".mp4")

                # 2. 임시 폴더에 고정 이름으로 다운로드
                temp_output_path = os.path.join(temp_dir, 'temp_video.%(ext)s')
                download_command = [
                    yt_dlp_path,
                    '--no-playlist',
                    '--playlist-items', '1',
                    '-f', 'bestvideo+bestaudio/best',
                    '--ffmpeg-location', ffmpeg_path,
                    '--progress',
                    '--newline',
                    '--no-warnings',
                    '-o', temp_output_path,
                    url,
                ]

                process = subprocess.Popen(
                    download_command,
                    stdout=subprocess.PIPE,
                    stderr=subprocess.STDOUT,
                    universal_newlines=True,
                    encoding='utf-8',
                    errors='ignore',
                    startupinfo=startupinfo,
                )
                self._set_current_process(process)

                full_output = collections.deque(maxlen=40)
                try:
                    if process.stdout:
                        for line in iter(process.stdout.readline, ''):
                            if self.is_closing:
                                break
                            if not line:
                                break
                            full_output.append(line)

                            # [download]  45.2% of   50.00MiB at    2.50MiB/s ETA 00:18
                            parsed = parse_yt_dlp_progress(line)
                            if parsed:
                                percent, speed, eta = parsed
                                details = []
                                if speed:
                                    details.append(speed)
                                if eta:
                                    details.append(f"ETA {eta}")
                                suffix = f" ({' '.join(details)})" if details else ""
                                self._safe_after(
                                    self.update_progress_ui,
                                    percent,
                                    f"다운로드 중... {percent:.1f}%{suffix}"
                                )
                    process.wait()
                finally:
                    self._set_current_process(None)

                if self.is_closing:
                    return

                if process.returncode != 0:
                    raise RuntimeError(f"다운로드 실패 (코드: {process.returncode}):\n{''.join(full_output)}")

                self._safe_after(self.update_progress_ui, 100, "다운로드 완료! 변환 준비 중...")

                # 3. glob 특수문자([], *, ?)에 안전한 방식으로 임시 다운로드 파일 탐색
                downloaded_files = [
                    os.path.join(temp_dir, fname)
                    for fname in os.listdir(temp_dir)
                    if fname.startswith('temp_video.')
                    and not fname.endswith(('.part', '.ytdl', '.temp', '.tmp'))
                    and os.path.isfile(os.path.join(temp_dir, fname))
                ]
                if not downloaded_files:
                    raise FileNotFoundError("다운로드된 임시 파일을 찾을 수 없습니다.")

                downloaded_file = max(downloaded_files, key=os.path.getsize)
                final_output_path = os.path.join(save_dir, f"{safe_title}.mp4")
                self.input_filepath = downloaded_file
                self.output_filepath = final_output_path

                # 4. H.264 / AAC 최적화 인코딩
                self._safe_after(self.update_progress_ui, 0, "최적화 중...")
                success, stderr_text = self._execute_ffmpeg(
                    downloaded_file, final_output_path, status_prefix="인코딩 중..."
                )

                if self.is_closing:
                    return

                if success:
                    self._safe_after(self.update_ui_after_task, "🎉 다운로드 및 변환 완료!", "green")
                else:
                    reason = self._format_ffmpeg_error(stderr_text)
                    self._safe_after(self.update_ui_after_task, "❌ 변환 과정에서 오류 발생", "red")
                    self._safe_after(
                        lambda msg=reason, detail=stderr_text: messagebox.showerror(
                            "변환 오류", f"{msg}\n\n상세 로그:\n{detail[-300:]}"
                        )
                    )

            except Exception as e:
                if self.is_closing:
                    return
                err_str = str(e)
                guide_msg = self._format_youtube_error(err_str)
                self._safe_after(self.update_ui_after_task, "❌ 다운로드 실패", "red")
                self._safe_after(
                    lambda g=guide_msg, d=err_str: messagebox.showwarning(
                        "다운로드 오류", f"{g}\n\n상세 오류:\n{d[:350]}"
                    )
                )

    # ==========================================
    # 로컬 파일 변환 관련 로직
    # ==========================================
    def process_selected_file(self, file_path):
        if self.is_busy:
            return

        if not file_path or not os.path.isfile(file_path):
            messagebox.showwarning("파일 오류", "폴더가 아닌 유효한 동영상 파일을 선택해 주세요.")
            return

        ext = os.path.splitext(file_path)[1].lower()
        if ext and ext not in VIDEO_EXTENSIONS:
            if not messagebox.askyesno(
                "확장자 확인",
                f"선택한 파일({os.path.basename(file_path)})은 일반적인 동영상 확장자가 아닙니다.\n계속 진행하시겠습니까?"
            ):
                return

        dir_name = os.path.dirname(file_path)
        base_name = os.path.basename(file_path)
        name_without_ext = os.path.splitext(base_name)[0]

        if not is_dir_writable(dir_name):
            alt_dir = filedialog.askdirectory(
                title="원본 폴더에 쓰기 권한이 없습니다. 변환된 파일을 저장할 폴더를 선택하세요"
            )
            if not alt_dir:
                return
            if not is_dir_writable(alt_dir):
                messagebox.showerror("권한 오류", "선택한 저장 폴더에도 쓰기 권한이 없습니다.")
                return
            target_dir = alt_dir
        else:
            target_dir = dir_name

        safe_base = sanitize_filename(f"converted_{name_without_ext}", target_dir, extension=".mp4")
        new_filename = f"{safe_base}.mp4"
        output_path = os.path.join(target_dir, new_filename)

        if os.path.abspath(file_path) == os.path.abspath(output_path):
            new_filename = f"{safe_base}_out.mp4"
            output_path = os.path.join(target_dir, new_filename)

        self.input_filepath = file_path
        self.output_filepath = output_path

        self.lbl_input.config(text=f"원본: {base_name}", fg="black")
        self.lbl_output.config(text=f"출력: {new_filename}", fg="blue")
        self.drop_zone.config(bg="#d4edda", text="✅ 파일 인식 완료!\n아래 변환 시작 버튼을 눌러주세요.")

        self.progress['value'] = 0
        self.lbl_status.config(text="대기 중", fg="black")
        self.btn_open_folder.pack_forget()

    def handle_drop(self, event):
        if self.is_busy:
            return

        try:
            paths = self.root.tk.splitlist(event.data)
        except Exception:
            raw = (event.data or "").strip()
            if raw.startswith('{') and raw.endswith('}'):
                raw = raw[1:-1]
            paths = [raw] if raw else []

        if not paths:
            return

        if len(paths) > 1:
            messagebox.showinfo("안내", "한 번에 하나의 파일만 변환할 수 있습니다.\n첫 번째 파일만 선택합니다.")

        self.process_selected_file(paths[0])

    def select_input(self):
        if self.is_busy:
            return

        file_path = filedialog.askopenfilename(
            title="동영상 파일 선택",
            filetypes=[
                ("Video Files", "*.mp4 *.avi *.mkv *.mov *.flv *.wmv *.webm *.ts *.m4v *.mpg *.mpeg *.mts *.m2ts *.3gp *.ogv"),
                ("All Files", "*.*"),
            ]
        )
        if file_path:
            self.process_selected_file(file_path)

    def get_video_duration(self, input_path):
        ffmpeg_exe_path = resource_path('ffmpeg.exe')
        command = [ffmpeg_exe_path, '-i', input_path]
        try:
            process = subprocess.run(
                command,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.PIPE,
                encoding='utf-8',
                errors='ignore',
                startupinfo=get_hidden_startupinfo(),
                timeout=15,
            )
            stderr_text = str(process.stderr or "")
            match = re.search(r"Duration: (\d{2}):(\d{2}):(\d{2}\.\d+)", stderr_text)
            if match:
                hours, minutes, seconds = map(float, match.groups())
                return (hours * 3600) + (minutes * 60) + seconds
        except Exception:
            pass
        return 0

    def start_conversion(self):
        if self.is_busy:
            return

        if not self.input_filepath or not os.path.isfile(self.input_filepath):
            messagebox.showwarning("입력 오류", "먼저 변환할 동영상 파일을 넣어주세요.")
            return

        out_dir = os.path.dirname(self.output_filepath)
        if not is_dir_writable(out_dir):
            messagebox.showerror("권한 오류", "출력 폴더에 쓰기 권한이 없습니다.")
            return

        ok, free_mb = has_enough_disk_space(out_dir)
        if not ok:
            messagebox.showerror(
                "디스크 공간 부족",
                f"출력 폴더의 여유 공간이 부족합니다. (현재 약 {free_mb}MB)\n최소 300MB 이상의 여유 공간을 확보해 주세요."
            )
            return

        input_path = self.input_filepath
        output_path = self.output_filepath

        self._set_busy(True)
        self.progress['value'] = 0
        self.lbl_status.config(text="영상 정보 분석 중...", fg="blue")

        threading.Thread(target=self.run_ffmpeg, args=(input_path, output_path), daemon=True).start()

    def run_ffmpeg(self, input_path, output_path):
        try:
            success, stderr_text = self._execute_ffmpeg(input_path, output_path, status_prefix="인코딩 중...")
            if self.is_closing:
                return
            if success:
                self._safe_after(self.update_ui_after_task, "🎉 변환 완료! (100%)", "green")
            else:
                reason = self._format_ffmpeg_error(stderr_text)
                self._safe_after(self.update_ui_after_task, "❌ 변환 실패", "red")
                self._safe_after(
                    lambda msg=reason, detail=stderr_text: messagebox.showerror(
                        "변환 실패", f"{msg}\n\n상세 로그:\n{detail[-300:]}"
                    )
                )
        except Exception as e:
            if self.is_closing:
                return
            self._safe_after(self.update_ui_after_task, f"알 수 없는 오류: {e}", "red")

    # ==========================================
    # 공통 UI 상태 관리
    # ==========================================
    def _set_busy(self, busy):
        self.is_busy = busy
        state = tk.DISABLED if busy else tk.NORMAL
        self.btn_convert.config(state=state, bg="gray" if busy else "#4CAF50")
        self.btn_youtube.config(state=state, bg="gray" if busy else "#FF0000")
        self.btn_browse.config(state=state)
        self.btn_update.config(state=state)
        self.btn_app_update.config(state=state)
        self.url_entry.config(state=state)
        if busy:
            self.btn_open_folder.pack_forget()

    def update_progress_ui(self, percent, text_msg):
        self.progress['value'] = percent
        self.lbl_status.config(text=text_msg, fg="blue")

    def update_ui_after_task(self, message, color):
        if color == "green":
            self.progress['value'] = 100
            self.btn_open_folder.pack(pady=5)

        self.lbl_status.config(text=message, fg=color)
        self._set_busy(False)
        self.drop_zone.config(bg="#e0e0e0", text="📁 창 어디에든 동영상 파일을 드래그 앤 드롭하세요")

    def open_output_folder(self):
        if self.output_filepath and os.path.exists(self.output_filepath):
            norm_path = os.path.normpath(self.output_filepath)
            if os.name == 'nt':
                # 파일명에 쉼표(,)나 공백이 있어도 탐색기에서 정확히 선택되도록 따옴표로 감쌈
                subprocess.Popen(f'explorer /select,"{norm_path}"')
            else:
                folder_path = os.path.dirname(norm_path)
                if sys.platform == 'darwin':
                    subprocess.Popen(['open', '-R', norm_path])
                else:
                    subprocess.Popen(['xdg-open', folder_path])
        else:
            messagebox.showerror("오류", "파일을 찾을 수 없습니다.")

    # ==========================================
    # yt-dlp 엔진 업데이트 (영구 경로 사용)
    # ==========================================
    def start_yt_dlp_update(self):
        if self.is_busy:
            return
        if messagebox.askyesno("업데이트 확인", "최신 버전의 유튜브 다운로드 엔진을 다운로드합니다.\n계속하시겠습니까?"):
            self._set_busy(True)
            self.lbl_status.config(text="엔진 업데이트 확인 중...", fg="blue")
            threading.Thread(target=self.run_yt_dlp_update, daemon=True).start()

    def run_yt_dlp_update(self):
        try:
            yt_dlp_path = get_yt_dlp_path()
            if not os.path.exists(yt_dlp_path):
                raise FileNotFoundError("yt-dlp.exe를 찾을 수 없습니다.")

            meipass = getattr(sys, '_MEIPASS', None)
            if meipass and os.path.abspath(yt_dlp_path).startswith(os.path.abspath(meipass)):
                self._safe_after(
                    lambda: messagebox.showwarning(
                        "권한 경고",
                        "영구 저장 폴더(%LOCALAPPDATA%)에 쓸 수 없어 임시 경로로 업데이트합니다.\n앱 재실행 시 업데이트가 유지되지 않을 수 있습니다."
                    )
                )

            command = [yt_dlp_path, '-U']
            process = subprocess.Popen(
                command,
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
                encoding='utf-8',
                errors='ignore',
                startupinfo=get_hidden_startupinfo(),
            )
            self._set_current_process(process)
            try:
                stdout, stderr = process.communicate(timeout=120)
            finally:
                self._set_current_process(None)

            if self.is_closing:
                return

            output = (stdout or "") + (stderr or "")
            if process.returncode == 0:
                if "is up to date" in output:
                    message = "엔진이 이미 최신 버전입니다."
                elif "Updated yt-dlp to" in output:
                    message = "엔진이 성공적으로 업데이트되었습니다."
                else:
                    message = output.strip() or "엔진 업데이트가 완료되었습니다."
                self._safe_after(lambda msg=message: messagebox.showinfo("업데이트 완료", msg))
            else:
                self._safe_after(
                    lambda out=output: messagebox.showerror("업데이트 오류", f"엔진 업데이트 중 오류가 발생했습니다:\n\n{out}")
                )

        except subprocess.TimeoutExpired:
            self._safe_after(lambda: messagebox.showerror("업데이트 오류", "엔진 업데이트 시간이 초과되었습니다. 네트워크를 확인해 주세요."))
        except FileNotFoundError:
            self._safe_after(lambda: messagebox.showerror("오류", "yt-dlp.exe를 찾을 수 없습니다. 프로그램 폴더에 파일이 있는지 확인하세요."))
        except Exception as e:
            self._safe_after(lambda err=e: messagebox.showerror("알 수 없는 오류", f"업데이트 중 알 수 없는 오류가 발생했습니다:\n{err}"))
        finally:
            if not self.is_closing:
                self._refresh_version_label_async()
                self._safe_after(self._reset_idle_ui)

    def _refresh_version_label_async(self):
        version_text = "버전 확인 불가"
        try:
            yt_dlp_path = get_yt_dlp_path()
            if os.path.exists(yt_dlp_path):
                version_output = subprocess.check_output(
                    [yt_dlp_path, '--version'],
                    startupinfo=get_hidden_startupinfo(),
                    encoding='utf-8',
                    errors='ignore',
                    timeout=15,
                ).strip()
                if version_output:
                    version_text = f"현재 v.{version_output}"
        except Exception:
            pass
        self._safe_after(lambda txt=version_text: self.version_label.config(text=txt))

    # ==========================================
    # 프로그램 자체 업데이트 (GitHub Releases)
    # ==========================================
    def check_app_update(self):
        if self.is_busy:
            return
        self._set_busy(True)
        self.lbl_status.config(text="업데이트 확인 중...", fg="blue")
        threading.Thread(target=self._run_app_update_check, daemon=True).start()

    def _run_app_update_check(self):
        try:
            url = f"https://api.github.com/repos/{GITHUB_REPO}/releases/latest"
            req = urllib.request.Request(url, headers={'User-Agent': 'SaamMediaTool-Updater'})
            with urllib.request.urlopen(req, timeout=15) as response:
                data = json.loads(response.read().decode('utf-8'))

            latest_version = data.get("tag_name")
            latest_tuple = parse_version(latest_version)
            current_tuple = parse_version(APP_VERSION)
            has_update = (
                bool(latest_version)
                and (latest_tuple > current_tuple if (latest_tuple and current_tuple) else latest_version != APP_VERSION)
            )

            if has_update:
                assets = data.get("assets", [])
                download_url = None
                for asset in assets:
                    if asset.get("name", "").lower().endswith(".exe"):
                        download_url = asset.get("browser_download_url")
                        break

                if download_url:
                    self._safe_after(self._prompt_app_update, latest_version, download_url)
                else:
                    self._safe_after(lambda: messagebox.showinfo("업데이트", "최신 버전이 릴리즈되었으나 .exe 파일이 없습니다."))
                    self._safe_after(self._reset_idle_ui)
            else:
                self._safe_after(lambda: messagebox.showinfo("업데이트", "이미 최신 버전입니다."))
                self._safe_after(self._reset_idle_ui)

        except urllib.error.HTTPError as e:
            if e.code == 403:
                msg = "GitHub API 요청 한도를 초과했습니다. 잠시 후 다시 시도해 주세요."
            else:
                msg = f"버전 확인 실패 (HTTP {e.code}):\n{e.reason}"
            self._safe_after(lambda m=msg: messagebox.showerror("오류", m))
            self._safe_after(self._reset_idle_ui)
        except urllib.error.URLError as e:
            self._safe_after(
                lambda err=e: messagebox.showerror("네트워크 오류", f"업데이트 서버에 연결할 수 없습니다.\n인터넷 또는 방화벽 설정을 확인해 주세요.\n\n{err.reason}")
            )
            self._safe_after(self._reset_idle_ui)
        except Exception as e:
            self._safe_after(lambda err=e: messagebox.showerror("오류", f"버전 확인 실패:\n{err}"))
            self._safe_after(self._reset_idle_ui)

    def _prompt_app_update(self, latest_version, download_url):
        if messagebox.askyesno("업데이트 발견", f"새로운 버전({latest_version})이 있습니다.\n업데이트하시겠습니까?"):
            self.lbl_status.config(text="프로그램 다운로드 중...", fg="blue")
            threading.Thread(target=self._download_and_apply_update, args=(download_url,), daemon=True).start()
        else:
            self._reset_idle_ui()

    def _download_and_apply_update(self, download_url):
        new_exe = None
        try:
            current_exe = sys.executable if getattr(sys, 'frozen', False) else sys.argv[0]
            if not getattr(sys, 'frozen', False) or not current_exe.lower().endswith('.exe'):
                self._safe_after(
                    lambda: messagebox.showerror(
                        "알림",
                        "파이썬 스크립트(.py) 상태에서는 업데이트가 불가능합니다.\n빌드된 .exe 환경에서 실행해 주세요."
                    )
                )
                self._safe_after(self._reset_idle_ui)
                return

            exe_dir = os.path.dirname(os.path.abspath(current_exe))
            if not is_dir_writable(exe_dir):
                self._safe_after(
                    lambda: messagebox.showerror(
                        "권한 오류",
                        "현재 설치된 폴더에 쓰기 권한이 없어 자동 업데이트할 수 없습니다.\n프로그램을 쓰기 가능한 폴더로 옮기거나 관리자 권한으로 실행해 주세요."
                    )
                )
                self._safe_after(self._reset_idle_ui)
                return

            ok, free_mb = has_enough_disk_space(exe_dir)
            if not ok:
                self._safe_after(
                    lambda mb=free_mb: messagebox.showerror(
                        "디스크 공간 부족",
                        f"설치 폴더의 여유 공간이 부족합니다. (현재 약 {mb}MB)\n공간을 확보한 뒤 다시 시도해 주세요."
                    )
                )
                self._safe_after(self._reset_idle_ui)
                return

            new_exe = current_exe + ".new"
            req = urllib.request.Request(download_url, headers={'User-Agent': 'SaamMediaTool-Updater'})
            with urllib.request.urlopen(req, timeout=60) as response:
                total_size = int(response.info().get('Content-Length', -1))
                downloaded = 0
                with open(new_exe, 'wb') as out_file:
                    while True:
                        if self.is_closing:
                            raise RuntimeError("사용자에 의해 업데이트가 취소되었습니다.")
                        chunk = response.read(65536)
                        if not chunk:
                            break
                        out_file.write(chunk)
                        downloaded += len(chunk)
                        if total_size > 0:
                            percent = min((downloaded / total_size) * 100, 100.0)
                            self._safe_after(self.update_progress_ui, percent, f"프로그램 업데이트 중... {percent:.1f}%")
                        else:
                            self._safe_after(
                                self.lbl_status.config,
                                {"text": f"프로그램 업데이트 중... ({downloaded // 1024} KB)", "fg": "blue"}
                            )

            if downloaded <= 0 or (total_size > 0 and downloaded != total_size):
                raise RuntimeError("다운로드된 파일이 불완전합니다. 네트워크 상태를 확인 후 다시 시도해 주세요.")

            # 안전한 Rename 교체 (실패 시 원래 파일로 즉시 롤백)
            old_exe = current_exe + ".old"
            if os.path.exists(old_exe):
                try:
                    os.remove(old_exe)
                except Exception:
                    pass

            os.rename(current_exe, old_exe)
            try:
                os.rename(new_exe, current_exe)
                new_exe = None
            except Exception as rename_err:
                if not os.path.exists(current_exe) and os.path.exists(old_exe):
                    try:
                        os.rename(old_exe, current_exe)
                    except Exception:
                        pass
                raise RuntimeError(
                    f"새 버전 파일 교체에 실패했습니다(백신 실시간 검사에 의해 잠겼을 수 있습니다): {rename_err}"
                )

            # PyInstaller 환경 변수 상속 차단
            clean_env = os.environ.copy()
            for k in list(clean_env.keys()):
                if '_MEI' in k.upper() or 'PYINSTALLER' in k.upper():
                    clean_env.pop(k, None)

            if 'PATH' in clean_env:
                paths = clean_env['PATH'].split(os.pathsep)
                clean_env['PATH'] = os.pathsep.join([p for p in paths if '_MEI' not in p.upper()])

            popen_kwargs = {'env': clean_env}
            if os.name == 'nt':
                popen_kwargs['creationflags'] = (
                    getattr(subprocess, 'DETACHED_PROCESS', 0)
                    | getattr(subprocess, 'CREATE_NEW_PROCESS_GROUP', 0)
                )

            subprocess.Popen([current_exe], **popen_kwargs)

            # os._exit 대신 정상 종료하여 PyInstaller _MEI 임시 폴더 정리 보장
            self._safe_after(self._finish_update_exit)

        except Exception as e:
            if new_exe and os.path.exists(new_exe):
                try:
                    os.remove(new_exe)
                except Exception:
                    pass
            if not self.is_closing:
                self._safe_after(lambda err=e: messagebox.showerror("오류", f"업데이트 적용 중 문제 발생:\n{err}"))
                self._safe_after(self._reset_idle_ui)

    def _finish_update_exit(self):
        self.is_closing = True
        try:
            self.root.destroy()
        except tk.TclError:
            pass

    def _reset_idle_ui(self):
        self.lbl_status.config(text="대기 중", fg="black")
        self._set_busy(False)


if __name__ == "__main__":
    root = TkinterDnD.Tk()
    app = VideoConverterApp(root)
    root.mainloop()
