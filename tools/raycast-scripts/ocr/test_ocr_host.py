"""Matching base-host isolation and launch selection, without OCR or UI access."""
import importlib.util
import io
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import types
import unittest
from unittest.mock import Mock, patch

spec = importlib.util.spec_from_file_location('ocr_host', Path(__file__).with_name('ocr_host.py'))
host = importlib.util.module_from_spec(spec)
spec.loader.exec_module(host)


class HostTests(unittest.TestCase):
    def fixture(self, root):
        module, home = Path(root)/'module with spaces', Path(root)/'base with spaces'
        packages = module/'.venv314/Lib/site-packages'
        packages.mkdir(parents=True); home.mkdir()
        (module/'.venv314/pyvenv.cfg').write_text(f'home = {home}\nversion_info = 3.14.10\n', encoding='utf-8')
        return module, home, packages

    def test_only_declared_environment_is_added_for_matching_isolated_host(self):
        with tempfile.TemporaryDirectory() as root:
            module, home, packages = self.fixture(root)
            runtime = types.SimpleNamespace(flags=types.SimpleNamespace(isolated=True, no_site=True),
                version_info=(3, 14, 10), _base_executable=str(home/'python.exe'), executable=str(home/'python.exe'), path=[])
            with patch.object(host, 'sys', runtime), patch.object(host.site, 'addsitedir') as add:
                self.assertEqual(str(packages), host.activate_environment(module)['site'])
                add.assert_called_once_with(str(packages))
                self.assertEqual(str(module), runtime.path[0])

    def test_wrong_version_or_base_never_loads_binary_dependencies(self):
        with tempfile.TemporaryDirectory() as root:
            module, home, packages = self.fixture(root)
            for version, base in [((3, 15, 0), home/'python.exe'), ((3, 14, 10), home/'other/python.exe')]:
                runtime = types.SimpleNamespace(flags=types.SimpleNamespace(isolated=True, no_site=True), version_info=version, _base_executable=str(base))
                with self.subTest(version=version, base=base), patch.object(host, 'sys', runtime), \
                     patch.object(host.site, 'addsitedir') as add:
                    with self.assertRaises(RuntimeError): host.activate_environment(module)
                    add.assert_not_called()

    def test_nonisolated_host_is_rejected(self):
        with patch.object(host, 'sys', types.SimpleNamespace(flags=types.SimpleNamespace(isolated=False, no_site=False))):
            with self.assertRaisesRegex(RuntimeError, '-I -S'): host.activate_environment()

    def test_bootstrap_failure_writes_safe_error_protocol(self):
        with tempfile.TemporaryDirectory() as root:
            result = Path(root)/'result.txt'
            with patch.object(host, 'activate_environment', side_effect=RuntimeError('private fixture detail')), \
                 patch.object(host.sys, 'argv', ['ocr_host.py', '--result-file', str(result)]), patch.object(host.sys, 'stderr', io.StringIO()):
                self.assertEqual(1, host.main())
            self.assertTrue(result.read_text('utf-8').startswith('ERROR:'))
            self.assertNotIn('private fixture', result.read_text('utf-8'))

    @unittest.skipUnless(sys.platform == 'win32', 'Windows launch selector')
    def test_powershell_prefers_base_then_legacy_then_global_fallback(self):
        with tempfile.TemporaryDirectory() as root:
            module, home, packages = self.fixture(root)
            (module/'ocr_host.py').write_text('# fixture', encoding='ascii')
            (home/'pythonw.exe').write_bytes(b'fixture')
            legacy = module/'.venv314/Scripts/pythonw.exe'
            legacy.parent.mkdir(); legacy.write_bytes(b'fixture')
            test = Path(root)/'selection.ps1'
            test.write_text('''param($Helper,$ModuleDir,$BaseDir)
. $Helper
$spec=Get-OcrLaunchSpec $ModuleDir
if($spec.Kind -ne 'base-host' -or $spec.Prefix.Count -ne 2 -or $spec.Prefix[0] -ne '-I' -or $spec.Prefix[1] -ne '-S'){throw 'base selection failed'}
if($spec.Python -ne (Join-Path $BaseDir 'pythonw.exe')){throw 'wrong base path'}
Remove-Item -LiteralPath (Join-Path $BaseDir 'pythonw.exe')
if((Get-OcrLaunchSpec $ModuleDir).Kind -ne 'legacy-venv'){throw 'legacy fallback failed'}
Remove-Item -LiteralPath (Join-Path $ModuleDir '.venv314\\Scripts\\pythonw.exe')
if($null -ne (Get-OcrLaunchSpec $ModuleDir)){throw 'global fallback failed'}
''', encoding='ascii')
            environment = os.environ.copy()
            environment['PSMODULEPATH'] = str(Path(os.environ['SystemRoot'])/'System32/WindowsPowerShell/v1.0/Modules')
            run = subprocess.run([str(Path(os.environ['SystemRoot'])/'System32/WindowsPowerShell/v1.0/powershell.exe'),
                '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', str(test), str(Path(__file__).with_name('OcrHost.ps1')), str(module), str(home)],
                capture_output=True, timeout=15, env=environment)
            self.assertEqual(0, run.returncode, run.stderr.decode('utf-8', 'replace'))

    def test_ocr_image_stdout_mode_uses_extract_text_without_clipboard(self):
        from contextlib import nullcontext
        fake_img = types.SimpleNamespace(convert=lambda mode: 'RGB_IMG')
        fake_pil = types.ModuleType('PIL')
        fake_image = types.ModuleType('PIL.Image')
        fake_image.Image = object
        fake_image.open = lambda path: nullcontext(fake_img)
        fake_grab = types.ModuleType('PIL.ImageGrab')
        fake_pil.Image = fake_image
        fake_pil.ImageGrab = fake_grab
        with tempfile.TemporaryDirectory() as root, \
             patch.dict(sys.modules, {'PIL': fake_pil, 'PIL.Image': fake_image, 'PIL.ImageGrab': fake_grab}):
            img_file = Path(root) / 'sample.png'
            img_file.write_bytes(b'PNG')
            ocr_spec = importlib.util.spec_from_file_location('ocr_stdout_mod', Path(__file__).with_name('ocr.py'))
            ocr_mod = importlib.util.module_from_spec(ocr_spec)
            ocr_spec.loader.exec_module(ocr_mod)
            out = io.StringIO()
            with patch.object(ocr_mod, 'load_engine', return_value='ENGINE'), \
                 patch.object(ocr_mod, 'extract_text', return_value='HELLO_TIERED') as extract, \
                 patch.object(ocr_mod, 'copy_to_clipboard') as copy_cb, \
                 patch.object(ocr_mod, 'send_win_shift_s') as clip_key, \
                 patch.object(ocr_mod.sys, 'argv', ['ocr.py', '--image', str(img_file), '--stdout']), \
                 patch.object(ocr_mod.sys, 'stdout', out), \
                 patch.dict(sys.modules, {'toolbox_controls': types.SimpleNamespace(module_enabled=lambda name: True)}):
                rc = ocr_mod.main()
            self.assertEqual(0, rc)
            self.assertEqual('HELLO_TIERED', out.getvalue())
            extract.assert_called_once_with('ENGINE', 'RGB_IMG')
            copy_cb.assert_not_called()
            clip_key.assert_not_called()

    @unittest.skipUnless(sys.platform == 'win32', 'Windows Run-OcrWorkflow tiered CLI')
    def test_run_ocr_workflow_uses_tiered_cli_when_config_is_auto_or_winrt(self):
        import shutil
        src_ocr = Path(__file__).parent
        src_tools = src_ocr.parents[1]
        environment = os.environ.copy()
        environment['PSMODULEPATH'] = str(Path(os.environ['SystemRoot'])/'System32/WindowsPowerShell/v1.0/Modules')
        ps_exe = str(Path(os.environ['SystemRoot'])/'System32/WindowsPowerShell/v1.0/powershell.exe')

        with tempfile.TemporaryDirectory() as root:
            repo = Path(root) / 'repo'
            ocr_dir = repo / 'tools' / 'raycast-scripts' / 'ocr'
            ocr_dir.mkdir(parents=True)
            shutil.copyfile(src_ocr / 'Run-OcrWorkflow.ps1', ocr_dir / 'Run-OcrWorkflow.ps1')
            shutil.copyfile(src_ocr / 'OcrHost.ps1', ocr_dir / 'OcrHost.ps1')
            shutil.copyfile(src_tools / 'ToolboxControls.ps1', repo / 'tools' / 'ToolboxControls.ps1')
            img = Path(root) / 'fixture.png'
            img.write_bytes(b'PNG')
            result = Path(root) / 'result.txt'
            stub = Path(root) / 'toolbox-cli-stub.cmd'
            stub.write_text(
                '@echo off\r\n'
                'if "%1"=="ocr-winrt" (\r\n'
                '  echo Hello WinRT\r\n'
                '  exit /b 0\r\n'
                ')\r\n'
                'if "%1"=="ocr-tiered" (\r\n'
                '  echo {"ok":true,"engine":"winrt","text":"Hello Tiered"}\r\n'
                '  exit /b 0\r\n'
                ')\r\n'
                'exit /b 2\r\n',
                encoding='ascii')

            for mode, expected_text in [('winrt', 'Hello WinRT'), ('auto', 'Hello Tiered')]:
                with self.subTest(mode=mode):
                    (ocr_dir / 'config.toml').write_text(f'ocr = "{mode}"\n', encoding='utf-8')
                    result.unlink(missing_ok=True)
                    run = subprocess.run(
                        [ps_exe, '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', str(ocr_dir / 'Run-OcrWorkflow.ps1'),
                         '-RequestId', f'req-{mode}', '-ResultFile', str(result), '-BaselineSequence', '1',
                         '-ImageFile', str(img), '-CliPath', str(stub)],
                        capture_output=True, timeout=15, env=environment)
                    self.assertEqual(0, run.returncode, run.stderr.decode('utf-8', 'replace'))
                    text = result.read_text('utf-8')
                    self.assertIn('version=1\n', text)
                    self.assertIn(f'request_id=req-{mode}\n', text)
                    self.assertIn('status=ok\n', text)
                    self.assertIn(f'text={expected_text}', text)

            # Empty tiered response maps cleanly to status=empty.
            empty_stub = Path(root) / 'toolbox-cli-empty.cmd'
            empty_stub.write_text('@echo off\r\necho {"ok":false,"engine":"winrt","text":""}\r\nexit /b 1\r\n', encoding='ascii')
            (ocr_dir / 'config.toml').write_text('ocr = "auto"\n', encoding='utf-8')
            result.unlink(missing_ok=True)
            run = subprocess.run(
                [ps_exe, '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', str(ocr_dir / 'Run-OcrWorkflow.ps1'),
                 '-RequestId', 'req-empty', '-ResultFile', str(result), '-BaselineSequence', '1',
                 '-ImageFile', str(img), '-CliPath', str(empty_stub)],
                capture_output=True, timeout=15, env=environment)
            self.assertEqual(0, run.returncode, run.stderr.decode('utf-8', 'replace'))
            self.assertIn('status=empty\n', result.read_text('utf-8'))


if __name__ == '__main__': unittest.main()
