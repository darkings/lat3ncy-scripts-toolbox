"""Profile ownership, local-first routing and cancellable stdin synthesis."""
import asyncio
from contextlib import redirect_stderr
import importlib.util
import io
import json
from pathlib import Path
import sys
import tempfile
import types
import unittest
from unittest.mock import AsyncMock, Mock, patch

sys.path.insert(0, str(Path(__file__).parent))
import tts_player as tts
import tts_runtime as runtime
spec = importlib.util.spec_from_file_location('local_host_installer', Path(__file__).with_name('install-deps.py'))
installer = importlib.util.module_from_spec(spec)
spec.loader.exec_module(installer)


class ProfileTests(unittest.TestCase):
    def test_ownership_is_required_before_readiness_and_cannot_be_replaced(self):
        with tempfile.TemporaryDirectory() as root:
            directory = Path(root)/'profile'
            first, other = Path(root)/'module one', Path(root)/'module two'
            runtime.claim_profile(directory, first)
            self.assertFalse(runtime.owns_profile(directory, first, ready=True))
            runtime.publish_ready(directory, first)
            self.assertTrue(runtime.owns_profile(directory, first, ready=True))
            with self.assertRaises(ValueError):
                runtime.claim_profile(directory, other)
            self.assertTrue(runtime.owns_profile(directory, first, ready=True))
            self.assertNotEqual(runtime.profile_directory(first, root), runtime.profile_directory(other, root))

    def test_unowned_nonempty_environment_is_preserved(self):
        with tempfile.TemporaryDirectory() as root:
            directory = Path(root)/'profile'; directory.mkdir()
            sentinel = directory/'unrelated.txt'; sentinel.write_text('keep', encoding='utf-8')
            with self.assertRaises(ValueError):
                runtime.claim_profile(directory, Path(root)/'module')
            self.assertEqual('keep', sentinel.read_text('utf-8'))
            self.assertFalse((directory/'.ready.txt').exists())

    def test_installer_never_executes_a_foreign_profile(self):
        with tempfile.TemporaryDirectory() as root, redirect_stderr(io.StringIO()):
            directory = Path(root)/'profile'; directory.mkdir()
            (directory/'foreign.txt').write_text('keep', encoding='utf-8')
            with patch.object(installer, 'environment_directory', return_value=directory), \
                 patch.object(installer, 'check_environment') as check, \
                 patch.object(sys, 'argv', ['install-deps.py', '--check', '--location', 'profile']):
                self.assertEqual(1, installer.main())
            check.assert_not_called()

    def test_failed_install_revokes_readiness_so_launcher_can_fall_back(self):
        with tempfile.TemporaryDirectory() as root, redirect_stderr(io.StringIO()):
            directory, module = Path(root)/'profile', Path(root)/'module'
            runtime.claim_profile(directory, module)
            runtime.publish_ready(directory, module)
            executable = directory/('Scripts/python.exe' if sys.platform == 'win32' else 'bin/python')
            executable.parent.mkdir(); executable.write_bytes(b'fixture')
            failure = installer.subprocess.CalledProcessError(1, 'pip')
            with patch.object(installer, 'ROOT', module), patch.object(installer, 'environment_directory', return_value=directory), \
                 patch.object(installer, 'check_environment', return_value={'status': 'outdated'}), \
                 patch.object(installer.subprocess, 'run', side_effect=[types.SimpleNamespace(returncode=0), failure]), \
                 patch.object(sys, 'argv', ['install-deps.py', '--location', 'profile']):
                self.assertEqual(1, installer.main())
            self.assertTrue(runtime.owns_profile(directory, module))
            self.assertFalse(runtime.owns_profile(directory, module, ready=True))
            runtime.publish_ready(directory, module)
            with patch.object(installer, 'ROOT', module), patch.object(installer, 'environment_directory', return_value=directory), \
                 patch.object(installer, 'check_environment', side_effect=RuntimeError('broken interpreter')), \
                 patch.object(sys, 'argv', ['install-deps.py', '--location', 'profile']):
                self.assertEqual(1, installer.main())
            self.assertFalse(runtime.owns_profile(directory, module, ready=True))


class LocalSynthesisTests(unittest.TestCase):
    def test_private_text_is_stdin_data_and_failed_output_is_not_cached(self):
        process = types.SimpleNamespace(returncode=1, communicate=AsyncMock(return_value=(b'', b'private error')))
        logger = Mock()
        with tempfile.TemporaryDirectory() as root, patch.object(tts, 'get_logger', return_value=logger), \
             patch.object(tts.asyncio, 'create_subprocess_exec', new=AsyncMock(return_value=process)) as spawn:
            text = "private <markup> & 'quotes' 中文"
            path = Path(root)/'output.wav'
            self.assertFalse(asyncio.run(tts.synthesize_sapi_segment('voice', text, 'en', '+0%', '+0Hz', '+0%', str(path))))
            self.assertNotIn(text, str(spawn.call_args))
            payload = json.loads(process.communicate.call_args.args[0])
            self.assertEqual(text, payload['text'])
            self.assertNotIn(text, str(logger.method_calls))
            self.assertEqual([], list(Path(root).iterdir()))

    def test_cancel_kills_child_waits_and_removes_partial_wav(self):
        with tempfile.TemporaryDirectory() as root, patch.object(tts, 'get_logger', return_value=Mock()):
            process = types.SimpleNamespace(returncode=None, kill=Mock(), wait=AsyncMock())
            async def stalled(payload):
                Path(json.loads(payload)['output']).write_bytes(b'partial')
                await asyncio.Event().wait()
            process.communicate = stalled
            with patch.object(tts.asyncio, 'create_subprocess_exec', new=AsyncMock(return_value=process)):
                async def run():
                    with self.assertRaises(TimeoutError):
                        await asyncio.wait_for(tts.synthesize_sapi_segment('voice', 'fixture', 'en', '+0%', '+0Hz', '+0%',
                            str(Path(root)/'output.wav')), .05)
                asyncio.run(run())
            process.kill.assert_called_once()
            process.wait.assert_awaited_once()
            self.assertEqual([], list(Path(root).iterdir()))

    def test_auto_prefers_local_wav_and_reuses_separate_cache_without_online(self):
        with tempfile.TemporaryDirectory() as root:
            async def local(voice, text, lang, rate, pitch, volume, path, **kwargs):
                Path(path).write_bytes(b'wave fixture'*8)
                return True
            sapi, edge = AsyncMock(side_effect=local), AsyncMock(return_value=False)
            async def run():
                events, files = [asyncio.Event()], [None]
                await tts.synthesize_one_segment(0, 'en', 'fixture', 'Microsoft Zira', '+0%', '+0Hz', '+0%',
                    str(Path(root)/'winrt.wav'), 'auto', events, files)
                self.assertTrue(events[0].is_set())
                return files[0]
            with patch.object(tts, 'get_logger', return_value=Mock()), \
                 patch.object(tts, 'synthesize_winrt_segment', new=AsyncMock(return_value=False)), \
                 patch.object(tts, 'synthesize_sapi_segment', new=sapi), patch.object(tts, 'synthesize_edge_segment', new=edge):
                first = asyncio.run(run())
                second = asyncio.run(run())
            self.assertEqual(first, second)
            self.assertTrue(first.endswith('.wav'))
            self.assertNotEqual(str(Path(root)/'winrt.wav'), first)
            self.assertFalse((Path(root)/'winrt.wav').exists())
            self.assertEqual(1, sapi.await_count)
            self.assertEqual(0, edge.await_count)

    def test_parse_sherpa_speed_normalizes_and_clamps(self):
        self.assertAlmostEqual(1.0, tts.parse_sherpa_speed('+0%'))
        self.assertAlmostEqual(1.25, tts.parse_sherpa_speed('+25%'))
        self.assertAlmostEqual(0.8, tts.parse_sherpa_speed('-20%'))
        self.assertAlmostEqual(2.0, tts.parse_sherpa_speed('+300%'))
        self.assertAlmostEqual(0.5, tts.parse_sherpa_speed('-90%'))
        self.assertAlmostEqual(1.0, tts.parse_sherpa_speed('invalid'))

    def test_manage_sherpa_models_check_install_sha256_and_traversal_guard(self):
        import hashlib
        import io
        import tarfile

        mgr_spec = importlib.util.spec_from_file_location('manage_sherpa_models_fixture', Path(__file__).with_name('manage-sherpa-models.py'))
        mgr = importlib.util.module_from_spec(mgr_spec)
        mgr_spec.loader.exec_module(mgr)
        with tempfile.TemporaryDirectory() as root:
            base = Path(root)
            target = base / 'models' / 'sherpa'
            self.assertFalse(mgr.check_models(target)['ready'])
            self.assertFalse(tts.sherpa_model_status(str(target))['ready'])

            good_tar = base / 'kokoro.tar.bz2'
            with tarfile.open(good_tar, 'w:bz2') as tf:
                for name, data in (
                    ('kokoro-test/model.int8.onnx', b'onnx-bytes'),
                    ('kokoro-test/voices.bin', b'voices-bytes'),
                    ('kokoro-test/tokens.txt', b'a 0\n'),
                ):
                    info = tarfile.TarInfo(name)
                    info.size = len(data)
                    tf.addfile(info, io.BytesIO(data))

            good_sha = hashlib.sha256(good_tar.read_bytes()).hexdigest()
            installed = mgr.install_from_archive(good_tar, target, sha256=good_sha)
            self.assertTrue(installed['ready'])
            self.assertEqual('ready', installed['status'])
            self.assertTrue(tts.sherpa_model_status(str(target))['ready'])

            # Bad SHA-256 refuses install and leaves existing files intact.
            marker = (target / 'tokens.txt').read_bytes()
            with self.assertRaisesRegex(ValueError, 'sha256_mismatch'):
                mgr.install_from_archive(good_tar, target, sha256='0' * 64)
            self.assertEqual(marker, (target / 'tokens.txt').read_bytes())

            # Traversal member is rejected.
            bad_tar = base / 'evil.tar'
            with tarfile.open(bad_tar, 'w') as tf:
                info = tarfile.TarInfo('../escape.txt')
                data = b'nope'
                info.size = len(data)
                tf.addfile(info, io.BytesIO(data))
            with self.assertRaisesRegex(ValueError, 'unsafe_archive_path'):
                mgr.install_from_archive(bad_tar, base / 'evil-target')
            self.assertFalse((base / 'escape.txt').exists())

            # Symlink member is rejected.
            sym_tar = base / 'sym.tar'
            with tarfile.open(sym_tar, 'w') as tf:
                info = tarfile.TarInfo('kokoro-test/link.txt')
                info.type = tarfile.SYMTYPE
                info.linkname = '/etc/passwd'
                tf.addfile(info)
            with self.assertRaisesRegex(ValueError, 'unsafe_archive_member'):
                mgr.install_from_archive(sym_tar, base / 'sym-target')

            # Truncated bzip2 archive returns structured JSON error instead of raw EOFError traceback.
            trunc_tar = base / 'trunc.tar.bz2'
            raw_good = good_tar.read_bytes()
            trunc_tar.write_bytes(raw_good[: len(raw_good) // 2])
            buf = io.StringIO()
            from contextlib import redirect_stdout
            with patch.object(sys, 'argv', ['manage-sherpa-models.py', '--install-archive', str(trunc_tar), '--model-dir', str(base / 'trunc-target')]), redirect_stdout(buf):
                code = mgr.main()
            self.assertEqual(1, code)
            payload = json.loads(buf.getvalue())
            self.assertEqual('error', payload['status'])
            self.assertFalse(payload['ready'])

    def test_load_config_clamps_sherpa_settings(self):
        with tempfile.TemporaryDirectory() as root:
            cfg = Path(root) / 'tts.toml'
            cfg.write_text('[sherpa]\nzh_sid = 999\nen_sid = -5\nworker_idle_seconds = 9999\n', encoding='utf-8')
            loaded = tts.load_config(str(cfg))
            self.assertEqual(200, loaded['sherpa']['zh_sid'])
            self.assertEqual(0, loaded['sherpa']['en_sid'])
            self.assertEqual(1800, loaded['sherpa']['worker_idle_seconds'])

    def test_sherpa_success_logs_structured_metadata_without_raw_text(self):
        with tempfile.TemporaryDirectory() as root:
            logger = Mock()
            secret = 'PRIVATE_SHERPA_UTTERANCE_123'
            async def fake_sherpa(text, lang, out_path, **kwargs):
                Path(out_path).write_bytes(b'RIFF' + b'x' * 80)
                return True
            async def run():
                events, files = [asyncio.Event()], [None]
                await tts.synthesize_one_segment(
                    0, 'zh', secret, 'Microsoft Yaoyao', '+0%', '+0Hz', '+0%',
                    str(Path(root) / 'winrt.wav'), 'auto', events, files,
                    log_text=False, sherpa_zh_sid=47, sherpa_worker_idle_seconds=60,
                )
                return files[0]
            with patch.object(tts, 'get_logger', return_value=logger), \
                 patch.object(tts, 'synthesize_sherpa_segment', new=AsyncMock(side_effect=fake_sherpa)) as sherpa_mock:
                result_path = asyncio.run(run())
            self.assertTrue(result_path and result_path.endswith('.wav'))
            self.assertEqual(47, sherpa_mock.call_args.kwargs['sid'])
            self.assertEqual(60, sherpa_mock.call_args.kwargs['worker_idle_seconds'])
            self.assertNotIn(secret, str(logger.method_calls))

    def test_sherpa_worker_security_boundaries_and_idle_exit(self):
        import threading
        import time
        import sherpa_worker as worker

        class FakeAudio:
            sample_rate = 24000
            samples = [0.0] * 120

        class FakeTts:
            def generate(self, text, sid=0, speed=1.0):
                return FakeAudio()

        with tempfile.TemporaryDirectory() as root:
            base = Path(root)
            model_dir = base / 'model'; model_dir.mkdir()
            cache_dir = base / 'cache'; cache_dir.mkdir()
            state_file = base / 'worker.json'
            t = threading.Thread(
                target=worker.serve,
                kwargs=dict(
                    model_dir=model_dir,
                    cache_dir=cache_dir,
                    state_file=state_file,
                    idle_seconds=1.2,
                    tts_loader=lambda: FakeTts(),
                    token='a' * 32,
                ),
                daemon=True,
            )
            t.start()
            deadline = time.monotonic() + 3.0
            while not state_file.exists() and time.monotonic() < deadline:
                time.sleep(0.05)
            self.assertTrue(state_file.exists())

            # Bad token rejected.
            bad = worker.handle_request(
                {'op': 'ping', 'token': 'b' * 32},
                expected_token='a' * 32,
                cache_dir=cache_dir,
                tts_loader=lambda: FakeTts(),
                synth_lock=threading.Lock(),
            )
            self.assertEqual({'ok': False, 'error': 'unauthorized'}, bad[0])

            # Output outside cache_dir rejected.
            outside = base / 'evil.wav'
            out_bad = worker.handle_request(
                {'op': 'synth', 'token': 'a' * 32, 'text': 'hi', 'sid': 0, 'speed': 1.0, 'output': str(outside)},
                expected_token='a' * 32,
                cache_dir=cache_dir,
                tts_loader=lambda: FakeTts(),
                synth_lock=threading.Lock(),
            )
            self.assertEqual('output_out_of_scope', out_bad[0]['error'])
            self.assertFalse(outside.exists())

            # Valid ping + synth via real localhost socket.
            self.assertTrue(tts._send_sherpa_worker_request(str(state_file), {'op': 'ping'})['ok'])
            target_wav = cache_dir / 'ok.wav'
            self.assertTrue(tts.try_sherpa_worker_synth(str(state_file), 'hello', 0, 1.0, str(target_wav)))
            self.assertGreater(target_wav.stat().st_size, 44)

            # Idle exit cleans up state file automatically.
            t.join(timeout=3.5)
            self.assertFalse(t.is_alive())
            self.assertFalse(state_file.exists())


if __name__ == '__main__':
    unittest.main()
