using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.SystemInfra;

namespace Lat3ncyToolbox.Core.Translate;

public sealed record TranslationOutcome(
    bool Ok,
    string Text,
    string Engine,
    string SourceLang,
    string TargetLang,
    bool Cached,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    string? FallbackFrom = null,
    bool Partial = false,
    int TotalSegments = 1,
    int CompletedSegments = 1,
    int FailedSegments = 0,
    int ResumedSegments = 0,
    string? FallbackReason = null);

public sealed record AiPromptPreset(string Id, string Label, string SystemPrompt);

/// <summary>
/// Bounded, text-free per-engine route summary compatible with tools/translate/engine_trace.py.
/// </summary>
public sealed partial class TranslationRouteTrace
{
    private static readonly string[] EngineOrder = ["tencent", "aliyun", "openai", "ollama", "google_gtx", "mymemory"];
    private static readonly HashSet<string> AllowedOutcomes = ["ok", "failed", "cached", "skipped"];
    private static readonly HashSet<string> AllowedKinds = ["none", "credentials", "cooldown", "auth", "timeout", "tls", "http", "network", "response", "too_long", "internal"];

    private sealed class RouteStats
    {
        public int Calls;
        public int Failed;
        public int Cached;
        public int Skipped;
        public long ElapsedMs;
        public string Kind = "none";
    }

    private readonly string _path;
    private readonly string _requestId;
    private readonly Dictionary<string, RouteStats> _routes = new(StringComparer.Ordinal);

    public TranslationRouteTrace(string path, string requestId)
    {
        if (string.IsNullOrWhiteSpace(requestId) || !RequestIdRegex().IsMatch(requestId))
            throw new ArgumentException("invalid_request_id", nameof(requestId));
        _path = path;
        _requestId = requestId;
    }

    public static string NormalizeEngine(string engine) => engine.Trim().ToLowerInvariant() switch
    {
        "google" => "google_gtx",
        "llm" => "openai",
        var other => other
    };

    public static string ClassifyFailureKind(Exception error)
    {
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        Exception? cur = error;
        for (int i = 0; i < 8 && cur != null && seen.Add(cur); i++)
        {
            if (cur is TimeoutException or OperationCanceledException)
                return "timeout";
            if (cur is System.Security.Authentication.AuthenticationException)
                return "tls";
            if (cur is HttpRequestException hre)
                return hre.StatusCode.HasValue ? "http" : "network";
            if (cur is IOException or System.Net.Sockets.SocketException)
                return "network";
            cur = cur.InnerException;
        }
        return error is JsonException or FormatException or InvalidOperationException ? "response" : "internal";
    }

    public void Record(string engine, string outcome, long elapsedMs = 0, string kind = "none")
    {
        string norm = NormalizeEngine(engine);
        if (!EngineOrder.Contains(norm, StringComparer.Ordinal) || !AllowedOutcomes.Contains(outcome) || !AllowedKinds.Contains(kind))
            return;

        if (!_routes.TryGetValue(norm, out var stats))
        {
            stats = new RouteStats();
            _routes[norm] = stats;
        }

        if (outcome is "ok" or "failed")
        {
            stats.Calls = Math.Min(200, stats.Calls + 1);
            stats.ElapsedMs = Math.Min(7_200_000, stats.ElapsedMs + Math.Clamp(elapsedMs, 0, 7_200_000));
            if (outcome == "failed")
                stats.Failed = Math.Min(stats.Calls, stats.Failed + 1);
        }
        else if (outcome == "cached")
        {
            stats.Cached = Math.Min(200, stats.Cached + 1);
        }
        else
        {
            stats.Skipped = Math.Min(200, stats.Skipped + 1);
        }

        if (kind != "none" && (outcome == "failed" || stats.Failed == 0))
            stats.Kind = kind;

        WriteAtomic();
    }

    private void WriteAtomic()
    {
        var sb = new StringBuilder();
        sb.Append("version=1\nrequest_id=").Append(_requestId).Append('\n');
        foreach (string engine in EngineOrder)
        {
            if (!_routes.TryGetValue(engine, out var s))
                continue;
            sb.Append("route_").Append(engine).Append('=')
              .Append(s.Calls).Append(',')
              .Append(s.Failed).Append(',')
              .Append(s.Cached).Append(',')
              .Append(s.Skipped).Append(',')
              .Append(s.ElapsedMs).Append(',')
              .Append(s.Kind).Append('\n');
        }
        try
        {
            AtomicFile.WriteTextAtomic(_path, sb.ToString());
        }
        catch
        {
            // A diagnostic write failure must never fail a usable translation.
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex RequestIdRegex();
}

/// <summary>
/// Native .NET 10 HTTP/2 pooled translation engine with zero cold-start latency.
/// Supports Tencent Cloud (TC3-HMAC-SHA256), Google GTX, and OpenAI-Compatible / local Ollama (TranslateGemma).
/// Reads secrets from DPAPI CredentialStore or env vars (never from plaintext Git-tracked TOML).
/// </summary>
public sealed partial class TranslationEngine
{
    private const int MaxHttpResponseBytes = 2 * 1024 * 1024;
    private const int AuthCooldownSeconds = 300;
    private const int DefaultMaxSegmentChars = 1800;

    private const int MaxVisionImageBytes = 4 * 1024 * 1024;

    private static readonly AiPromptPreset[] BuiltInPresets =
    [
        new("polish", "润色英文", "You are a concise writing editor. Polish the user's text into natural, clear, idiomatic English. Output ONLY the polished text without explanation."),
        new("summarize", "总结要点", "You are a concise assistant. Summarize the key points of the user's text in Simplified Chinese using short bullet points."),
        new("explain", "解释代码", "You are a senior software engineer. Explain what the user's code or technical snippet does concisely in Simplified Chinese."),
        new("fix_grammar", "纠错与改写", "You are a careful editor. Fix grammar, spelling, and awkward phrasing while preserving meaning and original language. Output ONLY the corrected text without explanation."),
        new("dictionary", "词典释义", "You are a concise bilingual dictionary. For the given word or short phrase, output in Simplified Chinese: 1) part of speech & pronunciation (IPA), 2) core meanings, 3) 1-2 short example sentences with Chinese translation.")
    ];

    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        ConnectTimeout = TimeSpan.FromSeconds(5),
        AutomaticDecompression = System.Net.DecompressionMethods.All
    })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    private readonly string _repoRoot;
    private readonly RollingLogger _logger;
    private readonly HttpClient _http;
    private readonly string? _vaultPathOverride;
    private readonly string? _cooldownPathOverride;
    private readonly string? _cachePathOverride;
    private readonly bool _allowEnvFallback;

    public TranslationEngine(
        string repoRoot,
        HttpClient? httpClient = null,
        RollingLogger? logger = null,
        string? vaultPathOverride = null,
        string? cooldownPathOverride = null,
        bool? allowEnvFallback = null,
        string? cachePathOverride = null)
    {
        _repoRoot = RepoLocator.CanonicalizePath(repoRoot);
        _http = httpClient ?? SharedHttp;
        _logger = logger ?? new RollingLogger(Path.Combine(RepoLocator.GetLocalAppDataRoot(), "translate.log"));
        _vaultPathOverride = vaultPathOverride;
        _cooldownPathOverride = cooldownPathOverride;
        _cachePathOverride = cachePathOverride
            ?? (vaultPathOverride != null
                ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(vaultPathOverride)) ?? RepoLocator.GetLocalAppDataRoot(), "translate-cache-test.json")
                : null);
        _allowEnvFallback = allowEnvFallback ?? (vaultPathOverride == null);
    }

    private string? ResolveSecret(string key, string? envVarName = null) =>
        CredentialStore.ResolveSecret(key, envVarName, _vaultPathOverride, _allowEnvFallback);

    public string ConfigPath => Path.Combine(_repoRoot, "tools", "translate", "config.toml");

    public IReadOnlyList<AiPromptPreset> GetAiPromptPresets() =>
        GetAiPromptPresets(TomlDocumentStore.LoadFile(ConfigPath));

    public static IReadOnlyList<AiPromptPreset> BuiltInAiPresets => BuiltInPresets;

    public static void SaveAiPromptPresets(string repoRoot, IReadOnlyList<AiPromptPreset> customPresets)
    {
        string cfgPath = Path.Combine(RepoLocator.CanonicalizePath(repoRoot), "tools", "translate", "config.toml");
        byte[] raw = File.Exists(cfgPath) ? AtomicFile.ReadBytesBounded(cfgPath, 256 * 1024) : [];
        var doc = TomlDocumentStore.Parse(raw);

        // Preserve non-ai_prompts lines verbatim and rewrite [ai_prompts] cleanly.
        bool hasBom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
        string text = Encoding.UTF8.GetString(raw, hasBom ? 3 : 0, raw.Length - (hasBom ? 3 : 0));
        string nl = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var keptLines = new List<string>();
        bool inAiPrompts = false;
        foreach (string line in text.Replace("\r\n", "\n").Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.StartsWith('['))
            {
                inAiPrompts = string.Equals(trimmed, "[ai_prompts]", StringComparison.OrdinalIgnoreCase);
                if (inAiPrompts) continue;
            }
            if (inAiPrompts) continue;
            keptLines.Add(line);
        }

        while (keptLines.Count > 0 && string.IsNullOrWhiteSpace(keptLines[^1]))
            keptLines.RemoveAt(keptLines.Count - 1);

        if (customPresets.Count > 0)
        {
            if (keptLines.Count > 0) keptLines.Add("");
            keptLines.Add("[ai_prompts]");
            foreach (var p in customPresets)
            {
                string id = p.Id.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(id) || string.IsNullOrWhiteSpace(p.SystemPrompt))
                    continue;
                string label = string.IsNullOrWhiteSpace(p.Label) ? id : p.Label.Trim().Replace('|', '/');
                string val = $"{label} | {p.SystemPrompt.Trim()}";
                keptLines.Add($"{id} = {TomlDocumentStore.SerializeValue(val)}");
            }
        }

        var enc = new UTF8Encoding(hasBom);
        string body = string.Join(nl, keptLines) + nl;
        byte[] pre = enc.GetPreamble();
        byte[] content = enc.GetBytes(body);
        byte[] outBytes = new byte[pre.Length + content.Length];
        Buffer.BlockCopy(pre, 0, outBytes, 0, pre.Length);
        Buffer.BlockCopy(content, 0, outBytes, pre.Length, content.Length);
        _ = doc;
        AtomicFile.WriteBytesAtomic(cfgPath, outBytes);
    }

    public static void ResetAiPromptPresets(string repoRoot) => SaveAiPromptPresets(repoRoot, []);

    public Dictionary<string, string> LoadGlossary()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string[] paths =
        [
            Path.Combine(_repoRoot, "tools", "translate", "glossary.toml"),
            Path.Combine(RepoLocator.GetLocalAppDataRoot(), "glossary.toml")
        ];
        foreach (string p in paths)
        {
            if (!File.Exists(p)) continue;
            try
            {
                var doc = TomlDocumentStore.LoadFile(p);
                foreach (var (k, e) in doc.Entries)
                {
                    if (e.Value is string v && !string.IsNullOrWhiteSpace(k) && !string.IsNullOrWhiteSpace(v))
                        map[k.Trim()] = v.Trim();
                }
            }
            catch { }
        }
        return map;
    }

    private string BuildGlossaryHint(string inputText)
    {
        var glossary = LoadGlossary();
        if (glossary.Count == 0 || string.IsNullOrWhiteSpace(inputText))
            return "";
        var hits = glossary
            .Where(kv => inputText.Contains(kv.Key, StringComparison.OrdinalIgnoreCase))
            .Take(20)
            .Select(kv => $"- {kv.Key} => {kv.Value}")
            .ToArray();
        return hits.Length == 0
            ? ""
            : "\nApply these preferred terminology translations when relevant:\n" + string.Join("\n", hits);
    }

    public async Task<(bool Ok, string Text)> AnalyzeImageStreamAsync(
        byte[] imageBytes,
        string mimeType,
        string prompt,
        Func<string, Task>? onChunk = null,
        CancellationToken ct = default)
    {
        if (imageBytes == null || imageBytes.Length == 0)
            return (false, "图片内容为空。");
        if (imageBytes.Length > MaxVisionImageBytes)
            return (false, $"图片超出上限（最大 {MaxVisionImageBytes / (1024 * 1024)} MB）。");

        var cfg = TomlDocumentStore.LoadFile(ConfigPath);
        string baseUrl = cfg.GetString("openai.base_url", "").TrimEnd('/');
        string model = cfg.GetString("openai.vision_model", cfg.GetString("openai.model", "translategemma"));
        if (string.IsNullOrWhiteSpace(baseUrl))
            return (false, "请先在「翻译设置 → 高级设置」中填写 OpenAI / Ollama 接口地址（openai.base_url）。");

        double timeoutSec = Math.Clamp(cfg.GetDouble("timeout_s", 4.0), 0.25, 30.0);
        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reqCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(60.0, timeoutSec * 6.0)));

        string safeMime = string.IsNullOrWhiteSpace(mimeType) ? "image/png" : mimeType.Trim().ToLowerInvariant();
        string dataUrl = $"data:{safeMime};base64,{Convert.ToBase64String(imageBytes)}";
        string effectivePrompt = string.IsNullOrWhiteSpace(prompt)
            ? "请用简体中文简洁准确地解读这张截图的内容（如代码、公式、报错信息或图表要点）。"
            : prompt.Trim();
        bool wantsStream = onChunk != null;

        try
        {
            string? apiKey = ResolveSecret("openai.api_key", "OPENAI_API_KEY");
            string payload = JsonSerializer.Serialize(new
            {
                model,
                temperature = 0.2,
                stream = wantsStream,
                messages = new object[]
                {
                    new
                    {
                        role = "user",
                        content = new object[]
                        {
                            new { type = "text", text = effectivePrompt },
                            new { type = "image_url", image_url = new { url = dataUrl } }
                        }
                    }
                }
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/chat/completions");
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            if (!string.IsNullOrWhiteSpace(apiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            if (!wantsStream)
            {
                string body = await SendBoundedAsync(req, reqCts.Token);
                using var doc = JsonDocument.Parse(body);
                return (true, ExtractOpenAiContent(doc.RootElement));
            }

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, reqCts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                if ((int)resp.StatusCode is 401 or 403)
                    throw new AuthFailedException($"http_{(int)resp.StatusCode}");
                throw new HttpRequestException($"http_{(int)resp.StatusCode}");
            }

            string? mediaType = resp.Content.Headers.ContentType?.MediaType;
            if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(reqCts.Token);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var sb = new StringBuilder();
                int bytesRead = 0;
                while (true)
                {
                    string? line = await reader.ReadLineAsync(reqCts.Token);
                    if (line == null) break;
                    bytesRead += Encoding.UTF8.GetByteCount(line) + 1;
                    if (bytesRead > MaxHttpResponseBytes)
                        throw new InvalidDataException("response_too_large");
                    if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
                    string data = line[5..].Trim();
                    if (string.IsNullOrEmpty(data)) continue;
                    if (data == "[DONE]") break;
                    string? delta = TryExtractSseDelta(data);
                    if (!string.IsNullOrEmpty(delta))
                    {
                        sb.Append(delta);
                        await onChunk!(sb.ToString());
                    }
                }
                string finalText = sb.ToString().Trim();
                if (string.IsNullOrEmpty(finalText))
                    throw new InvalidOperationException("empty_choices");
                return (true, finalText);
            }
            else
            {
                string body = await ReadResponseContentBoundedAsync(resp, reqCts.Token);
                using var doc = JsonDocument.Parse(body);
                string content = ExtractOpenAiContent(doc.RootElement);
                await onChunk!(content);
                return (true, content);
            }
        }
        catch (AuthFailedException ex) { return (false, $"AI 鉴权失败（{ex.Message}），请检查 API Key。"); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return (false, "AI 视觉解读超时，请检查模型服务。"); }
        catch (Exception ex) { return (false, $"AI 视觉解读失败（{ex.GetType().Name}）"); }
    }

    public static IReadOnlyList<AiPromptPreset> GetAiPromptPresets(TomlDocumentStore.TomlDocument cfg)
    {
        var list = new List<AiPromptPreset>(BuiltInPresets);
        var indexById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < list.Count; i++)
            indexById[list[i].Id] = i;

        const string prefix = "ai_prompts.";
        foreach (var (key, entry) in cfg.Entries)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal) || entry.Value is not string raw)
                continue;
            string id = key[prefix.Length..].Trim().ToLowerInvariant();
            string trimmed = raw.Trim();
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(trimmed))
                continue;

            string label = id;
            string prompt = trimmed;
            int bar = trimmed.IndexOf('|');
            if (bar > 0 && bar < trimmed.Length - 1)
            {
                string maybeLabel = trimmed[..bar].Trim();
                string maybePrompt = trimmed[(bar + 1)..].Trim();
                if (!string.IsNullOrEmpty(maybeLabel) && !string.IsNullOrEmpty(maybePrompt))
                {
                    label = maybeLabel;
                    prompt = maybePrompt;
                }
            }

            var preset = new AiPromptPreset(id, label, prompt);
            if (indexById.TryGetValue(id, out int idx))
                list[idx] = preset;
            else
            {
                indexById[id] = list.Count;
                list.Add(preset);
            }
        }
        return list;
    }

    public static (string Source, string Target) ResolveDirection(string text, string sourcePref, string targetPref)
    {
        string src = NormalizeLang(sourcePref);
        string tgt = NormalizeLang(targetPref);

        if (src == "auto")
        {
            int zh = 0, en = 0;
            foreach (char c in text)
            {
                if (c is >= '\u4E00' and <= '\u9FFF') zh++;
                else if (c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z')) en++;
            }
            src = zh >= en && zh > 0 ? "zh" : "en";
        }
        if (tgt == "auto")
            tgt = src == "zh" ? "en" : "zh";

        return (src, tgt);
    }

    public static string NormalizeLang(string? lang) =>
        (lang?.Trim().ToLowerInvariant()) switch
        {
            null or "" or "auto" => "auto",
            "zh" or "zh-cn" or "zh-hans" or "zh-tw" or "zh-hant" => "zh",
            "en" or "en-us" or "en-gb" => "en",
            _ => "auto"
        };

    public async Task<TranslationOutcome> TranslateAsync(
        string text,
        string? sourceOverride = null,
        string? targetOverride = null,
        CancellationToken ct = default) =>
        await TranslateWithProgressAsync(text, sourceOverride, targetOverride, null, null, null, ct);

    public async Task<TranslationOutcome> TranslateWithProgressAsync(
        string text,
        string? sourceOverride = null,
        string? targetOverride = null,
        string? resumeFilePath = null,
        string? progressOutputFile = null,
        string? requestId = null,
        CancellationToken ct = default,
        string? traceFilePath = null)
    {
        if (!ControlsStore.IsModuleEnabled(_repoRoot, "translate", defaultWhenMissing: true))
            return new TranslationOutcome(false, "", "none", "auto", "auto", false, "disabled", "翻译已在工具箱设置中关闭", TotalSegments: 1, CompletedSegments: 0, FailedSegments: 1);

        TranslationRouteTrace? trace = CreateRouteTrace(traceFilePath, requestId, resumeFilePath, progressOutputFile);

        string trimmed = text?.Trim() ?? "";
        if (string.IsNullOrEmpty(trimmed))
            return new TranslationOutcome(false, "", "none", "auto", "auto", false, "empty", "没有可翻译的文本", TotalSegments: 1, CompletedSegments: 0, FailedSegments: 1);

        var cfg = TomlDocumentStore.LoadFile(ConfigPath);
        int maxChars = Math.Clamp(cfg.GetInt("max_chars", 5000), 100, 20000);
        if (trimmed.Length > maxChars)
            return new TranslationOutcome(false, "", "none", "auto", "auto", false, "too_long", $"文本超出上限 ({maxChars} 字)", TotalSegments: 1, CompletedSegments: 0, FailedSegments: 1);

        if (SymbolsOrDigitsOnlyRegex().IsMatch(trimmed))
            return new TranslationOutcome(true, trimmed, "identity", "auto", "auto", false);

        string srcPref = sourceOverride ?? cfg.GetString("source_language", "auto");
        string tgtPref = targetOverride ?? cfg.GetString("target_language", "auto");
        var (src, tgt) = ResolveDirection(trimmed, srcPref, tgtPref);
        if (src == tgt)
            return new TranslationOutcome(true, trimmed, "identity", src, tgt, false);

        string primary = cfg.GetString("engine", "tencent").Trim().ToLowerInvariant();
        bool fallbackWithoutCreds = cfg.GetBool("fallback_without_credentials", true);
        bool fallbackOnAuth = cfg.GetBool("fallback_on_auth_error", true);
        double timeoutSec = Math.Clamp(cfg.GetDouble("timeout_s", 4.0), 0.25, 30.0);
        int maxCacheFiles = Math.Clamp(cfg.GetInt("cache.max_files", 500), 10, 10000);

        if (trimmed.Length > DefaultMaxSegmentChars)
        {
            var segments = SplitIntoSegments(trimmed, DefaultMaxSegmentChars);
            if (segments.Count > 1)
            {
                string checkpointHash = Sha256Hex($"{src}|{tgt}|{trimmed}");
                var restored = TryLoadCheckpoint(resumeFilePath, checkpointHash, segments.Count);
                int total = segments.Count;
                var translatedSegs = new string?[total];
                int completed = 0;
                int resumed = 0;
                int failed = 0;
                string lastEngine = primary;
                string? anyFallbackFrom = null;
                string? anyFallbackReason = null;
                string? firstErrorCode = null;
                string? firstErrorMessage = null;
                bool allCached = true;

                for (int i = 0; i < total; i++)
                {
                    var (segText, _) = segments[i];
                    if (string.IsNullOrWhiteSpace(segText))
                    {
                        translatedSegs[i] = segText;
                        completed++;
                        continue;
                    }

                    if (restored != null && restored.TryGetValue(i, out string? saved) && !string.IsNullOrEmpty(saved))
                    {
                        translatedSegs[i] = saved;
                        completed++;
                        resumed++;
                        continue;
                    }

                    var segOutcome = await TranslateSingleAsync(
                        segText, src, tgt, primary, fallbackWithoutCreds, fallbackOnAuth, timeoutSec, maxCacheFiles, cfg, ct, trace);
                    if (!segOutcome.Ok)
                    {
                        failed++;
                        firstErrorCode ??= segOutcome.ErrorCode;
                        firstErrorMessage ??= segOutcome.ErrorMessage;
                        allCached = false;
                    }
                    else
                    {
                        translatedSegs[i] = segOutcome.Text;
                        completed++;
                        lastEngine = segOutcome.Engine;
                        if (!string.IsNullOrEmpty(segOutcome.FallbackFrom))
                        {
                            anyFallbackFrom ??= segOutcome.FallbackFrom;
                            anyFallbackReason ??= segOutcome.FallbackReason;
                        }
                        allCached &= segOutcome.Cached;
                        SaveCheckpoint(resumeFilePath, checkpointHash, total, translatedSegs);
                    }

                    WriteProgressProtocol(progressOutputFile, requestId, completed, total, failed);
                }

                if (failed == 0)
                {
                    DeleteCheckpoint(resumeFilePath);
                    var combined = new StringBuilder(trimmed.Length + 64);
                    for (int i = 0; i < total; i++)
                    {
                        combined.Append(translatedSegs[i] ?? "");
                        combined.Append(segments[i].Separator);
                    }
                    return new TranslationOutcome(
                        true,
                        combined.ToString(),
                        lastEngine,
                        src,
                        tgt,
                        allCached,
                        FallbackFrom: anyFallbackFrom,
                        Partial: false,
                        TotalSegments: total,
                        CompletedSegments: completed,
                        FailedSegments: 0,
                        ResumedSegments: resumed,
                        FallbackReason: anyFallbackReason);
                }

                if (completed > 0)
                {
                    var partialBuilder = new StringBuilder(trimmed.Length + 64);
                    for (int i = 0; i < total; i++)
                    {
                        partialBuilder.Append(translatedSegs[i] ?? segments[i].Text);
                        partialBuilder.Append(segments[i].Separator);
                    }
                    return new TranslationOutcome(
                        false,
                        partialBuilder.ToString(),
                        "mixed",
                        src,
                        tgt,
                        false,
                        ErrorCode: NormalizeAhkErrorCode(firstErrorCode),
                        ErrorMessage: firstErrorMessage ?? "部分段落翻译失败，可重试",
                        FallbackFrom: anyFallbackFrom,
                        Partial: true,
                        TotalSegments: total,
                        CompletedSegments: completed,
                        FailedSegments: failed,
                        ResumedSegments: resumed,
                        FallbackReason: anyFallbackReason);
                }

                return new TranslationOutcome(
                    false,
                    "",
                    lastEngine,
                    src,
                    tgt,
                    false,
                    ErrorCode: NormalizeAhkErrorCode(firstErrorCode),
                    ErrorMessage: firstErrorMessage ?? "翻译服务暂时不可用",
                    FallbackFrom: anyFallbackFrom,
                    Partial: false,
                    TotalSegments: total,
                    CompletedSegments: 0,
                    FailedSegments: failed,
                    ResumedSegments: resumed,
                    FallbackReason: anyFallbackReason);
            }
        }

        return await TranslateSingleAsync(
            trimmed, src, tgt, primary, fallbackWithoutCreds, fallbackOnAuth, timeoutSec, maxCacheFiles, cfg, ct, trace);
    }

    private TranslationRouteTrace? CreateRouteTrace(string? traceFilePath, string? requestId, string? resumeFilePath, string? progressOutputFile)
    {
        if (string.IsNullOrWhiteSpace(traceFilePath) || string.IsNullOrWhiteSpace(requestId))
            return null;
        try
        {
            string fullTrace = Path.GetFullPath(traceFilePath);
            string[] reserved = [ConfigPath, resumeFilePath ?? "", progressOutputFile ?? ""];
            foreach (string res in reserved)
            {
                if (!string.IsNullOrWhiteSpace(res) && string.Equals(fullTrace, Path.GetFullPath(res), StringComparison.OrdinalIgnoreCase))
                    return null;
            }
            return new TranslationRouteTrace(fullTrace, requestId);
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizeAhkErrorCode(string? code) => code switch
    {
        "auth_failed" or "auth_cooldown" or "credentials_missing" => "auth",
        "timeout" => "timeout",
        "too_long" => "too_long",
        "config" => "config",
        _ => "network"
    };

    private static Dictionary<int, string>? TryLoadCheckpoint(string? path, string expectedHash, int expectedTotal)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(AtomicFile.ReadTextBounded(path, 512 * 1024));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("hash", out var hEl) || !string.Equals(hEl.GetString(), expectedHash, StringComparison.Ordinal))
                return null;
            if (!root.TryGetProperty("total", out var tEl) || !tEl.TryGetInt32(out int total) || total != expectedTotal)
                return null;
            if (!root.TryGetProperty("segments", out var segEl) || segEl.ValueKind != JsonValueKind.Object)
                return null;
            var map = new Dictionary<int, string>();
            foreach (var prop in segEl.EnumerateObject())
            {
                if (int.TryParse(prop.Name, out int idx) && idx >= 0 && idx < expectedTotal && prop.Value.ValueKind == JsonValueKind.String)
                    map[idx] = prop.Value.GetString() ?? "";
            }
            return map;
        }
        catch { return null; }
    }

    private static void SaveCheckpoint(string? path, string hash, int total, string?[] translatedSegs)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var dict = new Dictionary<string, string>();
            for (int i = 0; i < translatedSegs.Length; i++)
            {
                if (translatedSegs[i] != null)
                    dict[i.ToString()] = translatedSegs[i]!;
            }
            AtomicFile.WriteTextAtomic(path, JsonSerializer.Serialize(new { version = 1, hash, total, segments = dict }));
        }
        catch { }
    }

    private static void DeleteCheckpoint(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void WriteProgressProtocol(string? outputFile, string? requestId, int completed, int total, int failed)
    {
        if (string.IsNullOrWhiteSpace(outputFile)) return;
        try
        {
            string reqLine = !string.IsNullOrWhiteSpace(requestId) ? $"version=1\nrequest_id={requestId}\n" : "version=1\n";
            AtomicFile.WriteTextAtomic(outputFile, $"{reqLine}status=progress\ncompleted={completed}\ntotal={total}\nfailed={failed}\n");
        }
        catch { }
    }

    private async Task<TranslationOutcome> TranslateSingleAsync(
        string trimmed,
        string src,
        string tgt,
        string primary,
        bool fallbackWithoutCreds,
        bool fallbackOnAuth,
        double timeoutSec,
        int maxCacheFiles,
        TomlDocumentStore.TomlDocument cfg,
        CancellationToken ct,
        TranslationRouteTrace? trace = null)
    {
        var chain = BuildEngineChain(primary, cfg);
        string? lastError = null;
        string? fallbackFrom = null;
        string? fallbackReason = null;
        foreach (string engine in chain)
        {
            if (TryReadCache(engine, src, tgt, trimmed, out string cached))
            {
                trace?.Record(engine, "cached");
                return new TranslationOutcome(true, cached, engine, src, tgt, true, FallbackFrom: engine != primary ? (fallbackFrom ?? primary) : null, FallbackReason: engine != primary ? fallbackReason : null);
            }

            string? cooldownFp = fallbackOnAuth ? ComputeAuthCooldownFingerprint(engine, cfg) : null;
            if (cooldownFp != null && IsAuthCooldownActive(cooldownFp))
            {
                lastError = "auth_cooldown";
                fallbackFrom ??= engine;
                fallbackReason ??= "auth";
                trace?.Record(engine, "skipped", 0, "cooldown");
                _logger.Warn($"engine={engine} skipped due to auth_cooldown");
                continue;
            }

            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                string translated = engine switch
                {
                    "tencent" => await TranslateTencentAsync(trimmed, src, tgt, cfg, reqCts.Token),
                    "aliyun" => await TranslateAliyunAsync(trimmed, src, tgt, cfg, reqCts.Token),
                    "google_gtx" or "google" => await TranslateGoogleGtxAsync(trimmed, src, tgt, reqCts.Token),
                    "openai" or "llm" or "ollama" => await TranslateOpenAiCompatibleAsync(trimmed, src, tgt, cfg, reqCts.Token),
                    _ => throw new InvalidOperationException($"unsupported_engine:{engine}")
                };
                sw.Stop();
                trace?.Record(engine, "ok", sw.ElapsedMilliseconds);

                if (cooldownFp != null)
                    ClearAuthCooldown(cooldownFp);
                WriteCache(engine, src, tgt, trimmed, translated, maxCacheFiles);
                return new TranslationOutcome(true, translated, engine, src, tgt, false, FallbackFrom: engine != primary ? (fallbackFrom ?? primary) : null, FallbackReason: engine != primary ? fallbackReason : null);
            }
            catch (MissingCredentialsException)
            {
                sw.Stop();
                trace?.Record(engine, "skipped", 0, "credentials");
                if (!fallbackWithoutCreds)
                    return new TranslationOutcome(false, "", engine, src, tgt, false, "credentials_missing", "翻译服务尚未配置密钥");
                lastError = "credentials_missing";
                fallbackFrom ??= engine;
                fallbackReason ??= "credentials";
                continue;
            }
            catch (AuthFailedException)
            {
                sw.Stop();
                trace?.Record(engine, "failed", sw.ElapsedMilliseconds, "auth");
                if (!fallbackOnAuth)
                    return new TranslationOutcome(false, "", engine, src, tgt, false, "auth_failed", "翻译密钥无效或鉴权失败");
                if (cooldownFp != null)
                    RecordAuthCooldown(cooldownFp);
                lastError = "auth_failed";
                fallbackFrom ??= engine;
                fallbackReason ??= "auth";
                continue;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                sw.Stop();
                trace?.Record(engine, "failed", sw.ElapsedMilliseconds, "timeout");
                lastError = "timeout";
                fallbackFrom ??= engine;
                fallbackReason ??= "timeout";
                _logger.Warn($"engine={engine} failed kind=timeout");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                sw.Stop();
                trace?.Record(engine, "failed", sw.ElapsedMilliseconds, TranslationRouteTrace.ClassifyFailureKind(ex));
                lastError = ex.GetType().Name;
                fallbackFrom ??= engine;
                fallbackReason ??= "network";
                _logger.Warn($"engine={engine} failed kind={lastError}");
            }
        }

        return new TranslationOutcome(false, "", primary, src, tgt, false, lastError ?? "network", "翻译服务暂时不可用");
    }

    public static List<(string Text, string Separator)> SplitIntoSegments(string text, int maxSegmentChars = DefaultMaxSegmentChars)
    {
        var result = new List<(string Text, string Separator)>();
        if (string.IsNullOrEmpty(text))
            return result;
        if (text.Length <= maxSegmentChars)
        {
            result.Add((text, ""));
            return result;
        }

        // First split on paragraph breaks ("\r\n\r\n" or "\n\n") preserving exact separators.
        var blocks = SplitPreservingSeparator(text, "\r\n\r\n", "\n\n");
        foreach (var (block, sep) in blocks)
        {
            if (block.Length <= maxSegmentChars)
            {
                result.Add((block, sep));
                continue;
            }

            // Next split oversized paragraphs on single newlines.
            var lines = SplitPreservingSeparator(block, "\r\n", "\n");
            for (int li = 0; li < lines.Count; li++)
            {
                string line = lines[li].Text;
                string lineSep = li == lines.Count - 1 ? sep : lines[li].Separator;
                if (line.Length <= maxSegmentChars)
                {
                    result.Add((line, lineSep));
                    continue;
                }

                // Fall back to sentence/space-aware chunking without breaking UTF-16 surrogate pairs.
                int pos = 0;
                while (pos < line.Length)
                {
                    int remaining = line.Length - pos;
                    if (remaining <= maxSegmentChars)
                    {
                        result.Add((line[pos..], lineSep));
                        break;
                    }

                    int limit = pos + maxSegmentChars;
                    int cut = -1;
                    int minCut = pos + Math.Max(1, maxSegmentChars / 2);
                    for (int i = limit - 1; i >= minCut; i--)
                    {
                        char ch = line[i];
                        if (ch is '。' or '！' or '？' or '.' or '!' or '?' or ';' or '；')
                        {
                            cut = i + 1;
                            break;
                        }
                    }
                    if (cut < 0)
                    {
                        for (int i = limit - 1; i >= minCut; i--)
                        {
                            if (char.IsWhiteSpace(line[i]))
                            {
                                cut = i + 1;
                                break;
                            }
                        }
                    }
                    if (cut < 0)
                    {
                        cut = limit;
                        if (cut > pos && cut < line.Length && char.IsHighSurrogate(line[cut - 1]) && char.IsLowSurrogate(line[cut]))
                            cut--;
                    }
                    result.Add((line[pos..cut], ""));
                    pos = cut;
                }
            }
        }
        return result;
    }

    private static List<(string Text, string Separator)> SplitPreservingSeparator(string text, string sepA, string sepB)
    {
        var items = new List<(string Text, string Separator)>();
        int start = 0;
        while (start < text.Length)
        {
            int idxA = text.IndexOf(sepA, start, StringComparison.Ordinal);
            int idxB = text.IndexOf(sepB, start, StringComparison.Ordinal);
            int idx;
            string sep;
            if (idxA >= 0 && (idxB < 0 || idxA <= idxB)) { idx = idxA; sep = sepA; }
            else if (idxB >= 0) { idx = idxB; sep = sepB; }
            else
            {
                items.Add((text[start..], ""));
                break;
            }
            items.Add((text[start..idx], sep));
            start = idx + sep.Length;
        }
        return items;
    }

    public async Task<(bool Ok, string Message)> TestProviderAsync(string provider, CancellationToken ct = default)
    {
        var cfg = TomlDocumentStore.LoadFile(ConfigPath);
        double timeoutSec = Math.Clamp(cfg.GetDouble("timeout_s", 4.0), 0.25, 30.0);
        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reqCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(45.0, timeoutSec * 5.0)));
        string p = provider.Trim().ToLowerInvariant();
        try
        {
            string sample = p switch
            {
                "tencent" => await TranslateTencentAsync("hello", "en", "zh", cfg, reqCts.Token),
                "aliyun" => await TranslateAliyunAsync("hello", "en", "zh", cfg, reqCts.Token),
                "openai" or "llm" or "ollama" => await TranslateOpenAiCompatibleAsync("hello", "en", "zh", cfg, reqCts.Token),
                _ => throw new InvalidOperationException("unsupported_provider")
            };
            string preview = sample.Length > 24 ? sample[..24] + "…" : sample;
            return (true, $"连通正常（hello → {preview}）");
        }
        catch (MissingCredentialsException)
        {
            return (false, p == "openai" ? "未配置接口地址（请先在下方高级设置填写 openai.base_url）" : "尚未配置完整密钥");
        }
        catch (AuthFailedException ex)
        {
            return (false, $"鉴权失败（{ex.Message}），请检查密钥是否正确");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, "请求超时，请检查网络连接");
        }
        catch (Exception ex)
        {
            return (false, $"连通失败（{ex.GetType().Name}）");
        }
    }

    public Task<(bool Ok, string Text)> RunPromptActionAsync(string text, string action, CancellationToken ct = default) =>
        StreamPromptActionAsync(text, action, null, ct);

    public async Task<(bool Ok, string Text)> StreamPromptActionAsync(
        string text,
        string action,
        Action<string>? onDelta,
        CancellationToken ct = default)
    {
        string trimmed = text?.Trim() ?? "";
        if (string.IsNullOrEmpty(trimmed))
            return (false, "没有可处理的原文");

        var cfg = TomlDocumentStore.LoadFile(ConfigPath);
        string baseUrl = cfg.GetString("openai.base_url", "").TrimEnd('/');
        string model = cfg.GetString("openai.model", "translategemma");
        if (string.IsNullOrWhiteSpace(baseUrl))
            return (false, "请先在「翻译设置 → 高级设置」中填写 OpenAI / Ollama 接口地址（openai.base_url）。");

        double timeoutSec = Math.Clamp(cfg.GetDouble("timeout_s", 4.0), 0.25, 30.0);
        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reqCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(45.0, timeoutSec * 5.0)));

        string actionId = action.Trim().ToLowerInvariant();
        var preset = GetAiPromptPresets(cfg).FirstOrDefault(p => string.Equals(p.Id, actionId, StringComparison.OrdinalIgnoreCase));
        string systemPrompt = (preset?.SystemPrompt ?? "Respond concisely in Simplified Chinese.") + BuildGlossaryHint(trimmed);
        bool wantsStream = onDelta != null;

        try
        {
            string? apiKey = ResolveSecret("openai.api_key", "OPENAI_API_KEY");
            string payload = JsonSerializer.Serialize(new
            {
                model,
                temperature = 0.2,
                stream = wantsStream,
                messages = new[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = trimmed }
                }
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/chat/completions");
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            if (!string.IsNullOrWhiteSpace(apiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            if (!wantsStream)
            {
                string body = await SendBoundedAsync(req, reqCts.Token);
                using var doc = JsonDocument.Parse(body);
                return (true, ExtractOpenAiContent(doc.RootElement));
            }

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, reqCts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                if ((int)resp.StatusCode is 401 or 403)
                    throw new AuthFailedException($"http_{(int)resp.StatusCode}");
                throw new HttpRequestException($"http_{(int)resp.StatusCode}");
            }

            string? mediaType = resp.Content.Headers.ContentType?.MediaType;
            if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(reqCts.Token);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var sb = new StringBuilder();
                int bytesRead = 0;
                while (true)
                {
                    string? line = await reader.ReadLineAsync(reqCts.Token);
                    if (line == null) break;
                    bytesRead += Encoding.UTF8.GetByteCount(line) + 1;
                    if (bytesRead > MaxHttpResponseBytes)
                        throw new InvalidDataException("response_too_large");

                    if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                        continue;
                    string data = line[5..].Trim();
                    if (string.IsNullOrEmpty(data)) continue;
                    if (data == "[DONE]") break;

                    string? delta = TryExtractSseDelta(data);
                    if (!string.IsNullOrEmpty(delta))
                    {
                        sb.Append(delta);
                        onDelta!(sb.ToString());
                    }
                }
                string finalText = sb.ToString().Trim();
                if (string.IsNullOrEmpty(finalText))
                    throw new InvalidOperationException("empty_choices");
                return (true, finalText);
            }
            else
            {
                string body = await ReadResponseContentBoundedAsync(resp, reqCts.Token);
                using var doc = JsonDocument.Parse(body);
                string content = ExtractOpenAiContent(doc.RootElement);
                onDelta!(content);
                return (true, content);
            }
        }
        catch (AuthFailedException ex)
        {
            return (false, $"AI 鉴权失败（{ex.Message}），请检查 OpenAI API Key。");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (false, "AI 请求超时，请检查本地 Ollama 或接口连接。");
        }
        catch (Exception ex)
        {
            return (false, $"AI 请求失败（{ex.GetType().Name}）");
        }
    }

    private static string? TryExtractSseDelta(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                return null;
            var first = choices[0];
            if (first.TryGetProperty("delta", out var deltaEl) && deltaEl.ValueKind == JsonValueKind.Object
                && deltaEl.TryGetProperty("content", out var dc) && dc.ValueKind == JsonValueKind.String)
                return dc.GetString();
            if (first.TryGetProperty("message", out var msgEl) && msgEl.ValueKind == JsonValueKind.Object
                && msgEl.TryGetProperty("content", out var mc) && mc.ValueKind == JsonValueKind.String)
                return mc.GetString();
        }
        catch { }
        return null;
    }

    private static List<string> BuildEngineChain(string primary, TomlDocumentStore.TomlDocument cfg)
    {
        var chain = new List<string> { primary };
        if (!string.IsNullOrWhiteSpace(cfg.GetString("openai.base_url", "")) && !chain.Contains("openai"))
            chain.Add("openai");
        if (!chain.Contains("google_gtx"))
            chain.Add("google_gtx");
        return chain;
    }

    private async Task<string> TranslateTencentAsync(string text, string src, string tgt, TomlDocumentStore.TomlDocument cfg, CancellationToken ct)
    {
        string? secretId = ResolveSecret("tencent.secret_id", "TENCENTCLOUD_SECRET_ID");
        string? secretKey = ResolveSecret("tencent.secret_key", "TENCENTCLOUD_SECRET_KEY");
        if (string.IsNullOrWhiteSpace(secretId) || string.IsNullOrWhiteSpace(secretKey))
            throw new MissingCredentialsException();

        string host = SanitizeHost(cfg.GetString("tencent.endpoint", "tmt.tencentcloudapi.com"));
        string region = cfg.GetString("tencent.region", "ap-shanghai");
        int projectId = Math.Max(0, cfg.GetInt("tencent.project_id", 0));
        string payload = JsonSerializer.Serialize(new
        {
            SourceText = text,
            Source = src,
            Target = tgt,
            ProjectId = projectId
        });

        DateTimeOffset now = DateTimeOffset.UtcNow;
        long timestamp = now.ToUnixTimeSeconds();
        string date = now.ToString("yyyy-MM-dd");
        string canonicalHeaders = $"content-type:application/json; charset=utf-8\nhost:{host}\nx-tc-action:texttranslate\n";
        string signedHeaders = "content-type;host;x-tc-action";
        string hashedPayload = Sha256Hex(payload);
        string canonicalRequest = $"POST\n/\n\n{canonicalHeaders}\n{signedHeaders}\n{hashedPayload}";

        string credentialScope = $"{date}/tmt/tc3_request";
        string stringToSign = $"TC3-HMAC-SHA256\n{timestamp}\n{credentialScope}\n{Sha256Hex(canonicalRequest)}";

        byte[] kDate = HmacSha256(Encoding.UTF8.GetBytes("TC3" + secretKey), date);
        byte[] kService = HmacSha256(kDate, "tmt");
        byte[] kSigning = HmacSha256(kService, "tc3_request");
        string signature = Convert.ToHexString(HmacSha256(kSigning, stringToSign)).ToLowerInvariant();

        using var req = new HttpRequestMessage(HttpMethod.Post, $"https://{host}/");
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        req.Headers.TryAddWithoutValidation("Authorization",
            $"TC3-HMAC-SHA256 Credential={secretId}/{credentialScope}, SignedHeaders={signedHeaders}, Signature={signature}");
        req.Headers.TryAddWithoutValidation("X-TC-Action", "TextTranslate");
        req.Headers.TryAddWithoutValidation("X-TC-Version", "2018-03-21");
        req.Headers.TryAddWithoutValidation("X-TC-Timestamp", timestamp.ToString());
        req.Headers.TryAddWithoutValidation("X-TC-Region", region);

        string body = await SendBoundedAsync(req, ct);
        using var doc = JsonDocument.Parse(body);
        JsonElement response = doc.RootElement.GetProperty("Response");
        if (response.TryGetProperty("Error", out var err))
        {
            string code = err.TryGetProperty("Code", out var c) ? c.GetString() ?? "" : "";
            if (code.Contains("AuthFailure", StringComparison.OrdinalIgnoreCase))
                throw new AuthFailedException(code);
            throw new InvalidOperationException("tencent_error:" + code);
        }
        return response.GetProperty("TargetText").GetString() ?? "";
    }

    private async Task<string> TranslateAliyunAsync(string text, string src, string tgt, TomlDocumentStore.TomlDocument cfg, CancellationToken ct)
    {
        string? accessKeyId = ResolveSecret("aliyun.access_key_id", "ALIBABA_CLOUD_ACCESS_KEY_ID")
            ?? ResolveSecret("aliyun.access_key_id", "ALIYUN_ACCESS_KEY_ID");
        string? accessKeySecret = ResolveSecret("aliyun.access_key_secret", "ALIBABA_CLOUD_ACCESS_KEY_SECRET")
            ?? ResolveSecret("aliyun.access_key_secret", "ALIYUN_ACCESS_KEY_SECRET");
        if (string.IsNullOrWhiteSpace(accessKeyId) || string.IsNullOrWhiteSpace(accessKeySecret))
            throw new MissingCredentialsException();

        string endpoint = SanitizeHost(cfg.GetString("aliyun.endpoint", "mt.cn-hangzhou.aliyuncs.com"));
        var parameters = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["AccessKeyId"] = accessKeyId,
            ["Action"] = "TranslateGeneral",
            ["Format"] = "JSON",
            ["FormatType"] = "text",
            ["Scene"] = "general",
            ["SignatureMethod"] = "HMAC-SHA1",
            ["SignatureNonce"] = Guid.NewGuid().ToString("N"),
            ["SignatureVersion"] = "1.0",
            ["SourceLanguage"] = src,
            ["SourceText"] = text,
            ["TargetLanguage"] = tgt,
            ["Timestamp"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["Version"] = "2018-10-12"
        };

        string canonicalizedQuery = string.Join("&", parameters.Select(kv => $"{PercentEncode(kv.Key)}={PercentEncode(kv.Value)}"));
        string stringToSign = $"POST&%2F&{PercentEncode(canonicalizedQuery)}";
        using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(accessKeySecret + "&"));
        string signature = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(stringToSign)));
        string formBody = $"{canonicalizedQuery}&Signature={PercentEncode(signature)}";

        using var req = new HttpRequestMessage(HttpMethod.Post, $"https://{endpoint}/");
        req.Content = new StringContent(formBody, Encoding.UTF8, "application/x-www-form-urlencoded");

        string body = await SendBoundedAsync(req, ct);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.TryGetProperty("Code", out var codeEl))
        {
            string codeStr = codeEl.ValueKind == JsonValueKind.String ? codeEl.GetString() ?? "" : codeEl.GetRawText();
            if (!string.IsNullOrEmpty(codeStr) && codeStr != "200")
            {
                if (codeStr.Contains("AccessKey", StringComparison.OrdinalIgnoreCase)
                    || codeStr.Contains("Signature", StringComparison.OrdinalIgnoreCase)
                    || codeStr.Contains("Auth", StringComparison.OrdinalIgnoreCase))
                    throw new AuthFailedException(codeStr);
                throw new InvalidOperationException("aliyun_error:" + codeStr);
            }
        }
        return root.GetProperty("Data").GetProperty("Translated").GetString() ?? "";
    }

    private static string PercentEncode(string value) =>
        Uri.EscapeDataString(value)
            .Replace("+", "%20")
            .Replace("*", "%2A")
            .Replace("%7E", "~");

    private async Task<string> TranslateGoogleGtxAsync(string text, string src, string tgt, CancellationToken ct)
    {
        if (Encoding.UTF8.GetByteCount(text) > 4000)
            throw new InvalidOperationException("too_long");

        string url = $"https://translate.googleapis.com/translate_a/single?client=gtx&sl={Uri.EscapeDataString(src)}&tl={Uri.EscapeDataString(tgt)}&dt=t&q={Uri.EscapeDataString(text)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        string body = await SendBoundedAsync(req, ct);
        using var doc = JsonDocument.Parse(body);
        var sb = new StringBuilder();
        foreach (var segment in doc.RootElement[0].EnumerateArray())
        {
            if (segment.ValueKind == JsonValueKind.Array && segment.GetArrayLength() > 0 && segment[0].ValueKind == JsonValueKind.String)
                sb.Append(segment[0].GetString());
        }
        string result = sb.ToString().Trim();
        if (string.IsNullOrEmpty(result)) throw new InvalidOperationException("empty_response");
        return result;
    }

    private async Task<string> TranslateOpenAiCompatibleAsync(string text, string src, string tgt, TomlDocumentStore.TomlDocument cfg, CancellationToken ct)
    {
        string baseUrl = cfg.GetString("openai.base_url", "").TrimEnd('/');
        string model = cfg.GetString("openai.model", "translategemma");
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new MissingCredentialsException();

        string? apiKey = CredentialStore.ResolveSecret("openai.api_key", "OPENAI_API_KEY", _vaultPathOverride);
        string targetName = tgt == "zh" ? "Simplified Chinese" : "English";
        string sysPrompt = $"You are a precise translator. Translate the user text into {targetName}. Output ONLY the translation without explanation." + BuildGlossaryHint(text);
        string payload = JsonSerializer.Serialize(new
        {
            model,
            temperature = 0.1,
            messages = new[]
            {
                new { role = "system", content = sysPrompt },
                new { role = "user", content = text }
            }
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/chat/completions");
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        string body = await SendBoundedAsync(req, ct);
        using var doc = JsonDocument.Parse(body);
        return ExtractOpenAiContent(doc.RootElement);
    }

    private static string SanitizeHost(string raw)
    {
        string h = raw.Trim();
        if (h.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) h = h[8..];
        else if (h.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) h = h[7..];
        return h.TrimEnd('/');
    }

    private static string ExtractOpenAiContent(JsonElement root)
    {
        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            throw new InvalidOperationException("empty_choices");
        var first = choices[0];
        if (!first.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("empty_choices");
        if (!msg.TryGetProperty("content", out var contentEl) || contentEl.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException("empty_choices");
        string content = contentEl.GetString()?.Trim() ?? "";
        if (string.IsNullOrEmpty(content))
            throw new InvalidOperationException("empty_choices");
        return content;
    }

    private async Task<string> SendBoundedAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var resp = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        string text = await ReadResponseContentBoundedAsync(resp, ct);
        if (!resp.IsSuccessStatusCode)
        {
            if ((int)resp.StatusCode is 401 or 403) throw new AuthFailedException($"http_{(int)resp.StatusCode}");
            throw new HttpRequestException($"http_{(int)resp.StatusCode}");
        }
        return text;
    }

    private static async Task<string> ReadResponseContentBoundedAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        byte[] buffer = new byte[16384];
        int total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (total > MaxHttpResponseBytes)
                throw new InvalidDataException("response_too_large");
            ms.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private string CooldownPath => _cooldownPathOverride ?? Path.Combine(RepoLocator.GetLocalAppDataRoot(), "translate-auth-cooldown.json");

    private string? ComputeAuthCooldownFingerprint(string engine, TomlDocumentStore.TomlDocument cfg)
    {
        return engine switch
        {
            "tencent" => BuildFp(engine,
                ResolveSecret("tencent.secret_id", "TENCENTCLOUD_SECRET_ID"),
                SanitizeHost(cfg.GetString("tencent.endpoint", "tmt.tencentcloudapi.com")),
                cfg.GetString("tencent.region", "ap-shanghai"),
                cfg.GetInt("tencent.project_id", 0).ToString()),
            "aliyun" => BuildFp(engine,
                ResolveSecret("aliyun.access_key_id", "ALIBABA_CLOUD_ACCESS_KEY_ID")
                    ?? ResolveSecret("aliyun.access_key_id", "ALIYUN_ACCESS_KEY_ID"),
                SanitizeHost(cfg.GetString("aliyun.endpoint", "mt.cn-hangzhou.aliyuncs.com")),
                "", ""),
            "openai" or "llm" or "ollama" => BuildFp("openai",
                ResolveSecret("openai.api_key", "OPENAI_API_KEY"),
                cfg.GetString("openai.base_url", "").TrimEnd('/'),
                cfg.GetString("openai.model", "translategemma"),
                ""),
            _ => null
        };

        static string? BuildFp(string eng, string? credId, string endpoint, string region, string extra)
        {
            if (string.IsNullOrWhiteSpace(credId) && eng != "openai") return null;
            return Sha256Hex($"{eng}|{credId ?? ""}|{endpoint}|{region}|{extra}");
        }
    }

    private bool IsAuthCooldownActive(string fingerprint)
    {
        try
        {
            if (!File.Exists(CooldownPath)) return false;
            using var doc = JsonDocument.Parse(AtomicFile.ReadTextBounded(CooldownPath, 16384));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (!doc.RootElement.TryGetProperty(fingerprint, out var untilEl) || !untilEl.TryGetInt64(out long untilUnix))
                return false;
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return now < untilUnix && untilUnix <= now + AuthCooldownSeconds + 5;
        }
        catch { return false; }
    }

    private void RecordAuthCooldown(string fingerprint)
    {
        try
        {
            var dict = LoadCooldownDict();
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            dict[fingerprint] = now + AuthCooldownSeconds;
            PruneAndSaveCooldown(dict, now);
        }
        catch { }
    }

    private void ClearAuthCooldown(string fingerprint)
    {
        try
        {
            if (!File.Exists(CooldownPath)) return;
            var dict = LoadCooldownDict();
            if (dict.Remove(fingerprint))
                PruneAndSaveCooldown(dict, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }
        catch { }
    }

    private Dictionary<string, long> LoadCooldownDict()
    {
        var dict = new Dictionary<string, long>(StringComparer.Ordinal);
        if (!File.Exists(CooldownPath)) return dict;
        try
        {
            using var doc = JsonDocument.Parse(AtomicFile.ReadTextBounded(CooldownPath, 16384));
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt64(out long v))
                        dict[prop.Name] = v;
                }
            }
        }
        catch { }
        return dict;
    }

    private void PruneAndSaveCooldown(Dictionary<string, long> dict, long now)
    {
        foreach (string expired in dict.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList())
            dict.Remove(expired);
        AtomicFile.WriteTextAtomic(CooldownPath, JsonSerializer.Serialize(dict));
    }

    private string CachePath => _cachePathOverride ?? Path.Combine(RepoLocator.GetLocalAppDataRoot(), "translate-cache-v2.json");

    private bool TryReadCache(string engine, string src, string tgt, string text, out string value)
    {
        value = "";
        try
        {
            if (!File.Exists(CachePath)) return false;
            string key = Sha256Hex($"{engine}|{src}|{tgt}|{text}");
            using var doc = JsonDocument.Parse(AtomicFile.ReadTextBounded(CachePath, 2 * 1024 * 1024));
            if (doc.RootElement.TryGetProperty(key, out var entry))
            {
                if (entry.ValueKind == JsonValueKind.String)
                    value = entry.GetString() ?? "";
                else if (entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("v", out var vEl) && vEl.ValueKind == JsonValueKind.String)
                    value = vEl.GetString() ?? "";
                return !string.IsNullOrEmpty(value);
            }
        }
        catch { }
        return false;
    }

    private void WriteCache(string engine, string src, string tgt, string text, string translated, int maxEntries = 500)
    {
        using var mutex = new Mutex(false, "Local\\Lat3ncyToolbox-TranslateCache");
        bool acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(2)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) return;

            var dict = new Dictionary<string, CacheEntry>(StringComparer.Ordinal);
            if (File.Exists(CachePath))
            {
                try
                {
                    using var doc = JsonDocument.Parse(AtomicFile.ReadTextBounded(CachePath, 2 * 1024 * 1024));
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in doc.RootElement.EnumerateObject())
                        {
                            if (prop.Value.ValueKind == JsonValueKind.String)
                                dict[prop.Name] = new CacheEntry(prop.Value.GetString() ?? "", 0);
                            else if (prop.Value.ValueKind == JsonValueKind.Object
                                && prop.Value.TryGetProperty("v", out var vEl) && vEl.ValueKind == JsonValueKind.String)
                            {
                                long ts = prop.Value.TryGetProperty("t", out var tEl) && tEl.TryGetInt64(out long tVal) ? tVal : 0;
                                dict[prop.Name] = new CacheEntry(vEl.GetString() ?? "", ts);
                            }
                        }
                    }
                }
                catch { }
            }

            string cacheKey = Sha256Hex($"{engine}|{src}|{tgt}|{text}");
            dict[cacheKey] = new CacheEntry(translated, DateTimeOffset.UtcNow.ToUnixTimeSeconds());

            if (dict.Count > maxEntries)
            {
                int removeCount = dict.Count - Math.Max(1, (int)(maxEntries * 0.8));
                foreach (string oldKey in dict.OrderBy(kv => kv.Value.Timestamp).Take(removeCount).Select(kv => kv.Key).ToList())
                    dict.Remove(oldKey);
            }

            var serialized = dict.ToDictionary(kv => kv.Key, kv => new { v = kv.Value.Value, t = kv.Value.Timestamp }, StringComparer.Ordinal);
            AtomicFile.WriteTextAtomic(CachePath, JsonSerializer.Serialize(serialized));
        }
        catch { }
        finally
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
        }
    }

    private sealed record CacheEntry(string Value, long Timestamp);

    private static string Sha256Hex(string input) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();

    private static byte[] HmacSha256(byte[] key, string data)
    {
        using var hmac = new HMACSHA256(key);
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(data));
    }

    private sealed class MissingCredentialsException : Exception { }
    private sealed class AuthFailedException(string msg) : Exception(msg) { }

    [GeneratedRegex(@"^[\d\s\p{P}\p{S}]+$")]
    private static partial Regex SymbolsOrDigitsOnlyRegex();
}
