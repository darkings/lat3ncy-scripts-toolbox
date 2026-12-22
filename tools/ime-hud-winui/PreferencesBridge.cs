using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.Ops;

namespace Lat3ncyToolbox.ImeHudWinUi;

/// <summary>Fixed local helper, JSON stdio, no shell, keys, clipboard or network.</summary>
internal static class PreferencesBridge
{
    // Set only by the explicit isolated native test entry point.
    internal static string? ProbeTools;
    // Isolated tests can hold a successful write response to exercise later edits
    // deterministically. No requests, values or secrets are passed to the callback.
    internal static Func<Task>? ProbeAfterWrite;
    public static async Task<JsonElement> RunAsync(object? request, CancellationToken cancellation, bool defaults = false)
    {
        if (defaults && request != null) throw new ArgumentException("settings_unavailable");
        string repo = ResolveRepoRootOrThrow();
        JsonElement result = await Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            string json = request == null
                ? PreferencesBridgeService.GetSnapshotJson(repo, defaultsOnly: defaults)
                : PreferencesBridgeService.ApplyRequestJson(repo, request);
            return ParseCloned(json);
        }, cancellation);
        if (request != null && ProbeTools != null && ProbeAfterWrite is { } afterWrite)
            await afterWrite().WaitAsync(cancellation);
        return result;
    }

    public static async Task<JsonElement> RunConfigurationAsync(string module, object? request, CancellationToken cancellation)
    {
        if (module is not ("translate" or "tts" or "ocr" or "audio" or "theme" or "power" or "rgb" or "capture" or "raycast"))
            throw new ArgumentException("settings_unavailable");
        string repo = ResolveRepoRootOrThrow();
        JsonElement result = await Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            string json = request == null
                ? ConfigurationBridgeService.GetSnapshotJson(repo, module)
                : ConfigurationBridgeService.ApplyRequestJson(repo, module, request);
            return ParseCloned(json);
        }, cancellation);
        if (request != null && ProbeTools != null && ProbeAfterWrite is { } afterWrite)
            await afterWrite().WaitAsync(cancellation);
        return result;
    }

    public static async Task<JsonElement> RunControlsAsync(object? request, CancellationToken cancellation)
    {
        string repo = ResolveRepoRootOrThrow();
        JsonElement result = await Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            string json = request == null
                ? ControlsBridgeService.GetSnapshotJson(repo)
                : ControlsBridgeService.ApplyRequestJson(repo, request);
            return ParseCloned(json);
        }, cancellation);
        if (request != null && ProbeTools != null && ProbeAfterWrite is { } afterWrite)
            await afterWrite().WaitAsync(cancellation);
        return result;
    }

    public static async Task<JsonElement> RunCredentialsAsync(object? request, CancellationToken cancellation)
    {
        string repo = ResolveRepoRootOrThrow();
        string? vaultOverride = ProbeTools != null ? Path.Combine(repo, ".toolbox-state", "probe-credentials.dpapi") : null;
        JsonElement result = await Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            string json = request == null
                ? CredentialsBridgeService.GetSnapshotJson(repo, vaultOverride)
                : CredentialsBridgeService.ApplyRequestJson(repo, request, vaultOverride);
            return ParseCloned(json);
        }, cancellation);
        if (request != null && ProbeTools != null && ProbeAfterWrite is { } afterWrite)
            await afterWrite().WaitAsync(cancellation);
        return result;
    }

    public static async Task<JsonElement> RunReloadAsync(object? request, CancellationToken cancellation)
    {
        string repo = ResolveRepoRootOrThrow();
        JsonElement result = await Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            string json = request == null
                ? ReloadCoordinatorService.GetSnapshotJson(repo)
                : ReloadCoordinatorService.ApplyRequestJson(repo, request);
            return ParseCloned(json);
        }, cancellation);
        if (request != null && ProbeTools != null && ProbeAfterWrite is { } afterWrite)
            await afterWrite().WaitAsync(cancellation);
        return result;
    }

    public static Task<JsonElement> RunStatusAsync(CancellationToken cancellation) =>
        Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            return ParseCloned(StatusBridgeService.GetStatusJson(ResolveRepoRootOrThrow(), Environment.ProcessId));
        }, cancellation);

    public static Task<JsonElement> RunFullStatusAsync(CancellationToken cancellation) =>
        Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            return ParseCloned(StatusBridgeService.GetFullDiagnosticsJson(ResolveRepoRootOrThrow(), Environment.ProcessId));
        }, cancellation);

    static string ResolveRepoRootOrThrow()
    {
        if (ProbeTools != null)
            return Path.GetDirectoryName(Path.GetFullPath(ProbeTools)) ?? throw new InvalidOperationException("settings_unavailable");
        return RepoLocator.FindRepositoryRoot() ?? throw new InvalidOperationException("settings_unavailable");
    }

    static JsonElement ParseCloned(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    public static Task<JsonElement> RunCaptureActivityAsync(CancellationToken cancellation) =>
        Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            return ParseCloned(CaptureActivityService.GetSnapshotJson(ResolveRepoRootOrThrow()));
        }, cancellation);

    public static Task<JsonElement> RunCaptureRecentActionAsync(string mode, string action, CancellationToken cancellation)
    {
        if (mode is not ("Screenshot" or "Record") || action is not ("open" or "reveal" or "copy"))
            throw new ArgumentException("settings_unavailable");
        return Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            return ParseCloned(CaptureActivityService.ApplyActionJson(ResolveRepoRootOrThrow(), mode, action));
        }, cancellation);
    }

    public static Task<JsonElement> RunMaintenanceCenterAsync(CancellationToken cancellation) =>
        Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            return ParseCloned(MaintenanceCenterService.GetSnapshotJson(ResolveRepoRootOrThrow()));
        }, cancellation);

    public static async Task<JsonElement> RequestMaintenanceCancelAsync(CancellationToken cancellation)
    {
        JsonElement result = await Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            return ParseCloned(MaintenanceCenterService.RequestCancelJson(ResolveRepoRootOrThrow()));
        }, cancellation);
        if (ProbeTools != null && ProbeAfterWrite is { } afterWrite)
            await afterWrite().WaitAsync(cancellation);
        return result;
    }

    public static Task<JsonElement> RunSearchCatalogAsync(CancellationToken cancellation) =>
        Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            return ParseCloned(SettingsSearchCatalogService.GetCatalogJson());
        }, cancellation);

    public static Task<JsonElement> RunScenesAsync(object? request, CancellationToken cancellation) =>
        Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            string repo = ResolveRepoRootOrThrow();
            if (request == null)
                return ParseCloned(SceneProfileService.GetSnapshotJson(repo));

            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(request));
            string action = doc.RootElement.TryGetProperty("action", out var aEl) ? aEl.GetString() ?? "" : "";
            string json = action switch
            {
                "apply" => SceneProfileService.ApplySceneJson(repo, doc.RootElement.GetProperty("scene").GetString() ?? ""),
                "restore" => SceneProfileService.RestoreJson(repo),
                _ => throw new InvalidOperationException("invalid_request")
            };
            return ParseCloned(json);
        }, cancellation);

    static readonly Lazy<string> ResolvedPython = new(LocatePythonExe);

    static string LocatePythonExe()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        // Prefer toolbox-pinned Python 3.14 (uv managed or official installer).
        foreach (string uvRoot in new[]
        {
            Path.Combine(userProfile, "scoop", "persist", "uv", "python", "versions"),
            Path.Combine(localAppData, "uv", "python")
        })
        {
            if (!Directory.Exists(uvRoot)) continue;
            string? match = Directory.EnumerateDirectories(uvRoot, "cpython-3.14*").FirstOrDefault();
            if (match != null)
            {
                string py = Path.Combine(match, "python.exe");
                if (File.Exists(py)) return py;
            }
        }
        string official314 = Path.Combine(localAppData, "Programs", "Python", "Python314", "python.exe");
        if (File.Exists(official314)) return official314;

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string rawDir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (rawDir.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase)) continue;
                string candidate = Path.Combine(rawDir, "python.exe");
                if (File.Exists(candidate)) return candidate;
            }
        }
        string[] fallbacks =
        [
            Path.Combine(userProfile, "scoop", "apps", "python", "current", "python.exe"),
            @"D:\Applications\Scoop\apps\python\current\python.exe",
            Path.Combine(localAppData, "Programs", "Python", "Python313", "python.exe"),
            Path.Combine(localAppData, "Programs", "Python", "Python312", "python.exe"),
            Path.Combine(localAppData, "Programs", "Python", "Python311", "python.exe"),
        ];
        foreach (string c in fallbacks)
            if (File.Exists(c)) return c;
        return "python.exe";
    }

    static async Task<(string Text, bool Overflow)> ReadBoundedAsync(StreamReader reader, int maxChars, CancellationToken ct)
    {
        var sb = new StringBuilder(Math.Min(maxChars, 4096));
        char[] buf = new char[4096];
        bool overflow = false;
        while (true)
        {
            int n = await reader.ReadAsync(buf.AsMemory(), ct);
            if (n == 0) break;
            if (!overflow)
            {
                if (sb.Length + n > maxChars)
                    overflow = true;
                else
                    sb.Append(buf, 0, n);
            }
        }
        return (sb.ToString(), overflow);
    }

    static async Task<JsonElement> RunHelperAsync(string filename, object? request, CancellationToken cancellation,
                                                 string[] arguments, int limit, string? probeTools = null, int seconds = 10)
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        string? helper = null;
        for (int i = 0; i < 7 && directory != null; i++, directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, "tools", filename);
            if (File.Exists(candidate) && Directory.Exists(Path.Combine(directory.FullName, "ahk")))
            {
                helper = candidate;
                break;
            }
        }
        if (probeTools != null || ProbeTools != null) helper = Path.Combine(probeTools ?? ProbeTools!, filename);
        if (helper == null)
            throw new InvalidOperationException("settings_unavailable");

        var start = new ProcessStartInfo(ResolvedPython.Value)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(helper)!,
        };
        start.ArgumentList.Add("-I");
        start.ArgumentList.Add("-S");
        start.ArgumentList.Add(helper);
        if (request != null)
            start.ArgumentList.Add("--apply");
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("settings_unavailable");
        using var killOnCancel = timeout.Token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        });
        try
        {
            Task<(string Text, bool Overflow)> output = ReadBoundedAsync(process.StandardOutput, limit, timeout.Token);
            Task<(string Text, bool Overflow)> error = ReadBoundedAsync(process.StandardError, 8192, timeout.Token);
            if (request != null)
                await process.StandardInput.WriteAsync(JsonSerializer.Serialize(request).AsMemory(), timeout.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            var (json, overflow) = await output;
            await error; // drain bounded, never display private exception/provider details
            if (overflow || json.Length > limit)
                throw new InvalidOperationException("settings_unavailable");
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement result = doc.RootElement;
            if (process.ExitCode != 0 || result.GetProperty("status").GetString() != "ok")
            {
                string? code = result.TryGetProperty("code", out var value) ? value.GetString() : null;
                bool fixedValidation = code != null && (code.StartsWith("invalid_", StringComparison.Ordinal)
                    || code.StartsWith("hotkey_conflict_", StringComparison.Ordinal))
                    && code.Length <= 100 && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.');
                throw new InvalidOperationException(code is "settings_changed_reload" or "protected_config_manual" or "reload_busy" or "reload_capture_busy" or "reload_capture_unavailable" or "reload_disabled" or "stage_not_cancellable" || fixedValidation ? code : "settings_unavailable");
            }
            if (request != null && ProbeTools != null && ProbeAfterWrite is { } afterWrite)
                await afterWrite().WaitAsync(timeout.Token);
            return result.Clone();
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
            }
        }
    }

    internal static async Task VerifyIsolatedWritesAsync()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "tools", "toolbox_controls.py"))) directory = directory.Parent;
        if (directory == null) throw new InvalidOperationException("probe_repo_missing");
        string repo = Path.Combine(directory.FullName, ".tmp", "settings-native-write-" + Guid.NewGuid().ToString("N"));
        string tools = Path.Combine(repo, "tools"); Directory.CreateDirectory(tools); Directory.CreateDirectory(Path.Combine(repo, "ahk"));
        foreach (string file in new[] { "toolbox_preferences.py", "toolbox_controls.py", "toolbox_configuration.py", "configuration_schema.py", "toolbox_credentials.py", "toolbox_reload.py", "toolbox_capture_activity.py", "toolbox_settings_search.py" })
            await File.WriteAllBytesAsync(Path.Combine(tools, file), await File.ReadAllBytesAsync(Path.Combine(directory.FullName, "tools", file)));
        await File.WriteAllBytesAsync(Path.Combine(repo, "ahk", "shortcuts.ahk"), await File.ReadAllBytesAsync(Path.Combine(directory.FullName, "ahk", "shortcuts.ahk")));
        foreach (string module in new[] { "translate", "tts", "theme-scheduler" })
        { Directory.CreateDirectory(Path.Combine(tools, module)); await File.WriteAllTextAsync(Path.Combine(tools, module, "config.toml"), "# isolated probe; no credentials\n"); }
        async Task<JsonElement> Run(string file, object? request, params string[] args) =>
            await RunHelperAsync(file, request, CancellationToken.None, args, 262144, tools);
        JsonElement initial = await Run("toolbox_controls.py", null);
        JsonElement off = await Run("toolbox_controls.py", new { revision = initial.GetProperty("revision").GetString(), changes = new { module_theme_enabled = false } });
        JsonElement read = await Run("toolbox_controls.py", null);
        if (read.GetProperty("values").GetProperty("module_theme_enabled").GetBoolean()) throw new InvalidOperationException("probe_switch_reverted");
        await Run("toolbox_controls.py", new { revision = off.GetProperty("revision").GetString(), changes = new { module_theme_enabled = true } });
        JsonElement prefs = await Run("toolbox_preferences.py", null);
        await Run("toolbox_preferences.py", new { revision = prefs.GetProperty("revision").GetString(), changes = new { translate = new { target_language = "en" } } });
        if ((await Run("toolbox_preferences.py", null)).GetProperty("values").GetProperty("translate").GetProperty("target_language").GetString() != "en")
            throw new InvalidOperationException("probe_preference_not_saved");
        JsonElement config = await Run("toolbox_configuration.py", null, "--module", "theme");
        await Run("toolbox_configuration.py", new { revision = config.GetProperty("revision").GetString(), changes = new Dictionary<string, object> { ["general.show_notification"] = true } }, "--module", "theme");
        if (!(await Run("toolbox_configuration.py", null, "--module", "theme")).GetProperty("fields").EnumerateArray()
            .First(field => field.GetProperty("key").GetString() == "general.show_notification").GetProperty("value").GetBoolean())
            throw new InvalidOperationException("probe_config_not_saved");
        HudLog.Line("settings-write-probe=passed controls=off+on preferences=readback module=readback scope=isolated");
    }
}
