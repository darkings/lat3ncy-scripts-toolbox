#!/usr/bin/env python3
# @raycast.schemaVersion 1
# @raycast.title Install TTS Dependencies
# @raycast.mode compact
# @raycast.platform windows
# @raycast.packageName Lat3ncy Toolbox
# @raycast.description Install the locked TTS environment; --check only validates
"""Create/check the module-owned environment. Never installs into global Python."""
from __future__ import annotations

import argparse
import json
from pathlib import Path
import re
import shutil
import subprocess
import sys
import venv
from tts_runtime import claim_profile, owner_name, owns_profile, profile_directory, publish_ready

ROOT = Path(__file__).resolve().parent
LOCK = ROOT / 'requirements.lock'
TARGET_PYTHON = '3.14'
DEFAULT_LOCATION = 'profile' if sys.platform == 'win32' else 'repo'


def environment_directory(location: str = DEFAULT_LOCATION) -> Path:
    return profile_directory(ROOT) if location == 'profile' else ROOT/'.venv'


RUNTIME = environment_directory() / ('Scripts/python.exe' if sys.platform == 'win32' else 'bin/python')


def expected_versions(lock: Path = LOCK) -> dict[str, str]:
    versions = dict(re.findall(r'^([\w.-]+)==([^\s\\]+)', lock.read_text('utf-8'), re.MULTILINE))
    if not versions or 'edge-tts' not in versions:
        raise ValueError('TTS dependency lock is missing/invalid')
    return versions


def check_environment(python: Path = RUNTIME, lock: Path = LOCK) -> dict:
    expected = expected_versions(lock)
    if not python.is_file():
        return {'status': 'missing', 'python': str(python), 'mismatches': expected}
    query = '''import importlib.metadata as m,json,sys
result={}
for name in json.loads(sys.argv[1]):
 try: result[name]=m.version(name)
 except m.PackageNotFoundError: result[name]=None
print(json.dumps({'version': f'{sys.version_info.major}.{sys.version_info.minor}.{sys.version_info.micro}', 'packages': result}))
'''
    run = subprocess.run([str(python), '-c', query, json.dumps(list(expected))], capture_output=True, text=True, timeout=20)
    if run.returncode:
        raise RuntimeError(f'TTS interpreter check failed: exit {run.returncode}')
    payload = json.loads(run.stdout)
    actual = payload['packages'] if isinstance(payload, dict) and 'packages' in payload else payload
    py_ver = payload.get('version') if isinstance(payload, dict) else None
    mismatches = {name: {'expected': version, 'actual': actual.get(name)}
                  for name, version in expected.items() if actual.get(name) != version}
    result = {'status': 'ready' if not mismatches else 'outdated', 'python': str(python), 'mismatches': mismatches}
    if py_ver:
        result['python_version'] = py_ver
    return result


def _clear_venv_keep_owner(directory: Path) -> None:
    for name in ('Scripts', 'Lib', 'Include', 'bin', 'lib', 'include'):
        target = directory / name
        if target.exists():
            shutil.rmtree(target)
    for name in ('pyvenv.cfg', '.ready.txt'):
        (directory / name).unlink(missing_ok=True)


def _create_venv(directory: Path, target_python: str, clear: bool = False) -> None:
    uv = shutil.which('uv')
    if uv:
        cmd = [uv, 'venv', '--python', target_python, '--seed']
        if clear:
            cmd.extend(['--clear', '--force'])
        cmd.append(str(directory))
        subprocess.run(cmd, check=True, timeout=180)
        return
    venv.EnvBuilder(with_pip=True).create(directory)


def _install_sherpa_extra(runtime: Path) -> None:
    req = ROOT / 'requirements-sherpa.in'
    if not req.is_file():
        raise FileNotFoundError(str(req))
    uv = shutil.which('uv')
    if uv:
        subprocess.run([uv, 'pip', 'install', '--python', str(runtime), '-r', str(req)], check=True, timeout=300)
        return
    subprocess.run([str(runtime), '-m', 'pip', 'install', '-r', str(req)], check=True, timeout=300)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--check', action='store_true')
    parser.add_argument('--location', choices=['profile', 'repo'], default=DEFAULT_LOCATION)
    parser.add_argument('--python', default=TARGET_PYTHON, help='Target Python version for uv venv creation')
    parser.add_argument('--recreate', action='store_true', help='Recreate owned venv onto target Python version')
    parser.add_argument('--with-sherpa', action='store_true', help='Also install optional sherpa-onnx from requirements-sherpa.in')
    args = parser.parse_args()
    try:
        directory = environment_directory(args.location)
        runtime = directory / ('Scripts/python.exe' if sys.platform == 'win32' else 'bin/python')
        if args.location == 'profile' and directory.exists() and any(directory.iterdir()) and not owns_profile(directory, ROOT):
            raise ValueError('Refusing an unowned or foreign TTS environment')
        if args.location == 'profile' and not args.check:
            claim_profile(directory, ROOT)
            (directory/'.ready.txt').unlink(missing_ok=True)
        if args.recreate and not args.check:
            _clear_venv_keep_owner(directory)
        status = check_environment(runtime)
        if args.check:
            if args.location == 'profile' and not owns_profile(directory, ROOT, ready=True):
                status['status'] = 'unready'
            print(json.dumps(status))
            return 0 if status['status'] == 'ready' else 1
        if status['status'] == 'ready' and not args.recreate:
            if args.with_sherpa:
                _install_sherpa_extra(runtime)
            if args.location == 'profile':
                publish_ready(directory, ROOT)
            print(json.dumps(status))
            return 0
        if not runtime.is_file():
            _create_venv(directory, args.python, clear=(args.location == 'profile' or args.recreate))
            if args.location == 'profile' and not owns_profile(directory, ROOT):
                (directory / '.owner.txt').write_text(owner_name(ROOT), encoding='utf-8')
        has_pip = subprocess.run([str(runtime), '-m', 'pip', '--version'], capture_output=True, timeout=20)
        if has_pip.returncode:
            subprocess.run([str(runtime), '-m', 'ensurepip', '--upgrade'], check=True, timeout=120)
        subprocess.run([str(runtime), '-m', 'pip', 'install', '--require-hashes', '-r', str(LOCK)], check=True, timeout=300)
        if args.with_sherpa:
            _install_sherpa_extra(runtime)
        status = check_environment(runtime)
        if status['status'] == 'ready' and args.location == 'profile':
            publish_ready(directory, ROOT)
        print(json.dumps(status))
        return 0 if status['status'] == 'ready' else 1
    except (OSError, ValueError, subprocess.SubprocessError, RuntimeError) as error:
        print(f'TTS environment failed: {type(error).__name__}', file=sys.stderr)
        return 1


if __name__ == '__main__':
    raise SystemExit(main())
