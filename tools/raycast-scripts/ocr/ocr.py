"""剪贴板图片 OCR：配合系统截图工具（Win+Shift+S / ms-screenclip:）使用。

轮询系统剪贴板中的图片（由截图工具写入），用 RapidOCR 识别中英文，
把识别文本写回剪贴板。支持按需常驻本地守护模式（空闲 10 分钟自动退出），
避免每次触发都重新冷启动 Python + ONNX Runtime + 三个模型。
失败协议：--result-file 模式下识别失败时把错误写成首行 "ERROR: <原因>" 并 exit 1。
"""

import base64
import json
import os
import pathlib
import secrets
import socket
import subprocess
import sys
import threading
import time
from typing import Any

import tomllib
from PIL import Image, ImageGrab

SCRIPT_DIR = os.path.dirname(os.path.abspath(__file__))
CLIPBOARD_TIMEOUT_SECONDS = 45
CLIPBOARD_POLL_SECONDS = 0.06
DAEMON_IDLE_SECONDS = 600
DEBUG_LOG = os.path.join(SCRIPT_DIR, ".debug.log")


def _daemon_state_path() -> pathlib.Path:
    base = os.environ.get("LOCALAPPDATA") or os.environ.get("TEMP") or SCRIPT_DIR
    return pathlib.Path(base) / "lat3ncy-toolbox" / "ocr-daemon.json"


def _debug(message: str) -> None:
    """现场日志：写在仓库内（MSIX 不虚拟化 Projects 目录），排障用。"""
    try:
        with open(DEBUG_LOG, "a", encoding="utf-8") as log_file:
            log_file.write(f"{time.strftime('%H:%M:%S')} py {message}\n")
    except OSError:
        pass


def _session_id() -> int:
    """当前进程所在 Windows 会话；不是 1 就说明拿不到用户桌面/剪贴板。"""
    try:
        import ctypes

        session = ctypes.c_ulong()
        if ctypes.windll.kernel32.ProcessIdToSessionId(os.getpid(), ctypes.byref(session)):
            return int(session.value)
    except Exception:
        pass
    return -1


# config.toml 中预设的键名 -> RapidOCR 构造函数参数名
MODEL_PARAM_NAMES = {
    "det": "det_model_path",
    "cls": "cls_model_path",
    "rec": "rec_model_path",
}

# Raycast 托管时由外层 ps1 统一通知，py 侧静默以避免双泡
_SILENT_MODE = False


def copy_to_clipboard(text: str) -> None:
    try:
        import pyperclip

        pyperclip.copy(text)
    except Exception:
        # tkinter 剪贴板在进程退出后可能被清空，仅在 pyperclip 不可用时回退
        copy_to_clipboard_tkinter(text)


def copy_to_clipboard_tkinter(text: str) -> None:
    import tkinter as tk

    root = tk.Tk()
    root.withdraw()
    root.clipboard_clear()
    root.clipboard_append(text)
    root.update()
    root.destroy()


def _resolve_toast_script() -> pathlib.Path | None:
    """从脚本目录向上找仓库根，定位系统 Toast 脚本。"""
    current = pathlib.Path(SCRIPT_DIR).resolve()
    for _ in range(6):
        candidate = current / "shared" / "notify" / "toast.ps1"
        if candidate.is_file():
            return candidate
        if current.parent == current:
            break
        current = current.parent
    return None


def notify(title: str, message: str, wait: bool = True, *, force: bool = False) -> None:
    if _SILENT_MODE and not force:
        return
    toast = _resolve_toast_script()
    if toast is None:
        _debug("notify skipped: toast.ps1 not found")
        return
    runner_path: str | None = None
    try:
        # 命令行参数经 powershell.exe 5.1 会按 ANSI(GBK) 解码，中文必乱码
        # （仓库 _lib/notify.ps1 同因改用 UTF-8 runner）。这里把 UTF-8 文本
        # base64 后写进纯 ASCII runner：不依赖 BOM、不受引号/here-string 影响。
        title_b64 = base64.b64encode(title.encode("utf-8")).decode("ascii")
        message_b64 = base64.b64encode(message.encode("utf-8")).decode("ascii")
        runner = (
            "param([string]$ToastScript)\n"
            "$utf8 = [Text.Encoding]::UTF8\n"
            f"$title = $utf8.GetString([Convert]::FromBase64String('{title_b64}'))\n"
            f"$message = $utf8.GetString([Convert]::FromBase64String('{message_b64}'))\n"
            "try { & $ToastScript -Title $title -Message $message } finally {\n"
            # fire-and-forget 时父进程不能删这个文件（子进程还没读完），交给它自己收尾。
            "Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue\n"
            "}\n"
        )
        # 候选目录：脚本目录优先。不要用 tempfile.gettempdir()——它在
        # TEMP 不可用时抛 FileNotFoundError("No usable temporary directory found")，
        # 直接把 Toast 打断（2026-11-06 实测）。
        token = f"{os.getpid()}-{os.urandom(8).hex()}"
        candidates = [os.path.join(SCRIPT_DIR, f".toast-{token}.ps1")]
        temp_dir = os.environ.get("TEMP") or os.environ.get("TMP")
        if temp_dir:
            candidates.append(os.path.join(temp_dir, f"lat3ncy-ocr-toast-{token}.ps1"))
        for candidate in candidates:
            try:
                with open(candidate, "w", encoding="ascii", newline="\n") as runner_file:
                    runner_file.write(runner)
                runner_path = candidate
                break
            except OSError:
                continue
        if runner_path is None:
            _debug("notify failed: no writable runner path")
            return
        # wait=False 时绝不能建 PIPE：没人读的管道写满缓冲后会把子进程永久阻塞。
        sink = subprocess.PIPE if wait else subprocess.DEVNULL
        process = subprocess.Popen(
            [
                "powershell.exe",
                "-ExecutionPolicy",
                "Bypass",
                "-NoProfile",
                "-File",
                runner_path,
                "-ToastScript",
                str(toast),
            ],
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0x08000000),
            stdout=sink,
            stderr=sink,
        )
        if not wait:
            # 即时反馈用：不等待。runner 由子进程自己删（见上面的 Remove-Item）。
            _debug(f"notify fired pid={process.pid} (no wait)")
            runner_path = None  # ownership transferred after successful Popen
            return
        try:
            out, err = process.communicate(timeout=10)
        except subprocess.TimeoutExpired:
            process.kill()
            process.communicate()
            _debug(f"notify timeout pid={process.pid} runner={runner_path}")
            return
        _debug(
            f"notify pid={process.pid} rc={process.returncode} "
            f"stderr={err.decode('utf-8', 'replace').strip()[:150]!r}"
        )
    except Exception as error:
        _debug(f"notify threw: {error!r}")
        return
    finally:
        if runner_path:
            try:
                os.remove(runner_path)
            except OSError:
                pass


def _config_mtime() -> float:
    try:
        return os.path.getmtime(os.path.join(SCRIPT_DIR, "config.toml"))
    except OSError:
        return 0.0


def load_model_paths() -> dict[str, str]:
    """从 config.toml 读取模型配置，返回 RapidOCR 可用的模型路径参数。"""
    config_path = os.path.join(SCRIPT_DIR, "config.toml")
    try:
        with open(config_path, "rb") as config_file:
            config = tomllib.load(config_file)
        preset = config.get("models", {}).get(config.get("model", "default"), {})
    except (OSError, ValueError):
        return {}

    paths: dict[str, str] = {}
    root = pathlib.Path(SCRIPT_DIR).resolve()
    for key, param_name in MODEL_PARAM_NAMES.items():
        value = preset.get(key)
        if not isinstance(value, str) or not value:
            continue
        raw_path = pathlib.Path(value)
        if raw_path.is_absolute() or value.startswith(("\\", "/")) or ":" in value or ".." in raw_path.parts:
            continue
        candidate = (root / raw_path).resolve()
        try:
            candidate.relative_to(root)
        except ValueError:
            continue
        if candidate.is_file():
            paths[param_name] = str(candidate)
    return paths


def load_engine() -> Any:
    # 失败时抛 RuntimeError 而不是 notify+None：Raycast 静默模式下 notify 会被吞掉，
    # 错误交给 main() 写进 result 文件，由外层 ps1 透传到 Toast。
    # 显式向 RapidOCR 传入 ONNX 线程数（仅设 ORT_NUM_THREADS 环境变量 ONNX Runtime 不读），
    # 并关闭 180° 方向分类器（屏幕截图基本正向），显著降低 CPU 争抢与推理耗时。
    thread_cap = "4"
    for env_name in ("OMP_NUM_THREADS", "ORT_NUM_THREADS"):
        if not os.environ.get(env_name):
            os.environ[env_name] = thread_cap

    # 优先使用统一新包 `rapidocr` (v2/v3，原生支持 PP-OCRv5)，自动兼容旧包 `rapidocr_onnxruntime`。
    use_v2 = False
    try:
        from rapidocr import RapidOCR  # type: ignore[import-not-found]
        use_v2 = True
    except (ImportError, OSError):
        try:
            from rapidocr_onnxruntime import RapidOCR
        except (ImportError, OSError) as error:
            raise RuntimeError(
                f"RapidOCR 不可用（{error.__class__.__name__}），请先运行 install-deps.py；"
                "若 pip 报 onnxruntime 无匹配版本，说明当前 Python 版本还没有对应 wheel"
            ) from error

    model_kwargs: dict[str, Any] = dict(load_model_paths())
    if use_v2:
        params: dict[str, Any] = {"Global.use_cls": "cls_model_path" in model_kwargs}
        if "det_model_path" in model_kwargs:
            params["Det.model_path"] = model_kwargs["det_model_path"]
        if "cls_model_path" in model_kwargs:
            params["Cls.model_path"] = model_kwargs["cls_model_path"]
        if "rec_model_path" in model_kwargs:
            params["Rec.model_path"] = model_kwargs["rec_model_path"]
        try:
            return RapidOCR(params=params)
        except (OSError, RuntimeError, TypeError) as error:
            raise RuntimeError(f"RapidOCR v2 初始化失败：{str(error)[:120]}") from error

    model_kwargs.setdefault("intra_op_num_threads", 4)
    model_kwargs.setdefault("inter_op_num_threads", 1)
    if "cls_model_path" not in model_kwargs:
        model_kwargs["use_cls"] = False

    try:
        return RapidOCR(**model_kwargs)
    except (OSError, RuntimeError) as error:
        raise RuntimeError(f"RapidOCR 初始化失败：{str(error)[:120]}") from error


def send_win_shift_s() -> None:
    """通过 ctypes 注入 Win+Shift+S 打开系统截图框选（finally 确保抬键防卡死）。"""
    import ctypes

    user32 = ctypes.windll.user32
    vk_lwin = 0x5B
    vk_shift = 0x10
    vk_s = 0x53
    keyeventf_keyup = 0x0002
    try:
        user32.keybd_event(vk_lwin, 0, 0, 0)
        user32.keybd_event(vk_shift, 0, 0, 0)
        user32.keybd_event(vk_s, 0, 0, 0)
        time.sleep(0.06)
    finally:
        user32.keybd_event(vk_s, 0, keyeventf_keyup, 0)
        user32.keybd_event(vk_shift, 0, keyeventf_keyup, 0)
        user32.keybd_event(vk_lwin, 0, keyeventf_keyup, 0)


def write_result(result_file: str, text: str) -> None:
    with open(result_file, "w", encoding="utf-8") as result:
        result.write(text)


def extract_text(engine: Any, image: Image.Image) -> str:
    """Pure recognition boundary: no clipboard writes, notifications or files."""
    import numpy as np

    # 大图先降采样：RapidOCR 的耗时随像素数近似线性增长。
    original_size = image.size
    max_side = 1600
    longest = max(original_size)
    if longest > max_side:
        scale = max_side / longest
        image = image.resize(
            (max(1, int(image.width * scale)), max(1, int(image.height * scale))),
            Image.LANCZOS,
        )
        _debug(f"downscale {original_size} -> {image.size}")
    else:
        _debug(f"no downscale, size={original_size}")

    try:
        raw_out = engine(np.array(image))
    except (RuntimeError, OSError) as error:
        raise RuntimeError(f"识别失败：{str(error)[:120]}") from error

    text = ""
    if hasattr(raw_out, "txts"):
        txts = getattr(raw_out, "txts", None)
        if txts:
            text = "\n".join(str(line) for line in txts).strip()
    elif isinstance(raw_out, tuple) and len(raw_out) >= 1 and raw_out[0]:
        text = "\n".join(line[1] for line in raw_out[0]).strip()

    return text


def recognize(
    engine: Any,
    image: Image.Image,
    result_file: str | None = None,
    notify_on_done: bool = False,
    notify_failure: bool | None = None,
) -> int:
    if notify_failure is None:
        notify_failure = notify_on_done
    text = extract_text(engine, image)

    if result_file is not None:
        # Raycast detached / 守护流程：先交付剪贴板，再异步发完成 Toast（避免阻塞 500–800ms 等 powershell 退出），
        # 最后写诊断 result 文件。
        if text:
            # 必须完成交付后才提示“已复制”；失败交给调用方的错误通知。
            copy_to_clipboard(text)
        if notify_on_done:
            preview = text.replace("\r", " ").replace("\n", " ")
            if len(preview) > 90:
                preview = preview[:90] + "..."
            if preview:
                notify("✓ OCR 文本已复制", preview, wait=False, force=True)
            else:
                notify("! 未识别到文字", "所选区域内未检测到有效字符", wait=False, force=True)
        elif notify_failure and not text:
            notify("! 未识别到文字", "所选区域内未检测到有效字符", wait=False, force=True)
        try:
            write_result(result_file, text)
        except OSError as error:
            _debug(f"write_result failed (ignored): {error}")
        return 0

    if text:
        copy_to_clipboard(text)
        preview = text.replace("\r", " ").replace("\n", " ")
        if len(preview) > 60:
            preview = preview[:60] + "..."
        notify("OCR 已复制", f"{len(text)} 个字符：{preview}")
    else:
        notify("OCR 未识别到文字", "请重新框选更清晰的区域")

    return 0


def _clipboard_sequence() -> int:
    """Windows 剪贴板序列号：内容变化时递增；取不到返回 0（退回旧行为）。"""
    try:
        import ctypes

        return int(ctypes.windll.user32.GetClipboardSequenceNumber())
    except Exception:
        return 0


def wait_for_clipboard_image(
    baseline_sequence: int,
    timeout_seconds: float = CLIPBOARD_TIMEOUT_SECONDS,
    is_cancelled=None,
) -> Image.Image | None:
    """等待剪贴板出现新图片。先比对序列号再抓图，避免每轮白白解码旧图。"""
    deadline = time.monotonic() + timeout_seconds
    while time.monotonic() < deadline:
        if is_cancelled and is_cancelled():
            return None
        current_sequence = _clipboard_sequence()
        if baseline_sequence == 0 or current_sequence != baseline_sequence:
            clipboard = ImageGrab.grabclipboard()
            if isinstance(clipboard, Image.Image):
                _debug(f"clipboard image {clipboard.size} seq={baseline_sequence}->{current_sequence}")
                return clipboard
            # 剪贴板更新成了非图片（例如用户复制了文本），更新基线继续等截图。
            if baseline_sequence != 0:
                baseline_sequence = current_sequence
        time.sleep(CLIPBOARD_POLL_SECONDS)
    return None


def _deliver_error(
    error: Exception,
    result_file: str | None,
    notify_failure: bool,
) -> None:
    error_message = str(error).strip() or error.__class__.__name__
    error_message = " ".join(error_message.split())
    if len(error_message) > 200:
        error_message = error_message[:200] + "..."
    _debug(f"error exit=1 {error_message}")
    if result_file is not None:
        try:
            write_result(result_file, f"ERROR: {error_message}")
        except OSError as write_error:
            _debug(f"error result write failed (ignored): {write_error}")
    if notify_failure:
        notify("× OCR 失败", error_message[:160], wait=False, force=True)
    elif result_file is None:
        notify("OCR 失败", error_message)


def run_ocr_from_clipboard(
    timeout_seconds: int = CLIPBOARD_TIMEOUT_SECONDS,
    inject_screenshot: bool = True,
    result_file: str | None = None,
    notify_on_done: bool = False,
    notify_failure: bool | None = None,
    engine: Any = None,
    baseline_sequence: int | None = None,
    is_cancelled=None,
) -> int:
    _debug(f"start session={_session_id()} inject={inject_screenshot} notify={notify_on_done} result={result_file}")

    # 必须在出框/加载引擎之前读基线：剪贴板里可能还留着上一张截图，
    # 不比较序列号会立刻把旧图当成刚框选的内容识别（错误但看起来像成功）。
    if baseline_sequence is None:
        baseline_sequence = _clipboard_sequence()
    _debug(f"baseline_seq={baseline_sequence}")

    # 先出截图框，再加载 RapidOCR。模型冷启动通常 1～5 秒，不能挡在框选前面。
    if inject_screenshot:
        send_win_shift_s()

    if engine is None:
        engine = load_engine()
        _debug("engine ready")

    image = wait_for_clipboard_image(
        baseline_sequence,
        timeout_seconds=timeout_seconds,
        is_cancelled=is_cancelled,
    )

    if image is None:
        if is_cancelled and is_cancelled():
            _debug("clipboard cancelled by newer request")
            return 0
        _debug("clipboard timeout")
        if notify_on_done:
            notify("OCR 已取消", "未检测到截图，请在截屏工具中框选区域后重试", wait=False)
        return 0

    try:
        return recognize(
            engine,
            image,
            result_file,
            notify_on_done=notify_on_done,
            notify_failure=notify_failure,
        )
    finally:
        close = getattr(image, "close", None)
        if callable(close):
            try:
                close()
            except Exception:
                pass


def request_daemon_extract(image_path: str, timeout: float = 20.0) -> str | None:
    """供 ocr_workflow 等本机调用方复用已预热的 OCR 守护进程；不可用时返回 None。"""
    state_path = _daemon_state_path()
    try:
        info = json.loads(state_path.read_text("utf-8"))
        port = int(info["port"])
        token = str(info["token"])
    except Exception:
        return None
    payload = json.dumps({"token": token, "action": "ocr_image", "image_path": image_path}) + "\n"
    try:
        with socket.create_connection(("127.0.0.1", port), timeout=0.12) as conn:
            conn.settimeout(timeout)
            conn.sendall(payload.encode("utf-8"))
            chunks: list[bytes] = []
            while True:
                data = conn.recv(65536)
                if not data:
                    break
                chunks.append(data)
                if b"\n" in data:
                    break
        reply = json.loads(b"".join(chunks).decode("utf-8").splitlines()[0])
        if reply.get("ok"):
            return str(reply.get("text", ""))
    except Exception:
        return None
    return None


def _write_daemon_state(port: int, token: str) -> None:
    path = _daemon_state_path()
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_name(f"{path.name}.{os.getpid()}.tmp")
    doc = {"port": port, "token": token, "pid": os.getpid(), "updated": time.time()}
    tmp.write_text(json.dumps(doc), encoding="utf-8")
    os.replace(tmp, path)


def _clear_daemon_state(port: int) -> None:
    path = _daemon_state_path()
    try:
        info = json.loads(path.read_text("utf-8"))
        if int(info.get("pid", -1)) == os.getpid() and int(info.get("port", -1)) == port:
            path.unlink(missing_ok=True)
    except Exception:
        pass


def serve_daemon(engine: Any, idle_seconds: float = DAEMON_IDLE_SECONDS) -> int:
    """按需常驻守护：保持 RapidOCR 驻留内存，空闲超限自动退出释放内存。"""
    token = secrets.token_hex(16)
    engine_lock = threading.Lock()
    state = {
        "engine": engine,
        "config_mtime": _config_mtime(),
        "last_activity": time.monotonic(),
        "generation": 0,
    }

    def get_engine() -> Any:
        mtime = _config_mtime()
        if mtime != state["config_mtime"] or state["engine"] is None:
            _debug("daemon reloading engine after config change")
            state["engine"] = load_engine()
            state["config_mtime"] = mtime
        return state["engine"]

    def run_clipboard_job(
        gen: int,
        baseline: int,
        result_file: str | None,
        notify_mode: str,
        timeout: int,
    ) -> None:
        notify_on_done = notify_mode == "success"
        notify_failure = notify_mode in ("success", "failure")
        try:
            image = wait_for_clipboard_image(
                baseline,
                timeout_seconds=timeout,
                is_cancelled=lambda: state["generation"] != gen,
            )
            state["last_activity"] = time.monotonic()
            if image is None:
                if state["generation"] == gen and notify_on_done:
                    notify("OCR 已取消", "未检测到截图，请在截屏工具中框选区域后重试", wait=False, force=True)
                return
            try:
                with engine_lock:
                    active_engine = get_engine()
                    recognize(
                        active_engine,
                        image,
                        result_file=result_file,
                        notify_on_done=notify_on_done,
                        notify_failure=notify_failure,
                    )
            finally:
                close = getattr(image, "close", None)
                if callable(close):
                    try:
                        close()
                    except Exception:
                        pass
            state["last_activity"] = time.monotonic()
        except Exception as error:
            _deliver_error(error, result_file, notify_failure)

    server = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    exclusive = getattr(socket, "SO_EXCLUSIVEADDRUSE", None)
    if sys.platform == "win32" and exclusive is not None:
        server.setsockopt(socket.SOL_SOCKET, exclusive, 1)
    server.bind(("127.0.0.1", 0))
    port = server.getsockname()[1]
    server.listen(8)
    server.settimeout(1.0)
    _write_daemon_state(port, token)
    _debug(f"daemon listening port={port} pid={os.getpid()}")

    try:
        while True:
            if time.monotonic() - state["last_activity"] >= idle_seconds:
                _debug("daemon idle exit")
                break
            try:
                conn, _ = server.accept()
            except socket.timeout:
                continue
            except OSError:
                break
            with conn:
                conn.settimeout(2.0)
                try:
                    raw = b""
                    while b"\n" not in raw and len(raw) < 65536:
                        chunk = conn.recv(4096)
                        if not chunk:
                            break
                        raw += chunk
                    req = json.loads(raw.decode("utf-8").splitlines()[0])
                    if not isinstance(req, dict):
                        conn.sendall(b'{"ok":false,"error":"invalid_request"}\n')
                        continue
                except Exception:
                    continue
                req_token = req.get("token")
                if not isinstance(req_token, str) or not secrets.compare_digest(req_token, token):
                    conn.sendall(b'{"ok":false,"error":"unauthorized"}\n')
                    continue
                state["last_activity"] = time.monotonic()
                action = req.get("action")
                if action == "ping":
                    conn.sendall(b'{"ok":true}\n')
                elif action == "stop":
                    conn.sendall(b'{"ok":true}\n')
                    break
                elif action == "ocr_clipboard":
                    state["generation"] += 1
                    gen = state["generation"]
                    baseline = req.get("baseline")
                    if not isinstance(baseline, int) or isinstance(baseline, bool) or baseline < 0:
                        baseline = _clipboard_sequence()
                    result_file = req.get("result_file")
                    if result_file is not None and not isinstance(result_file, str):
                        result_file = None
                    notify_mode = str(req.get("notify_mode") or "success")
                    if notify_mode not in ("success", "failure", "silent"):
                        notify_mode = "success"
                    try:
                        timeout = max(1, min(120, int(req.get("timeout") or CLIPBOARD_TIMEOUT_SECONDS)))
                    except (TypeError, ValueError):
                        timeout = CLIPBOARD_TIMEOUT_SECONDS
                    worker = threading.Thread(
                        target=run_clipboard_job,
                        args=(gen, baseline, result_file, notify_mode, timeout),
                        daemon=True,
                    )
                    worker.start()
                    conn.sendall(b'{"ok":true,"accepted":true}\n')
                elif action == "ocr_image":
                    image_path = str(req.get("image_path") or "")
                    try:
                        with Image.open(image_path) as opened:
                            rgb = opened.convert("RGB")
                        with engine_lock:
                            active_engine = get_engine()
                            text = extract_text(active_engine, rgb)
                        state["last_activity"] = time.monotonic()
                        resp = json.dumps({"ok": True, "text": text}) + "\n"
                        conn.sendall(resp.encode("utf-8"))
                    except Exception as exc:
                        resp = json.dumps({"ok": False, "error": type(exc).__name__}) + "\n"
                        conn.sendall(resp.encode("utf-8"))
                else:
                    conn.sendall(b'{"ok":false,"error":"unknown_action"}\n')
    finally:
        server.close()
        _clear_daemon_state(port)
    return 0


def _parse_notify_flags(args: list[str], result_file: str | None) -> tuple[bool, bool]:
    notify_mode = None
    if '--notify-mode' in args:
        position = args.index('--notify-mode')
        if position + 1 < len(args) and args[position + 1] in ('success', 'failure', 'silent'):
            notify_mode = args[position + 1]
    if notify_mode is None:
        legacy = "--notify-on-done" in args
        notify_on_done = legacy
        notify_failure = True if result_file is None else legacy
    else:
        notify_on_done = notify_mode == "success"
        notify_failure = notify_mode in ("success", "failure")
    return notify_on_done, notify_failure


def main() -> int:
    global _SILENT_MODE
    args = sys.argv[1:]
    inject_screenshot = "--no-screenshot" not in args
    daemon_run = "--daemon-run" in args
    serve_only = "--serve" in args
    stdout_mode = "--stdout" in args
    image_path = None
    if "--image" in args:
        position = args.index("--image")
        if position + 1 < len(args):
            image_path = args[position + 1]
    result_file = None
    if "--result-file" in args:
        position = args.index("--result-file")
        if position + 1 < len(args):
            result_file = args[position + 1]
    notify_on_done, notify_failure = _parse_notify_flags(args, result_file)

    # Raycast detached 流程：仅当完全静默（不弹成功也不弹失败）时关闭默认 notify。
    _SILENT_MODE = stdout_mode or (result_file is not None and not notify_on_done and not notify_failure)

    sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[2]))
    from toolbox_controls import module_enabled
    if not module_enabled("ocr"):
        if result_file is not None:
            try:
                write_result(result_file, "ERROR: OCR 已在工具箱设置中关闭")
            except OSError as write_error:
                _debug(f"disabled result write failed (ignored): {write_error}")
        return 0

    try:
        if image_path is not None:
            if not os.path.isfile(image_path):
                raise FileNotFoundError(f"图片不存在：{image_path}")
            engine = load_engine()
            with Image.open(image_path) as img:
                text = extract_text(engine, img.convert("RGB"))
            if stdout_mode:
                if hasattr(sys.stdout, "reconfigure"):
                    sys.stdout.reconfigure(encoding="utf-8")
                sys.stdout.write(text)
                sys.stdout.flush()
                return 0
            if result_file is not None:
                if text:
                    copy_to_clipboard(text)
                write_result(result_file, text)
                return 0
            if text:
                copy_to_clipboard(text)
            return 0

        if serve_only:
            return serve_daemon(load_engine())

        if daemon_run:
            baseline = _clipboard_sequence()
            if inject_screenshot:
                send_win_shift_s()
            engine = load_engine()
            _debug("engine ready (daemon-run)")
            exit_code = run_ocr_from_clipboard(
                inject_screenshot=False,
                result_file=result_file,
                notify_on_done=notify_on_done,
                notify_failure=notify_failure,
                engine=engine,
                baseline_sequence=baseline,
            )
            _debug(f"first job done exit={exit_code}, entering warm daemon")
            serve_daemon(engine)
            return exit_code

        exit_code = run_ocr_from_clipboard(
            inject_screenshot=inject_screenshot,
            result_file=result_file,
            notify_on_done=notify_on_done,
            notify_failure=notify_failure,
        )
        _debug(f"done exit={exit_code}")
        return exit_code
    except Exception as error:
        error_message = str(error).strip() or error.__class__.__name__
        # 压成单行：result 文件与 Toast 都是单行协议
        error_message = " ".join(error_message.split())
        if len(error_message) > 200:
            error_message = error_message[:200] + "..."
        _debug(f"error exit=1 {error_message}")
        if result_file is not None:
            try:
                write_result(result_file, f"ERROR: {error_message}")
            except OSError as write_error:
                _debug(f"error result write failed (ignored): {write_error}")
        if notify_failure:
            notify("× OCR 失败", error_message[:160])
        elif result_file is None:
            notify("OCR 失败", error_message)
        return 1


if __name__ == "__main__":
    sys.exit(main())
