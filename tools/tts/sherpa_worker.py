#!/usr/bin/env python3
"""Idle-exiting localhost warm worker for sherpa-onnx (Kokoro-82M) offline TTS.

Listens only on 127.0.0.1 ephemeral port, authenticates requests with a per-instance
random token stored in --state-file, validates output paths stay inside --cache-dir,
never logs spoken text, and exits automatically after --idle-seconds of inactivity.
"""
from __future__ import annotations

import argparse
import hmac
import json
import os
from pathlib import Path
import secrets
import socket
import sys
import threading
import time
import uuid
import wave


def build_kokoro_tts(model_dir: str, num_threads: int = 2):
    import sherpa_onnx  # type: ignore[import-not-found]

    int8_path = os.path.join(model_dir, 'model.int8.onnx')
    full_path = os.path.join(model_dir, 'model.onnx')
    model_file = int8_path if (os.path.isfile(int8_path) and os.path.getsize(int8_path) > 0) else full_path
    voices_bin = os.path.join(model_dir, 'voices.bin')
    tokens_txt = os.path.join(model_dir, 'tokens.txt')
    data_dir = os.path.join(model_dir, 'espeak-ng-data')
    dict_dir = os.path.join(model_dir, 'dict')
    lexicon_parts = [
        p for p in (
            os.path.join(model_dir, 'lexicon-zh.txt'),
            os.path.join(model_dir, 'lexicon-us-en.txt'),
        ) if os.path.isfile(p)
    ]
    tts_cfg = sherpa_onnx.OfflineTtsConfig(
        model=sherpa_onnx.OfflineTtsModelConfig(
            kokoro=sherpa_onnx.OfflineTtsKokoroModelConfig(
                model=model_file,
                voices=voices_bin,
                tokens=tokens_txt,
                data_dir=data_dir if os.path.isdir(data_dir) else '',
                dict_dir=dict_dir if os.path.isdir(dict_dir) else '',
                lexicon=','.join(lexicon_parts),
            ),
            num_threads=num_threads,
        )
    )
    return sherpa_onnx.OfflineTts(tts_cfg)


def write_wav_atomic(audio, cache_path: Path) -> int:
    if not audio.samples:
        return 0
    cache_path.parent.mkdir(parents=True, exist_ok=True)
    tmp = cache_path.with_name(f'.sherpa-worker-{os.getpid()}-{uuid.uuid4().hex}.wav')
    try:
        pcm = bytearray()
        for sample in audio.samples:
            clamped = max(-1.0, min(1.0, float(sample)))
            val = int(clamped * 32767.0)
            pcm.extend(val.to_bytes(2, byteorder='little', signed=True))
        with wave.open(str(tmp), 'wb') as wf:
            wf.setnchannels(1)
            wf.setsampwidth(2)
            wf.setframerate(int(audio.sample_rate))
            wf.writeframes(pcm)
        size = tmp.stat().st_size
        try:
            os.replace(tmp, cache_path)
        except PermissionError:
            if not (cache_path.is_file() and cache_path.stat().st_size > 44):
                raise
        return size
    finally:
        tmp.unlink(missing_ok=True)


def write_state_atomic(state_file: Path, payload: dict) -> None:
    state_file.parent.mkdir(parents=True, exist_ok=True)
    tmp = state_file.with_name(f'{state_file.name}.{os.getpid()}.{uuid.uuid4().hex}.tmp')
    try:
        tmp.write_text(json.dumps(payload, ensure_ascii=False), encoding='utf-8')
        os.replace(tmp, state_file)
    finally:
        tmp.unlink(missing_ok=True)


def remove_own_state(state_file: Path, token: str) -> None:
    try:
        if not state_file.is_file():
            return
        data = json.loads(state_file.read_text(encoding='utf-8'))
        if isinstance(data, dict) and data.get('token') == token:
            state_file.unlink(missing_ok=True)
    except (OSError, ValueError):
        pass


def handle_request(
    raw: dict,
    *,
    expected_token: str,
    cache_dir: Path,
    tts_loader,
    synth_lock: threading.Lock,
) -> tuple[dict, bool]:
    if not isinstance(raw, dict):
        return {'ok': False, 'error': 'invalid_request'}, False
    token = raw.get('token')
    if not isinstance(token, str) or not hmac.compare_digest(token, expected_token):
        return {'ok': False, 'error': 'unauthorized'}, False

    op = raw.get('op')
    if op == 'ping':
        return {'ok': True}, False
    if op == 'shutdown':
        return {'ok': True}, True
    if op == 'synth':
        text = raw.get('text')
        output = raw.get('output')
        sid = raw.get('sid', 0)
        speed = raw.get('speed', 1.0)
        if not isinstance(text, str) or not text:
            return {'ok': False, 'error': 'empty_text'}, False
        if not isinstance(output, str) or not output:
            return {'ok': False, 'error': 'invalid_output'}, False
        if type(sid) is not int or not (0 <= sid <= 200):
            return {'ok': False, 'error': 'invalid_sid'}, False
        if not isinstance(speed, (int, float)) or isinstance(speed, bool):
            return {'ok': False, 'error': 'invalid_speed'}, False
        speed_f = max(0.5, min(2.0, float(speed)))

        out_path = Path(output).resolve()
        cache_root = cache_dir.resolve()
        if out_path.suffix.lower() != '.wav' or not out_path.is_relative_to(cache_root):
            return {'ok': False, 'error': 'output_out_of_scope'}, False

        try:
            with synth_lock:
                tts = tts_loader()
                audio = tts.generate(text, sid=sid, speed=speed_f)
            size = write_wav_atomic(audio, out_path)
            if size <= 44:
                return {'ok': False, 'error': 'empty_audio'}, False
            return {'ok': True, 'bytes': size}, False
        except Exception as err:
            return {'ok': False, 'error': type(err).__name__}, False

    return {'ok': False, 'error': 'unknown_op'}, False


def serve(
    *,
    model_dir: Path,
    cache_dir: Path,
    state_file: Path,
    idle_seconds: float,
    tts_loader=None,
    token: str | None = None,
) -> int:
    expected_token = token or secrets.token_hex(16)
    synth_lock = threading.Lock()
    cached_tts: list = [None]

    def _get_tts():
        if cached_tts[0] is None:
            cached_tts[0] = (tts_loader or (lambda: build_kokoro_tts(str(model_dir))))()
        return cached_tts[0]

    # Eagerly load model unless a custom test loader is injected.
    if tts_loader is None:
        _get_tts()

    sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    sock.bind(('127.0.0.1', 0))
    sock.listen(8)
    sock.settimeout(0.5)
    port = sock.getsockname()[1]

    state_payload = {
        'version': 1,
        'pid': os.getpid(),
        'port': port,
        'token': expected_token,
        'model_dir': str(model_dir.resolve()),
        'cache_dir': str(cache_dir.resolve()),
    }
    write_state_atomic(state_file, state_payload)

    last_active = time.monotonic()
    stop_flag = False
    try:
        while not stop_flag:
            if not model_dir.is_dir():
                break
            if time.monotonic() - last_active >= idle_seconds:
                break
            try:
                conn, _ = sock.accept()
            except socket.timeout:
                continue
            with conn:
                conn.settimeout(30.0)
                try:
                    data = bytearray()
                    while len(data) < 262144:
                        chunk = conn.recv(4096)
                        if not chunk:
                            break
                        nl = chunk.find(b'\n')
                        if nl >= 0:
                            data.extend(chunk[:nl])
                            break
                        data.extend(chunk)
                    if not data:
                        continue
                    req = json.loads(data.decode('utf-8'))
                except (OSError, ValueError):
                    resp = {'ok': False, 'error': 'malformed_request'}
                    should_stop = False
                else:
                    last_active = time.monotonic()
                    resp, should_stop = handle_request(
                        req,
                        expected_token=expected_token,
                        cache_dir=cache_dir,
                        tts_loader=_get_tts,
                        synth_lock=synth_lock,
                    )
                    last_active = time.monotonic()
                try:
                    conn.sendall((json.dumps(resp, ensure_ascii=False) + '\n').encode('utf-8'))
                except OSError:
                    pass
                if should_stop:
                    stop_flag = True
    finally:
        sock.close()
        remove_own_state(state_file, expected_token)
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--model-dir', type=Path, required=True)
    parser.add_argument('--cache-dir', type=Path, required=True)
    parser.add_argument('--state-file', type=Path, required=True)
    parser.add_argument('--idle-seconds', type=float, default=180.0)
    args = parser.parse_args()
    idle = max(0.5, min(1800.0, args.idle_seconds))
    return serve(
        model_dir=args.model_dir,
        cache_dir=args.cache_dir,
        state_file=args.state_file,
        idle_seconds=idle,
    )


if __name__ == '__main__':
    raise SystemExit(main())
