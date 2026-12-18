"""Windows DPAPI CurrentUser credential vault compatible with Toolbox.Core CredentialStore.

Uses crypt32.dll CryptProtectData/CryptUnprotectData with the exact entropy
b"Lat3ncyToolbox.CredentialStore.v1" and stores an encrypted UTF-8 JSON object
at %LOCALAPPDATA%\\lat3ncy-toolbox\\credentials.dpapi. Pure stdlib; never logs secrets.
"""
from __future__ import annotations

import ctypes
from ctypes import wintypes
import json
import os
from pathlib import Path
import sys
import uuid

_ENTROPY = b"Lat3ncyToolbox.CredentialStore.v1"
_CRYPTPROTECT_UI_FORBIDDEN = 0x1
_MAX_VAULT_BYTES = 256 * 1024


class _DataBlob(ctypes.Structure):
    _fields_ = [("cbData", wintypes.DWORD), ("pbData", ctypes.POINTER(ctypes.c_char))]


def _make_blob(data: bytes) -> tuple[_DataBlob, ctypes.Array[ctypes.c_char]]:
    buf = ctypes.create_string_buffer(data, len(data))
    return _DataBlob(len(data), buf), buf


def vault_path(override: str | Path | None = None) -> Path:
    if override is not None:
        return Path(override)
    env_override = os.environ.get("LAT3NCY_CREDENTIAL_VAULT", "").strip()
    if env_override:
        return Path(env_override)
    local = os.environ.get("LOCALAPPDATA") or str(
        Path(os.environ.get("USERPROFILE", str(Path.home()))) / "AppData" / "Local"
    )
    return Path(local) / "lat3ncy-toolbox" / "credentials.dpapi"


def _setup_win32():
    crypt32 = ctypes.windll.crypt32
    kernel32 = ctypes.windll.kernel32
    crypt32.CryptProtectData.argtypes = [
        ctypes.POINTER(_DataBlob),
        wintypes.LPCWSTR,
        ctypes.POINTER(_DataBlob),
        ctypes.c_void_p,
        ctypes.c_void_p,
        wintypes.DWORD,
        ctypes.POINTER(_DataBlob),
    ]
    crypt32.CryptProtectData.restype = wintypes.BOOL
    crypt32.CryptUnprotectData.argtypes = [
        ctypes.POINTER(_DataBlob),
        ctypes.c_void_p,
        ctypes.POINTER(_DataBlob),
        ctypes.c_void_p,
        ctypes.c_void_p,
        wintypes.DWORD,
        ctypes.POINTER(_DataBlob),
    ]
    crypt32.CryptUnprotectData.restype = wintypes.BOOL
    kernel32.LocalFree.argtypes = [ctypes.c_void_p]
    kernel32.LocalFree.restype = ctypes.c_void_p
    return crypt32, kernel32


def unprotect(encrypted: bytes) -> bytes:
    if sys.platform != "win32" or not encrypted:
        return b""
    crypt32, kernel32 = _setup_win32()
    in_blob, _in_buf = _make_blob(encrypted)
    ent_blob, _ent_buf = _make_blob(_ENTROPY)
    out_blob = _DataBlob()
    if not crypt32.CryptUnprotectData(
        ctypes.byref(in_blob),
        None,
        ctypes.byref(ent_blob),
        None,
        None,
        _CRYPTPROTECT_UI_FORBIDDEN,
        ctypes.byref(out_blob),
    ):
        raise OSError(ctypes.get_last_error() or "CryptUnprotectData failed")
    try:
        return ctypes.string_at(out_blob.pbData, out_blob.cbData)
    finally:
        if out_blob.pbData:
            kernel32.LocalFree(out_blob.pbData)


def protect(plain: bytes) -> bytes:
    if sys.platform != "win32":
        raise OSError("DPAPI is only available on Windows")
    crypt32, kernel32 = _setup_win32()
    in_blob, _in_buf = _make_blob(plain)
    ent_blob, _ent_buf = _make_blob(_ENTROPY)
    out_blob = _DataBlob()
    if not crypt32.CryptProtectData(
        ctypes.byref(in_blob),
        "Lat3ncyToolbox",
        ctypes.byref(ent_blob),
        None,
        None,
        _CRYPTPROTECT_UI_FORBIDDEN,
        ctypes.byref(out_blob),
    ):
        raise OSError(ctypes.get_last_error() or "CryptProtectData failed")
    try:
        return ctypes.string_at(out_blob.pbData, out_blob.cbData)
    finally:
        if out_blob.pbData:
            kernel32.LocalFree(out_blob.pbData)


def load_all(path: str | Path | None = None) -> dict[str, str]:
    if sys.platform != "win32" or os.environ.get("LAT3NCY_DISABLE_DPAPI_VAULT") == "1":
        return {}
    target = vault_path(path)
    try:
        with target.open("rb") as stream:
            raw = stream.read(_MAX_VAULT_BYTES + 1)
        if not raw or len(raw) > _MAX_VAULT_BYTES:
            return {}
        plain = unprotect(raw)
        data = json.loads(plain.decode("utf-8"))
        if not isinstance(data, dict):
            return {}
        return {
            k.strip(): v.strip()
            for k, v in data.items()
            if isinstance(k, str) and isinstance(v, str) and k.strip() and v.strip()
        }
    except (OSError, ValueError, UnicodeDecodeError):
        return {}


def save_all(secrets: dict[str, str], path: str | Path | None = None) -> None:
    target = vault_path(path)
    cleaned = {
        k.strip(): v.strip()
        for k, v in secrets.items()
        if isinstance(k, str) and isinstance(v, str) and k.strip() and v.strip()
    }
    encrypted = protect(json.dumps(cleaned, ensure_ascii=False, separators=(",", ":")).encode("utf-8"))
    target.parent.mkdir(parents=True, exist_ok=True)
    tmp = target.with_name(f".{target.name}.{uuid.uuid4().hex}.tmp")
    try:
        with tmp.open("wb") as stream:
            stream.write(encrypted)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(tmp, target)
    finally:
        tmp.unlink(missing_ok=True)


def list_keys(path: str | Path | None = None) -> frozenset[str]:
    return frozenset(load_all(path).keys())


def get_secret(key: str, path: str | Path | None = None) -> str:
    if not key:
        return ""
    return load_all(path).get(key, "")


def remove_keys(keys: set[str] | frozenset[str], path: str | Path | None = None) -> bool:
    if sys.platform != "win32" or os.environ.get("LAT3NCY_DISABLE_DPAPI_VAULT") == "1":
        return False
    target = vault_path(path)
    if not target.is_file():
        return False
    current = load_all(target)
    updated = {k: v for k, v in current.items() if k not in keys}
    if len(updated) == len(current):
        return False
    save_all(updated, target)
    return True
