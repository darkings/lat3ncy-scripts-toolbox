using System.Text;
using System.Text.Json;
using Lat3ncyToolbox.Core.Audio;
using Lat3ncyToolbox.Core.Capture;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.Ops;
using Lat3ncyToolbox.Core.SystemInfra;
using Lat3ncyToolbox.Core.Theme;
using Lat3ncyToolbox.Core.Translate;
using Lat3ncyToolbox.CursorSizeHost;

namespace Lat3ncyToolbox.Core.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    public static async Task<int> Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        string tempBase = RepoLocator.FindRepositoryRoot() is { } repo
            ? Path.Combine(repo, ".tmp")
            : Path.GetTempPath();
        string tempRoot = Path.Combine(tempBase, $"lat3ncy-dotnet-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            Run("RepoLocator canonicalization & hash stability", () =>
            {
                string h1 = RepoLocator.ComputeRepoHashHex(@"C:\Projects\My Tools\");
                string h2 = RepoLocator.ComputeRepoHashHex(@"c:\projects\my tools");
                Assert(h1 == h2 && h1.Length == 16, $"Hash mismatch: {h1} vs {h2}");
            });

            Run("AtomicFile write/read bounded & size limit", () =>
            {
                string f = Path.Combine(tempRoot, "atomic.txt");
                AtomicFile.WriteTextAtomic(f, "你好 Toolbox");
                Assert(AtomicFile.ReadTextBounded(f) == "你好 Toolbox", "Content mismatch");
                bool threw = false;
                try { AtomicFile.ReadBytesBounded(f, 4); } catch (InvalidDataException) { threw = true; }
                Assert(threw, "Expected InvalidDataException for oversized file");
            });

            Run("TomlDocumentStore preserves comments, BOM, and literal paths", () =>
            {
                string sample = "# header\r\n[caffeine]\r\ncoffee_dir = \"%LOCALAPPDATA%\\coffee\" # inline note\r\n[wake]\r\ndisable_devices = true\r\nkeep = [\"*键盘*\", \"*Mouse*\"]\r\n";
                byte[] utf8Bom = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(sample)];
                var doc = TomlDocumentStore.Parse(utf8Bom, literalBackslashStrings: true);
                Assert(doc.GetString("caffeine.coffee_dir") == @"%LOCALAPPDATA%\coffee", "literal path failed");
                Assert(doc.GetBool("wake.disable_devices"), "bool failed");
                Assert(doc.GetStringArray("wake.keep").Length == 2, "array failed");

                byte[] updated = TomlDocumentStore.RenderUpdates(utf8Bom, new Dictionary<string, object>
                {
                    ["wake.disable_devices"] = false,
                    ["wake.disable_timers"] = true
                }, literalBackslashStrings: true);

                Assert(updated[0] == 0xEF && updated[1] == 0xBB && updated[2] == 0xBF, "BOM lost");
                string text = Encoding.UTF8.GetString(updated, 3, updated.Length - 3);
                Assert(text.Contains("# inline note"), "Inline comment lost");
                var doc2 = TomlDocumentStore.Parse(updated, literalBackslashStrings: true);
                Assert(!doc2.GetBool("wake.disable_devices") && doc2.GetBool("wake.disable_timers"), "Updated values mismatch");
            });

            Run("ControlsStore canonicalizes `&` whitespace & forwards unknown keys", () =>
            {
                Assert(ControlsStore.CanonicalizeBinding("~CapsLock&s") == "~CapsLock & s", "Caps & spacing");
                Assert(ControlsStore.CanonicalizeBinding("  ~CapsLock   &   Escape ") == "~CapsLock & Esc", "Escape alias");
                bool invalid = false;
                try { ControlsStore.CanonicalizeBinding("~CapsLock & ^s"); } catch (ArgumentException) { invalid = true; }
                Assert(invalid, "Should reject modifier after CapsLock &");

                string fakeRepo = Path.Combine(tempRoot, "repo-controls");
                Directory.CreateDirectory(fakeRepo);
                AtomicFile.WriteTextAtomic(ControlsStore.GetControlsPath(fakeRepo),
                    "{\"version\":1,\"module_audio_enabled\":false,\"future_unknown_key\":true}");
                Assert(!ControlsStore.IsModuleEnabled(fakeRepo, "audio"), "Audio should be disabled");
                Assert(ControlsStore.IsModuleEnabled(fakeRepo, "theme"), "Missing module key should default true");
            });

            Run("CredentialStore DPAPI encrypt/decrypt roundtrip", () =>
            {
                string vault = Path.Combine(tempRoot, "creds.dpapi");
                CredentialStore.SetSecret("tencent.secret_key", "s3cr3t-value-测试", vault);
                byte[] cipher = File.ReadAllBytes(vault);
                Assert(!Encoding.UTF8.GetString(cipher).Contains("s3cr3t-value"), "Ciphertext leaked plaintext!");
                string? restored = CredentialStore.ResolveSecret("tencent.secret_key", null, vault);
                Assert(restored == "s3cr3t-value-测试", $"Restored mismatch: {restored}");
            });

            Run("SunScheduleCalculator offline NOAA math (Shanghai)", () =>
            {
                var tz = TimeZoneInfo.CreateCustomTimeZone("CST", TimeSpan.FromHours(8), "CST", "CST");
                var res = SunScheduleCalculator.ComputeNoaaLocal(new DateOnly(2026, 6, 21), 31.2304, 121.4737, tz);
                Assert(res != null, "NOAA returned null");
                Assert(res!.Value.Sunrise.Hour is >= 4 and <= 5, $"Unexpected summer sunrise: {res.Value.Sunrise}");
                Assert(res.Value.Sunset.Hour is >= 18 and <= 19, $"Unexpected summer sunset: {res.Value.Sunset}");
            });

            Run("CursorSchemeService preserves UTF-16LE BOM, UTF-8 BOM, and ANSI .theme encodings", () =>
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
                    string file = Path.Combine(tempRoot, $"{name}.theme");
                    string content = "[Theme]\r\nDisplayName=中文主题\r\n[Control Panel\\Cursors]\r\nArrow=old.cur\r\nDefaultValue=Old\r\n";
                    byte[] pre = withBom ? enc.GetPreamble() : [];
                    byte[] body = enc.GetBytes(content);
                    File.WriteAllBytes(file, [.. pre, .. body]);

                    Assert(CursorSchemeService.SyncThemeFileCursors(file, roles, "Cursor Concept 3 Light"), $"{name} sync failed");
                    byte[] after = File.ReadAllBytes(file);
                    var (detEnc, detPre) = CursorSchemeService.DetectThemeEncoding(after);
                    Assert(detPre == pre.Length, $"{name} preamble changed");
                    string decoded = detEnc.GetString(after, detPre, after.Length - detPre);
                    Assert(decoded.Contains("DisplayName=中文主题") && decoded.Contains(@"Arrow=C:\Cursors\arrow.cur"), $"{name} corrupted text");
                }
            });

            Run("CaptureService template sanitization & atomic unique extra copy", () =>
            {
                string rendered = CaptureService.RenderDestinationName("{mode}-{name}-bad:name*", CaptureMode.Screenshot, @"C:\src\shot.png");
                Assert(rendered.EndsWith(".png") && !rendered.Contains(':') && !rendered.Contains('*'), $"Unsafe filename: {rendered}");

                string src = Path.Combine(tempRoot, "shot.png");
                File.WriteAllText(src, "png-bytes");
                string dstDir = Path.Combine(tempRoot, "extra");
                string p1 = CaptureService.CopyToExtraDirectoryAtomic(src, dstDir, "fixed", CaptureMode.Screenshot);
                string p2 = CaptureService.CopyToExtraDirectoryAtomic(src, dstDir, "fixed", CaptureMode.Screenshot);
                Assert(p1 != p2 && File.Exists(p1) && File.Exists(p2), "Unique collision naming failed");
            });

            await RunAsync("TranslationEngine direction, identity & disabled gate", async () =>
            {
                string fakeRepo = Path.Combine(tempRoot, "repo-tr");
                Directory.CreateDirectory(fakeRepo);
                var engine = new TranslationEngine(fakeRepo);

                var (s1, t1) = TranslationEngine.ResolveDirection("你好世界", "auto", "auto");
                Assert(s1 == "zh" && t1 == "en", $"zh->en failed: {s1}->{t1}");

                var (s2, t2) = TranslationEngine.ResolveDirection("Hello World", "auto", "auto");
                Assert(s2 == "en" && t2 == "zh", $"en->zh failed: {s2}->{t2}");

                var sameLang = await engine.TranslateAsync("Hello World", "en", "en");
                Assert(sameLang.Ok && sameLang.Engine == "identity" && sameLang.Text == "Hello World", "Same-lang identity failed");

                var digits = await engine.TranslateAsync("12345-67890");
                Assert(digits.Ok && digits.Engine == "identity", "Digits identity failed");
            });

            Run("WatchdogService heartbeat freshness & PID reuse detection", () =>
            {
                string fakeRepo = Path.Combine(tempRoot, "repo-wd");
                Directory.CreateDirectory(fakeRepo);
                var wd = new WatchdogService(fakeRepo);
                string hb = Path.Combine(tempRoot, "pp-status.json");

                long myFt = ProcessIdentity.GetCurrentProcessCreationFileTime();
                AtomicFile.WriteTextAtomic(hb, JsonSerializer.Serialize(new
                {
                    version = 2,
                    pid = Environment.ProcessId,
                    creationFileTimeUtc = myFt,
                    updatedUtc = DateTimeOffset.UtcNow.ToString("O")
                }));
                Assert(wd.CheckPowerPolicyHeartbeat(hb).State == "running", "Fresh own PID heartbeat should be running");

                AtomicFile.WriteTextAtomic(hb, JsonSerializer.Serialize(new
                {
                    version = 2,
                    pid = Environment.ProcessId,
                    creationFileTimeUtc = myFt + 12345,
                    updatedUtc = DateTimeOffset.UtcNow.ToString("O")
                }));
                Assert(wd.CheckPowerPolicyHeartbeat(hb).Detail == "pid_reused", "Wrong FILETIME must detect PID reuse");
            });

            Run("AudioSwitcherService keyword & exclusion matching", () =>
            {
                var devices = new[]
                {
                    new AudioDeviceInfo("1", "耳机 (Jie's AirPods Hands-Free AG Audio)", false, 1),
                    new AudioDeviceInfo("2", "耳机 (Jie's AirPods 立体声)", false, 1),
                    new AudioDeviceInfo("3", "G27Q2 (NVIDIA High Definition Audio)", true, 1)
                };
                var hit = AudioSwitcherService.FindMatch(devices, ["AirPods"], ["Hands-Free"]);
                Assert(hit?.Id == "2", $"Expected stereo AirPods, got {hit?.Name}");
            });

            Run("ShakeDetector triggers on real shake & rejects linear flick", () =>
            {
                var d = new ShakeDetector();
                bool linearTriggered = false;
                for (int i = 0; i < 20; i++)
                    if (d.ObserveDelta(25, 2, i * 16L, false, false)) linearTriggered = true;
                Assert(!linearTriggered, "Linear move should not trigger");

                d.Reset();
                bool shakeTriggered = false;
                for (int i = 0; i < 24; i++)
                {
                    double dx = (i % 4 < 2) ? 45.0 : -45.0;
                    if (d.ObserveDelta(dx, 2.0, 1000 + i * 18L, false, false)) { shakeTriggered = true; break; }
                }
                Assert(shakeTriggered, "Real shake must trigger");
            });

            Run("ProcessIdentity.QuoteCommandLineArg handles trailing backslash & quotes", () =>
            {
                string q = ProcessIdentity.QuoteCommandLineArg(@"C:\My Dir\");
                Assert(q == "\"C:\\My Dir\\\\\"", $"Unexpected quoting: {q}");
            });

            Run("MaintenanceCenterService snapshot, PascalCase normalization & cancel gating", () =>
            {
                string repo = Path.Combine(tempRoot, "maint-repo");
                string stateDir = Path.Combine(repo, ".toolbox-state");
                Directory.CreateDirectory(stateDir);
                var idle = MaintenanceCenterService.GetState(repo);
                Assert(idle.Stage == "idle" && !idle.Cancellable, "Missing file should be idle");
                bool threw = false;
                try { MaintenanceCenterService.RequestCancelJson(repo); } catch (InvalidOperationException ex) { threw = ex.Message == "stage_not_cancellable"; }
                Assert(threw, "Idle cancel must throw stage_not_cancellable");

                File.WriteAllText(Path.Combine(stateDir, "maintenance-progress.json"),
                    "{\"Version\":1,\"Stage\":\"build\",\"Result\":\"running\",\"UpdatedUtc\":\"2026-12-18T00:00:00Z\",\"Failure\":\"build_failed\"}");
                var running = MaintenanceCenterService.GetState(repo);
                Assert(running.Stage == "build" && running.Cancellable && running.Failure == "build_failed", "Expected cancellable build state");
                string cancelJson = MaintenanceCenterService.RequestCancelJson(repo);
                Assert(cancelJson.Contains("\"cancelled_stage\":\"build\""), $"Unexpected cancel json: {cancelJson}");
                Assert(File.Exists(Path.Combine(stateDir, "maintenance-cancel.flag")), "Cancel flag missing");
            });

            Run("CaptureActivityService receipt snapshot & recording state", () =>
            {
                string repo = Path.Combine(tempRoot, "cap-repo");
                string stateDir = Path.Combine(repo, ".toolbox-state");
                Directory.CreateDirectory(stateDir);
                string img = Path.Combine(repo, "shot.png");
                File.WriteAllBytes(img, [0x89, 0x50, 0x4E, 0x47]);
                var now = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
                string tok = "0123456789abcdef0123456789abcdef";
                File.WriteAllText(Path.Combine(stateDir, "capture-screenshot.json"),
                    $"{{\"version\":1,\"id\":\"{tok}\",\"mode\":\"Screenshot\",\"deadlineUtc\":\"2026-12-18T10:05:00Z\"}}");
                File.WriteAllText(Path.Combine(stateDir, "capture-result-screenshot.json"),
                    System.Text.Json.JsonSerializer.Serialize(new
                    {
                        version = 1, id = tok, mode = "Screenshot", state = "completed", reason = "none",
                        clipboard = "success", extra_copy = "off", updated_utc = "2026-12-18T09:59:55Z", file_path = img
                    }));
                string snap = CaptureActivityService.GetSnapshotJson(repo, now);
                Assert(snap.Contains("\"state\":\"completed\"") && snap.Contains("\"has_file\":true"), $"Unexpected snap: {snap}");
                Assert(!snap.Contains("shot.png"), "Snapshot must never leak file paths");
                Assert(CaptureActivityService.GetRecordingState(repo, now) == "idle", "No record session should be idle");
            });

            Run("CredentialsBridgeService saves to DPAPI vault, clears TOML plaintext & validates pairs", () =>
            {
                string repo = Path.Combine(tempRoot, "cred-repo");
                string cfgDir = Path.Combine(repo, "tools", "translate");
                Directory.CreateDirectory(cfgDir);
                string cfgPath = Path.Combine(cfgDir, "config.toml");
                string vault = Path.Combine(repo, "vault.dpapi");
                File.WriteAllText(cfgPath, "# keep\n[tencent]\nsecret_id = \"\"\nsecret_key = \"\"\nprefer_config_credentials = false\n");

                using var snapDoc = System.Text.Json.JsonDocument.Parse(CredentialsBridgeService.GetSnapshotJson(repo, vault));
                string rev = snapDoc.RootElement.GetProperty("revision").GetString()!;

                bool pairErr = false;
                try { CredentialsBridgeService.ApplyRequestJson(repo, new { provider = "tencent", revision = rev, changes = new { secret_id = "ONLY_ID" } }, vault); }
                catch (InvalidOperationException ex) { pairErr = ex.Message == "invalid_credentials_pair"; }
                Assert(pairErr, "Expected invalid_credentials_pair");

                using var savedDoc = System.Text.Json.JsonDocument.Parse(CredentialsBridgeService.ApplyRequestJson(repo,
                    new { provider = "tencent", revision = rev, changes = new { secret_id = "ID_1", secret_key = "KEY_2" } }, vault));
                var fields = savedDoc.RootElement.GetProperty("providers")[0].GetProperty("fields");
                Assert(fields[0].GetProperty("source").GetString() == "dpapi", "Expected dpapi source after save");
                string afterToml = File.ReadAllText(cfgPath);
                Assert(!afterToml.Contains("ID_1") && !afterToml.Contains("KEY_2") && afterToml.Contains("# keep"), "TOML must stay plaintext-free and keep comments");

                string rev2 = savedDoc.RootElement.GetProperty("revision").GetString()!;
                using var clearedDoc = System.Text.Json.JsonDocument.Parse(CredentialsBridgeService.ApplyRequestJson(repo,
                    new { provider = "tencent", revision = rev2, clear = true }, vault));
                Assert(CredentialStore.LoadAll(vault).Count == 0, "DPAPI vault should be empty after clear");
            });

            Run("ReloadCoordinatorService submits request, blocks busy & reconciles completed", () =>
            {
                string repo = Path.Combine(tempRoot, "reload-repo");
                string stateDir = Path.Combine(repo, ".toolbox-state");
                string themeDir = Path.Combine(repo, "tools", "theme-scheduler");
                Directory.CreateDirectory(stateDir);
                Directory.CreateDirectory(themeDir);
                byte[] cfgBytes = System.Text.Encoding.UTF8.GetBytes("[schedule]\n");
                File.WriteAllBytes(Path.Combine(themeDir, "config.toml"), cfgBytes);
                string cfgRev = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(cfgBytes)).ToLowerInvariant();
                File.WriteAllText(Path.Combine(stateDir, "reload-pending.json"), $"{{\"theme\":\"{cfgRev}\"}}");

                using var reqDoc = System.Text.Json.JsonDocument.Parse(ReloadCoordinatorService.ApplyRequestJson(repo, new { action = "reload" }));
                string reqId = reqDoc.RootElement.GetProperty("id").GetString()!;
                Assert(reqId.Length == 32, "Expected 32-hex reload id");

                bool busy = false;
                try { ReloadCoordinatorService.ApplyRequestJson(repo, new { action = "reload" }); }
                catch (InvalidOperationException ex) { busy = ex.Message == "reload_busy"; }
                Assert(busy, "Second reload while pending must throw reload_busy");

                File.WriteAllText(Path.Combine(stateDir, "reload-result.json"),
                    $"{{\"id\":\"{reqId}\",\"status\":\"completed\",\"completed\":\"theme\",\"failed\":\"\"}}");
                using var snapAfter = System.Text.Json.JsonDocument.Parse(ReloadCoordinatorService.GetSnapshotJson(repo));
                Assert(snapAfter.RootElement.GetProperty("pending").GetArrayLength() == 0, "Completed module should be reconciled out of pending");
            });

            Run("PreferencesBridgeService save, sparse section reset & revision conflict", () =>
            {
                string repo = Path.Combine(tempRoot, "prefs-repo");
                Directory.CreateDirectory(Path.Combine(repo, "tools", "translate"));
                Directory.CreateDirectory(Path.Combine(repo, "tools", "tts"));
                File.WriteAllText(Path.Combine(repo, "tools", "translate", "config.toml"), "engine = \"tencent\"\ntarget_language = \"auto\"\n");
                File.WriteAllText(Path.Combine(repo, "tools", "tts", "config.toml"), "engine = \"auto\"\nrate = \"+0%\"\n");

                using var snap = System.Text.Json.JsonDocument.Parse(PreferencesBridgeService.GetSnapshotJson(repo));
                string rev = snap.RootElement.GetProperty("revision").GetString()!;
                string baseRev = snap.RootElement.GetProperty("base_revision").GetString()!;

                using var saved = System.Text.Json.JsonDocument.Parse(PreferencesBridgeService.ApplyRequestJson(repo, new
                {
                    revision = rev,
                    changes = new { translate = new { target_language = "en" }, tts = new { rate = "+5%" } }
                }));
                Assert(saved.RootElement.GetProperty("values").GetProperty("translate").GetProperty("target_language").GetString() == "en", "translate target_language should be saved");
                string rev2 = saved.RootElement.GetProperty("revision").GetString()!;

                using var reset = System.Text.Json.JsonDocument.Parse(PreferencesBridgeService.ApplyRequestJson(repo, new
                {
                    revision = rev2,
                    changes = new { },
                    reset_section = "translate",
                    base_revision = baseRev
                }));
                Assert(reset.RootElement.GetProperty("values").GetProperty("translate").GetProperty("target_language").GetString() == "auto", "translate should reset to TOML default");
                Assert(reset.RootElement.GetProperty("values").GetProperty("tts").GetProperty("rate").GetString() == "+5%", "tts override must be preserved");
            });

            Run("ControlsBridgeService parses shortcuts.ahk, detects conflicts & saves atomically", () =>
            {
                string repo = Path.Combine(tempRoot, "ctrl-repo");
                Directory.CreateDirectory(Path.Combine(repo, "ahk"));
                string realRepo = RepoLocator.FindRepositoryRoot()!;
                File.Copy(Path.Combine(realRepo, "ahk", "shortcuts.ahk"), Path.Combine(repo, "ahk", "shortcuts.ahk"));

                using var snap = System.Text.Json.JsonDocument.Parse(ControlsBridgeService.GetSnapshotJson(repo));
                string rev = snap.RootElement.GetProperty("revision").GetString()!;
                Assert(snap.RootElement.GetProperty("values").GetProperty("module_theme_enabled").GetBoolean(), "default theme enabled");

                using var saved = System.Text.Json.JsonDocument.Parse(ControlsBridgeService.ApplyRequestJson(repo, new
                {
                    revision = rev,
                    changes = new { module_theme_enabled = false }
                }));
                Assert(!saved.RootElement.GetProperty("values").GetProperty("module_theme_enabled").GetBoolean(), "theme switch should persist");

                string rev2 = saved.RootElement.GetProperty("revision").GetString()!;
                bool conflict = false;
                try
                {
                    ControlsBridgeService.ApplyRequestJson(repo, new
                    {
                        revision = rev2,
                        changes = new { binding_TranslateSelectedText = "~CapsLock & s" }
                    });
                }
                catch (InvalidOperationException ex) { conflict = ex.Message == "hotkey_conflict_SpeakSelectedText_TranslateSelectedText"; }
                Assert(conflict, "Duplicate CapsLock & s binding must raise hotkey_conflict_SpeakSelectedText_TranslateSelectedText");
            });

            Run("ConfigurationBridgeService validates, writes TOML & marks reload pending", () =>
            {
                string repo = Path.Combine(tempRoot, "cfg-repo");
                string themeDir = Path.Combine(repo, "tools", "theme-scheduler");
                Directory.CreateDirectory(themeDir);
                File.WriteAllText(Path.Combine(themeDir, "config.toml"), "# header\n[schedule]\nfixed_light_time = \"07:00\"\n");

                using var snap = System.Text.Json.JsonDocument.Parse(ConfigurationBridgeService.GetSnapshotJson(repo, "theme"));
                string rev = snap.RootElement.GetProperty("revision").GetString()!;

                bool badTime = false;
                try
                {
                    ConfigurationBridgeService.ApplyRequestJson(repo, "theme", new
                    {
                        revision = rev,
                        changes = new Dictionary<string, object> { ["schedule.fixed_light_time"] = "25:99" }
                    });
                }
                catch (InvalidOperationException ex) { badTime = ex.Message == "invalid_schedule.fixed_light_time"; }
                Assert(badTime, "Invalid HH:mm must throw invalid_schedule.fixed_light_time");

                using var saved = System.Text.Json.JsonDocument.Parse(ConfigurationBridgeService.ApplyRequestJson(repo, "theme", new
                {
                    revision = rev,
                    changes = new Dictionary<string, object> { ["schedule.fixed_light_time"] = "08:15" }
                }));
                Assert(File.ReadAllText(Path.Combine(themeDir, "config.toml")).Contains("08:15"), "Updated time must be written");
                using var reloadSnap = System.Text.Json.JsonDocument.Parse(ReloadCoordinatorService.GetSnapshotJson(repo));
                Assert(reloadSnap.RootElement.GetProperty("pending").GetArrayLength() == 1, "Schedule change must mark theme pending");
            });

            Run("SettingsSearchCatalogService and StatusBridgeService return valid contracts", () =>
            {
                using var cat = System.Text.Json.JsonDocument.Parse(SettingsSearchCatalogService.GetCatalogJson());
                Assert(cat.RootElement.GetProperty("status").GetString() == "ok", "Catalog status must be ok");
                Assert(cat.RootElement.GetProperty("items").GetArrayLength() >= 100, "Catalog should contain all pages/fields/controls");

                string realRepo = RepoLocator.FindRepositoryRoot()!;
                using var st = System.Text.Json.JsonDocument.Parse(StatusBridgeService.GetStatusJson(realRepo, Environment.ProcessId));
                Assert(st.RootElement.GetProperty("status").GetString() == "ok", "Status must be ok");
                Assert(st.RootElement.GetProperty("components").GetArrayLength() == 5, "Expected 5 resident components");
                Assert(st.RootElement.GetProperty("commit").GetString()!.Length == 40, "Expected 40-hex git commit SHA");
            });

            await RunAsync("CaptureService session-correlated watch writes receipt readable by CaptureActivityService", async () =>
            {
                string repo = Path.Combine(tempRoot, "cap-watch-repo");
                string watchDir = Path.Combine(repo, "watch");
                string extraDir = Path.Combine(repo, "extra");
                string stateDir = Path.Combine(repo, ".toolbox-state");
                Directory.CreateDirectory(watchDir);
                Directory.CreateDirectory(stateDir);
                string tok = "fedcba9876543210fedcba9876543210";
                var started = DateTimeOffset.UtcNow;
                var deadline = started.AddSeconds(10);
                File.WriteAllText(Path.Combine(stateDir, "capture-screenshot.json"),
                    System.Text.Json.JsonSerializer.Serialize(new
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
                Assert(outcome.State == "completed" && outcome.ExtraCopy == "success" && !string.IsNullOrEmpty(outcome.ExtraPath), $"Unexpected outcome: {outcome}");

                string snap = CaptureActivityService.GetSnapshotJson(repo);
                Assert(snap.Contains("\"state\":\"completed\"") && snap.Contains("\"has_file\":true"), $"Activity service did not read receipt: {snap}");
            });

            Run("SceneProfileService applies gaming/presentation while preserving CapsLock and restores original", () =>
            {
                string repo = Path.Combine(tempRoot, "scene-repo");
                Directory.CreateDirectory(Path.Combine(repo, "ahk"));
                string realRepo = RepoLocator.FindRepositoryRoot()!;
                File.Copy(Path.Combine(realRepo, "ahk", "shortcuts.ahk"), Path.Combine(repo, "ahk", "shortcuts.ahk"));

                using var before = System.Text.Json.JsonDocument.Parse(ControlsBridgeService.GetSnapshotJson(repo));
                Assert(before.RootElement.GetProperty("values").GetProperty("feature_FindMouse_enabled").GetBoolean(), "FindMouse starts enabled");

                using var gaming = System.Text.Json.JsonDocument.Parse(SceneProfileService.ApplySceneJson(repo, "gaming"));
                Assert(gaming.RootElement.GetProperty("active").GetString() == "gaming" && gaming.RootElement.GetProperty("can_restore").GetBoolean(), "Gaming scene should be active & restorable");

                using var afterGaming = System.Text.Json.JsonDocument.Parse(ControlsBridgeService.GetSnapshotJson(repo));
                var gv = afterGaming.RootElement.GetProperty("values");
                Assert(!gv.GetProperty("feature_FindMouse_enabled").GetBoolean(), "Gaming scene must disable FindMouse");
                Assert(gv.GetProperty("feature_CapsLockIme_enabled").GetBoolean(), "Gaming scene must preserve CapsLockIme");
                Assert(gv.GetProperty("feature_AudioSwitcher_enabled").GetBoolean(), "Gaming scene keeps AudioSwitcher");

                // Chained switch to presentation keeps original baseline for restore
                SceneProfileService.ApplySceneJson(repo, "presentation");
                using var restored = System.Text.Json.JsonDocument.Parse(SceneProfileService.RestoreJson(repo));
                Assert(restored.RootElement.GetProperty("active").GetString() == "" && !restored.RootElement.GetProperty("can_restore").GetBoolean(), "Restore should clear active scene");

                using var afterRestore = System.Text.Json.JsonDocument.Parse(ControlsBridgeService.GetSnapshotJson(repo));
                Assert(afterRestore.RootElement.GetProperty("values").GetProperty("feature_FindMouse_enabled").GetBoolean(), "FindMouse must be restored to true");
            });

            Run("TranslationHistoryService is opt-in, bounded, deduplicates & exports Markdown", () =>
            {
                string store = Path.Combine(tempRoot, "trans-hist.json");
                Assert(!TranslationHistoryService.IsEnabled(store), "History must default to disabled");
                Assert(!TranslationHistoryService.TryRecord("hello", "你好", store), "Disabled history must not record");

                TranslationHistoryService.SetEnabled(true, store);
                Assert(TranslationHistoryService.TryRecord("hello", "你好", store), "Enabled history should record");
                Assert(TranslationHistoryService.TryRecord("hello", "你好", store), "Duplicate should succeed without adding second entry");
                Assert(TranslationHistoryService.Load(store).Entries.Count == 1, "Consecutive duplicate should be deduplicated");

                string exportDir = Path.Combine(tempRoot, "md-export");
                string mdPath = TranslationHistoryService.ExportMarkdownFile("hello", "你好", exportDir);
                Assert(File.Exists(mdPath), "Exported markdown file must exist");
                string md = File.ReadAllText(mdPath);
                Assert(md.Contains("## 原文") && md.Contains("hello") && md.Contains("## 译文") && md.Contains("你好"), "Markdown content mismatch");

                TranslationHistoryService.Clear(store);
                Assert(TranslationHistoryService.Load(store).Entries.Count == 0, "Clear must empty history entries");
            });

            Run("CredentialsBridgeService supports OpenAI DPAPI save, snapshot & clear roundtrip", () =>
            {
                string repo = Path.Combine(tempRoot, "openai-cred-repo");
                string transDir = Path.Combine(repo, "tools", "translate");
                Directory.CreateDirectory(transDir);
                File.WriteAllText(Path.Combine(transDir, "config.toml"), "[openai]\nbase_url = \"\"\nmodel = \"translategemma\"\n");
                string vault = Path.Combine(tempRoot, "openai.dpapi");

                using var snap = System.Text.Json.JsonDocument.Parse(CredentialsBridgeService.GetSnapshotJson(repo, vault));
                string rev = snap.RootElement.GetProperty("revision").GetString()!;
                var providers = snap.RootElement.GetProperty("providers").EnumerateArray().ToArray();
                Assert(providers.Any(p => p.GetProperty("id").GetString() == "openai"), "openai provider must exist");

                using var saved = System.Text.Json.JsonDocument.Parse(CredentialsBridgeService.ApplyRequestJson(repo, new
                {
                    provider = "openai",
                    revision = rev,
                    changes = new { api_key = "sk-test-12345" }
                }, vault));
                var openaiAfterSave = saved.RootElement.GetProperty("providers").EnumerateArray().Single(p => p.GetProperty("id").GetString() == "openai");
                Assert(openaiAfterSave.GetProperty("fields")[0].GetProperty("source").GetString() == "dpapi", "openai api_key must be stored in dpapi vault");
                Assert(!File.ReadAllText(Path.Combine(transDir, "config.toml")).Contains("sk-test-12345"), "plaintext secret must never enter config.toml");

                string rev2 = saved.RootElement.GetProperty("revision").GetString()!;
                using var cleared = System.Text.Json.JsonDocument.Parse(CredentialsBridgeService.ApplyRequestJson(repo, new
                {
                    provider = "openai",
                    revision = rev2,
                    clear = true
                }, vault));
                Assert(!CredentialStore.LoadAll(vault).ContainsKey("openai.api_key"), "clear must remove openai.api_key from dpapi vault");
            });

            await RunAsync("TranslationEngine RunPromptActionAsync and TestProviderAsync fail closed when unconfigured", async () =>
            {
                string repo = Path.Combine(tempRoot, "trans-probe-repo");
                string transDir = Path.Combine(repo, "tools", "translate");
                Directory.CreateDirectory(transDir);
                File.WriteAllText(Path.Combine(transDir, "config.toml"), "[openai]\nbase_url = \"\"\nmodel = \"translategemma\"\n");
                string vault = Path.Combine(tempRoot, "empty.dpapi");

                var engine = new TranslationEngine(repo, vaultPathOverride: vault);
                var (okPrompt, msgPrompt) = await engine.RunPromptActionAsync("hello world", "polish");
                Assert(!okPrompt && msgPrompt.Contains("openai.base_url"), "Unconfigured OpenAI endpoint must fail closed with guidance");

                var (okAli, msgAli) = await engine.TestProviderAsync("aliyun");
                Assert(!okAli && msgAli.Contains("密钥"), "Unconfigured Aliyun probe must report missing credentials");
            });

            Run("WatchdogService FindAutoHotkeyV2 returns null or an existing executable", () =>
            {
                string repo = RepoLocator.FindRepositoryRoot()!;
                var wd = new WatchdogService(repo);
                string? found = wd.FindAutoHotkeyV2();
                Assert(found == null || File.Exists(found), "FindAutoHotkeyV2 must only return an existing path");
            });
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }

        Console.WriteLine($"Toolbox.Core.Tests summary: {_passed} PASSED, {_failed} FAILED");
        return _failed == 0 ? 0 : 1;
    }

    private static void Run(string name, Action body)
    {
        try { body(); _passed++; Console.WriteLine($"PASS: {name}"); }
        catch (Exception ex) { _failed++; Console.WriteLine($"FAIL: {name} -> {ex.Message}"); }
    }

    private static async Task RunAsync(string name, Func<Task> body)
    {
        try { await body(); _passed++; Console.WriteLine($"PASS: {name}"); }
        catch (Exception ex) { _failed++; Console.WriteLine($"FAIL: {name} -> {ex.Message}"); }
    }

    private static void Assert(bool cond, string message)
    {
        if (!cond) throw new Exception(message);
    }
}
