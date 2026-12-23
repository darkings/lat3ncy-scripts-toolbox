"""Raycast entry policy: real PowerShell gates, isolated files, no command bodies."""
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import tomllib
import unittest

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / 'tools'))
import toolbox_configuration as config

COMMANDS = ('screenshot', 'record-screen', 'screenshot-ocr', 'screenshot-translate', 'next-wallpaper', 'toggle-rgb', 'switch-scene', 'connect-rdp')
MAINTENANCE = ('restart-autohotkey', 'reload-ime-hud', 'deploy-toolbox', 'diagnose-ime-hud-anchor', 'fix-rdp-clipboard-prompt', 'upgrade-packages')
NAMES = COMMANDS + MAINTENANCE
FIELDS = {'general.enabled', 'notify.mode', 'diagnostics.scope',
          *('commands.' + x.replace('-', '_') for x in COMMANDS),
          *('maintenance.' + x.replace('-', '_') for x in MAINTENANCE)}
HOST = str(Path(os.environ.get('SystemRoot', 'C:/Windows')) / 'System32/WindowsPowerShell/v1.0/powershell.exe')


class RaycastCatalogTests(unittest.TestCase):
    def test_public_catalog_covers_tracked_commands_except_always_available_settings(self):
        spec = config.MODULES['raycast']
        self.assertEqual(FIELDS, {f['key'] for f in spec['fields']})
        self.assertTrue(all(f['type'] == 'bool' and f['default'] is True
                            for f in spec['fields'] if f['type'] == 'bool'))
        self.assertEqual({'notify.mode', 'diagnostics.scope'},
                         {f['key'] for f in spec['fields'] if f['type'] == 'string'})
        tracked = subprocess.check_output(['git', '-C', str(ROOT), 'ls-files', 'tools/raycast-scripts/*.ps1']).decode().splitlines()
        top = {Path(p).stem for p in tracked if len(Path(p).parts) == 3}
        self.assertEqual(set(NAMES) | {'toolbox-settings'}, top)
        self.assertNotIn('Test-ToolboxRaycastCommandEnabled', (ROOT / 'tools/raycast-scripts/toolbox-settings.ps1').read_text('utf-8-sig'))
        reload = (ROOT / 'tools/raycast-scripts/reload-ime-hud.ps1').read_text('utf-8-sig')
        self.assertNotIn('Stop-Process', reload)
        self.assertIn('Rebuild-ToolboxHud.ps1', reload)
        self.assertNotIn('dotnet publish', reload)
        self.assertNotIn('build-anchor-locator.ps1', reload)


@unittest.skipUnless(os.name == 'nt', 'Windows PowerShell policy consumer')
class RaycastPolicyTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(); self.addCleanup(self.temp.cleanup)
        self.repo = Path(self.temp.name) / 'repo with spaces'
        self.scripts = self.repo / 'tools/raycast-scripts'
        (self.scripts / '_lib').mkdir(parents=True)
        self.helper = self.scripts / '_lib/settings.ps1'
        shutil.copyfile(ROOT / 'tools/raycast-scripts/_lib/settings.ps1', self.helper)
        self.path = self.scripts / 'config.toml'
        self.probe = self.repo / 'read.ps1'
        names = ','.join("'" + name + "'" for name in NAMES)
        self.probe.write_text("param([string]$Helper,[string]$Repo)\n. $Helper\n$result=@{}\nforeach($name in @(" + names + ")){$result[$name]=Test-ToolboxRaycastCommandEnabled -Command $name -RepoRoot $Repo}\n$result['unknown']=Test-ToolboxRaycastCommandEnabled -Command 'unknown' -RepoRoot $Repo\n$result|ConvertTo-Json -Compress\n", encoding='ascii')

    def read(self):
        run = subprocess.run([HOST, '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', str(self.probe), str(self.helper), str(self.repo)], capture_output=True, timeout=10)
        self.assertEqual(0, run.returncode, run.stderr.decode(errors='replace'))
        return json.loads(run.stdout)

    def test_missing_configuration_retains_defaults_and_unknown_command_is_rejected(self):
        result = self.read()
        self.assertTrue(all(result[n] for n in NAMES)); self.assertFalse(result['unknown'])

    def test_each_saved_entry_switch_matches_runtime_and_master_overrides_all(self):
        for name in NAMES:
            group = 'commands.' if name in COMMANDS else 'maintenance.'
            self.path.write_bytes(config.render(b'', 'raycast', {group + name.replace('-', '_'): False}))
            result = self.read()
            self.assertFalse(result[name])
            blocked = {name, 'reload-ime-hud'} if name == 'restart-autohotkey' else {name}
            self.assertTrue(all(result[n] for n in NAMES if n not in blocked))
            self.assertTrue(all(not result[n] for n in blocked))
        self.path.write_bytes(config.render(b'', 'raycast', {'general.enabled': False}))
        self.assertFalse(any(self.read().values()))

    def test_bom_comments_and_invalid_duplicate_or_oversized_policy_fail_closed(self):
        self.path.write_text('# fixture\n[commands] # group\nscreenshot = false # off\n', encoding='utf-8-sig')
        self.assertFalse(self.read()['screenshot']); self.assertTrue(self.read()['record-screen'])
        for raw in ('[commands]\nscreenshot=false\nscreenshot=true\n', '[general]\nenabled="false"\n', '[general]\n[general]\n', '#' * 16385):
            self.path.write_text(raw)
            self.assertFalse(any(self.read().values()))

    def test_actual_entry_prefixes_gate_before_any_command_body(self):
        # Execute the actual prefix and replace the body with a fixed exception.
        # A regression cannot open capture UI, stop a process or alter system policy.
        for name in NAMES:
            source = (ROOT / 'tools/raycast-scripts' / (name + '.ps1')).read_text('utf-8-sig')
            gate = "if(-not(Test-ToolboxRaycastCommandEnabled -Command '" + name + "')){exit 0}"
            self.assertEqual(1, source.count(gate))
            before, _ = source.split(gate, 1)
            # Only declarations/comments, error preference and our helper load precede the gate.
            executable = before.split('$ErrorActionPreference', 1)[1]
            self.assertNotIn('Start-Process', executable); self.assertNotIn('Add-Type', executable)
            probe = self.scripts / (name + '.ps1')
            probe.write_text(before + gate + '\nthrow "COMMAND_BODY_REACHED"\n', encoding='utf-8-sig')
            self.path.write_bytes(config.render(b'', 'raycast', {'general.enabled': False}))
            run = subprocess.run([HOST, '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', str(probe)], capture_output=True, timeout=10)
            self.assertEqual(0, run.returncode, name)
            self.assertEqual(b'', run.stdout); self.assertEqual(b'', run.stderr)
            self.path.write_bytes(config.render(b'', 'raycast', {'general.enabled': True}))
            run = subprocess.run([HOST, '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', str(probe)], capture_output=True, timeout=10)
            self.assertNotEqual(0, run.returncode, name)
            self.assertIn(b'COMMAND_BODY_REACHED', run.stderr)

    def test_diagnostic_restart_respects_entry_policy_and_child_failure(self):
        source = (ROOT / 'tools/raycast-scripts/diagnose-ime-hud-anchor.ps1').read_text('utf-8-sig')
        branch = source[source.index('if ($Restart) {'):]
        script = self.repo / 'diagnostic-restart.ps1'
        for allowed, child_code in ((False, 0), (True, 9), (True, 0)):
            self.path.write_bytes(config.render(b'', 'raycast', {'maintenance.restart_autohotkey': allowed}))
            prefix = "param([string]$Helper)\n$ErrorActionPreference='Stop'\n. $Helper\n$Restart=$true;$restartAhk='isolated-restart.ps1'\n"
            prefix += "function powershell.exe {$global:LASTEXITCODE=" + str(child_code) + ";Write-Output 'FIXED_CHILD_CALLED'}\n"
            script.write_text(prefix + branch, encoding='utf-8-sig')
            run = subprocess.run([HOST, '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', str(script), str(self.helper)], capture_output=True, timeout=10)
            if not allowed:
                self.assertEqual(0, run.returncode); self.assertNotIn(b'FIXED_CHILD_CALLED', run.stdout)
                self.assertNotIn(b'Restart done', run.stdout)
            elif child_code:
                self.assertEqual(1, run.returncode); self.assertNotIn(b'Restart done', run.stdout)
            else:
                self.assertEqual(0, run.returncode); self.assertIn(b'Restart done', run.stdout)


@unittest.skipUnless(os.name == 'nt', 'Windows PowerShell option consumer')
class RaycastScriptOptionTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.repo = Path(self.temp.name) / 'repo with spaces'
        self.scripts = self.repo / 'tools/raycast-scripts'
        (self.scripts / '_lib').mkdir(parents=True)
        for name in ('settings.ps1', 'notify.ps1'):
            shutil.copyfile(ROOT / 'tools/raycast-scripts' / '_lib' / name, self.scripts / '_lib' / name)
        self.path = self.scripts / 'config.toml'
        self.probe = self.repo / 'options.ps1'
        self.probe.write_text(
            'param([string]$Helper,[string]$Notify,[string]$Repo)\n'
            '. $Helper\n. $Notify\n'
            'function Show-SystemToast { param([string]$Title,[string]$Message) Write-Host "TOAST:$Title"; return $true }\n'
            '"MODE=" + (Get-ToolboxRaycastNotifyMode -RepoRoot $Repo)\n'
            '"SCOPE=" + (Get-ToolboxRaycastDiagnosticScope -RepoRoot $Repo)\n'
            '"SUCCESS=" + [bool](Show-ToolboxSuccessToast -Title ok -Message x)\n'
            '"FAILURE=" + [bool](Show-ToolboxFailureToast -Title bad -Message x)\n',
            encoding='ascii')

    def run_probe(self):
        run = subprocess.run([HOST, '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', str(self.probe),
                              str(self.scripts / '_lib' / 'settings.ps1'),
                              str(self.scripts / '_lib' / 'notify.ps1'), str(self.repo)],
                             capture_output=True, timeout=15)
        self.assertEqual(0, run.returncode, run.stderr.decode(errors='replace'))
        return run.stdout.decode()

    def test_defaults_match_schema_and_committed_config(self):
        spec = {f['key']: f for f in config.MODULES['raycast']['fields']}
        self.assertEqual(['success', 'failure', 'silent'], spec['notify.mode']['choices'])
        self.assertEqual(['brief', 'full'], spec['diagnostics.scope']['choices'])
        raw = (ROOT / 'tools/raycast-scripts/config.toml').read_bytes()
        parsed = tomllib.loads(raw.decode('utf-8-sig'))
        self.assertEqual(spec['notify.mode']['default'], parsed['notify']['mode'])
        self.assertEqual(spec['diagnostics.scope']['default'], parsed['diagnostics']['scope'])
        result = self.run_probe()
        self.assertIn('MODE=success', result)
        self.assertIn('SCOPE=full', result)

    def test_success_failure_and_silent_modes_match_runtime(self):
        for mode, success, failure in (('success', 'True', 'True'), ('failure', 'False', 'True'), ('silent', 'False', 'False')):
            self.path.write_bytes(config.render(b'', 'raycast', {
                'notify.mode': mode, 'diagnostics.scope': 'brief'}))
            result = self.run_probe()
            self.assertIn('MODE=' + mode, result)
            self.assertIn('SCOPE=brief', result)
            self.assertIn('SUCCESS=' + success, result)
            self.assertIn('FAILURE=' + failure, result)
            self.assertEqual(int(success == 'True'), result.count('TOAST:ok'))
            self.assertEqual(int(failure == 'True'), result.count('TOAST:bad'))

    def test_invalid_option_values_fall_back_and_do_not_break_entry_gate(self):
        self.path.write_text('[notify]\nmode = "loud"\n[diagnostics]\nscope = "tiny"\n')
        result = self.run_probe()
        self.assertIn('MODE=success', result)
        self.assertIn('SCOPE=full', result)


class RaycastOptionWiringTests(unittest.TestCase):
    def test_entries_use_shared_wrappers_and_ocr_forwards_mode(self):
        tracked = subprocess.check_output(['git', '-C', str(ROOT), 'ls-files', 'tools/raycast-scripts/*.ps1']).decode().splitlines()
        entries = [Path(p).stem for p in tracked if len(Path(p).parts) == 3]
        for name in entries:
            if name == 'toolbox-settings':
                continue
            source = (ROOT / 'tools/raycast-scripts' / (name + '.ps1')).read_text('utf-8-sig')
            if name == 'diagnose-ime-hud-anchor':
                self.assertIn('Get-ToolboxRaycastDiagnosticScope', source)
                self.assertIn('Write-DiagnosticDetail', source)
            else:
                self.assertIn('Show-ToolboxFailureToast', source)
                self.assertNotIn('Show-SystemToast -Title', source)
        ocr_ps = (ROOT / 'tools/raycast-scripts/screenshot-ocr.ps1').read_text('utf-8-sig')
        self.assertIn('--notify-mode {4}', ocr_ps)
        ocr_py = (ROOT / 'tools/raycast-scripts/ocr/ocr.py').read_text('utf-8-sig')
        self.assertIn("'--notify-mode' in args", ocr_py)
        for helper in ('settings.ps1', 'notify.ps1'):
            helper_text = (ROOT / 'tools/raycast-scripts/_lib' / helper).read_text('utf-8-sig')
            self.assertIn('Get-ToolboxRaycastNotifyMode' if helper == 'settings.ps1' else 'Get-ToolboxNotifyMode', helper_text)


@unittest.skipUnless(os.name == 'nt', 'Windows PowerShell package upgrade helper')
class PackageUpgradeTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.helper = ROOT / 'tools/raycast-scripts/_lib/package-upgrade.ps1'

    def run_ps(self, body):
        probe = self.root / 'probe.ps1'
        script = (
            "$ErrorActionPreference = 'Stop'\n"
            f". '{str(self.helper).replace(chr(39), chr(39) * 2)}'\n"
            + body
        )
        probe.write_text(script, encoding='utf-8-sig')
        run = subprocess.run(
            [HOST, '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', str(probe)],
            capture_output=True,
            timeout=20,
        )
        self.assertEqual(0, run.returncode, run.stderr.decode(errors='replace') + run.stdout.decode(errors='replace'))
        return json.loads(run.stdout.decode('utf-8-sig'))

    def test_resolve_mode_defaults_case_folding_and_validation(self):
        result = self.run_ps(r"""
$invalid = $false
try { $null = Resolve-PackageUpgradeMode -Mode 'bogus' } catch { $invalid = $true }
@{
  empty = (Resolve-PackageUpgradeMode -Mode '')
  spaces = (Resolve-PackageUpgradeMode -Mode '   ')
  all = (Resolve-PackageUpgradeMode -Mode 'ALL')
  check = (Resolve-PackageUpgradeMode -Mode ' Check ')
  scoop = (Resolve-PackageUpgradeMode -Mode 'Scoop')
  winget = (Resolve-PackageUpgradeMode -Mode 'WINGET')
  clean = (Resolve-PackageUpgradeMode -Mode 'clean')
  terminal = (Resolve-PackageUpgradeMode -Mode 'Terminal')
  invalid = $invalid
} | ConvertTo-Json -Compress
""")
        self.assertEqual('all', result['empty'])
        self.assertEqual('all', result['spaces'])
        self.assertEqual('all', result['all'])
        self.assertEqual('check', result['check'])
        self.assertEqual('scoop', result['scoop'])
        self.assertEqual('winget', result['winget'])
        self.assertEqual('clean', result['clean'])
        self.assertEqual('terminal', result['terminal'])
        self.assertTrue(result['invalid'])

    def test_format_line_strips_ansi_collapses_cr_and_filters_noise(self):
        result = self.run_ps(r"""
@{
  ansi = (Format-PackageUpgradeLine -Line ([char]27 + '[32mUpdated git' + [char]27 + '[0m'))
  osc = (Format-PackageUpgradeLine -Line ([char]27 + ']0;Winget' + [char]7 + 'Successfully installed'))
  cr = (Format-PackageUpgradeLine -Line ("Downloading...`r  50%`rInstalling Package X"))
  spinner = (Format-PackageUpgradeLine -Line '  \  ')
  bar = (Format-PackageUpgradeLine -Line '██████████░░░░░░')
  bytes = (Format-PackageUpgradeLine -Line '12.5 MB / 48.0 MB')
  pct = (Format-PackageUpgradeLine -Line '75%')
  empty = (Format-PackageUpgradeLine -Line '   ')
} | ConvertTo-Json -Compress
""")
        self.assertEqual('Updated git', result['ansi'])
        self.assertEqual('Successfully installed', result['osc'])
        self.assertEqual('Installing Package X', result['cr'])
        for key in ('spinner', 'bar', 'bytes', 'pct', 'empty'):
            self.assertIsNone(result[key], key)

    def test_winget_exit_classification(self):
        result = self.run_ps(r"""
@{
  ok = (Get-WingetExitClassification -ExitCode 0)
  not_applicable = (Get-WingetExitClassification -ExitCode -1978335189)
  no_apps = (Get-WingetExitClassification -ExitCode -1978335212)
  partial = (Get-WingetExitClassification -ExitCode -1978335188)
  failed = (Get-WingetExitClassification -ExitCode 1)
} | ConvertTo-Json -Compress
""")
        self.assertEqual('ok', result['ok'])
        self.assertEqual('up_to_date', result['not_applicable'])
        self.assertEqual('up_to_date', result['no_apps'])
        self.assertEqual('partial_failure', result['partial'])
        self.assertEqual('failed', result['failed'])

    def test_get_held_scoop_apps_reads_fixture(self):
        scoop_root = self.root / 'scoop'
        for name, content in (
            ('python314', '{"hold": true}'),
            ('git', '{"hold": false}'),
            ('autohotkey', '{"hold": true}'),
            ('broken', '{not-json'),
        ):
            install_json = scoop_root / 'apps' / name / 'current' / 'install.json'
            install_json.parent.mkdir(parents=True)
            install_json.write_text(content, encoding='utf-8')
        escaped = str(scoop_root).replace("'", "''")
        result = self.run_ps(f"@(Get-HeldScoopApps -ScoopRoot '{escaped}') | ConvertTo-Json -Compress")
        self.assertEqual(['autohotkey', 'python314'], result)

    def test_orchestration_modes_cleanup_warning_degradation_and_mutex(self):
        result = self.run_ps(r"""
function Invoke-Case {
  param(
    [string]$Mode,
    [hashtable]$ExitMap = @{},
    [bool]$HasScoop = $true,
    [bool]$HasWinget = $true,
    [bool]$Elevated = $false,
    [string]$MutexName = ('Local\Lat3ncyPkgTest-' + [guid]::NewGuid().ToString('N'))
  )
  $calls = New-Object System.Collections.Generic.List[string]
  $runner = {
    param($FilePath, $Arguments, $TimeoutSeconds, $StatusWriter, $LogWriter)
    $sig = ([IO.Path]::GetFileName($FilePath)) + ' ' + ($Arguments -join ' ')
    $calls.Add($sig)
    $code = 0
    $timedOut = $false
    foreach ($k in $ExitMap.Keys) {
      if ($sig -like $k) {
        $v = $ExitMap[$k]
        if ($v -eq 'TIMEOUT') { $timedOut = $true; $code = -1 } else { $code = [int]$v }
        break
      }
    }
    return @{ ExitCode = $code; TimedOut = $timedOut; OutputLines = @(); ErrorText = '' }
  }
  $scoopRes = if ($HasScoop) { { @{ FilePath = 'scoop.cmd'; PrefixArgs = @(); Kind = 'cmd' } } } else { { $null } }
  $wingetRes = if ($HasWinget) { { 'winget.exe' } } else { { $null } }
  $res = Invoke-ToolboxPackageUpgrade -Mode $Mode -CommandRunner $runner -ScoopResolver $scoopRes -WingetResolver $wingetRes -HeldAppsResolver { @('python314') } -ElevatedChecker { $Elevated } -MutexName $MutexName
  $res['Calls'] = @($calls)
  return $res
}

$heldMutexName = 'Local\Lat3ncyPkgTest-Busy-' + [guid]::NewGuid().ToString('N')
$acquired = [System.Threading.ManualResetEventSlim]::new($false)
$release = [System.Threading.ManualResetEventSlim]::new($false)
$holderPs = [powershell]::Create()
$null = $holderPs.AddScript({
  param($name, $acq, $rel)
  $m = [System.Threading.Mutex]::new($false, $name)
  $got = $m.WaitOne(0)
  try {
    $acq.Set()
    $null = $rel.Wait(15000)
  } finally {
    if ($got) { $m.ReleaseMutex() }
    $m.Dispose()
  }
}).AddArgument($heldMutexName).AddArgument($acquired).AddArgument($release)
$holderHandle = $holderPs.BeginInvoke()
$null = $acquired.Wait(5000)
try {
  $busy = Invoke-Case -Mode 'all' -MutexName $heldMutexName
} finally {
  $release.Set()
  $null = $holderPs.EndInvoke($holderHandle)
  $holderPs.Dispose()
  $acquired.Dispose()
  $release.Dispose()
}

@{
  check = (Invoke-Case -Mode 'check' -ExitMap @{ '*winget.exe upgrade*' = -1978335189 })
  all_cleanup_warn = (Invoke-Case -Mode 'all' -ExitMap @{ '*scoop.cmd cleanup *' = 1 })
  all_scoop_fail = (Invoke-Case -Mode 'all' -ExitMap @{ '*scoop.cmd update *' = 2 })
  clean_only = (Invoke-Case -Mode 'clean')
  missing_tools = (Invoke-Case -Mode 'all' -HasScoop $false -HasWinget $false)
  elevated = (Invoke-Case -Mode 'all' -Elevated $true)
  busy = $busy
} | ConvertTo-Json -Depth 5 -Compress
""")
        # check mode must never run upgrade or cleanup
        check_calls = result['check']['Calls']
        self.assertIn('scoop.cmd update', check_calls)
        self.assertIn('scoop.cmd status', check_calls)
        self.assertIn('winget.exe upgrade --accept-source-agreements --disable-interactivity', check_calls)
        self.assertFalse(any('update *' in c or 'cleanup' in c or '--all' in c for c in check_calls))
        self.assertEqual('up-to-date', result['check']['WingetStatus'])
        self.assertTrue(result['check']['Success'])

        # all mode runs scoop update, update *, cleanup *, cache rm *, winget upgrade --all --silent ...
        all_warn = result['all_cleanup_warn']
        self.assertEqual([
            'scoop.cmd update',
            'scoop.cmd update *',
            'scoop.cmd cleanup *',
            'scoop.cmd cache rm *',
            'winget.exe pin list --disable-interactivity',
            'winget.exe upgrade --all --silent --accept-source-agreements --accept-package-agreements --disable-interactivity',
        ], all_warn['Calls'])
        self.assertEqual('updated', all_warn['ScoopStatus'])
        self.assertEqual('warning', all_warn['CleanupStatus'])
        self.assertEqual('updated', all_warn['WingetStatus'])
        self.assertTrue(all_warn['Success'])

        # scoop failure must not abort winget in all mode
        scoop_fail = result['all_scoop_fail']
        self.assertEqual('failed', scoop_fail['ScoopStatus'])
        self.assertEqual('updated', scoop_fail['WingetStatus'])
        self.assertFalse(scoop_fail['Success'])
        self.assertEqual(1, scoop_fail['ExitCode'])

        # clean mode only runs scoop cleanup * and cache rm *
        clean_only = result['clean_only']
        self.assertEqual(['scoop.cmd cleanup *', 'scoop.cmd cache rm *'], clean_only['Calls'])
        self.assertEqual('cleaned', clean_only['CleanupStatus'])
        self.assertEqual('skipped', clean_only['WingetStatus'])
        self.assertTrue(clean_only['Success'])

        # missing tools degrade cleanly
        missing = result['missing_tools']
        self.assertEqual('skipped', missing['ScoopStatus'])
        self.assertEqual('skipped', missing['CleanupStatus'])
        self.assertEqual('skipped', missing['WingetStatus'])
        self.assertTrue(missing['Success'])

        # elevated skips scoop but still runs winget
        elevated = result['elevated']
        self.assertEqual('skipped-elevated', elevated['ScoopStatus'])
        self.assertEqual('skipped-elevated', elevated['CleanupStatus'])
        self.assertEqual('updated', elevated['WingetStatus'])
        self.assertTrue(elevated['Success'])

        # mutex conflict returns failure with clear message
        busy = result['busy']
        self.assertFalse(busy['Success'])
        self.assertEqual(1, busy['ExitCode'])
        self.assertIn('正在运行', busy['Summary'])

    def test_progress_parsing_and_ascii_bar(self):
        result = self.run_ps(r"""
$mb = Parse-UpgradeProgressLine -Line ("Downloading`r  █████░░░░░  25.0 MB / 50.0 MB")
$kb = Parse-UpgradeProgressLine -Line '512 KB / 1.0 MB'
$gb = Parse-UpgradeProgressLine -Line '1.5 GB / 2.0 GB'
$pct = Parse-UpgradeProgressLine -Line '[####------] 42.7% (12 MB)'
$non = Parse-UpgradeProgressLine -Line 'Successfully installed'
@{
  mb = $mb
  kb = $kb
  gb = $gb
  pct = $pct
  non = $non
  bar0 = (Format-AsciiProgressBar -Percent -5)
  bar42 = (Format-AsciiProgressBar -Percent 42 -Detail '21.3 MB / 50.8 MB')
  bar100 = (Format-AsciiProgressBar -Percent 150)
  dur_s = (Format-DurationText -Seconds 42.8)
  dur_m = (Format-DurationText -Seconds 349.79)
  w_ascii = (Get-DisplayWidth -Text 'Scoop')
  w_cjk = (Get-DisplayWidth -Text '失败项')
  pad_ascii = (Format-DisplayPadRight -Text 'Scoop' -TargetWidth 8)
  pad_cjk = (Format-DisplayPadRight -Text '清理' -TargetWidth 8)
  hdr = (Format-SectionHeader -Title 'Winget 升级' -Width 30)
} | ConvertTo-Json -Compress
""")
        self.assertEqual(50, result['mb']['Percent'])
        self.assertEqual('25.0 MB / 50.0 MB', result['mb']['Detail'])
        self.assertEqual(50, result['kb']['Percent'])
        self.assertEqual(75, result['gb']['Percent'])
        self.assertEqual(42, result['pct']['Percent'])
        self.assertEqual('12 MB', result['pct']['Detail'])
        self.assertIsNone(result['non'])
        self.assertEqual('[░░░░░░░░░░] 0%', result['bar0'])
        self.assertEqual('[████░░░░░░] 42% (21.3 MB / 50.8 MB)', result['bar42'])
        self.assertEqual('[██████████] 100%', result['bar100'])
        self.assertEqual('42s', result['dur_s'])
        self.assertEqual('5m 49s', result['dur_m'])
        self.assertEqual(5, result['w_ascii'])
        self.assertEqual(6, result['w_cjk'])
        self.assertEqual('Scoop   ', result['pad_ascii'])
        self.assertEqual('清理    ', result['pad_cjk'])
        self.assertTrue(result['hdr'].startswith('── Winget 升级 '))
        self.assertEqual(30, len(result['hdr']) + 2)  # 2 CJK chars = +2 display width -> 30 cols

    def test_scoop_utf8_command_builder(self):
        result = self.run_ps(r"""
$ps1Args = Build-ScoopCommandArguments -Scoop @{ Kind = 'ps1'; ScriptPath = "C:\Users\Jie\scoop\shims\scoop.ps1"; PrefixArgs = @() } -ScoopArgs @('update', '*')
$cmdArgs = Build-ScoopCommandArguments -Scoop @{ Kind = 'cmd'; PrefixArgs = @() } -ScoopArgs @('cleanup', '*')
@{
  ps1 = $ps1Args
  cmd = $cmdArgs
} | ConvertTo-Json -Compress
""")
        ps1_args = result['ps1']
        self.assertEqual('-NoProfile', ps1_args[0])
        self.assertEqual('-Command', ps1_args[3])
        self.assertIn('[System.Text.UTF8Encoding]::new($false)', ps1_args[4])
        self.assertIn("'update' '*'", ps1_args[4])
        self.assertIn('exit $LASTEXITCODE', ps1_args[4])
        self.assertEqual(['cleanup', '*'], result['cmd'])

    def test_structured_real_world_output_parsing(self):
        result = self.run_ps(r"""
$statusLines = New-Object System.Collections.Generic.List[string]
$statusWriter = { param([AllowEmptyString()][string]$Line) $statusLines.Add($Line) }
$runner = {
  param($FilePath, $Arguments, $TimeoutSeconds, $InnerStatus, $InnerLog, $OnOut, $OnErr, $HbSeconds, $OnHb)
  $sig = ([IO.Path]::GetFileName($FilePath)) + ' ' + ($Arguments -join ' ')
  if ($sig -eq 'scoop.cmd update') {
    return @{ ExitCode = 0; TimedOut = $false; OutputLines = @('Updating Scoop...', 'Updating Buckets...', 'Scoop was updated successfully!'); ErrorText = '' }
  }
  if ($sig -eq 'scoop.cmd update *') {
    $lines = @(
      'Updating 3 outdated apps:',
      "Updating 'autohotkey' (2.0.34 -> 2.0.35)",
      'ERROR The following instances of "autohotkey" are still running. Close them and try again.',
      'NPM(K) PM(M) WS(M) CPU(s) Id SI ProcessName',
      '13 6.79 15.43 2.98 816 1 AutoHotkey64',
      'Running process detected, skip updating.',
      "Updating 'flutter' (3.50.3 -> 3.50.4)",
      'ERROR The following instances of "flutter" are still running. Close them and try again.',
      'NPM(K) PM(M) WS(M) CPU(s) Id SI ProcessName',
      '22 54.16 66.93 0.28 20940 1 dart',
      'Running process detected, skip updating.',
      "Updating 'python' (3.15.2 -> 3.15.3)",
      'ERROR The following instances of "python" are still running. Close them and try again.',
      'NPM(K) PM(M) WS(M) CPU(s) Id SI ProcessName',
      '26 51.28 67.39 1.30 21400 1 python',
      'Running process detected, skip updating.'
    )
    return @{ ExitCode = 0; TimedOut = $false; OutputLines = $lines; ErrorText = '' }
  }
  if ($sig -eq 'scoop.cmd cleanup *') {
    $err = @(
      'Remove-Item: C:\Users\Jie\scoop\apps\scoop\current\libexec\scoop-cleanup.ps1:50',
      'Line |',
      '  50 | Remove-Item $dir -ErrorAction Stop -Recurse -Force',
      '     | ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~',
      "     | Access to the path 'C:\Users\Jie\scoop\apps\7zip\26.04\Codecs' is denied."
    ) -join "`n"
    return @{ ExitCode = 1; TimedOut = $false; OutputLines = @('Removing 7zip: 26.04'); ErrorText = $err }
  }
  if ($sig -eq 'scoop.cmd cache rm *') {
    $lines = [System.Collections.Generic.List[string]]::new()
    1..45 | ForEach-Object { $lines.Add("Removing pkg$_#1.0.0#abcdef.zip...") }
    $lines.Add('Deleted: 45 files, 6.1 GB')
    return @{ ExitCode = 0; TimedOut = $false; OutputLines = @($lines); ErrorText = '' }
  }
  if ($sig -like 'winget.exe pin list*') {
    $pins = @(
      '名称       ID                   版本    源     包钉类型',
      '-------------------------------------------------------',
      'PowerShell Microsoft.PowerShell 7.7.1.0 winget Pinning'
    )
    return @{ ExitCode = 0; TimedOut = $false; OutputLines = $pins; ErrorText = '' }
  }
  if ($sig -like 'winget.exe upgrade --all*') {
    $lines = @(
      '名称 ID 版本 可用 源',
      '------------------------------------------------------',
      'Tailscale Tailscale.Tailscale 1.104.7 1.106.6 winget',
      '8 升级可用。',
      '(1/7) 已找到 Microsoft Build of OpenJDK with Hotspot 25 [Microsoft.OpenJDK.25] 版本 25.0.5.103',
      '此应用程序由其所有者授权给你。',
      'Microsoft 对第三方程序包概不负责，也不向第三方程序包授予任何许可证。',
      '正在下载 https://aka.ms/download-jdk/microsoft-jdk-25.0.5.1-1-windows-x64.msi#winget',
      '  ████░░░░░░  40.0 MB / 100.0 MB',
      '已成功验证安装程序哈希',
      '正在启动程序包卸载...',
      '卸载失败，退出代码为: 1603',
      '(2/7) 已找到 Tailscale [Tailscale.Tailscale] 版本 1.106.6',
      '此应用程序由其所有者授权给你。',
      'Microsoft 对第三方程序包概不负责，也不向第三方程序包授予任何许可证。',
      '正在下载 https://pkgs.tailscale.com/stable/tailscale-setup-1.106.6-amd64.msi',
      '  ██████████  100%',
      '已成功验证安装程序哈希',
      '正在启动程序包安装...',
      '已成功安装',
      '1 程序包的版本号无法确定。使用 --include-unknown 查看所有结果。'
    )
    return @{ ExitCode = -1978335188; TimedOut = $false; OutputLines = $lines; ErrorText = '' }
  }
  return @{ ExitCode = 0; TimedOut = $false; OutputLines = @(); ErrorText = '' }
}

$res = Invoke-ToolboxPackageUpgrade -Mode 'all' -StatusWriter $statusWriter -CommandRunner $runner `
  -ScoopResolver { @{ FilePath = 'scoop.cmd'; PrefixArgs = @(); Kind = 'cmd' } } `
  -WingetResolver { 'winget.exe' } `
  -HeldAppsResolver { @() } `
  -ElevatedChecker { $false } `
  -AhkController { param($op) @{ CanUpdate = $false; Stopped = $false; Reason = 'test-skip' } } `
  -RetryMsi1603Interactive $false `
  -LogFilePath 'C:\Users\Jie\AppData\Local\lat3ncy-toolbox\package-upgrade.log' `
  -MutexName ('Local\Lat3ncyPkgReplay-' + [guid]::NewGuid().ToString('N'))

@{
  Result = $res
  Lines  = @($statusLines)
} | ConvertTo-Json -Depth 6 -Compress
""")
        res = result['Result']
        joined = '\n'.join(result['Lines'])
        self.assertFalse(res['Success'])
        self.assertEqual(1, res['ExitCode'])
        self.assertEqual('skipped-running', res['ScoopStatus'])
        self.assertEqual(3, len(res['ScoopSkipped']))
        self.assertEqual('warning', res['CleanupStatus'])
        self.assertIn('6.1 GB', res['CacheFreedSummary'])
        self.assertEqual('partial-failed', res['WingetStatus'])
        self.assertEqual(1, len(res['WingetUpdated']))
        self.assertEqual(1, len(res['WingetFailed']))
        self.assertEqual('Microsoft.OpenJDK.25', res['WingetFailed'][0]['Id'])
        self.assertIn('1603', res['WingetFailed'][0]['Reason'])

        # Clean output keeps signal and suppresses noise
        self.assertIn('[i] 已锁定  Microsoft.PowerShell (7.7.1.0)', joined)
        self.assertIn('· 下载中…', joined)
        self.assertIn('[████', joined)
        self.assertIn('6.1 GB', joined)
        self.assertIn('7zip\\26.04\\Codecs', joined)
        self.assertIn('MSI 致命错误', joined)
        self.assertIn('AutoHotkey64', joined)
        self.assertIn('Microsoft.OpenJDK.25', joined)
        self.assertIn('[✓]', joined)
        self.assertIn('[-]', joined)
        self.assertIn('[!]', joined)
        self.assertIn('[✗]', joined)
        self.assertNotIn('名称       ID', joined)
        self.assertNotIn('⏭', joined)
        self.assertNotIn('⏳', joined)
        self.assertNotIn('⚠', joined)
        self.assertNotIn('此应用程序由其所有者授权给你', joined)
        self.assertNotIn('https://aka.ms/', joined)
        self.assertNotIn('https://pkgs.tailscale.com/', joined)
        self.assertNotIn('Removing pkg1#', joined)
        self.assertNotIn('Remove-Item:', joined)
        self.assertNotIn('NPM(K)', joined)

    def test_streaming_heartbeat_emits_during_silent_wait(self):
        result = self.run_ps(r"""
$beats = New-Object System.Collections.Generic.List[int]
$psExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$res = Invoke-ExternalToolStreaming -FilePath $psExe `
  -Arguments @('-NoProfile', '-Command', 'Start-Sleep -Milliseconds 2200') `
  -TimeoutSeconds 15 `
  -HeartbeatIntervalSeconds 1 `
  -OnHeartbeat { param($sec) $beats.Add([int]$sec) }
@{
  ExitCode = $res.ExitCode
  TimedOut = $res.TimedOut
  BeatCount = $beats.Count
  Beats = @($beats)
} | ConvertTo-Json -Compress
""")
        self.assertEqual(0, result['ExitCode'])
        self.assertFalse(result['TimedOut'])
        self.assertGreaterEqual(result['BeatCount'], 1)

    def test_default_streaming_runner_end_to_end_no_recursion(self):
        fake_scoop = self.root / 'fake-scoop.ps1'
        fake_scoop.write_text(
            "param([Parameter(ValueFromRemainingArguments=$true)][string[]]$Rest)\n"
            "$joined = ($Rest -join ' ')\n"
            "if ($joined -eq 'update') {\n"
            "  Write-Output 'Updating Scoop...'\n"
            "  Write-Output 'Scoop was updated successfully!'\n"
            "  exit 0\n"
            "}\n"
            "if ($joined -eq 'update *') {\n"
            "  Write-Output 'Updating 1 outdated app:'\n"
            "  Write-Output \"Updating 'demo' (1.0 -> 2.0)\"\n"
            "  Write-Output '  ████░░░░░░  40.0 MB / 100.0 MB'\n"
            "  Write-Output \"'demo' (2.0) was installed successfully!\"\n"
            "  exit 0\n"
            "}\n"
            "if ($joined -eq 'cleanup *') {\n"
            "  Write-Output 'Removing 7zip: 26.04'\n"
            "  [Console]::Error.WriteLine(\"无法移除项 C:\\fake\\7zip\\26.04\\Codecs: Access to the path 'C:\\fake\\7zip\\26.04\\Codecs' is denied.\")\n"
            "  exit 1\n"
            "}\n"
            "if ($joined -eq 'cache rm *') {\n"
            "  Write-Output 'Removing demo#1.0#abcdef.zip...'\n"
            "  Write-Output 'Deleted: 1 files, 12 MB'\n"
            "  exit 0\n"
            "}\n"
            "exit 0\n",
            encoding='utf-8-sig',
        )
        escaped = str(fake_scoop).replace("'", "''")
        result = self.run_ps(f"""
$statusLines = New-Object System.Collections.Generic.List[string]
$statusWriter = {{ param([AllowEmptyString()][string]$Line) $statusLines.Add($Line) }}
$psExe = Join-Path $env:SystemRoot 'System32\\WindowsPowerShell\\v1.0\\powershell.exe'
$res = Invoke-ToolboxPackageUpgrade -Mode 'scoop' -StatusWriter $statusWriter `
  -ScoopResolver {{ @{{ FilePath = $psExe; PrefixArgs = @(); ScriptPath = '{escaped}'; Kind = 'ps1' }} }} `
  -WingetResolver {{ $null }} `
  -HeldAppsResolver {{ @() }} `
  -ElevatedChecker {{ $false }} `
  -HeartbeatIntervalSeconds 5 `
  -MutexName ('Local\\Lat3ncyPkgE2E-' + [guid]::NewGuid().ToString('N'))
@{{
  Result = $res
  Lines  = @($statusLines)
}} | ConvertTo-Json -Depth 6 -Compress
""")
        res = result['Result']
        joined = '\n'.join(result['Lines'])
        self.assertTrue(res['Success'], joined)
        self.assertEqual(0, res['ExitCode'])
        self.assertEqual('updated', res['ScoopStatus'])
        self.assertEqual(1, len(res['ScoopUpdated']))
        self.assertEqual('warning', res['CleanupStatus'])
        self.assertIn('12 MB', res['CacheFreedSummary'])
        self.assertIn('[✓] demo', joined)
        self.assertIn('1.0 → 2.0', joined)
        self.assertIn('[████', joined)
        self.assertIn('12 MB', joined)
        self.assertNotIn('调用深度溢出', joined)
        self.assertNotIn('\ufffd', joined)

    def test_error_hints_and_unsuppressed_error_details(self):
        result = self.run_ps(r"""
$hints = @{
  h1603 = (Get-UpgradeErrorHint -Code '1603')
  h1602 = (Get-UpgradeErrorHint -Code '1602')
  h1618 = (Get-UpgradeErrorHint -Code '1618')
  h1223 = (Get-UpgradeErrorHint -Code '1223')
  hhash = (Get-UpgradeErrorHint -Code '-1978335215')
  hunk  = (Get-UpgradeErrorHint -Code '99999')
}

$lines = New-Object System.Collections.Generic.List[string]
$writer = { param([AllowEmptyString()][string]$Line) $lines.Add($Line) }
$runner = {
  param($FilePath, $Arguments, $TimeoutSeconds)
  $sig = ([IO.Path]::GetFileName($FilePath)) + ' ' + ($Arguments -join ' ')
  if ($sig -eq 'scoop.cmd update') {
    return @{ ExitCode = 0; TimedOut = $false; OutputLines = @('Scoop was updated successfully!'); ErrorText = '' }
  }
  if ($sig -eq 'scoop.cmd update *') {
    return @{
      ExitCode = 1
      TimedOut = $false
      OutputLines = @("Updating 'foo' (1.0 -> 2.0)", 'WARN Download failed: HTTP 403')
      ErrorText = 'Scoop fatal boom'
    }
  }
  if ($sig -eq 'scoop.cmd cleanup *') {
    return @{
      ExitCode = 1
      TimedOut = $false
      OutputLines = @('Removing 7zip: 26.04')
      ErrorText = "Access to the path 'C:\Users\Jie\scoop\apps\7zip\26.04\Codecs' is denied."
    }
  }
  if ($sig -eq 'scoop.cmd cache rm *') {
    return @{ ExitCode = 0; TimedOut = $false; OutputLines = @('Deleted: 0 files'); ErrorText = '' }
  }
  if ($sig -like 'winget.exe pin list*') {
    return @{ ExitCode = 0; TimedOut = $false; OutputLines = @(); ErrorText = '' }
  }
  if ($sig -like 'winget.exe upgrade --all*') {
    return @{
      ExitCode = -1978335188
      TimedOut = $false
      OutputLines = @(
        '(1/1) 已找到 OpenJDK [Microsoft.OpenJDK.25] 版本 25.0.5.103',
        '正在启动程序包卸载...',
        '卸载失败，退出代码为: 1603',
        '有关详细信息，请参见日志: C:\temp\winget.log'
      )
      ErrorText = 'Installer hash mismatch'
    }
  }
  return @{ ExitCode = 0; TimedOut = $false; OutputLines = @(); ErrorText = '' }
}
$res = Invoke-ToolboxPackageUpgrade -Mode 'all' -StatusWriter $writer -CommandRunner $runner `
  -ScoopResolver { @{ FilePath = 'scoop.cmd'; PrefixArgs = @(); Kind = 'cmd' } } `
  -WingetResolver { 'winget.exe' } `
  -HeldAppsResolver { @() } `
  -ElevatedChecker { $false } `
  -RetryMsi1603Interactive $false `
  -MutexName ('Local\Lat3ncyPkgErr-' + [guid]::NewGuid().ToString('N'))

$fallbackLines = New-Object System.Collections.Generic.List[string]
$fbWriter = { param([AllowEmptyString()][string]$Line) $fallbackLines.Add($Line) }
$fbRunner = {
  param($FilePath, $Arguments, $TimeoutSeconds)
  $sig = ([IO.Path]::GetFileName($FilePath)) + ' ' + ($Arguments -join ' ')
  if ($sig -like 'winget.exe upgrade --all*') {
    return @{ ExitCode = -1978335215; TimedOut = $false; OutputLines = @('unexpected winget crash'); ErrorText = 'boom detail' }
  }
  return @{ ExitCode = 0; TimedOut = $false; OutputLines = @(); ErrorText = '' }
}
$null = Invoke-ToolboxPackageUpgrade -Mode 'winget' -StatusWriter $fbWriter -CommandRunner $fbRunner `
  -WingetResolver { 'winget.exe' } `
  -MutexName ('Local\Lat3ncyPkgFb-' + [guid]::NewGuid().ToString('N'))

@{
  Hints = $hints
  Res = $res
  Lines = @($lines)
  FallbackLines = @($fallbackLines)
} | ConvertTo-Json -Depth 6 -Compress
""")
        h = result['Hints']
        self.assertIn('MSI 致命错误', h['h1603'])
        self.assertIn('取消', h['h1602'])
        self.assertIn('另一个安装程序', h['h1618'])
        self.assertIn('UAC', h['h1223'])
        self.assertIn('哈希', h['hhash'])
        self.assertEqual('', h['hunk'])

        joined = '\n'.join(result['Lines'])
        self.assertIn('Download failed: HTTP 403', joined)
        self.assertIn('Scoop fatal boom', joined)
        self.assertIn('7zip\\26.04\\Codecs', joined)
        self.assertIn('MSI 致命错误', joined)
        self.assertIn('C:\\temp\\winget.log', joined)
        self.assertIn('Installer hash mismatch', joined)

        fb = '\n'.join(result['FallbackLines'])
        self.assertIn('安装包哈希校验不匹配', fb)
        self.assertIn('boom detail', fb)

    def test_terminal_mode_launch_and_fallback(self):
        result = self.run_ps(r"""
$wtCaptured = $null
$wtInfo = Start-PackageUpgradeTerminal -TerminalScriptPath 'C:\repo\run-upgrade-terminal.ps1' `
  -WtResolver { 'C:\WindowsApps\wt.exe' } `
  -ShellResolver { 'C:\Program Files\PowerShell\7\pwsh.exe' } `
  -ProcessStarter { param($fp, $argList) $script:wtCaptured = @{ FilePath = $fp; Args = @($argList) } }

$conCaptured = $null
$conInfo = Start-PackageUpgradeTerminal -TerminalScriptPath 'C:\repo\run-upgrade-terminal.ps1' `
  -WtResolver { $null } `
  -ShellResolver { 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe' } `
  -ProcessStarter { param($fp, $argList) $script:conCaptured = @{ FilePath = $fp; Args = @($argList) } }

$termMutex = 'Local\Lat3ncyPkgTerm-' + [guid]::NewGuid().ToString('N')
$heldDuringLaunch = $false
$termRes = Invoke-ToolboxPackageUpgrade -Mode 'terminal' -MutexName $termMutex -TerminalLauncher {
  $m = [System.Threading.Mutex]::new($false, $termMutex)
  $got = $m.WaitOne(0)
  if ($got) { $m.ReleaseMutex() } else { $script:heldDuringLaunch = $true }
  $m.Dispose()
  return @{ Launched = $true; Launcher = 'wt' }
}

$busyMutex = 'Local\Lat3ncyPkgTermBusy-' + [guid]::NewGuid().ToString('N')
$acq = [System.Threading.ManualResetEventSlim]::new($false)
$rel = [System.Threading.ManualResetEventSlim]::new($false)
$ps = [powershell]::Create()
$null = $ps.AddScript({
  param($n, $a, $r)
  $m = [System.Threading.Mutex]::new($false, $n)
  $g = $m.WaitOne(0)
  try { $a.Set(); $null = $r.Wait(15000) } finally { if ($g) { $m.ReleaseMutex() }; $m.Dispose() }
}).AddArgument($busyMutex).AddArgument($acq).AddArgument($rel)
$handle = $ps.BeginInvoke()
$null = $acq.Wait(5000)
try {
  $busyRes = Invoke-ToolboxPackageUpgrade -Mode 'terminal' -MutexName $busyMutex -TerminalLauncher { throw 'SHOULD_NOT_LAUNCH' }
} finally {
  $rel.Set()
  $null = $ps.EndInvoke($handle)
  $ps.Dispose(); $acq.Dispose(); $rel.Dispose()
}

@{
  WtInfo = $wtInfo
  WtCaptured = $wtCaptured
  ConInfo = $conInfo
  ConCaptured = $conCaptured
  TermRes = $termRes
  HeldDuringLaunch = $heldDuringLaunch
  BusyRes = $busyRes
} | ConvertTo-Json -Depth 6 -Compress
""")
        self.assertEqual('wt', result['WtInfo']['Launcher'])
        wt_args = result['WtCaptured']['Args']
        self.assertEqual('new-tab', wt_args[0])
        self.assertEqual('--title', wt_args[1])
        self.assertIn('-File', wt_args)
        self.assertIn('C:\\repo\\run-upgrade-terminal.ps1', wt_args)

        self.assertEqual('console', result['ConInfo']['Launcher'])
        self.assertIn('-File', result['ConCaptured']['Args'])

        self.assertTrue(result['TermRes']['Success'])
        self.assertEqual('terminal', result['TermRes']['Mode'])
        self.assertFalse(result['HeldDuringLaunch'])

        self.assertFalse(result['BusyRes']['Success'])
        self.assertEqual(1, result['BusyRes']['ExitCode'])

    def test_autohotkey_auto_stop_update_and_restart(self):
        result = self.run_ps(r"""
function Run-AhkCase {
  param([bool]$CanUpdate, [int]$AhkExitCode)
  $ops = New-Object System.Collections.Generic.List[string]
  $calls = New-Object System.Collections.Generic.List[string]
  $runner = {
    param($FilePath, $Arguments, $TimeoutSeconds)
    $sig = ([IO.Path]::GetFileName($FilePath)) + ' ' + ($Arguments -join ' ')
    $calls.Add($sig)
    if ($sig -eq 'scoop.cmd update') {
      return @{ ExitCode = 0; TimedOut = $false; OutputLines = @('Scoop was updated successfully!'); ErrorText = '' }
    }
    if ($sig -eq 'scoop.cmd update *') {
      return @{
        ExitCode = 0
        TimedOut = $false
        OutputLines = @(
          'Updating 1 outdated app:',
          "Updating 'autohotkey' (2.0.34 -> 2.0.35)",
          'ERROR The following instances of "autohotkey" are still running.',
          'NPM(K) PM(M) WS(M) CPU(s) Id SI ProcessName',
          '13 6.79 15.43 2.98 816 1 AutoHotkey64',
          'Running process detected, skip updating.'
        )
        ErrorText = ''
      }
    }
    if ($sig -eq 'scoop.cmd update autohotkey') {
      if ($AhkExitCode -eq 0) {
        return @{ ExitCode = 0; TimedOut = $false; OutputLines = @("'autohotkey' (2.0.35) was installed successfully!"); ErrorText = '' }
      }
      return @{ ExitCode = $AhkExitCode; TimedOut = $false; OutputLines = @('ERROR Download failed'); ErrorText = '' }
    }
    return @{ ExitCode = 0; TimedOut = $false; OutputLines = @(); ErrorText = '' }
  }
  $ctrl = {
    param($op)
    $ops.Add($op)
    if ($op -eq 'stop') {
      return @{ CanUpdate = $CanUpdate; Stopped = $CanUpdate; Reason = $(if ($CanUpdate) { 'stopped' } else { 'foreign ahk' }) }
    }
    return @{ Started = $true; Message = 'PID: 999' }
  }
  $res = Invoke-ToolboxPackageUpgrade -Mode 'scoop' -CommandRunner $runner `
    -ScoopResolver { @{ FilePath = 'scoop.cmd'; PrefixArgs = @(); Kind = 'cmd' } } `
    -WingetResolver { $null } `
    -HeldAppsResolver { @() } `
    -ElevatedChecker { $false } `
    -AhkController $ctrl `
    -MutexName ('Local\Lat3ncyPkgAhk-' + [guid]::NewGuid().ToString('N'))
  return @{ Res = $res; Ops = @($ops); Calls = @($calls) }
}

@{
  Ok      = (Run-AhkCase -CanUpdate $true -AhkExitCode 0)
  Fail    = (Run-AhkCase -CanUpdate $true -AhkExitCode 1)
  Foreign = (Run-AhkCase -CanUpdate $false -AhkExitCode 0)
} | ConvertTo-Json -Depth 6 -Compress
""")
        ok = result['Ok']
        self.assertEqual(['stop', 'start'], ok['Ops'])
        self.assertIn('scoop.cmd update autohotkey', ok['Calls'])
        self.assertTrue(ok['Res']['Success'])
        self.assertEqual('updated', ok['Res']['ScoopStatus'])
        self.assertEqual(0, len(ok['Res']['ScoopSkipped']))
        self.assertEqual(1, len(ok['Res']['ScoopUpdated']))
        self.assertEqual('autohotkey', ok['Res']['ScoopUpdated'][0]['Name'])

        fail = result['Fail']
        self.assertEqual(['stop', 'start'], fail['Ops'])  # MUST still restart AHK in finally!
        self.assertFalse(fail['Res']['Success'])
        self.assertEqual('failed', fail['Res']['ScoopStatus'])

        foreign = result['Foreign']
        self.assertEqual(['stop'], foreign['Ops'])
        self.assertNotIn('scoop.cmd update autohotkey', foreign['Calls'])
        self.assertEqual(1, len(foreign['Res']['ScoopSkipped']))

    def test_winget_1603_interactive_retry(self):
        result = self.run_ps(r"""
function Run-RetryCase {
  param([bool]$Elevated)
  $calls = New-Object System.Collections.Generic.List[string]
  $runner = {
    param($FilePath, $Arguments, $TimeoutSeconds)
    $sig = ([IO.Path]::GetFileName($FilePath)) + ' ' + ($Arguments -join ' ')
    $calls.Add($sig)
    if ($sig -like 'winget.exe pin list*') {
      return @{ ExitCode = 0; TimedOut = $false; OutputLines = @(); ErrorText = '' }
    }
    if ($sig -like 'winget.exe upgrade --all*') {
      return @{
        ExitCode = -1978335188
        TimedOut = $false
        OutputLines = @(
          '(1/1) 已找到 OpenJDK 25 [Microsoft.OpenJDK.25] 版本 25.0.5.103',
          '正在启动程序包卸载...',
          '卸载失败，退出代码为: 1603'
        )
        ErrorText = ''
      }
    }
    if ($sig -eq 'winget.exe upgrade --id Microsoft.OpenJDK.25 --exact --accept-source-agreements --accept-package-agreements') {
      return @{ ExitCode = 0; TimedOut = $false; OutputLines = @('已成功安装'); ErrorText = '' }
    }
    return @{ ExitCode = 0; TimedOut = $false; OutputLines = @(); ErrorText = '' }
  }
  $res = Invoke-ToolboxPackageUpgrade -Mode 'winget' -CommandRunner $runner `
    -WingetResolver { 'winget.exe' } `
    -ElevatedChecker { $Elevated } `
    -MutexName ('Local\Lat3ncyPkgMsiRetry-' + [guid]::NewGuid().ToString('N'))
  return @{ Res = $res; Calls = @($calls) }
}

@{
  NonElevated = (Run-RetryCase -Elevated $false)
  Elevated    = (Run-RetryCase -Elevated $true)
} | ConvertTo-Json -Depth 6 -Compress
""")
        non_elev = result['NonElevated']
        expected_retry = 'winget.exe upgrade --id Microsoft.OpenJDK.25 --exact --accept-source-agreements --accept-package-agreements'
        self.assertIn(expected_retry, non_elev['Calls'])
        self.assertTrue(non_elev['Res']['Success'])
        self.assertEqual(0, non_elev['Res']['ExitCode'])
        self.assertEqual('updated', non_elev['Res']['WingetStatus'])
        self.assertEqual(0, len(non_elev['Res']['WingetFailed']))
        self.assertEqual(1, len(non_elev['Res']['WingetUpdated']))
        self.assertEqual('Microsoft.OpenJDK.25', non_elev['Res']['WingetUpdated'][0]['Id'])

        elev = result['Elevated']
        self.assertNotIn(expected_retry, elev['Calls'])
        self.assertFalse(elev['Res']['Success'])
        self.assertEqual('partial-failed', elev['Res']['WingetStatus'])


if __name__ == '__main__': unittest.main()
