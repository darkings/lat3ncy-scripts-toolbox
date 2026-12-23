using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Lat3ncyToolbox.Core.Audio;
using Lat3ncyToolbox.Core.Capture;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.Ops;
using Lat3ncyToolbox.Core.Rgb;
using Lat3ncyToolbox.Core.SystemInfra;
using Lat3ncyToolbox.Core.Theme;
using Lat3ncyToolbox.Core.Translate;
using Lat3ncyToolbox.CursorSizeHost;
using Xunit;

namespace Lat3ncyToolbox.Core.Tests;

public sealed class ToolboxCoreTests : IDisposable
{
    private readonly string _tempRoot;

    public ToolboxCoreTests()
    {
        string tempBase = RepoLocator.FindRepositoryRoot() is { } repo
            ? Path.Combine(repo, ".tmp")
            : Path.GetTempPath();
        _tempRoot = Path.Combine(tempBase, $"lat3ncy-xunit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void RepoLocator_CanonicalizationAndHashStability()
    {
        string h1 = RepoLocator.ComputeRepoHashHex(@"C:\Projects\My Tools\");
        string h2 = RepoLocator.ComputeRepoHashHex(@"c:\projects\my tools");
        Assert.Equal(h1, h2);
        Assert.Equal(16, h1.Length);
    }

    [Fact]
    public void AtomicFile_WriteReadBoundedAndSizeLimit()
    {
        string f = Path.Combine(_tempRoot, "atomic.txt");
        AtomicFile.WriteTextAtomic(f, "你好 Toolbox");
        Assert.Equal("你好 Toolbox", AtomicFile.ReadTextBounded(f));
        Assert.Throws<InvalidDataException>(() => AtomicFile.ReadBytesBounded(f, 4));
    }

    [Fact]
    public void TomlDocumentStore_PreservesCommentsBomAndLiteralPaths()
    {
        string sample = "# header\r\n[caffeine]\r\ncoffee_dir = \"%LOCALAPPDATA%\\coffee\" # inline note\r\n[wake]\r\ndisable_devices = true\r\nkeep = [\"*键盘*\", \"*Mouse*\"]\r\n";
        byte[] utf8Bom = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(sample)];
        var doc = TomlDocumentStore.Parse(utf8Bom, literalBackslashStrings: true);
        Assert.Equal(@"%LOCALAPPDATA%\coffee", doc.GetString("caffeine.coffee_dir"));
        Assert.True(doc.GetBool("wake.disable_devices"));
        Assert.Equal(2, doc.GetStringArray("wake.keep").Length);

        byte[] updated = TomlDocumentStore.RenderUpdates(utf8Bom, new Dictionary<string, object>
        {
            ["wake.disable_devices"] = false,
            ["wake.disable_timers"] = true
        }, literalBackslashStrings: true);

        Assert.True(updated[0] == 0xEF && updated[1] == 0xBB && updated[2] == 0xBF);
        string text = Encoding.UTF8.GetString(updated, 3, updated.Length - 3);
        Assert.Contains("# inline note", text);
        var doc2 = TomlDocumentStore.Parse(updated, literalBackslashStrings: true);
        Assert.False(doc2.GetBool("wake.disable_devices"));
        Assert.True(doc2.GetBool("wake.disable_timers"));
    }

    [Fact]
    public void ControlsStore_CanonicalizesAmpersandAndForwardsUnknownKeys()
    {
        Assert.Equal("~CapsLock & s", ControlsStore.CanonicalizeBinding("~CapsLock&s"));
        Assert.Equal("~CapsLock & Esc", ControlsStore.CanonicalizeBinding("  ~CapsLock   &   Escape "));
        Assert.Throws<ArgumentException>(() => ControlsStore.CanonicalizeBinding("~CapsLock & ^s"));

        string fakeRepo = Path.Combine(_tempRoot, "repo-controls");
        Directory.CreateDirectory(fakeRepo);
        AtomicFile.WriteTextAtomic(ControlsStore.GetControlsPath(fakeRepo),
            "{\"version\":1,\"module_audio_enabled\":false,\"future_unknown_key\":true}");
        Assert.False(ControlsStore.IsModuleEnabled(fakeRepo, "audio"));
        Assert.True(ControlsStore.IsModuleEnabled(fakeRepo, "theme"));
    }

    [Fact]
    public void CredentialStore_DpapiEncryptDecryptRoundtrip()
    {
        string vault = Path.Combine(_tempRoot, "creds.dpapi");
        CredentialStore.SetSecret("tencent.secret_key", "s3cr3t-value-测试", vault);
        byte[] cipher = File.ReadAllBytes(vault);
        Assert.DoesNotContain("s3cr3t-value", Encoding.UTF8.GetString(cipher));
        Assert.Equal("s3cr3t-value-测试", CredentialStore.ResolveSecret("tencent.secret_key", null, vault));
    }

    [Fact]
    public void SunScheduleCalculator_OfflineNoaaMathShanghai()
    {
        var tz = TimeZoneInfo.CreateCustomTimeZone("CST", TimeSpan.FromHours(8), "CST", "CST");
        var res = SunScheduleCalculator.ComputeNoaaLocal(new DateOnly(2026, 6, 21), 31.2304, 121.4737, tz);
        Assert.NotNull(res);
        Assert.InRange(res!.Value.Sunrise.Hour, 4, 5);
        Assert.InRange(res.Value.Sunset.Hour, 18, 19);
    }

    [Fact]
    public void CursorSchemeService_PreservesThemeEncodings()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var roles = new Dictionary<string, string> { ["Arrow"] = @"C:\Cursors\arrow.cur" };

        foreach (var (name, enc, withBom) in new (string, Encoding, bool)[]
        {
            ("utf16", new UnicodeEncoding(false, true), true),
            ("utf8bom", new UTF8Encoding(true), true),
            ("ansi", Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.ANSICodePage), false)
        })
        {
            string file = Path.Combine(_tempRoot, $"{name}.theme");
            string content = "[Theme]\r\nDisplayName=中文主题\r\n[Control Panel\\Cursors]\r\nArrow=old.cur\r\nDefaultValue=Old\r\n";
            byte[] pre = withBom ? enc.GetPreamble() : [];
            byte[] body = enc.GetBytes(content);
            File.WriteAllBytes(file, [.. pre, .. body]);

            Assert.True(CursorSchemeService.SyncThemeFileCursors(file, roles, "Cursor Concept 3 Light"), $"{name} sync failed");
            byte[] after = File.ReadAllBytes(file);
            var (detEnc, detPre) = CursorSchemeService.DetectThemeEncoding(after);
            Assert.Equal(pre.Length, detPre);
            string decoded = detEnc.GetString(after, detPre, after.Length - detPre);
            Assert.Contains("DisplayName=中文主题", decoded);
            Assert.Contains(@"Arrow=C:\Cursors\arrow.cur", decoded);
        }
    }

    [Fact]
    public void CaptureService_TemplateSanitizationAndAtomicUniqueCopy()
    {
        string rendered = CaptureService.RenderDestinationName("{mode}-{name}-bad:name*", CaptureMode.Screenshot, @"C:\src\shot.png");
        Assert.EndsWith(".png", rendered);
        Assert.DoesNotContain(":", rendered);
        Assert.DoesNotContain("*", rendered);

        string src = Path.Combine(_tempRoot, "shot.png");
        File.WriteAllText(src, "png-bytes");
        string dstDir = Path.Combine(_tempRoot, "extra");
        string p1 = CaptureService.CopyToExtraDirectoryAtomic(src, dstDir, "fixed", CaptureMode.Screenshot);
        string p2 = CaptureService.CopyToExtraDirectoryAtomic(src, dstDir, "fixed", CaptureMode.Screenshot);
        Assert.NotEqual(p1, p2);
        Assert.True(File.Exists(p1) && File.Exists(p2));
    }

    [Fact]
    public async Task TranslationEngine_DirectionIdentityAndDisabledGate()
    {
        string fakeRepo = Path.Combine(_tempRoot, "repo-tr");
        Directory.CreateDirectory(fakeRepo);
        var engine = new TranslationEngine(fakeRepo);

        var (s1, t1) = TranslationEngine.ResolveDirection("你好世界", "auto", "auto");
        Assert.Equal(("zh", "en"), (s1, t1));

        var (s2, t2) = TranslationEngine.ResolveDirection("Hello World", "auto", "auto");
        Assert.Equal(("en", "zh"), (s2, t2));

        var sameLang = await engine.TranslateAsync("Hello World", "en", "en");
        Assert.True(sameLang.Ok);
        Assert.Equal("identity", sameLang.Engine);
        Assert.Equal("Hello World", sameLang.Text);

        var digits = await engine.TranslateAsync("12345-67890");
        Assert.True(digits.Ok);
        Assert.Equal("identity", digits.Engine);
    }

    [Fact]
    public void WatchdogService_HeartbeatFreshnessAndPidReuseDetection()
    {
        string fakeRepo = Path.Combine(_tempRoot, "repo-wd");
        Directory.CreateDirectory(fakeRepo);
        var wd = new WatchdogService(fakeRepo);
        string hb = Path.Combine(_tempRoot, "pp-status.json");

        long myFt = ProcessIdentity.GetCurrentProcessCreationFileTime();
        AtomicFile.WriteTextAtomic(hb, JsonSerializer.Serialize(new
        {
            version = 2,
            pid = Environment.ProcessId,
            creationFileTimeUtc = myFt,
            updatedUtc = DateTimeOffset.UtcNow.ToString("O")
        }));
        Assert.Equal("running", wd.CheckPowerPolicyHeartbeat(hb).State);

        AtomicFile.WriteTextAtomic(hb, JsonSerializer.Serialize(new
        {
            version = 2,
            pid = Environment.ProcessId,
            creationFileTimeUtc = myFt + 12345,
            updatedUtc = DateTimeOffset.UtcNow.ToString("O")
        }));
        Assert.Equal("pid_reused", wd.CheckPowerPolicyHeartbeat(hb).Detail);
    }

    [Fact]
    public void WatchdogService_MutexNamesMatchAhkFnv1aContract_AndDetectActiveMutexes()
    {
        const string sampleRepo = @"C:\Users\Example\Projects\lat3ncy-scripts-toolbox";
        string expectedHash = RepoLocator.ComputeFnv1a32(sampleRepo).ToString("x8");
        string actualHash = RepoLocator.ComputeInstanceHashHex(sampleRepo + "\\");
        Assert.Equal(8, actualHash.Length);
        Assert.Equal(expectedHash, actualHash);

        string fakeRepo = Path.Combine(_tempRoot, "wd-mutex-repo-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(fakeRepo);
        var wd = new WatchdogService(fakeRepo);
        Assert.StartsWith(@"Local\Lat3ncyToolboxInstance-", wd.AhkInstanceMutexName);
        Assert.EndsWith("-Deployment", wd.DeployLeaseMutexName);
        Assert.False(wd.IsAhkRunning());
        Assert.False(wd.IsDeployLeaseHeld());

        using (var ahkMutex = new Mutex(false, wd.AhkInstanceMutexName))
        {
            Assert.True(wd.IsAhkRunning());
            GC.KeepAlive(ahkMutex);
        }
        Assert.False(wd.IsAhkRunning());

        // Hold deploy lease on a dedicated background thread so WaitOne(0) on test thread sees it locked.
        using var heldEvent = new ManualResetEventSlim(false);
        using var releaseEvent = new ManualResetEventSlim(false);
        var holder = new Thread(() =>
        {
            using var deployMutex = new Mutex(true, wd.DeployLeaseMutexName, out bool created);
            if (created)
            {
                heldEvent.Set();
                releaseEvent.Wait(TimeSpan.FromSeconds(5));
                deployMutex.ReleaseMutex();
            }
            else
            {
                heldEvent.Set();
            }
        });
        holder.Start();
        try
        {
            Assert.True(heldEvent.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(wd.IsDeployLeaseHeld());
        }
        finally
        {
            releaseEvent.Set();
            holder.Join(TimeSpan.FromSeconds(5));
        }
        Assert.False(wd.IsDeployLeaseHeld());
    }

    [Fact]
    public void AudioSwitcherService_KeywordAndExclusionMatching()
    {
        var devices = new[]
        {
            new AudioDeviceInfo("1", "耳机 (Jie's AirPods Hands-Free AG Audio)", false, 1),
            new AudioDeviceInfo("2", "耳机 (Jie's AirPods 立体声)", false, 1),
            new AudioDeviceInfo("3", "G27Q2 (NVIDIA High Definition Audio)", true, 1)
        };
        var hit = AudioSwitcherService.FindMatch(devices, ["AirPods"], ["Hands-Free"]);
        Assert.Equal("2", hit?.Id);
    }

    [Fact]
    public void ShakeDetector_TriggersOnShakeAndRejectsLinearFlick()
    {
        var d = new ShakeDetector();
        bool linearTriggered = false;
        for (int i = 0; i < 20; i++)
            if (d.ObserveDelta(25, 2, i * 16L, false, false)) linearTriggered = true;
        Assert.False(linearTriggered);

        d.Reset();
        bool shakeTriggered = false;
        for (int i = 0; i < 24; i++)
        {
            double dx = (i % 4 < 2) ? 45.0 : -45.0;
            if (d.ObserveDelta(dx, 2.0, 1000 + i * 18L, false, false)) { shakeTriggered = true; break; }
        }
        Assert.True(shakeTriggered);
    }

    [Fact]
    public void ProcessIdentity_QuoteCommandLineArgHandlesTrailingBackslashAndQuotes()
    {
        string q = ProcessIdentity.QuoteCommandLineArg(@"C:\My Dir\");
        Assert.Equal("\"C:\\My Dir\\\\\"", q);
    }

    [Fact]
    public void MaintenanceCenterService_SnapshotNormalizationAndCancelGating()
    {
        string repo = Path.Combine(_tempRoot, "maint-repo");
        string stateDir = Path.Combine(repo, ".toolbox-state");
        Directory.CreateDirectory(stateDir);
        var idle = MaintenanceCenterService.GetState(repo);
        Assert.Equal("idle", idle.Stage);
        Assert.False(idle.Cancellable);

        var ex = Assert.Throws<InvalidOperationException>(() => MaintenanceCenterService.RequestCancelJson(repo));
        Assert.Equal("stage_not_cancellable", ex.Message);

        File.WriteAllText(Path.Combine(stateDir, "maintenance-progress.json"),
            "{\"Version\":1,\"Stage\":\"build\",\"Result\":\"running\",\"UpdatedUtc\":\"2026-12-18T00:00:00Z\",\"Failure\":\"build_failed\"}");
        var running = MaintenanceCenterService.GetState(repo);
        Assert.Equal("build", running.Stage);
        Assert.True(running.Cancellable);
        Assert.Equal("build_failed", running.Failure);

        string cancelJson = MaintenanceCenterService.RequestCancelJson(repo);
        Assert.Contains("\"cancelled_stage\":\"build\"", cancelJson);
        Assert.True(File.Exists(Path.Combine(stateDir, "maintenance-cancel.flag")));
    }

    [Fact]
    public void CaptureActivityService_ReceiptSnapshotAndRecordingState()
    {
        string repo = Path.Combine(_tempRoot, "cap-repo");
        string stateDir = Path.Combine(repo, ".toolbox-state");
        Directory.CreateDirectory(stateDir);
        string img = Path.Combine(repo, "shot.png");
        File.WriteAllBytes(img, [0x89, 0x50, 0x4E, 0x47]);
        var now = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
        string tok = "0123456789abcdef0123456789abcdef";
        File.WriteAllText(Path.Combine(stateDir, "capture-screenshot.json"),
            $"{{\"version\":1,\"id\":\"{tok}\",\"mode\":\"Screenshot\",\"deadlineUtc\":\"2026-12-18T10:05:00Z\"}}");
        File.WriteAllText(Path.Combine(stateDir, "capture-result-screenshot.json"),
            JsonSerializer.Serialize(new
            {
                version = 1, id = tok, mode = "Screenshot", state = "completed", reason = "none",
                clipboard = "success", extra_copy = "off", updated_utc = "2026-12-18T09:59:55Z", file_path = img
            }));
        string snap = CaptureActivityService.GetSnapshotJson(repo, now);
        Assert.Contains("\"state\":\"completed\"", snap);
        Assert.Contains("\"has_file\":true", snap);
        Assert.DoesNotContain("shot.png", snap);
        Assert.Equal("idle", CaptureActivityService.GetRecordingState(repo, now));
    }

    [Fact]
    public void CredentialsBridgeService_SavesToDpapiClearsTomlAndValidatesPairs()
    {
        string repo = Path.Combine(_tempRoot, "cred-repo");
        string cfgDir = Path.Combine(repo, "tools", "translate");
        Directory.CreateDirectory(cfgDir);
        string cfgPath = Path.Combine(cfgDir, "config.toml");
        string vault = Path.Combine(repo, "vault.dpapi");
        File.WriteAllText(cfgPath, "# keep\n[tencent]\nsecret_id = \"\"\nsecret_key = \"\"\nprefer_config_credentials = false\n");

        using var snapDoc = JsonDocument.Parse(CredentialsBridgeService.GetSnapshotJson(repo, vault));
        string rev = snapDoc.RootElement.GetProperty("revision").GetString()!;

        var ex = Assert.Throws<InvalidOperationException>(() =>
            CredentialsBridgeService.ApplyRequestJson(repo, new { provider = "tencent", revision = rev, changes = new { secret_id = "ONLY_ID" } }, vault));
        Assert.Equal("invalid_credentials_pair", ex.Message);

        using var savedDoc = JsonDocument.Parse(CredentialsBridgeService.ApplyRequestJson(repo,
            new { provider = "tencent", revision = rev, changes = new { secret_id = "ID_1", secret_key = "KEY_2" } }, vault));
        var fields = savedDoc.RootElement.GetProperty("providers")[0].GetProperty("fields");
        Assert.Equal("dpapi", fields[0].GetProperty("source").GetString());
        string afterToml = File.ReadAllText(cfgPath);
        Assert.DoesNotContain("ID_1", afterToml);
        Assert.DoesNotContain("KEY_2", afterToml);
        Assert.Contains("# keep", afterToml);

        string rev2 = savedDoc.RootElement.GetProperty("revision").GetString()!;
        using var clearedDoc = JsonDocument.Parse(CredentialsBridgeService.ApplyRequestJson(repo,
            new { provider = "tencent", revision = rev2, clear = true }, vault));
        Assert.Empty(CredentialStore.LoadAll(vault));
    }

    [Fact]
    public void ReloadCoordinatorService_SubmitsBlocksBusyAndReconcilesCompleted()
    {
        string repo = Path.Combine(_tempRoot, "reload-repo");
        string stateDir = Path.Combine(repo, ".toolbox-state");
        string themeDir = Path.Combine(repo, "tools", "theme-scheduler");
        Directory.CreateDirectory(stateDir);
        Directory.CreateDirectory(themeDir);
        byte[] cfgBytes = Encoding.UTF8.GetBytes("[schedule]\n");
        File.WriteAllBytes(Path.Combine(themeDir, "config.toml"), cfgBytes);
        string cfgRev = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(cfgBytes)).ToLowerInvariant();
        File.WriteAllText(Path.Combine(stateDir, "reload-pending.json"), $"{{\"theme\":\"{cfgRev}\"}}");

        using var reqDoc = JsonDocument.Parse(ReloadCoordinatorService.ApplyRequestJson(repo, new { action = "reload" }));
        string reqId = reqDoc.RootElement.GetProperty("id").GetString()!;
        Assert.Equal(32, reqId.Length);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            ReloadCoordinatorService.ApplyRequestJson(repo, new { action = "reload" }));
        Assert.Equal("reload_busy", ex.Message);

        File.WriteAllText(Path.Combine(stateDir, "reload-result.json"),
            $"{{\"id\":\"{reqId}\",\"status\":\"completed\",\"completed\":\"theme\",\"failed\":\"\"}}");
        using var snapAfter = JsonDocument.Parse(ReloadCoordinatorService.GetSnapshotJson(repo));
        Assert.Equal(0, snapAfter.RootElement.GetProperty("pending").GetArrayLength());
    }

    [Fact]
    public void PreferencesBridgeService_SaveSparseSectionResetAndRevisionConflict()
    {
        string repo = Path.Combine(_tempRoot, "prefs-repo");
        Directory.CreateDirectory(Path.Combine(repo, "tools", "translate"));
        Directory.CreateDirectory(Path.Combine(repo, "tools", "tts"));
        File.WriteAllText(Path.Combine(repo, "tools", "translate", "config.toml"), "engine = \"tencent\"\ntarget_language = \"auto\"\n");
        File.WriteAllText(Path.Combine(repo, "tools", "tts", "config.toml"), "engine = \"auto\"\nrate = \"+0%\"\n");

        using var snap = JsonDocument.Parse(PreferencesBridgeService.GetSnapshotJson(repo));
        string rev = snap.RootElement.GetProperty("revision").GetString()!;
        string baseRev = snap.RootElement.GetProperty("base_revision").GetString()!;

        using var saved = JsonDocument.Parse(PreferencesBridgeService.ApplyRequestJson(repo, new
        {
            revision = rev,
            changes = new { translate = new { target_language = "en" }, tts = new { rate = "+5%" } }
        }));
        Assert.Equal("en", saved.RootElement.GetProperty("values").GetProperty("translate").GetProperty("target_language").GetString());
        string rev2 = saved.RootElement.GetProperty("revision").GetString()!;

        using var reset = JsonDocument.Parse(PreferencesBridgeService.ApplyRequestJson(repo, new
        {
            revision = rev2,
            changes = new { },
            reset_section = "translate",
            base_revision = baseRev
        }));
        Assert.Equal("auto", reset.RootElement.GetProperty("values").GetProperty("translate").GetProperty("target_language").GetString());
        Assert.Equal("+5%", reset.RootElement.GetProperty("values").GetProperty("tts").GetProperty("rate").GetString());
    }

    [Fact]
    public void ControlsBridgeService_ParsesShortcutsDetectsConflictsAndSavesAtomically()
    {
        string repo = Path.Combine(_tempRoot, "ctrl-repo");
        Directory.CreateDirectory(Path.Combine(repo, "ahk"));
        string realRepo = RepoLocator.FindRepositoryRoot()!;
        File.Copy(Path.Combine(realRepo, "ahk", "shortcuts.ahk"), Path.Combine(repo, "ahk", "shortcuts.ahk"));

        using var snap = JsonDocument.Parse(ControlsBridgeService.GetSnapshotJson(repo));
        string rev = snap.RootElement.GetProperty("revision").GetString()!;
        Assert.True(snap.RootElement.GetProperty("values").GetProperty("module_theme_enabled").GetBoolean());

        using var saved = JsonDocument.Parse(ControlsBridgeService.ApplyRequestJson(repo, new
        {
            revision = rev,
            changes = new { module_theme_enabled = false }
        }));
        Assert.False(saved.RootElement.GetProperty("values").GetProperty("module_theme_enabled").GetBoolean());

        string rev2 = saved.RootElement.GetProperty("revision").GetString()!;
        var ex = Assert.Throws<InvalidOperationException>(() =>
            ControlsBridgeService.ApplyRequestJson(repo, new
            {
                revision = rev2,
                changes = new { binding_TranslateSelectedText = "~CapsLock & s" }
            }));
        Assert.Equal("hotkey_conflict_SpeakSelectedText_TranslateSelectedText", ex.Message);
    }

    [Fact]
    public void ConfigurationBridgeService_ValidatesWritesTomlAndMarksReloadPending()
    {
        string repo = Path.Combine(_tempRoot, "cfg-repo");
        string themeDir = Path.Combine(repo, "tools", "theme-scheduler");
        Directory.CreateDirectory(themeDir);
        File.WriteAllText(Path.Combine(themeDir, "config.toml"), "# header\n[schedule]\nfixed_light_time = \"07:00\"\n");

        using var snap = JsonDocument.Parse(ConfigurationBridgeService.GetSnapshotJson(repo, "theme"));
        string rev = snap.RootElement.GetProperty("revision").GetString()!;

        var ex = Assert.Throws<InvalidOperationException>(() =>
            ConfigurationBridgeService.ApplyRequestJson(repo, "theme", new
            {
                revision = rev,
                changes = new Dictionary<string, object> { ["schedule.fixed_light_time"] = "25:99" }
            }));
        Assert.Equal("invalid_schedule.fixed_light_time", ex.Message);

        using var saved = JsonDocument.Parse(ConfigurationBridgeService.ApplyRequestJson(repo, "theme", new
        {
            revision = rev,
            changes = new Dictionary<string, object> { ["schedule.fixed_light_time"] = "08:15" }
        }));
        Assert.Contains("08:15", File.ReadAllText(Path.Combine(themeDir, "config.toml")));
        using var reloadSnap = JsonDocument.Parse(ReloadCoordinatorService.GetSnapshotJson(repo));
        Assert.Equal(1, reloadSnap.RootElement.GetProperty("pending").GetArrayLength());
    }

    [Fact]
    public void SettingsSearchCatalogService_AndStatusBridgeServiceContracts()
    {
        using var cat = JsonDocument.Parse(SettingsSearchCatalogService.GetCatalogJson());
        Assert.Equal("ok", cat.RootElement.GetProperty("status").GetString());
        Assert.True(cat.RootElement.GetProperty("items").GetArrayLength() >= 100);

        string realRepo = RepoLocator.FindRepositoryRoot()!;
        using var st = JsonDocument.Parse(StatusBridgeService.GetStatusJson(realRepo, Environment.ProcessId));
        Assert.Equal("ok", st.RootElement.GetProperty("status").GetString());
        Assert.Equal(5, st.RootElement.GetProperty("components").GetArrayLength());
        Assert.Equal(40, st.RootElement.GetProperty("commit").GetString()!.Length);
    }

    [Fact]
    public async Task CaptureService_SessionCorrelatedWatchWritesReceipt()
    {
        string repo = Path.Combine(_tempRoot, "cap-watch-repo");
        string watchDir = Path.Combine(repo, "watch");
        string extraDir = Path.Combine(repo, "extra");
        string stateDir = Path.Combine(repo, ".toolbox-state");
        Directory.CreateDirectory(watchDir);
        Directory.CreateDirectory(stateDir);
        string tok = "fedcba9876543210fedcba9876543210";
        var started = DateTimeOffset.UtcNow;
        var deadline = started.AddSeconds(10);
        File.WriteAllText(Path.Combine(stateDir, "capture-screenshot.json"),
            JsonSerializer.Serialize(new
            {
                version = 1,
                id = tok,
                mode = "Screenshot",
                startedUtc = started.ToString("O"),
                deadlineUtc = deadline.ToString("O"),
                options = new
                {
                    CopyToClipboard = false,
                    ExtraDirectory = extraDir,
                    NameTemplate = "{mode}-{guid8}",
                    AfterAction = "none"
                }
            }));

        var svc = new CaptureService(repo);
        var watchTask = svc.WatchAndProcessAsync(CaptureMode.Screenshot, watchDir, sessionId: tok);
        await Task.Delay(150);
        File.WriteAllBytes(Path.Combine(watchDir, "shot.png"), [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A]);
        var outcome = await watchTask;
        Assert.Equal("completed", outcome.State);
        Assert.Equal("success", outcome.ExtraCopy);
        Assert.False(string.IsNullOrEmpty(outcome.ExtraPath));

        string snap = CaptureActivityService.GetSnapshotJson(repo);
        Assert.Contains("\"state\":\"completed\"", snap);
        Assert.Contains("\"has_file\":true", snap);
    }

    [Fact]
    public void SceneProfileService_AppliesScenesPreservesCapsLockAndRestores()
    {
        string repo = Path.Combine(_tempRoot, "scene-repo");
        Directory.CreateDirectory(Path.Combine(repo, "ahk"));
        string realRepo = RepoLocator.FindRepositoryRoot()!;
        File.Copy(Path.Combine(realRepo, "ahk", "shortcuts.ahk"), Path.Combine(repo, "ahk", "shortcuts.ahk"));

        using var before = JsonDocument.Parse(ControlsBridgeService.GetSnapshotJson(repo));
        Assert.True(before.RootElement.GetProperty("values").GetProperty("feature_FindMouse_enabled").GetBoolean());

        using var gaming = JsonDocument.Parse(SceneProfileService.ApplySceneJson(repo, "gaming"));
        Assert.Equal("gaming", gaming.RootElement.GetProperty("active").GetString());
        Assert.True(gaming.RootElement.GetProperty("can_restore").GetBoolean());

        using var afterGaming = JsonDocument.Parse(ControlsBridgeService.GetSnapshotJson(repo));
        var gv = afterGaming.RootElement.GetProperty("values");
        Assert.False(gv.GetProperty("feature_FindMouse_enabled").GetBoolean());
        Assert.True(gv.GetProperty("feature_CapsLockIme_enabled").GetBoolean());
        Assert.True(gv.GetProperty("feature_AudioSwitcher_enabled").GetBoolean());

        SceneProfileService.ApplySceneJson(repo, "presentation");
        using var restored = JsonDocument.Parse(SceneProfileService.RestoreJson(repo));
        Assert.Equal("", restored.RootElement.GetProperty("active").GetString());
        Assert.False(restored.RootElement.GetProperty("can_restore").GetBoolean());

        using var afterRestore = JsonDocument.Parse(ControlsBridgeService.GetSnapshotJson(repo));
        Assert.True(afterRestore.RootElement.GetProperty("values").GetProperty("feature_FindMouse_enabled").GetBoolean());
    }

    [Fact]
    public void TranslationHistoryService_OptInBoundedDeduplicatesAndExportsMarkdown()
    {
        string store = Path.Combine(_tempRoot, "trans-hist.json");
        Assert.False(TranslationHistoryService.IsEnabled(store));
        Assert.False(TranslationHistoryService.TryRecord("hello", "你好", store));

        TranslationHistoryService.SetEnabled(true, store);
        Assert.True(TranslationHistoryService.TryRecord("hello", "你好", store));
        Assert.True(TranslationHistoryService.TryRecord("hello", "你好", store));
        Assert.Single(TranslationHistoryService.Load(store).Entries);

        string exportDir = Path.Combine(_tempRoot, "md-export");
        string mdPath = TranslationHistoryService.ExportMarkdownFile("hello", "你好", exportDir);
        Assert.True(File.Exists(mdPath));
        string md = File.ReadAllText(mdPath);
        Assert.Contains("## 原文", md);
        Assert.Contains("hello", md);
        Assert.Contains("## 译文", md);
        Assert.Contains("你好", md);

        TranslationHistoryService.Clear(store);
        Assert.Empty(TranslationHistoryService.Load(store).Entries);
    }

    [Fact]
    public void CredentialsBridgeService_OpenAiDpapiRoundtrip()
    {
        string repo = Path.Combine(_tempRoot, "openai-cred-repo");
        string transDir = Path.Combine(repo, "tools", "translate");
        Directory.CreateDirectory(transDir);
        File.WriteAllText(Path.Combine(transDir, "config.toml"), "[openai]\nbase_url = \"\"\nmodel = \"translategemma\"\n");
        string vault = Path.Combine(_tempRoot, "openai.dpapi");

        using var snap = JsonDocument.Parse(CredentialsBridgeService.GetSnapshotJson(repo, vault));
        string rev = snap.RootElement.GetProperty("revision").GetString()!;
        var providers = snap.RootElement.GetProperty("providers").EnumerateArray().ToArray();
        Assert.Contains(providers, p => p.GetProperty("id").GetString() == "openai");

        using var saved = JsonDocument.Parse(CredentialsBridgeService.ApplyRequestJson(repo, new
        {
            provider = "openai",
            revision = rev,
            changes = new { api_key = "sk-test-12345" }
        }, vault));
        var openaiAfterSave = saved.RootElement.GetProperty("providers").EnumerateArray().Single(p => p.GetProperty("id").GetString() == "openai");
        Assert.Equal("dpapi", openaiAfterSave.GetProperty("fields")[0].GetProperty("source").GetString());
        Assert.DoesNotContain("sk-test-12345", File.ReadAllText(Path.Combine(transDir, "config.toml")));

        string rev2 = saved.RootElement.GetProperty("revision").GetString()!;
        using var cleared = JsonDocument.Parse(CredentialsBridgeService.ApplyRequestJson(repo, new
        {
            provider = "openai",
            revision = rev2,
            clear = true
        }, vault));
        Assert.DoesNotContain("openai.api_key", CredentialStore.LoadAll(vault).Keys);
    }

    [Fact]
    public async Task TranslationEngine_RunPromptAndTestProviderFailClosedWhenUnconfigured()
    {
        string repo = Path.Combine(_tempRoot, "trans-probe-repo");
        string transDir = Path.Combine(repo, "tools", "translate");
        Directory.CreateDirectory(transDir);
        File.WriteAllText(Path.Combine(transDir, "config.toml"), "[openai]\nbase_url = \"\"\nmodel = \"translategemma\"\n");
        string vault = Path.Combine(_tempRoot, "empty.dpapi");

        var engine = new TranslationEngine(repo, vaultPathOverride: vault);
        var (okPrompt, msgPrompt) = await engine.RunPromptActionAsync("hello world", "polish");
        Assert.False(okPrompt);
        Assert.Contains("openai.base_url", msgPrompt);

        var (okAli, msgAli) = await engine.TestProviderAsync("aliyun");
        Assert.False(okAli);
        Assert.Contains("密钥", msgAli);
        Assert.Null(CredentialStore.ResolveSecret("tencent.secret_id", "TEMP", vault, allowEnvFallback: false));
    }

    [Fact]
    public void WatchdogService_FindAutoHotkeyV2ReturnsNullOrExistingExecutable()
    {
        string repo = RepoLocator.FindRepositoryRoot()!;
        var wd = new WatchdogService(repo);
        string? found = wd.FindAutoHotkeyV2();
        Assert.True(found == null || File.Exists(found));
    }

    [Fact]
    public void TomlDocumentStore_RoundTripsUnicodeSymbolsEscapesAndIsolatesArrayTables()
    {
        string raw = "[capture]\nname = \"截图+备份&a<b>c\"\nlegacy = \"\\u4E2D\\u6587\\U0001F600\"\n[[items]]\nname = \"should_not_leak\"\n[after]\nflag = true\n";
        var doc = TomlDocumentStore.Parse(Encoding.UTF8.GetBytes(raw));
        Assert.Equal("截图+备份&a<b>c", doc.GetString("capture.name"));
        Assert.Equal("中文😀", doc.GetString("capture.legacy"));
        Assert.DoesNotContain("items.name", doc.Entries.Keys);
        Assert.True(doc.GetBool("after.flag"));

        byte[] updated = TomlDocumentStore.RenderUpdates(Encoding.UTF8.GetBytes(raw), new Dictionary<string, object>
        {
            ["capture.name"] = "路径/中文+测试&1<2>3"
        });
        string rendered = Encoding.UTF8.GetString(updated);
        Assert.Contains("name = \"路径/中文+测试&1<2>3\"", rendered);
        var doc2 = TomlDocumentStore.Parse(updated);
        Assert.Equal("路径/中文+测试&1<2>3", doc2.GetString("capture.name"));

        Assert.Throws<ArgumentException>(() => TomlDocumentStore.SerializeValue("bad\"quote", literalBackslashStrings: true));
    }

    [Fact]
    public async Task TranslationEngine_StrictlyHonorsFallbackFalseProjectIdAndEmptyChoices()
    {
        string repo = Path.Combine(_tempRoot, "trans-strict-repo");
        string transDir = Path.Combine(repo, "tools", "translate");
        Directory.CreateDirectory(transDir);
        string vault = Path.Combine(_tempRoot, "trans-strict.dpapi");
        File.WriteAllText(Path.Combine(transDir, "config.toml"),
            "engine = \"tencent\"\nfallback_without_credentials = false\nfallback_on_auth_error = false\ntimeout_s = 2\n[tencent]\nproject_id = 42\n[openai]\nbase_url = \"http://127.0.0.1:9/v1\"\nmodel = \"test\"\n");

        int calls = 0;
        string lastBody = "";
        var handler = new StubHttpHandler(req =>
        {
            calls++;
            lastBody = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "";
            if (req.RequestUri!.AbsoluteUri.Contains("chat/completions"))
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"choices\":[]}", Encoding.UTF8, "application/json") };
            if (req.RequestUri.AbsoluteUri.Contains("tmt.tencentcloudapi.com"))
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"Response\":{\"Error\":{\"Code\":\"AuthFailure.SignatureFailure\"}}}", Encoding.UTF8, "application/json")
                };
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("[[[\"fallback\"]]]", Encoding.UTF8, "application/json") };
        });
        using var http = new HttpClient(handler);
        var engine = new TranslationEngine(repo, httpClient: http, vaultPathOverride: vault);

        var missing = await engine.TranslateAsync("hello world", "en", "zh");
        Assert.False(missing.Ok);
        Assert.Equal("credentials_missing", missing.ErrorCode);
        Assert.Equal(0, calls);

        CredentialStore.SetSecret("tencent.secret_id", "id-test", vault);
        CredentialStore.SetSecret("tencent.secret_key", "key-test", vault);
        var authFail = await engine.TranslateAsync("hello world", "en", "zh");
        Assert.False(authFail.Ok);
        Assert.Equal("auth_failed", authFail.ErrorCode);
        Assert.Equal(1, calls);
        Assert.Contains("\"ProjectId\":42", lastBody);

        var (aiOk, aiMsg) = await engine.RunPromptActionAsync("hello world", "polish");
        Assert.False(aiOk);
        Assert.Contains("InvalidOperationException", aiMsg);
    }

    [Fact]
    public void PowerPolicyHost_LoadConfigParsesRepoSecondsKeysAndWakeKeep()
    {
        string repo = RepoLocator.FindRepositoryRoot()!;
        string realCfg = Path.Combine(repo, "tools", "power-policy", "config.toml");
        var cfg = Lat3ncyToolbox.PowerPolicyHost.Program.LoadConfig(realCfg);
        Assert.Equal(600u, cfg.AcVideoSec);
        Assert.Equal(600u, cfg.DcVideoSec);
        Assert.Equal(1800u, cfg.DcStandbySec);
        Assert.Equal(3600u, cfg.DcHibernateSec);
        Assert.NotEmpty(cfg.WakeWhitelist);

        string customCfg = Path.Combine(_tempRoot, "power-custom.toml");
        File.WriteAllText(customCfg, "[general]\ninterval_seconds = 3\n[power]\nac_standby_seconds = 120\ndc_hibernate_seconds = 7200\n[wake]\nkeep = \"USB Receiver;TrackPoint\"\n");
        var c = Lat3ncyToolbox.PowerPolicyHost.Program.LoadConfig(customCfg);
        Assert.Equal(3, c.IntervalSeconds);
        Assert.Equal(120u, c.AcStandbySec);
        Assert.Equal(7200u, c.DcHibernateSec);
        Assert.Equal(["USB Receiver", "TrackPoint"], c.WakeWhitelist);
    }

    [Fact]
    public void SceneProfileService_IncrementalRestorePreservesUnrelatedUserEdits()
    {
        string fakeRepo = Path.Combine(_tempRoot, "scene-inc-repo");
        Directory.CreateDirectory(Path.Combine(fakeRepo, "ahk"));
        string realRepo = RepoLocator.FindRepositoryRoot()!;
        File.Copy(Path.Combine(realRepo, "ahk", "shortcuts.ahk"), Path.Combine(fakeRepo, "ahk", "shortcuts.ahk"));
        string ctrlPath = ControlsStore.GetControlsPath(fakeRepo);
        AtomicFile.WriteTextAtomic(ctrlPath, "{\"version\":1,\"module_rgb_enabled\":true,\"feature_ToggleHiddenFiles_enabled\":true}");

        SceneProfileService.ApplySceneJson(fakeRepo, "presentation");

        using (var snap = JsonDocument.Parse(ControlsBridgeService.GetSnapshotJson(fakeRepo)))
        {
            string rev = snap.RootElement.GetProperty("revision").GetString()!;
            ControlsBridgeService.ApplyRequestJson(fakeRepo, new
            {
                revision = rev,
                changes = new Dictionary<string, object> { ["feature_ToggleHiddenFiles_enabled"] = false }
            });
        }

        SceneProfileService.RestoreJson(fakeRepo);
        using var after = JsonDocument.Parse(AtomicFile.ReadTextBounded(ctrlPath));
        Assert.True(after.RootElement.GetProperty("module_rgb_enabled").GetBoolean());
        Assert.False(after.RootElement.GetProperty("feature_ToggleHiddenFiles_enabled").GetBoolean());
    }

    [Fact]
    public void CredentialStore_CacheInvalidatesOnSetSecretAndSaveAll()
    {
        string vault = Path.Combine(_tempRoot, "cred-cache.dpapi");
        CredentialStore.SetSecret("k1", "v1", vault);
        Assert.Equal("v1", CredentialStore.ResolveSecret("k1", null, vault));
        CredentialStore.SetSecret("k1", "v2", vault);
        Assert.Equal("v2", CredentialStore.ResolveSecret("k1", null, vault));
        CredentialStore.SaveAll(new Dictionary<string, string> { ["k1"] = "v3" }, vault);
        Assert.Equal("v3", CredentialStore.ResolveSecret("k1", null, vault));
    }

    [Fact]
    public async Task TranslationEngine_StreamPromptActionHandlesSseAndCustomAiPrompts()
    {
        string repo = Path.Combine(_tempRoot, "trans-sse-repo");
        string transDir = Path.Combine(repo, "tools", "translate");
        Directory.CreateDirectory(transDir);
        string vault = Path.Combine(_tempRoot, "trans-sse.dpapi");
        File.WriteAllText(Path.Combine(transDir, "config.toml"),
            "[openai]\nbase_url = \"http://127.0.0.1:9/v1\"\nmodel = \"test\"\n[ai_prompts]\nsql = \"生成 SQL | Convert request to SQL.\"\npolish = \"定制润色 | Custom polish prompt\"\n");

        string sentPayload = "";
        var handler = new StubHttpHandler(req =>
        {
            sentPayload = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "";
            string sse =
                "data: {\"choices\":[{\"delta\":{\"content\":\"SELECT \"}}]}\n\n" +
                "data: {\"choices\":[{\"delta\":{\"content\":\"1;\"}}]}\n\n" +
                "data: [DONE]\n\n";
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        });
        using var http = new HttpClient(handler);
        var engine = new TranslationEngine(repo, httpClient: http, vaultPathOverride: vault);

        var presets = engine.GetAiPromptPresets();
        Assert.Contains(presets, p => p.Id == "sql" && p.Label == "生成 SQL");
        Assert.Equal("定制润色", presets.Single(p => p.Id == "polish").Label);

        var deltas = new List<string>();
        var (ok, text) = await engine.StreamPromptActionAsync("one", "sql", d => deltas.Add(d));
        Assert.True(ok);
        Assert.Equal("SELECT 1;", text);
        Assert.Equal(["SELECT ", "SELECT 1;"], deltas);
        Assert.Contains("\"stream\":true", sentPayload);
        Assert.Contains("Convert request to SQL.", sentPayload);
    }

    [Fact]
    public async Task TranslationEngine_AuthCooldownSkipsPrimaryAndSetsFallbackFrom()
    {
        string repo = Path.Combine(_tempRoot, "trans-cooldown-repo");
        string transDir = Path.Combine(repo, "tools", "translate");
        Directory.CreateDirectory(transDir);
        string vault = Path.Combine(_tempRoot, "trans-cooldown.dpapi");
        string cooldown = Path.Combine(_tempRoot, "trans-cooldown.json");
        File.WriteAllText(Path.Combine(transDir, "config.toml"),
            "engine = \"tencent\"\nfallback_without_credentials = true\nfallback_on_auth_error = true\ntimeout_s = 2\n");
        CredentialStore.SetSecret("tencent.secret_id", "cd-id", vault);
        CredentialStore.SetSecret("tencent.secret_key", "cd-key", vault);

        int tencentCalls = 0;
        int googleCalls = 0;
        var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.Contains("tmt.tencentcloudapi.com"))
            {
                tencentCalls++;
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"Response\":{\"Error\":{\"Code\":\"AuthFailure.SecretIdNotFound\"}}}", Encoding.UTF8, "application/json")
                };
            }
            googleCalls++;
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("[[[\"你好世界\"]]]", Encoding.UTF8, "application/json")
            };
        });
        using var http = new HttpClient(handler);
        var engine = new TranslationEngine(repo, httpClient: http, vaultPathOverride: vault, cooldownPathOverride: cooldown);

        var r1 = await engine.TranslateAsync("first cooldown sample " + Guid.NewGuid().ToString("N")[..6], "en", "zh");
        Assert.True(r1.Ok);
        Assert.Equal("google_gtx", r1.Engine);
        Assert.Equal("tencent", r1.FallbackFrom);
        Assert.Equal((1, 1), (tencentCalls, googleCalls));

        var r2 = await engine.TranslateAsync("second cooldown sample " + Guid.NewGuid().ToString("N")[..6], "en", "zh");
        Assert.True(r2.Ok);
        Assert.Equal("google_gtx", r2.Engine);
        Assert.Equal("tencent", r2.FallbackFrom);
        Assert.Equal((1, 2), (tencentCalls, googleCalls));
    }

    [Fact]
    public void TranslationEngine_SplitIntoSegmentsSplitsLongParagraphsLosslessly()
    {
        string full = new string('A', 1200) + ". \n\n" + new string('B', 1100) + "\n\n" + new string('C', 2000);
        var segs = TranslationEngine.SplitIntoSegments(full, 1800);
        Assert.True(segs.Count >= 4);
        Assert.All(segs, s => Assert.True(s.Text.Length <= 1800));
        string rejoined = string.Concat(segs.Select(s => s.Text + s.Separator));
        Assert.Equal(full, rejoined);
    }

    [Fact]
    public void RdpProfileService_SaveListDefaultDeleteAndTraversalRejection()
    {
        string repo = Path.Combine(_tempRoot, "rdp-repo");
        Directory.CreateDirectory(RdpProfileService.GetRdpDirectory(repo));
        File.WriteAllText(Path.Combine(RdpProfileService.GetRdpDirectory(repo), "office.rdp"), "full address:s:127.0.0.1\n");

        RdpProfileService.SaveProfile(repo, "office", "office.rdp", "Office PC", fullscreen: true, setAsDefault: true);
        RdpProfileService.SaveProfile(repo, "lab", "lab.rdp", "Lab Box", fullscreen: false, setAsDefault: false);

        var (def, list) = RdpProfileService.LoadProfiles(repo);
        Assert.Equal("office", def);
        Assert.Equal(2, list.Count);
        var (resolved, resolvedPath) = RdpProfileService.ResolveProfile(repo, null);
        Assert.Equal("office", resolved.Name);
        Assert.EndsWith("office.rdp", resolvedPath, StringComparison.OrdinalIgnoreCase);

        Assert.Throws<ArgumentException>(() => RdpProfileService.SaveProfile(repo, "../evil", "evil.rdp"));
        Assert.Throws<InvalidOperationException>(() => RdpProfileService.SaveProfile(repo, "escape", "..\\..\\secret.rdp"));

        Assert.True(RdpProfileService.DeleteProfile(repo, "office"));
        var (defAfter, listAfter) = RdpProfileService.LoadProfiles(repo);
        Assert.Equal("", defAfter);
        Assert.Single(listAfter);
        Assert.Equal("lab", listAfter[0].Name);
    }

    [Fact]
    public void SceneProfileService_AutoTriggerRespectsManualOverrideAndNormalizesRules()
    {
        string repo = Path.Combine(_tempRoot, "scene-auto-repo");
        Directory.CreateDirectory(Path.Combine(repo, "ahk"));
        string realRepo = RepoLocator.FindRepositoryRoot()!;
        File.Copy(Path.Combine(realRepo, "ahk", "shortcuts.ahk"), Path.Combine(repo, "ahk", "shortcuts.ahk"));

        SceneProfileService.SaveRules(repo, new SceneProfileService.SceneAutoRules(
            AutoSwitchEnabled: true,
            GamingProcesses: [" CS2.exe ", "cs2", "VALORANT"],
            PresentationProcesses: ["POWERPNT.EXE"],
            LinkAudioOnScene: false,
            LinkThemeOnScene: false));

        var rules = SceneProfileService.GetRules(repo);
        Assert.True(rules.AutoSwitchEnabled);
        Assert.Equal(2, rules.GamingProcesses.Length);
        Assert.Contains("cs2", rules.GamingProcesses);

        Assert.Equal(("apply", "gaming"), SceneProfileService.EvaluateAutoTrigger(repo, "cs2.exe"));

        SceneProfileService.ApplySceneJson(repo, "gaming", autoTriggered: true);
        Assert.Equal("none", SceneProfileService.EvaluateAutoTrigger(repo, "cs2").Action);
        Assert.Equal("restore", SceneProfileService.EvaluateAutoTrigger(repo, "explorer").Action);

        SceneProfileService.RestoreJson(repo);
        SceneProfileService.ApplySceneJson(repo, "presentation", autoTriggered: false);
        Assert.Equal("none", SceneProfileService.EvaluateAutoTrigger(repo, "cs2").Action);
        Assert.Equal("none", SceneProfileService.EvaluateAutoTrigger(repo, "explorer").Action);
    }

    [Fact]
    public void ToolboxRpc_NamedPipeRoundtrip()
    {
        string repo = Path.Combine(_tempRoot, "rpc-repo");
        Directory.CreateDirectory(repo);
        string pipeName = "Lat3ncyToolbox-RpcTest-" + Guid.NewGuid().ToString("N")[..12];
        using var server = new ToolboxRpcServer(repo, pipeName);

        var (okPing, pingJson) = ToolboxRpcClient.TryCall(repo, "ping", timeoutMs: 2000, pipeNameOverride: pipeName);
        Assert.True(okPing && pingJson != null);
        Assert.Contains("\"ok\":true", pingJson);

        var (okScene, sceneJson) = ToolboxRpcClient.TryCall(repo, "scene-list", timeoutMs: 2000, pipeNameOverride: pipeName);
        Assert.True(okScene && sceneJson != null);
        Assert.Contains("\"gaming\"", sceneJson);

        var (okRdp, rdpJson) = ToolboxRpcClient.TryCall(repo, "rdp-list", timeoutMs: 2000, pipeNameOverride: pipeName);
        Assert.True(okRdp && rdpJson != null);
        Assert.Contains("\"ok\":true", rdpJson);

        var (okBad, badJson) = ToolboxRpcClient.TryCall(repo, "nonexistent", timeoutMs: 2000, pipeNameOverride: pipeName);
        Assert.True(okBad && badJson != null);
        Assert.Contains("unknown_command", badJson);

        var (okMissing, _) = ToolboxRpcClient.TryCall(repo, "ping", timeoutMs: 100, pipeNameOverride: pipeName + "-missing");
        Assert.False(okMissing);

        var (okStatus, statusJson) = ToolboxRpcClient.TryCall(repo, "status", timeoutMs: 2000, pipeNameOverride: pipeName);
        Assert.True(okStatus && statusJson != null);
        Assert.Contains("\"ok\":true", statusJson);

        var (okTrans, transJson) = ToolboxRpcClient.TryCallPayload(repo, new { cmd = "translate", text = "12345" }, 2000, 2000, pipeName);
        Assert.True(okTrans && transJson != null);
        Assert.Contains("\"identity\"", transJson);
    }

    [Fact]
    public async Task TranslationEngine_MultiSegmentProgressCheckpointAndResume()
    {
        string repo = Path.Combine(_tempRoot, "trans-resume-repo");
        string transDir = Path.Combine(repo, "tools", "translate");
        Directory.CreateDirectory(transDir);
        string vault = Path.Combine(_tempRoot, "trans-resume.dpapi");
        string resumePath = Path.Combine(_tempRoot, "resume.json");
        string progressPath = Path.Combine(_tempRoot, "progress.txt");
        File.WriteAllText(Path.Combine(transDir, "config.toml"),
            "engine = \"google_gtx\"\nmax_chars = 10000\ntimeout_s = 2\n");

        string nonce = Guid.NewGuid().ToString("N")[..8];
        string segA = $"[{nonce}-SEG1] " + new string('A', 1200) + ".";
        string segB = $"[{nonce}-SEG2] " + new string('B', 1200) + ".";
        string full = segA + "\n\n" + segB;

        int callCount = 0;
        bool failSecond = true;
        var handler = new StubHttpHandler(req =>
        {
            callCount++;
            string q = Uri.UnescapeDataString(req.RequestUri!.Query);
            if (failSecond && q.Contains("BBBB"))
                return new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError);
            string marker = q.Contains("AAAA") ? "译文A" : "译文B";
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent($"[[[\"{marker}\"]]]", Encoding.UTF8, "application/json")
            };
        });
        using var http = new HttpClient(handler);
        var engine = new TranslationEngine(repo, httpClient: http, vaultPathOverride: vault);

        var partial = await engine.TranslateWithProgressAsync(full, "en", "zh", resumePath, progressPath, "req-1");
        Assert.False(partial.Ok);
        Assert.True(partial.Partial);
        Assert.Equal(2, partial.TotalSegments);
        Assert.Equal(1, partial.CompletedSegments);
        Assert.Equal(1, partial.FailedSegments);
        Assert.True(File.Exists(resumePath));
        Assert.True(File.Exists(progressPath));
        Assert.Contains("status=progress", File.ReadAllText(progressPath));

        failSecond = false;
        int callsBeforeResume = callCount;
        var resumed = await engine.TranslateWithProgressAsync(full, "en", "zh", resumePath, progressPath, "req-2");
        Assert.True(resumed.Ok);
        Assert.Equal(1, resumed.ResumedSegments);
        Assert.Equal(1, callCount - callsBeforeResume);
        Assert.Contains("译文A", resumed.Text);
        Assert.Contains("译文B", resumed.Text);
        Assert.False(File.Exists(resumePath));
    }

    [Fact]
    public void ConfigTransferService_ExportPreviewApplyAndAesGcmSecrets()
    {
        string repo = Path.Combine(_tempRoot, "transfer-repo");
        string realRepo = RepoLocator.FindRepositoryRoot()!;
        Directory.CreateDirectory(Path.Combine(repo, "ahk"));
        File.Copy(Path.Combine(realRepo, "ahk", "shortcuts.ahk"), Path.Combine(repo, "ahk", "shortcuts.ahk"));
        Directory.CreateDirectory(Path.Combine(repo, "tools", "translate"));
        File.WriteAllText(Path.Combine(repo, "tools", "translate", "config.toml"), "max_chars = 2500\n");

        string vaultSrc = Path.Combine(_tempRoot, "vault-src.dpapi");
        string vaultDst = Path.Combine(_tempRoot, "vault-dst.dpapi");
        CredentialStore.SetSecret("openai.api_key", "sk-secret-roundtrip", vaultSrc);

        string plainBundle = ConfigTransferService.ExportBundleJson(repo, includeEncryptedSecrets: false, vaultOverride: vaultSrc);
        Assert.DoesNotContain("sk-secret-roundtrip", plainBundle);
        Assert.DoesNotContain("encrypted_credentials", plainBundle);
        using (var plainDoc = JsonDocument.Parse(plainBundle))
        {
            var rgbMod = plainDoc.RootElement.GetProperty("modules").GetProperty("rgb");
            Assert.False(rgbMod.GetProperty("fields").TryGetProperty("hi75.exe", out _));
            Assert.Contains(rgbMod.GetProperty("skipped").EnumerateArray(), x => x.GetString() == "hi75.exe");
        }

        string encBundle = ConfigTransferService.ExportBundleJson(repo, includeEncryptedSecrets: true, passphrase: "correct horse battery", vaultOverride: vaultSrc);
        Assert.DoesNotContain("sk-secret-roundtrip", encBundle);
        Assert.Contains("encrypted_credentials", encBundle);

        // Mutate max_chars locally so preview detects a diff.
        using (var snap = JsonDocument.Parse(ConfigurationBridgeService.GetSnapshotJson(repo, "translate")))
        {
            string rev = snap.RootElement.GetProperty("revision").GetString()!;
            ConfigurationBridgeService.ApplyRequestJson(repo, "translate", new { revision = rev, changes = new { max_chars = 1800 } });
        }

        // Remove stale revision from bundle to test value-level apply cleanly.
        string strippedBundle = encBundle.Replace(
            $"\"revision\": \"{JsonDocument.Parse(encBundle).RootElement.GetProperty("modules").GetProperty("translate").GetProperty("revision").GetString()}\"",
            "\"revision\": \"\"");
        using var previewDoc = JsonDocument.Parse(ConfigTransferService.PreviewImportJson(repo, strippedBundle));
        Assert.True(previewDoc.RootElement.GetProperty("preview").GetProperty("has_encrypted_credentials").GetBoolean());
        Assert.True(previewDoc.RootElement.GetProperty("preview").GetProperty("changes").GetArrayLength() >= 1);

        Assert.Throws<InvalidOperationException>(() =>
            ConfigTransferService.ApplyImportJson(repo, strippedBundle, passphrase: "wrong-password", vaultOverride: vaultDst));
        Assert.False(File.Exists(vaultDst));

        ConfigTransferService.ApplyImportJson(repo, strippedBundle, passphrase: "correct horse battery", vaultOverride: vaultDst);
        Assert.Equal("sk-secret-roundtrip", CredentialStore.ResolveSecret("openai.api_key", null, vaultDst));
        using var afterSnap = JsonDocument.Parse(ConfigurationBridgeService.GetSnapshotJson(repo, "translate"));
        Assert.Equal(2500, afterSnap.RootElement.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("key").GetString() == "max_chars").GetProperty("value").GetInt32());
    }

    [Fact]
    public void StatusBridgeService_GetFullDiagnosticsJsonReturnsSchema()
    {
        string repo = RepoLocator.FindRepositoryRoot()!;
        using var doc = JsonDocument.Parse(StatusBridgeService.GetFullDiagnosticsJson(repo, Environment.ProcessId));
        Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
        var diags = doc.RootElement.GetProperty("diagnostics").EnumerateArray().ToArray();
        Assert.Equal(3, diags.Length);
        Assert.Contains(diags, d => d.GetProperty("id").GetString() == "translate");
        Assert.Contains(diags, d => d.GetProperty("id").GetString() == "tts");
        Assert.Contains(diags, d => d.GetProperty("id").GetString() == "ocr");
    }

    [Fact]
    public void RdpProfileService_ResolveFallbackAndMissing()
    {
        string repo = Path.Combine(_tempRoot, "rdp-fallback-repo");
        string rdpDir = RdpProfileService.GetRdpDirectory(repo);
        Directory.CreateDirectory(rdpDir);
        File.WriteAllText(Path.Combine(rdpDir, "devbox.rdp"), "full address:s:10.0.0.2\n");

        var (profile, fullPath) = RdpProfileService.ResolveProfile(repo, "devbox");
        Assert.Equal("devbox", profile.Name);
        Assert.Equal(Path.GetFullPath(Path.Combine(rdpDir, "devbox.rdp")), fullPath);
        Assert.Throws<InvalidOperationException>(() => RdpProfileService.ResolveProfile(repo, "nonexistent"));
        Assert.Throws<InvalidOperationException>(() => RdpProfileService.ResolveProfile(repo, "../bad"));
    }

    [Fact]
    public async Task TranslationEngine_AiPromptsEditorGlossaryAndVisionSse()
    {
        string repo = Path.Combine(_tempRoot, "ai-vision-repo");
        string transDir = Path.Combine(repo, "tools", "translate");
        Directory.CreateDirectory(transDir);
        string cfgPath = Path.Combine(transDir, "config.toml");
        File.WriteAllText(cfgPath, "[openai]\nbase_url = \"http://127.0.0.1:9/v1\"\nmodel = \"vision-test\"\n");
        File.WriteAllText(Path.Combine(transDir, "glossary.toml"), "lat3ncy = \"延迟工具箱\"\n");

        TranslationEngine.SaveAiPromptPresets(repo, [
            new AiPromptPreset("sql", "生成 SQL", "Convert request into SQL."),
            new AiPromptPreset("rewrite", "重写", "Rewrite clearly.")
        ]);

        string capturedBody = "";
        var handler = new StubHttpHandler(req =>
        {
            capturedBody = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "";
            string sse =
                "data: {\"choices\":[{\"delta\":{\"content\":\"图表显示 \"}}]}\n\n" +
                "data: {\"choices\":[{\"delta\":{\"content\":\"正常\"}}]}\n\n" +
                "data: [DONE]\n\n";
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        });
        using var http = new HttpClient(handler);
        var engine = new TranslationEngine(repo, httpClient: http, vaultPathOverride: Path.Combine(_tempRoot, "empty.dpapi"));

        var presets = engine.GetAiPromptPresets();
        Assert.Contains(presets, p => p.Id == "dictionary");
        Assert.Contains(presets, p => p.Id == "sql" && p.Label == "生成 SQL");

        var (gOk, _) = await engine.StreamPromptActionAsync("Check lat3ncy settings", "dictionary", _ => { });
        Assert.True(gOk);
        using (var bodyDoc = JsonDocument.Parse(capturedBody))
        {
            string sysContent = bodyDoc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString() ?? "";
            Assert.Contains("延迟工具箱", sysContent);
        }

        var chunks = new List<string>();
        var (vOk, vText) = await engine.AnalyzeImageStreamAsync([0x89, 0x50, 0x4E, 0x47], "image/png", "解读", c => { chunks.Add(c); return Task.CompletedTask; });
        Assert.True(vOk);
        Assert.Equal("图表显示 正常", vText);
        Assert.Equal(["图表显示 ", "图表显示 正常"], chunks);
        Assert.Contains("image_url", capturedBody);

        var (bigOk, bigMsg) = await engine.AnalyzeImageStreamAsync(new byte[4 * 1024 * 1024 + 1], "image/png", "解读");
        Assert.False(bigOk);
        Assert.Contains("4 MB", bigMsg);

        TranslationEngine.ResetAiPromptPresets(repo);
        Assert.DoesNotContain(engine.GetAiPromptPresets(), p => p.Id == "sql");
    }

    [Fact]
    public void SceneProfileService_HardwareTriggersCustomScenesAndDiffPreview()
    {
        string repo = Path.Combine(_tempRoot, "scene-hw-repo");
        string realRepo = RepoLocator.FindRepositoryRoot()!;
        Directory.CreateDirectory(Path.Combine(repo, "ahk"));
        File.Copy(Path.Combine(realRepo, "ahk", "shortcuts.ahk"), Path.Combine(repo, "ahk", "shortcuts.ahk"));

        SceneProfileService.SaveRules(repo, new SceneProfileService.SceneAutoRules(
            AutoSwitchEnabled: false,
            GamingProcesses: [],
            PresentationProcesses: [],
            LinkAudioOnScene: false,
            LinkThemeOnScene: false,
            AutoPresentationOnExternalMonitor: true,
            AutoSceneOnBattery: "gaming"));

        Assert.Equal(("apply", "presentation"), SceneProfileService.EvaluateAutoTrigger(repo, "explorer", monitorCount: 2, onAcPower: true));
        Assert.Equal(("apply", "gaming"), SceneProfileService.EvaluateAutoTrigger(repo, "explorer", monitorCount: 1, onAcPower: false));
        Assert.Equal("none", SceneProfileService.EvaluateAutoTrigger(repo, "explorer", monitorCount: 1, onAcPower: true).Action);

        // Manual override blocks hardware auto-trigger.
        SceneProfileService.ApplySceneJson(repo, "work", autoTriggered: false);
        Assert.Equal("none", SceneProfileService.EvaluateAutoTrigger(repo, "explorer", monitorCount: 2, onAcPower: false).Action);
        SceneProfileService.RestoreJson(repo);

        var custom = SceneProfileService.CaptureCurrentAsCustomScene(repo, "my_focus", "专注模式", "测试自定义");
        Assert.Equal("my_focus", custom.Id);
        Assert.Contains(SceneProfileService.GetAllScenes(repo), s => s.Id == "my_focus");
        Assert.NotEmpty(SceneProfileService.PreviewSceneDiff(repo, "gaming"));
        Assert.False(SceneProfileService.DeleteCustomScene(repo, "gaming"));
        Assert.True(SceneProfileService.DeleteCustomScene(repo, "my_focus"));
    }

    [Fact]
    public void TranslationHistoryService_FavoritesEvictionSearchAndAnkiCsv()
    {
        string store = Path.Combine(_tempRoot, "trans-hist-v2.json");
        TranslationHistoryService.SetEnabled(true, store);
        Assert.True(TranslationHistoryService.TryRecord("keep, \"quoted\"\nword", "保留译文", store));
        string favId = TranslationHistoryService.Load(store).Entries[0].Id;
        Assert.True(TranslationHistoryService.ToggleFavorite(favId, store));

        for (int i = 0; i < TranslationHistoryService.MaxEntries + 5; i++)
            TranslationHistoryService.TryRecord($"src-{i}", $"res-{i}", store);

        var loaded = TranslationHistoryService.Load(store);
        Assert.Equal(TranslationHistoryService.MaxEntries, loaded.Entries.Count);
        Assert.Contains(loaded.Entries, e => e.Id == favId && e.Favorite);

        var favs = TranslationHistoryService.Search(favoritesOnly: true, storePath: store);
        Assert.Single(favs);
        var matched = TranslationHistoryService.Search("src-54", storePath: store);
        Assert.Single(matched);

        string md = TranslationHistoryService.ExportBatchMarkdown(favs);
        Assert.Contains("★ ", md);
        Assert.Contains("保留译文", md);

        string csv = TranslationHistoryService.ExportAnkiCsv(favs);
        Assert.StartsWith("\uFEFFSource,Translation,CreatedUtc,Favorite", csv);
        Assert.Contains("\"keep, \"\"quoted\"\"\nword\"", csv);

        Assert.True(TranslationHistoryService.DeleteEntry(favId, store));
        Assert.Empty(TranslationHistoryService.Search(favoritesOnly: true, storePath: store));
    }

    [Fact]
    public void PowerPolicyHost_WakeJournalWriteAheadPartialRestoreAndCorruptRefusal()
    {
        string journal = Path.Combine(_tempRoot, "wake-disabled-devices.json");
        var recorded = Lat3ncyToolbox.PowerPolicyHost.Program.RecordWakeDisabledJournal(journal, ["DevA", "DevB", "deva"]);
        Assert.Equal(2, recorded.Count);
        Assert.True(File.Exists(journal));

        // Partial restore keeps failed device and drops succeeded device.
        Lat3ncyToolbox.PowerPolicyHost.Program.ReconcileWakeRestoreJournal(journal, dev => dev != "DevB");
        Assert.True(File.Exists(journal));
        string remaining = File.ReadAllText(journal);
        Assert.DoesNotContain("DevA", remaining);
        Assert.Contains("DevB", remaining);

        // Full restore removes journal cleanly.
        Lat3ncyToolbox.PowerPolicyHost.Program.ReconcileWakeRestoreJournal(journal, _ => true);
        Assert.False(File.Exists(journal));

        // Corrupt journal throws and is preserved (never silently overwritten).
        File.WriteAllText(journal, "{corrupt");
        Assert.ThrowsAny<Exception>(() => Lat3ncyToolbox.PowerPolicyHost.Program.RecordWakeDisabledJournal(journal, ["DevC"]));
        Assert.Equal("{corrupt", File.ReadAllText(journal));
    }

    [Fact]
    public void WindowsNativeOcrService_CreateEngineDoesNotThrow()
    {
        var ex = Record.Exception(() => Lat3ncyToolbox.Core.Ocr.WindowsNativeOcrService.CreateEngine("en-US"));
        Assert.Null(ex);
    }

    [Fact]
    public void ToolboxDoctorService_InspectsSyntheticRepoWithoutLeakingSecrets()
    {
        string repo = Path.Combine(_tempRoot, "doctor-repo");
        string fakePf = Path.Combine(_tempRoot, "doctor-pf");
        string vaultPath = Path.Combine(_tempRoot, "doctor-vault.dpapi");
        Directory.CreateDirectory(Path.Combine(repo, "out", "power-policy"));
        Directory.CreateDirectory(Path.Combine(repo, "tools", "ime-hud-winui", "out"));
        Directory.CreateDirectory(Path.Combine(repo, "tools", "translate"));
        File.WriteAllText(Path.Combine(repo, ".python-version"), "3.14\n");
        File.WriteAllText(Path.Combine(repo, "out", "toolbox-cli.exe"), "stub");
        File.WriteAllText(Path.Combine(repo, "out", "toolbox-bg.exe"), "stub");
        File.WriteAllText(Path.Combine(repo, "out", "CursorSizeHost.exe"), "stub");
        File.WriteAllText(Path.Combine(repo, "out", "power-policy", "PowerPolicyHost.exe"), "stub");
        File.WriteAllText(Path.Combine(repo, "tools", "ime-hud-winui", "out", "ImeHudWinUi.exe"), "stub");
        File.WriteAllText(Path.Combine(repo, "tools", "translate", "config.toml"), "engine = \"broken\n");
        CredentialStore.SetSecret("openai.api_key", "SUPER_SECRET_TOKEN_XYZ", vaultPath);

        var badReport = ToolboxDoctorService.Run(repo, probeRpc: false, programFilesOverride: fakePf, vaultPathOverride: vaultPath);
        Assert.Equal(1, badReport.Version);
        Assert.Contains(badReport.Checks, c => c.Id == "binaries" && c.Status == "ok");
        Assert.Contains(badReport.Checks, c => c.Id == "python-runtimes");
        Assert.Contains(badReport.Checks, c => c.Id == "power-policy-sync");
        Assert.Contains(badReport.Checks, c => c.Id == "credentials" && c.Status == "ok");
        Assert.Contains(badReport.Checks, c => c.Id == "configs" && c.Status == "fail");
        Assert.DoesNotContain("SUPER_SECRET_TOKEN_XYZ", ToolboxDoctorService.ToJson(badReport));
        Assert.DoesNotContain("SUPER_SECRET_TOKEN_XYZ", ToolboxDoctorService.FormatText(badReport));

        File.WriteAllText(Path.Combine(repo, "tools", "translate", "config.toml"), "engine = \"google_gtx\"\n");
        var goodReport = ToolboxDoctorService.Run(repo, probeRpc: false, programFilesOverride: fakePf, vaultPathOverride: vaultPath);
        Assert.Contains(goodReport.Checks, c => c.Id == "configs" && c.Status == "ok");
        Assert.Equal(0, goodReport.FailCount);

        var sherpaBefore = ToolboxDoctorService.GetSherpaTtsStatus(repo);
        Assert.False(sherpaBefore.ModelsReady);
        Directory.CreateDirectory(sherpaBefore.ModelDir);
        File.WriteAllText(Path.Combine(sherpaBefore.ModelDir, "model.int8.onnx"), "stub");
        File.WriteAllText(Path.Combine(sherpaBefore.ModelDir, "voices.bin"), "stub");
        File.WriteAllText(Path.Combine(sherpaBefore.ModelDir, "tokens.txt"), "stub");
        Assert.True(ToolboxDoctorService.GetSherpaTtsStatus(repo).ModelsReady);
    }

    [Fact]
    public void RgbAmbientMath_MatchesColorProcessingBlackFrameSnapAndConfigParsing()
    {
        string realRepo = RepoLocator.FindRepositoryRoot()!;
        var cfg = RgbConfig.Load(realRepo);
        Assert.Contains("b550", cfg.OpenRgbDeviceMatch);
        Assert.Equal(36, cfg.OpenRgbZoneSizes["d_led1"]);
        Assert.Equal(36, cfg.OpenRgbZoneSizes["d_led2"]);
        Assert.Equal(120, cfg.Hi75LedCount);

        // Black frame preserves prior EMA and emits null color.
        var priorEma = new RgbFloatColor(100, 120, 140);
        byte[] dark = new byte[100 * 3];
        var (darkEma, darkRgb, darkBr) = RgbAmbientMath.ProcessFrame(dark, 100, priorEma, 0.18, 22.0);
        Assert.Null(darkRgb);
        Assert.Equal(priorEma, darkEma);
        Assert.Equal(0.0, darkBr);

        // Bright frame snaps when delta >= snap_delta and smooths when delta < snap_delta.
        byte[] brightRed = new byte[100 * 3];
        for (int i = 0; i < 100; i++) { brightRed[i * 3] = 200; brightRed[i * 3 + 1] = 80; brightRed[i * 3 + 2] = 60; }
        var (snapEma, snapRgb, _) = RgbAmbientMath.ProcessFrame(brightRed, 100, priorEma, 0.18, 22.0, saturationBoost: 1.0, snapDelta: 50.0);
        Assert.NotNull(snapRgb);
        Assert.Equal(200, snapRgb!.Value.R);
        Assert.Equal(80, snapRgb.Value.G);
        Assert.Equal(60, snapRgb.Value.B);

        var (smoothEma, smoothRgb, _) = RgbAmbientMath.ProcessFrame(brightRed, 100, new RgbFloatColor(190, 80, 60), 0.2, 22.0, saturationBoost: 1.0, snapDelta: 80.0);
        Assert.NotNull(smoothRgb);
        Assert.Equal(192.0, smoothEma!.Value.R, precision: 6);
        Assert.NotNull(snapEma);
    }

    [Fact]
    public void Hi75HidDriver_BuildsExact520ByteInitAndDirectReports()
    {
        byte[] init = Hi75HidDriver.BuildInitReport();
        Assert.Equal(520, init.Length);
        Assert.Equal(0x06, init[0]);
        Assert.Equal(0x84, init[1]);
        Assert.Equal(0x01, init[4]);
        Assert.Equal(0x80, init[6]);
        Assert.Equal(0x00, init[8]);

        byte[] direct = Hi75HidDriver.BuildDirectReport(0x11, 0x22, 0x33, 120);
        Assert.Equal(520, direct.Length);
        Assert.Equal(0x06, direct[0]);
        Assert.Equal(0x08, direct[1]);
        Assert.Equal(0x01, direct[4]);
        Assert.Equal(0x7A, direct[6]);
        Assert.Equal(0x01, direct[7]);
        Assert.Equal(0x11, direct[8]);
        Assert.Equal(0x22, direct[9]);
        Assert.Equal(0x33, direct[10]);
        Assert.Equal(0x11, direct[8 + 119 * 3]);
        Assert.Equal(0x22, direct[8 + 119 * 3 + 1]);
        Assert.Equal(0x33, direct[8 + 119 * 3 + 2]);
        Assert.Equal(0x00, direct[8 + 120 * 3]);
    }

    [Fact]
    public async Task OpenRgbClient_LoopbackTcpHandshakeResizeAndUpdateLeds()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        bool sawDirectMode = false;
        int resizedZone = -1, resizedCount = -1;
        var ledPackets = new List<(ushort Count, byte R, byte G, byte B)>();

        static void WriteAscii(BinaryWriter bw, string s)
        {
            byte[] b = Encoding.ASCII.GetBytes(s);
            bw.Write((ushort)(b.Length + 1));
            bw.Write(b);
            bw.Write((byte)0);
        }

        static byte[] BuildDevicePayload(uint zoneLeds)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
            bw.Write(0u); // size placeholder
            bw.Write(0);  // DeviceType.MOTHERBOARD
            WriteAscii(bw, "Gigabyte B550M DS3H");
            WriteAscii(bw, "Gigabyte");
            WriteAscii(bw, "desc");
            WriteAscii(bw, "1.0");
            WriteAscii(bw, "serial");
            WriteAscii(bw, "loc");
            bw.Write((ushort)2); // 2 modes
            bw.Write(0);         // active mode 0 (Static)
            foreach (string mName in new[] { "Static", "Direct" })
            {
                WriteAscii(bw, mName);
                bw.Write(0);  // value
                bw.Write(0u); // flags
                bw.Write(0u); bw.Write(0u); // speed min/max
                bw.Write(0u); bw.Write(0u); // brightness min/max (v3+)
                bw.Write(0u); bw.Write(0u); // colors min/max
                bw.Write(0u); // speed
                bw.Write(0u); // brightness (v3+)
                bw.Write(0u); // direction
                bw.Write(1u); // color_mode PER_LED
                bw.Write((ushort)0); // num_colors
            }
            bw.Write((ushort)1); // 1 zone
            WriteAscii(bw, "D_LED1");
            bw.Write(1);  // LINEAR
            bw.Write(0u); // leds_min
            bw.Write(100u); // leds_max
            bw.Write(zoneLeds);
            bw.Write((ushort)0); // matrix_zone_size
            bw.Write((ushort)0); // segments (v4+)
            bw.Write((ushort)zoneLeds); // leds
            for (uint i = 0; i < zoneLeds; i++) { WriteAscii(bw, $"LED {i}"); bw.Write(i); }
            bw.Write((ushort)zoneLeds); // colors
            for (uint i = 0; i < zoneLeds; i++) { bw.Write(0u); }
            bw.Flush();
            byte[] data = ms.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), (uint)data.Length);
            return data;
        }

        static void ReadAll(NetworkStream ns, byte[] buf)
        {
            int pos = 0;
            while (pos < buf.Length)
            {
                int n = ns.Read(buf, pos, buf.Length - pos);
                if (n <= 0) throw new EndOfStreamException();
                pos += n;
            }
        }

        var serverTask = Task.Run(() =>
        {
            using var client = listener.AcceptTcpClient();
            using var ns = client.GetStream();
            uint currentZoneLeds = 0;
            byte[] hdr = new byte[16];
            while (true)
            {
                try { ReadAll(ns, hdr); } catch (EndOfStreamException) { break; }
                uint devId = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(4, 4));
                var pType = (OpenRgbPacketType)BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(8, 4));
                uint pSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(12, 4));
                byte[] body = pSize == 0 ? [] : new byte[pSize];
                if (pSize > 0) ReadAll(ns, body);

                switch (pType)
                {
                    case OpenRgbPacketType.RequestProtocolVersion:
                    {
                        byte[] resp = new byte[4];
                        BinaryPrimitives.WriteUInt32LittleEndian(resp, 4);
                        byte[] rh = OpenRgbClient.BuildHeader(0, pType, 4);
                        ns.Write(rh); ns.Write(resp); ns.Flush();
                        break;
                    }
                    case OpenRgbPacketType.RequestControllerCount:
                    {
                        byte[] resp = new byte[4];
                        BinaryPrimitives.WriteUInt32LittleEndian(resp, 1);
                        byte[] rh = OpenRgbClient.BuildHeader(0, pType, 4);
                        ns.Write(rh); ns.Write(resp); ns.Flush();
                        break;
                    }
                    case OpenRgbPacketType.RequestControllerData:
                    {
                        byte[] dev = BuildDevicePayload(currentZoneLeds);
                        byte[] rh = OpenRgbClient.BuildHeader(devId, pType, (uint)dev.Length);
                        ns.Write(rh); ns.Write(dev); ns.Flush();
                        break;
                    }
                    case OpenRgbPacketType.UpdateMode:
                    {
                        string text = Encoding.ASCII.GetString(body);
                        if (text.Contains("Direct", StringComparison.Ordinal)) sawDirectMode = true;
                        break;
                    }
                    case OpenRgbPacketType.ResizeZone:
                    {
                        resizedZone = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(0, 4));
                        resizedCount = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(4, 4));
                        currentZoneLeds = (uint)resizedCount;
                        break;
                    }
                    case OpenRgbPacketType.UpdateLeds:
                    {
                        ushort cnt = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(4, 2));
                        ledPackets.Add((cnt, body[6], body[7], body[8]));
                        break;
                    }
                }
            }
        });

        using (var ctrl = new OpenRgbController(
            enabled: true,
            host: "127.0.0.1",
            port: port,
            brightness: 100,
            mode: "Direct",
            deviceMatch: ["b550"],
            zoneSizes: new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["d_led1"] = 36 }))
        {
            Assert.True(ctrl.Push(new RgbByteColor(100, 150, 200)));
            Assert.True(ctrl.Off(force: true));
        }

        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(sawDirectMode);
        Assert.Equal(0, resizedZone);
        Assert.Equal(36, resizedCount);
        Assert.Equal(2, ledPackets.Count);
        Assert.Equal((36, (byte)100, (byte)150, (byte)200), ledPackets[0]);
        Assert.Equal((36, (byte)0, (byte)0, (byte)0), ledPackets[1]);
    }

    [Fact]
    public void RgbAmbientService_QuitFlagToggleAndBench()
    {
        string flagName = RgbAmbientService.ComputeQuitFlagName(@"C:\Repo\tools\rgb");
        Assert.Matches("^rgb-quit-[0-9a-f]{24}\\.flag$", flagName);

        string stateDir = Path.Combine(_tempRoot, "rgb-state");
        Directory.CreateDirectory(stateDir);
        var (enabledAfterFirst, flagPath) = RgbAmbientService.ToggleLights(_tempRoot, stateDir);
        Assert.False(enabledAfterFirst);
        Assert.True(File.Exists(flagPath));
        var (enabledAfterSecond, _) = RgbAmbientService.ToggleLights(_tempRoot, stateDir);
        Assert.True(enabledAfterSecond);
        Assert.False(File.Exists(flagPath));

        string quitFile = Path.Combine(stateDir, flagName);
        long now = 1_700_000_000;
        File.WriteAllText(quitFile, JsonSerializer.Serialize(new
        {
            version = 1,
            id = "0123456789abcdef0123456789abcdef",
            expires_utc = now + 10,
            targets = new[] { new { pid = 4242, start_ticks = "123456789" } }
        }));
        Assert.True(RgbAmbientService.IsQuitRequested(quitFile, pidOverride: 4242, startTicksOverride: "123456789", nowUnixOverride: now));
        Assert.False(RgbAmbientService.IsQuitRequested(quitFile, pidOverride: 9999, startTicksOverride: "123456789", nowUnixOverride: now));
        Assert.False(RgbAmbientService.IsQuitRequested(quitFile, pidOverride: 4242, startTicksOverride: "123456789", nowUnixOverride: now + 31));
        File.WriteAllText(quitFile, "{bad json");
        Assert.False(RgbAmbientService.IsQuitRequested(quitFile, pidOverride: 4242, startTicksOverride: "123456789", nowUnixOverride: now));

        var bench = RgbAmbientService.RunBench(10);
        Assert.Equal(10, bench.Frames);
        Assert.True(bench.Fps > 0);
    }

    [Fact]
    public void RgbCaptureBackend_ConfigRegionAndStatusJson()
    {
        string cfgFile = Path.Combine(_tempRoot, "rgb-backend.toml");
        File.WriteAllText(cfgFile, "[capture]\nbackend = \"WGC\"\nregion = \"10,20,100,80\"\n");
        var wgcCfg = RgbConfig.LoadFromFile(cfgFile);
        Assert.Equal("wgc", wgcCfg.CaptureBackend);

        File.WriteAllText(cfgFile, "[capture]\n");
        var defaultCfg = RgbConfig.LoadFromFile(cfgFile);
        Assert.Equal("bitblt", defaultCfg.CaptureBackend);

        Assert.Equal((800, 450, 320, 180), ScreenSampler.ComputeRegion("", 1920, 1080));
        Assert.Equal((0, 0, 1920, 1080), ScreenSampler.ComputeRegion("full", 1920, 1080));
        Assert.Equal((10, 20, 100, 80), ScreenSampler.ComputeRegion("10,20,100,80", 1920, 1080));
        Assert.Equal((0, 0, 200, 100), ScreenSampler.ComputeRegion("", 200, 100));
        Assert.Equal((40, 10, 320, 180), ScreenSampler.ComputeRegion("bad", 400, 200));

        string realRepo = RepoLocator.FindRepositoryRoot()!;
        var svc = new RgbAmbientService(realRepo);
        using var statusDoc = JsonDocument.Parse(svc.GetStatusJson());
        Assert.Equal("bitblt", statusDoc.RootElement.GetProperty("captureBackend").GetString());
        Assert.True(statusDoc.RootElement.GetProperty("wgcSupported").ValueKind is JsonValueKind.True or JsonValueKind.False);
    }

    [Fact]
    public async Task TranslationEngine_WritesBoundedPrivacySafeRouteTraceFile()
    {
        string repo = Path.Combine(_tempRoot, "trace-repo");
        string transDir = Path.Combine(repo, "tools", "translate");
        Directory.CreateDirectory(transDir);
        File.WriteAllText(Path.Combine(transDir, "config.toml"), "engine = \"tencent\"\nfallback_without_credentials = true\n");

        var handler = new StubHttpHandler(_ =>
            new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("[[[\"你好\",\"hello\",null,null,10]],null,\"en\"]", Encoding.UTF8, "application/json")
            });
        using var http = new HttpClient(handler);
        var engine = new TranslationEngine(
            repo,
            httpClient: http,
            vaultPathOverride: Path.Combine(_tempRoot, "empty-trace.dpapi"),
            cachePathOverride: Path.Combine(_tempRoot, "trace-cache.json"));

        string tracePath = Path.Combine(_tempRoot, "route.trace");
        string progressPath = Path.Combine(_tempRoot, "output.txt");
        var outcome = await engine.TranslateWithProgressAsync(
            "secret hello text",
            "en",
            "zh",
            progressOutputFile: progressPath,
            requestId: "req_trace_1",
            traceFilePath: tracePath);

        Assert.True(outcome.Ok);
        Assert.Equal("google_gtx", outcome.Engine);
        Assert.True(File.Exists(tracePath));
        string trace = File.ReadAllText(tracePath, Encoding.UTF8);
        Assert.Contains("version=1", trace);
        Assert.Contains("request_id=req_trace_1", trace);
        Assert.Contains("route_tencent=0,0,0,1,0,credentials", trace);
        Assert.Matches(@"route_google_gtx=1,0,0,0,\d+,none", trace);
        Assert.DoesNotContain("secret hello text", trace);
        Assert.DoesNotContain("你好", trace);

        // Repeat call hits isolated cache and records cached=1 cleanly.
        string tracePath2 = Path.Combine(_tempRoot, "route-cached.trace");
        var cachedOutcome = await engine.TranslateWithProgressAsync(
            "secret hello text",
            "en",
            "zh",
            progressOutputFile: progressPath,
            requestId: "req_trace_cached",
            traceFilePath: tracePath2);
        Assert.True(cachedOutcome.Ok);
        Assert.True(cachedOutcome.Cached);
        string trace2 = File.ReadAllText(tracePath2, Encoding.UTF8);
        Assert.Contains("route_google_gtx=0,0,1,0,0,none", trace2);

        // Colliding traceFilePath == progressOutputFile must not overwrite progressOutputFile.
        File.WriteAllText(progressPath, "KEEP_ME");
        await engine.TranslateWithProgressAsync(
            "another text",
            "en",
            "zh",
            progressOutputFile: progressPath,
            requestId: "req_trace_2",
            traceFilePath: progressPath);
        Assert.Equal("KEEP_ME", File.ReadAllText(progressPath, Encoding.UTF8));
    }

    [Fact]
    public async Task ToolboxRpc_ConcurrentCallsAndNewRoutes()
    {
        string repo = Path.Combine(_tempRoot, "rpc-concurrent-repo");
        string rdpDir = RdpProfileService.GetRdpDirectory(repo);
        Directory.CreateDirectory(rdpDir);
        File.WriteAllText(Path.Combine(rdpDir, "devbox.rdp"), "full address:s:10.0.0.2\n");
        string pipeName = $"Lat3ncyToolbox-RpcTest-{Guid.NewGuid():N}";
        using var server = new ToolboxRpcServer(repo, pipeName);

        var tasks = new[]
        {
            Task.Run(() => ToolboxRpcClient.TryCall(repo, "ping", timeoutMs: 2000, pipeNameOverride: pipeName)),
            Task.Run(() => ToolboxRpcClient.TryCall(repo, "status", timeoutMs: 2000, pipeNameOverride: pipeName)),
            Task.Run(() => ToolboxRpcClient.TryCallPayload(repo, new { cmd = "rdp-resolve", target = "devbox" }, connectTimeoutMs: 2000, readTimeoutMs: 2000, pipeNameOverride: pipeName)),
            Task.Run(() => ToolboxRpcClient.TryCall(repo, "doctor", timeoutMs: 2000, pipeNameOverride: pipeName)),
        };

        var results = await Task.WhenAll(tasks);
        Assert.All(results, r =>
        {
            Assert.True(r.Connected);
            Assert.False(string.IsNullOrWhiteSpace(r.ResponseJson));
        });
        using (var ping = JsonDocument.Parse(results[0].ResponseJson!))
            Assert.True(ping.RootElement.GetProperty("ok").GetBoolean());
        using (var status = JsonDocument.Parse(results[1].ResponseJson!))
            Assert.True(status.RootElement.GetProperty("ok").GetBoolean());
        using (var rdp = JsonDocument.Parse(results[2].ResponseJson!))
        {
            Assert.True(rdp.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("devbox", rdp.RootElement.GetProperty("name").GetString());
        }
        using (var doctor = JsonDocument.Parse(results[3].ResponseJson!))
            Assert.Equal(1, doctor.RootElement.GetProperty("version").GetInt32());
    }

    [Fact]
    public void ToolboxRpc_ThemeReloadInvokesHostedCallback()
    {
        string repo = Path.Combine(_tempRoot, "rpc-theme-reload-repo");
        Directory.CreateDirectory(repo);
        string pipeName = $"Lat3ncyToolbox-RpcTheme-{Guid.NewGuid():N}";
        int calls = 0;
        using var server = new ToolboxRpcServer(repo, pipeName, _ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(true);
        });

        var (connected, json) = ToolboxRpcClient.TryCall(repo, "theme-reload", timeoutMs: 2000, pipeNameOverride: pipeName);
        Assert.True(connected);
        Assert.False(string.IsNullOrWhiteSpace(json));
        using var doc = JsonDocument.Parse(json!);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("hosted").GetBoolean());
        Assert.Equal(1, calls);
    }

    [Fact]
    public void PreferencesBridge_AcceptsOpenAiOllamaAndSherpaEngines()
    {
        string repo = Path.Combine(_tempRoot, "prefs-engines-repo");
        Directory.CreateDirectory(Path.Combine(repo, "tools", "translate"));
        Directory.CreateDirectory(Path.Combine(repo, "tools", "tts"));

        foreach (string eng in new[] { "openai", "ollama" })
        {
            using var snap = JsonDocument.Parse(PreferencesBridgeService.GetSnapshotJson(repo));
            string rev = snap.RootElement.GetProperty("revision").GetString()!;
            using var saved = JsonDocument.Parse(PreferencesBridgeService.ApplyRequestJson(repo, new
            {
                revision = rev,
                changes = new { translate = new { engine = eng } }
            }));
            Assert.Equal(eng, saved.RootElement.GetProperty("values").GetProperty("translate").GetProperty("engine").GetString());
        }

        using (var snap = JsonDocument.Parse(PreferencesBridgeService.GetSnapshotJson(repo)))
        {
            string rev = snap.RootElement.GetProperty("revision").GetString()!;
            using var saved = JsonDocument.Parse(PreferencesBridgeService.ApplyRequestJson(repo, new
            {
                revision = rev,
                changes = new { tts = new { engine = "sherpa" } }
            }));
            Assert.Equal("sherpa", saved.RootElement.GetProperty("values").GetProperty("tts").GetProperty("engine").GetString());

            string nextRev = saved.RootElement.GetProperty("revision").GetString()!;
            Assert.Throws<InvalidOperationException>(() => PreferencesBridgeService.ApplyRequestJson(repo, new
            {
                revision = nextRev,
                changes = new { translate = new { engine = "invalid_engine" } }
            }));
        }
    }

    [Fact]
    public void PowerPolicyHost_ComputeConfigFingerprintChangesOnEdit()
    {
        string cfgPath = Path.Combine(_tempRoot, "power-fp.toml");
        Assert.Equal("", Lat3ncyToolbox.PowerPolicyHost.Program.ComputeConfigFingerprint(cfgPath));
        File.WriteAllText(cfgPath, "[power]\nac_standby_seconds = 0\n");
        string h1 = Lat3ncyToolbox.PowerPolicyHost.Program.ComputeConfigFingerprint(cfgPath);
        Assert.Equal(64, h1.Length);
        Assert.Equal(h1, Lat3ncyToolbox.PowerPolicyHost.Program.ComputeConfigFingerprint(cfgPath));
        File.WriteAllText(cfgPath, "[power]\nac_standby_seconds = 600\n");
        string h2 = Lat3ncyToolbox.PowerPolicyHost.Program.ComputeConfigFingerprint(cfgPath);
        Assert.NotEqual(h1, h2);
    }

    [Fact]
    public void TomlDocumentStore_RejectsUnclosedTableHeader()
    {
        Assert.Throws<FormatException>(() => TomlDocumentStore.Parse(Encoding.UTF8.GetBytes("[invalid fixture")));
    }

    [Fact]
    public void ConfigurationBridge_RejectsWriteToReadonlyHi75Exe()
    {
        string repo = Path.Combine(_tempRoot, "cfg-ro-rgb-repo");
        string rgbDir = Path.Combine(repo, "tools", "rgb");
        Directory.CreateDirectory(rgbDir);
        File.WriteAllText(Path.Combine(rgbDir, "config.toml"), "[hi75]\nexe = \"dist/hi75/hi75.exe\"\n");

        using var snap = JsonDocument.Parse(ConfigurationBridgeService.GetSnapshotJson(repo, "rgb"));
        string rev = snap.RootElement.GetProperty("revision").GetString()!;
        var hi75Field = snap.RootElement.GetProperty("fields").EnumerateArray()
            .Single(f => f.GetProperty("key").GetString() == "hi75.exe");
        Assert.True(hi75Field.GetProperty("readonly").GetBoolean());

        var ex = Assert.Throws<InvalidOperationException>(() =>
            ConfigurationBridgeService.ApplyRequestJson(repo, "rgb", new
            {
                revision = rev,
                changes = new Dictionary<string, object> { ["hi75.exe"] = "other.exe" }
            }));
        Assert.Equal("invalid_field", ex.Message);
    }

    [Fact]
    public void ToolboxDoctorService_IsSystemPrincipalXmlIdentifiesSystemAndUserAccounts()
    {
        Assert.True(ToolboxDoctorService.IsSystemPrincipalXml("<Task><Principals><Principal><UserId>S-1-5-18</UserId></Principal></Principals></Task>"));
        Assert.True(ToolboxDoctorService.IsSystemPrincipalXml("<Task><Principals><Principal><UserId>NT AUTHORITY\\SYSTEM</UserId></Principal></Principals></Task>"));
        Assert.True(ToolboxDoctorService.IsSystemPrincipalXml("<Task><Principals><Principal><UserId>system</UserId></Principal></Principals></Task>"));
        Assert.False(ToolboxDoctorService.IsSystemPrincipalXml("<Task><Principals><Principal><UserId>STYX\\Jie</UserId></Principal></Principals></Task>"));
        Assert.False(ToolboxDoctorService.IsSystemPrincipalXml("<Task><Principals><Principal><UserId>Jie</UserId></Principal></Principals></Task>"));
        Assert.False(ToolboxDoctorService.IsSystemPrincipalXml(""));
    }

    [Fact]
    public void WatchdogService_TryRecoverPausedRgbHonorsStaleThreshold()
    {
        string repo = Path.Combine(_tempRoot, "wd-rgb-repo");
        string tmp = Path.Combine(repo, ".tmp");
        Directory.CreateDirectory(tmp);
        string marker = Path.Combine(tmp, "rgb-paused-by-build.flag");
        File.WriteAllText(marker, "{\"taskWasRunning\":true}");

        var wd = new WatchdogService(repo);
        var started = new List<string>();

        // Fresh marker must not trigger while a build may still be running.
        File.SetLastWriteTimeUtc(marker, DateTime.UtcNow);
        bool freshResult = wd.TryRecoverPausedRgb(TimeSpan.FromSeconds(30), t => started.Add(t), () => false);
        Assert.False(freshResult);
        Assert.Empty(started);
        Assert.True(File.Exists(marker));

        // Stale marker must recover RGB-Ambient and clear itself when writer is idle.
        File.SetLastWriteTimeUtc(marker, DateTime.UtcNow.AddMinutes(-2));
        bool staleResult = wd.TryRecoverPausedRgb(TimeSpan.FromSeconds(30), t => started.Add(t), () => false);
        Assert.True(staleResult);
        Assert.Equal(["RGB-Ambient"], started);
        Assert.False(File.Exists(marker));

        // Active writer clears marker without restarting RGB-Ambient.
        started.Clear();
        File.WriteAllText(marker, "{\"taskWasRunning\":true}");
        bool activeResult = wd.TryRecoverPausedRgb(TimeSpan.FromSeconds(30), t => started.Add(t), () => true);
        Assert.False(activeResult);
        Assert.Empty(started);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void RgbAmbientMath_AutoOffHonorsThresholdHoldAndRecovery()
    {
        string cfgPath = Path.Combine(_tempRoot, "rgb-auto-off.toml");
        File.WriteAllText(cfgPath, "[process]\nauto_off = true\noff_brightness = 3.5\noff_hold_s = 5.0\n");
        var cfg = RgbConfig.LoadFromFile(cfgPath);
        Assert.True(cfg.AutoOff);
        Assert.Equal(3.5, cfg.OffBrightness);
        Assert.Equal(5.0, cfg.OffHoldS);

        double? darkSince = null;
        // Disabled feature never triggers auto-off.
        Assert.False(RgbAmbientMath.ShouldAutoOff(false, 0.0, 3.5, 5.0, 10.0, ref darkSince));
        Assert.Null(darkSince);

        // Dark below hold duration keeps lights on while tracking start time.
        Assert.False(RgbAmbientMath.ShouldAutoOff(true, 2.0, 3.5, 5.0, 10.0, ref darkSince));
        Assert.Equal(10.0, darkSince);
        Assert.False(RgbAmbientMath.ShouldAutoOff(true, 3.5, 3.5, 5.0, 14.9, ref darkSince));
        Assert.True(RgbAmbientMath.ShouldAutoOff(true, 1.0, 3.5, 5.0, 15.0, ref darkSince));

        // Bright frame resets dark timer immediately.
        Assert.False(RgbAmbientMath.ShouldAutoOff(true, 10.0, 3.5, 5.0, 16.0, ref darkSince));
        Assert.Null(darkSince);
    }

    [Fact]
    public void RgbAmbientMath_PreservesDarkRichRedWhileFilteringDarkGrey()
    {
        byte[] darkRed = new byte[100 * 3];
        byte[] darkGrey = new byte[100 * 3];
        for (int i = 0; i < 100; i++)
        {
            darkRed[i * 3] = 56;
            darkRed[i * 3 + 1] = 4;
            darkRed[i * 3 + 2] = 4;

            darkGrey[i * 3] = 18;
            darkGrey[i * 3 + 1] = 18;
            darkGrey[i * 3 + 2] = 18;
        }

        var (redEma, redRgb, _) = RgbAmbientMath.ProcessFrame(darkRed, 100, null, 0.18, 22.0, saturationBoost: 1.0);
        Assert.NotNull(redRgb);
        Assert.True(redRgb!.Value.R > 50);
        Assert.True(redRgb.Value.G < 15);
        Assert.True(redRgb.Value.B < 15);

        var (greyEma, greyRgb, _) = RgbAmbientMath.ProcessFrame(darkGrey, 100, redEma, 0.18, 22.0, saturationBoost: 1.0);
        Assert.Null(greyRgb);
        Assert.Equal(redEma, greyEma);
    }

    [Fact]
    public void ScreenSampler_ComputeSampleGridBoundsFullScreen()
    {
        var (fullW, fullH) = ScreenSampler.ComputeSampleGrid(2560, 1440, 8);
        Assert.InRange(fullW, 1, 64);
        Assert.InRange(fullH, 1, 36);
        Assert.Equal((64, 36), (fullW, fullH));

        var (smallW, smallH) = ScreenSampler.ComputeSampleGrid(320, 180, 8);
        Assert.Equal((40, 23), (smallW, smallH));

        string cfgPath = Path.Combine(_tempRoot, "rgb-monitor.toml");
        File.WriteAllText(cfgPath, "[capture]\nmonitor = 2\nregion = \"full\"\n");
        var cfg = RgbConfig.LoadFromFile(cfgPath);
        Assert.Equal(2, cfg.CaptureMonitor);
        Assert.Equal("full", cfg.CaptureRegion);
    }

    [Fact]
    public void RgbAmbientMath_DominantModePicksRedOverMixedBlueWhileMeanBlendsPurple()
    {
        byte[] frame = new byte[100 * 3];
        for (int i = 0; i < 55; i++)
        {
            frame[i * 3] = 220;
            frame[i * 3 + 1] = 30;
            frame[i * 3 + 2] = 30;
        }
        for (int i = 55; i < 100; i++)
        {
            frame[i * 3] = 40;
            frame[i * 3 + 1] = 60;
            frame[i * 3 + 2] = 190;
        }

        var (_, domRgb, _) = RgbAmbientMath.ProcessFrame(frame, 100, null, 1.0, 22.0, saturationBoost: 1.0, colorMode: "dominant");
        var (_, meanRgb, _) = RgbAmbientMath.ProcessFrame(frame, 100, null, 1.0, 22.0, saturationBoost: 1.0, colorMode: "mean");

        Assert.NotNull(domRgb);
        Assert.NotNull(meanRgb);
        Assert.True(domRgb!.Value.R > 180, $"Expected dominant R > 180, got {domRgb.Value}");
        Assert.True(domRgb.Value.G < 50, $"Expected dominant G < 50, got {domRgb.Value}");
        Assert.True(domRgb.Value.B < 50, $"Expected dominant B < 50, got {domRgb.Value}");
        Assert.True(meanRgb!.Value.B > 90, $"Expected mean B > 90, got {meanRgb.Value}");
    }

    [Fact]
    public void RgbAmbientMath_DominantModeWrapsRedHueAcross360AndFallsBackForNeutral()
    {
        byte[] wrapRed = new byte[100 * 3];
        for (int i = 0; i < 50; i++)
        {
            wrapRed[i * 3] = 210;
            wrapRed[i * 3 + 1] = 20;
            wrapRed[i * 3 + 2] = 50; // ~345 deg
        }
        for (int i = 50; i < 100; i++)
        {
            wrapRed[i * 3] = 210;
            wrapRed[i * 3 + 1] = 50;
            wrapRed[i * 3 + 2] = 20; // ~15 deg
        }

        var (_, redRgb, _) = RgbAmbientMath.ProcessFrame(wrapRed, 100, null, 1.0, 22.0, saturationBoost: 1.0, colorMode: "dominant");
        Assert.NotNull(redRgb);
        Assert.True(redRgb!.Value.R > 190);
        Assert.True(redRgb.Value.G < 50);
        Assert.True(redRgb.Value.B < 50);

        byte[] grey = new byte[100 * 3];
        for (int i = 0; i < 100; i++)
        {
            grey[i * 3] = 160;
            grey[i * 3 + 1] = 160;
            grey[i * 3 + 2] = 160;
        }
        var (_, greyRgb, _) = RgbAmbientMath.ProcessFrame(grey, 100, null, 1.0, 22.0, saturationBoost: 1.0, colorMode: "dominant");
        Assert.NotNull(greyRgb);
        Assert.Equal(new RgbByteColor(160, 160, 160), greyRgb!.Value);
    }

    [Fact]
    public void RgbAmbientMath_AnalyzeFrameHistogramAndConfigColorMode()
    {
        byte[] frame = new byte[100 * 3];
        for (int i = 0; i < 50; i++) { frame[i * 3] = 220; frame[i * 3 + 1] = 20; frame[i * 3 + 2] = 20; }
        for (int i = 50; i < 80; i++) { frame[i * 3] = 20; frame[i * 3 + 1] = 50; frame[i * 3 + 2] = 210; }
        for (int i = 80; i < 100; i++) { frame[i * 3] = 5; frame[i * 3 + 1] = 5; frame[i * 3 + 2] = 5; }

        var hist = RgbAmbientMath.AnalyzeFrameHistogram(frame, 100, 22.0, 5);
        Assert.Equal(3, hist.Length);
        Assert.Equal("Red", hist[0].Name);
        Assert.Equal(50.0, hist[0].Pct);
        Assert.Equal([220, 20, 20], hist[0].AvgRgb);
        Assert.Equal("Blue", hist[1].Name);
        Assert.Equal(30.0, hist[1].Pct);
        Assert.Equal([20, 50, 210], hist[1].AvgRgb);
        Assert.Equal("Dark", hist[2].Name);
        Assert.Equal(20.0, hist[2].Pct);
        Assert.Equal([5, 5, 5], hist[2].AvgRgb);

        string meanPath = Path.Combine(_tempRoot, "rgb-mean.toml");
        File.WriteAllText(meanPath, "[process]\ncolor_mode = \"mean\"\n");
        Assert.Equal("mean", RgbConfig.LoadFromFile(meanPath).ColorMode);

        string missingPath = Path.Combine(_tempRoot, "rgb-default.toml");
        File.WriteAllText(missingPath, "[process]\nema_alpha = 0.2\n");
        Assert.Equal("dominant", RgbConfig.LoadFromFile(missingPath).ColorMode);

        string invalidPath = Path.Combine(_tempRoot, "rgb-invalid.toml");
        File.WriteAllText(invalidPath, "[process]\ncolor_mode = \"bogus\"\n");
        Assert.Equal("dominant", RgbConfig.LoadFromFile(invalidPath).ColorMode);
    }

    [Fact]
    public void RgbAmbientMath_BrightnessLiftAndLedGammaKeepRedPureWithoutPinkWashout()
    {
        byte[] red = new byte[100 * 3];
        byte[] darkRed = new byte[100 * 3];
        for (int i = 0; i < 100; i++)
        {
            red[i * 3] = 160; red[i * 3 + 1] = 25; red[i * 3 + 2] = 25;
            darkRed[i * 3] = 56; darkRed[i * 3 + 1] = 4; darkRed[i * 3 + 2] = 4;
        }

        var (_, pureRed, _) = RgbAmbientMath.ProcessFrame(
            red, 100, null, 1.0, 22.0, saturationBoost: 1.05, gamma: 0.80, colorMode: "dominant", brightnessLiftPeak: 210.0);
        Assert.NotNull(pureRed);
        Assert.Equal(210, pureRed!.Value.R);
        Assert.True(pureRed.Value.G < 30, $"Expected G < 30, got {pureRed.Value}");
        Assert.True(pureRed.Value.B < 30, $"Expected B < 30, got {pureRed.Value}");

        var (_, pinkRed, _) = RgbAmbientMath.ProcessFrame(
            red, 100, null, 1.0, 22.0, saturationBoost: 1.05, gamma: 1.4, colorMode: "dominant", brightnessLiftPeak: 0.0);
        Assert.NotNull(pinkRed);
        Assert.True(pinkRed!.Value.G > 40, $"Expected high-gamma pink washout G > 40, got {pinkRed.Value}");

        var (_, liftedDarkRed, _) = RgbAmbientMath.ProcessFrame(
            darkRed, 100, null, 1.0, 22.0, saturationBoost: 1.05, gamma: 0.80, colorMode: "dominant", brightnessLiftPeak: 210.0);
        Assert.NotNull(liftedDarkRed);
        Assert.True(liftedDarkRed!.Value.R >= 90, $"Expected lifted dark red R >= 90, got {liftedDarkRed.Value}");
        Assert.True(liftedDarkRed.Value.G <= 10, $"Expected lifted dark red G <= 10, got {liftedDarkRed.Value}");
        Assert.True(liftedDarkRed.Value.B <= 10, $"Expected lifted dark red B <= 10, got {liftedDarkRed.Value}");

        string customPath = Path.Combine(_tempRoot, "rgb-lift.toml");
        File.WriteAllText(customPath, "[process]\nbrightness_lift_peak = 190\n");
        Assert.Equal(190.0, RgbConfig.LoadFromFile(customPath).BrightnessLiftPeak);

        string defaultPath = Path.Combine(_tempRoot, "rgb-lift-default.toml");
        File.WriteAllText(defaultPath, "[process]\nema_alpha = 0.2\n");
        Assert.Equal(210.0, RgbConfig.LoadFromFile(defaultPath).BrightnessLiftPeak);
    }

    [Fact]
    public void FindMouseService_ComputesExactAhkFnv1aPipeNameAndShakeDetectorMatches()
    {
        string p1 = Lat3ncyToolbox.Core.Input.FindMouseService.ComputeAhkPipeName(@"C:\Users\Jie\Projects\lat3ncy-scripts-toolbox");
        string p2 = Lat3ncyToolbox.Core.Input.FindMouseService.ComputeAhkPipeName(@"c:\users\jie\projects\lat3ncy-scripts-toolbox\");
        Assert.Equal(p1, p2);
        Assert.StartsWith("Lat3ncyFindMouse-", p1, StringComparison.Ordinal);
        Assert.Equal("Lat3ncyFindMouse-".Length + 8, p1.Length);

        // Verify exact FNV-1a 32-bit hash against known algorithm
        byte[] utf8 = Encoding.UTF8.GetBytes(@"c:\users\jie\projects\lat3ncy-scripts-toolbox");
        uint expected = 2166136261u;
        foreach (byte b in utf8)
        {
            expected ^= b;
            expected *= 16777619u;
        }
        Assert.Equal($"Lat3ncyFindMouse-{expected:x8}", p1);

        var detector = new Lat3ncyToolbox.Core.Input.FindMouseShakeDetector();
        bool triggered = false;
        for (int i = 0; i < 24; i++)
        {
            double dx = (i % 4 < 2) ? 45.0 : -45.0;
            if (detector.ObserveDelta(dx, 2.0, i * 18L, false, false))
            {
                triggered = true;
                break;
            }
        }
        Assert.True(triggered);
    }

    [Fact]
    public void RgbAmbientMath_ComputeAdaptiveFpsUsesActiveIdleAndDeepIdleTiers()
    {
        Assert.Equal(12, RgbAmbientMath.ComputeAdaptiveFps(idleForS: 0.5, idleTimeoutS: 3.0, fpsActive: 12, fpsIdle: 6));
        Assert.Equal(6, RgbAmbientMath.ComputeAdaptiveFps(idleForS: 4.0, idleTimeoutS: 3.0, fpsActive: 12, fpsIdle: 6));
        Assert.Equal(2, RgbAmbientMath.ComputeAdaptiveFps(idleForS: 10.5, idleTimeoutS: 3.0, fpsActive: 12, fpsIdle: 6));
        Assert.Equal(1, RgbAmbientMath.ComputeAdaptiveFps(idleForS: 12.0, idleTimeoutS: 3.0, fpsActive: 12, fpsIdle: 1));
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
