#!/usr/bin/env python3
"""Manage optional offline sherpa-onnx (Kokoro-82M) TTS model files safely.

Stdlib only. Never downloads models automatically during --check.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import shutil
import sys
import tarfile
import urllib.request

ROOT = Path(__file__).resolve().parent
DEFAULT_MODEL_DIR = ROOT / 'models' / 'sherpa'
DEFAULT_URL = 'https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/kokoro-multi-lang-v1_0.tar.bz2'


def check_models(model_dir: Path = DEFAULT_MODEL_DIR) -> dict:
    int8_path = model_dir / 'model.int8.onnx'
    full_path = model_dir / 'model.onnx'
    model_file = ''
    if int8_path.is_file() and int8_path.stat().st_size > 0:
        model_file = str(int8_path)
    elif full_path.is_file() and full_path.stat().st_size > 0:
        model_file = str(full_path)

    missing: list[str] = []
    if not model_file:
        missing.append('model.int8.onnx')
    for name in ('voices.bin', 'tokens.txt'):
        p = model_dir / name
        if not (p.is_file() and p.stat().st_size > 0):
            missing.append(name)

    ready = len(missing) == 0
    return {
        'status': 'ready' if ready else 'missing',
        'ready': ready,
        'model_dir': str(model_dir),
        'model_file': model_file,
        'missing': missing,
    }


def verify_sha256(path: Path, expected_hex: str) -> None:
    expected = expected_hex.strip().lower()
    if not expected:
        return
    digest = hashlib.sha256()
    with path.open('rb') as stream:
        for chunk in iter(lambda: stream.read(65536), b''):
            digest.update(chunk)
    actual = digest.hexdigest().lower()
    if actual != expected:
        raise ValueError('sha256_mismatch')


def _safe_rel_parts(raw_name: str) -> tuple[str, ...]:
    normalized = raw_name.replace('\\', '/')
    if normalized.startswith('/') or ':' in normalized.split('/')[0]:
        raise ValueError('unsafe_archive_path')
    posix = PurePosixPath(normalized)
    if posix.is_absolute():
        raise ValueError('unsafe_archive_path')
    parts = tuple(p for p in posix.parts if p not in ('', '.'))
    if any(p == '..' for p in parts):
        raise ValueError('unsafe_archive_path')
    return parts


def safe_extract_tar(archive: Path, dest: Path) -> None:
    dest.mkdir(parents=True, exist_ok=True)
    dest_resolved = dest.resolve()
    with tarfile.open(archive, 'r:*') as tf:
        members = tf.getmembers()
        validated: list[tuple[tarfile.TarInfo, tuple[str, ...]]] = []
        top_dirs: set[str] = set()
        for member in members:
            if member.issym() or member.islnk() or member.isdev():
                raise ValueError('unsafe_archive_member')
            parts = _safe_rel_parts(member.name)
            if not parts:
                continue
            validated.append((member, parts))
            top_dirs.add(parts[0])

        strip_top = (
            len(top_dirs) == 1
            and any(len(parts) > 1 for _, parts in validated)
        )

        for member, parts in validated:
            rel_parts = parts[1:] if strip_top else parts
            if not rel_parts:
                continue
            target = (dest_resolved / Path(*rel_parts)).resolve()
            if not target.is_relative_to(dest_resolved):
                raise ValueError('unsafe_archive_path')
            if member.isdir():
                target.mkdir(parents=True, exist_ok=True)
            elif member.isfile():
                target.parent.mkdir(parents=True, exist_ok=True)
                extracted = tf.extractfile(member)
                if extracted is None:
                    raise ValueError('unreadable_archive_member')
                with extracted, target.open('wb') as out:
                    shutil.copyfileobj(extracted, out)


def install_from_archive(archive: Path, target_dir: Path = DEFAULT_MODEL_DIR, sha256: str = '') -> dict:
    if not archive.is_file():
        raise FileNotFoundError(str(archive))
    verify_sha256(archive, sha256)

    target_dir = target_dir.resolve()
    target_dir.parent.mkdir(parents=True, exist_ok=True)
    staging = target_dir.parent / f'.sherpa-staging-{os.getpid()}'
    backup = target_dir.parent / f'.sherpa-old-{os.getpid()}'

    for temp in (staging, backup):
        if temp.exists():
            shutil.rmtree(temp)

    try:
        safe_extract_tar(archive, staging)
        status = check_models(staging)
        if not status['ready']:
            raise ValueError('incomplete_model_archive')

        moved_old = False
        if target_dir.exists():
            os.replace(target_dir, backup)
            moved_old = True
        try:
            os.replace(staging, target_dir)
        except Exception:
            if moved_old and backup.exists() and not target_dir.exists():
                os.replace(backup, target_dir)
            raise
        if moved_old and backup.exists():
            shutil.rmtree(backup, ignore_errors=True)
        return check_models(target_dir)
    finally:
        if staging.exists():
            shutil.rmtree(staging, ignore_errors=True)


def download_archive(url: str, dest: Path) -> None:
    tmp = dest.with_suffix(dest.suffix + f'.{os.getpid()}.part')
    try:
        with urllib.request.urlopen(url, timeout=60) as resp, tmp.open('wb') as out:
            shutil.copyfileobj(resp, out)
        os.replace(tmp, dest)
    finally:
        tmp.unlink(missing_ok=True)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--check', action='store_true')
    parser.add_argument('--model-dir', type=Path, default=DEFAULT_MODEL_DIR)
    parser.add_argument('--install-archive', type=Path, default=None)
    parser.add_argument('--sha256', default='')
    parser.add_argument('--download', action='store_true')
    parser.add_argument('--url', default=DEFAULT_URL)
    args = parser.parse_args()

    try:
        if args.check:
            status = check_models(args.model_dir)
            print(json.dumps(status, ensure_ascii=False))
            return 0 if status['ready'] else 1

        if args.install_archive is not None:
            status = install_from_archive(args.install_archive, args.model_dir, sha256=args.sha256)
            print(json.dumps(status, ensure_ascii=False))
            return 0 if status['ready'] else 1

        if args.download:
            archive = args.model_dir.parent / 'kokoro-download.tar.bz2'
            archive.parent.mkdir(parents=True, exist_ok=True)
            try:
                download_archive(args.url, archive)
                status = install_from_archive(archive, args.model_dir, sha256=args.sha256)
                print(json.dumps(status, ensure_ascii=False))
                return 0 if status['ready'] else 1
            finally:
                archive.unlink(missing_ok=True)

        status = check_models(args.model_dir)
        print(json.dumps(status, ensure_ascii=False))
        return 0 if status['ready'] else 1
    except (OSError, ValueError, EOFError, tarfile.TarError) as error:
        print(json.dumps({'status': 'error', 'ready': False, 'error': str(error) or type(error).__name__}, ensure_ascii=False))
        return 1


if __name__ == '__main__':
    raise SystemExit(main())
