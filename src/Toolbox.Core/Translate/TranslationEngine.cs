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
    string? ErrorMessage = null);

/// <summary>
/// Native .NET 10 HTTP/2 pooled translation engine with zero cold-start latency.
/// Supports Tencent Cloud (TC3-HMAC-SHA256), Google GTX, and OpenAI-Compatible / local Ollama (TranslateGemma).
/// Reads secrets from DPAPI CredentialStore or env vars (never from plaintext Git-tracked TOML).
/// </summary>
public sealed partial class TranslationEngine
{
    private const int MaxHttpResponseBytes = 2 * 1024 * 1024;

    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        ConnectTimeout = TimeSpan.FromSeconds(5),
        AutomaticDecompression = System.Net.DecompressionMethods.All
    })
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    private readonly string _repoRoot;
    private readonly RollingLogger _logger;
    private readonly HttpClient _http;
    private readonly string? _vaultPathOverride;

    public TranslationEngine(string repoRoot, HttpClient? httpClient = null, RollingLogger? logger = null, string? vaultPathOverride = null)
    {
        _repoRoot = RepoLocator.CanonicalizePath(repoRoot);
        _http = httpClient ?? SharedHttp;
        _logger = logger ?? new RollingLogger(Path.Combine(RepoLocator.GetLocalAppDataRoot(), "translate.log"));
        _vaultPathOverride = vaultPathOverride;
    }

    public string ConfigPath => Path.Combine(_repoRoot, "tools", "translate", "config.toml");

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
        CancellationToken ct = default)
    {
        if (!ControlsStore.IsModuleEnabled(_repoRoot, "translate", defaultWhenMissing: true))
            return new TranslationOutcome(false, "", "none", "auto", "auto", false, "disabled", "翻译已在工具箱设置中关闭");

        string trimmed = text?.Trim() ?? "";
        if (string.IsNullOrEmpty(trimmed))
            return new TranslationOutcome(false, "", "none", "auto", "auto", false, "empty", "没有可翻译的文本");

        var cfg = TomlDocumentStore.LoadFile(ConfigPath);
        int maxChars = Math.Clamp(cfg.GetInt("max_chars", 5000), 100, 20000);
        if (trimmed.Length > maxChars)
            return new TranslationOutcome(false, "", "none", "auto", "auto", false, "too_long", $"文本超出上限 ({maxChars} 字)");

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

        var chain = BuildEngineChain(primary, cfg);
        string? lastError = null;
        foreach (string engine in chain)
        {
            if (TryReadCache(engine, src, tgt, trimmed, out string cached))
                return new TranslationOutcome(true, cached, engine, src, tgt, true);

            try
            {
                string translated = engine switch
                {
                    "tencent" => await TranslateTencentAsync(trimmed, src, tgt, cfg, ct),
                    "aliyun" => await TranslateAliyunAsync(trimmed, src, tgt, cfg, ct),
                    "google_gtx" or "google" => await TranslateGoogleGtxAsync(trimmed, src, tgt, ct),
                    "openai" or "llm" or "ollama" => await TranslateOpenAiCompatibleAsync(trimmed, src, tgt, cfg, ct),
                    _ => throw new InvalidOperationException($"unsupported_engine:{engine}")
                };

                WriteCache(engine, src, tgt, trimmed, translated);
                return new TranslationOutcome(true, translated, engine, src, tgt, false);
            }
            catch (MissingCredentialsException) when (fallbackWithoutCreds)
            {
                lastError = "credentials_missing";
                continue;
            }
            catch (AuthFailedException) when (fallbackOnAuth)
            {
                lastError = "auth_failed";
                continue;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastError = ex.GetType().Name;
                _logger.Warn($"engine={engine} failed kind={lastError}");
            }
        }

        return new TranslationOutcome(false, "", primary, src, tgt, false, lastError ?? "network", "翻译服务暂时不可用");
    }

    public async Task<(bool Ok, string Message)> TestProviderAsync(string provider, CancellationToken ct = default)
    {
        var cfg = TomlDocumentStore.LoadFile(ConfigPath);
        string p = provider.Trim().ToLowerInvariant();
        try
        {
            string sample = p switch
            {
                "tencent" => await TranslateTencentAsync("hello", "en", "zh", cfg, ct),
                "aliyun" => await TranslateAliyunAsync("hello", "en", "zh", cfg, ct),
                "openai" or "llm" or "ollama" => await TranslateOpenAiCompatibleAsync("hello", "en", "zh", cfg, ct),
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
        catch (TaskCanceledException)
        {
            return (false, "请求超时，请检查网络连接");
        }
        catch (Exception ex)
        {
            return (false, $"连通失败（{ex.GetType().Name}）");
        }
    }

    public async Task<(bool Ok, string Text)> RunPromptActionAsync(string text, string action, CancellationToken ct = default)
    {
        string trimmed = text?.Trim() ?? "";
        if (string.IsNullOrEmpty(trimmed))
            return (false, "没有可处理的原文");

        var cfg = TomlDocumentStore.LoadFile(ConfigPath);
        string baseUrl = cfg.GetString("openai.base_url", "").TrimEnd('/');
        string model = cfg.GetString("openai.model", "translategemma");
        if (string.IsNullOrWhiteSpace(baseUrl))
            return (false, "请先在「翻译设置 → 高级设置」中填写 OpenAI / Ollama 接口地址（openai.base_url）。");

        string systemPrompt = action.Trim().ToLowerInvariant() switch
        {
            "polish" => "You are a concise writing editor. Polish the user's text into natural, clear, idiomatic English. Output ONLY the polished text without explanation.",
            "summarize" => "You are a concise assistant. Summarize the key points of the user's text in Simplified Chinese using short bullet points.",
            "explain" => "You are a senior software engineer. Explain what the user's code or technical snippet does concisely in Simplified Chinese.",
            _ => "Respond concisely in Simplified Chinese."
        };

        try
        {
            string? apiKey = CredentialStore.ResolveSecret("openai.api_key", "OPENAI_API_KEY", _vaultPathOverride);
            string payload = JsonSerializer.Serialize(new
            {
                model,
                temperature = 0.2,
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

            string body = await SendBoundedAsync(req, ct);
            using var doc = JsonDocument.Parse(body);
            string content = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
            return (true, content.Trim());
        }
        catch (AuthFailedException ex)
        {
            return (false, $"AI 鉴权失败（{ex.Message}），请检查 OpenAI API Key。");
        }
        catch (TaskCanceledException)
        {
            return (false, "AI 请求超时，请检查本地 Ollama 或接口连接。");
        }
        catch (Exception ex)
        {
            return (false, $"AI 请求失败（{ex.GetType().Name}）");
        }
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
        string? secretId = CredentialStore.ResolveSecret("tencent.secret_id", "TENCENTCLOUD_SECRET_ID", _vaultPathOverride);
        string? secretKey = CredentialStore.ResolveSecret("tencent.secret_key", "TENCENTCLOUD_SECRET_KEY", _vaultPathOverride);
        if (string.IsNullOrWhiteSpace(secretId) || string.IsNullOrWhiteSpace(secretKey))
            throw new MissingCredentialsException();

        string host = cfg.GetString("tencent.endpoint", "tmt.tencentcloudapi.com");
        string region = cfg.GetString("tencent.region", "ap-shanghai");
        string payload = JsonSerializer.Serialize(new
        {
            SourceText = text,
            Source = src,
            Target = tgt,
            ProjectId = 0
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
        string? accessKeyId = CredentialStore.ResolveSecret("aliyun.access_key_id", "ALIBABA_CLOUD_ACCESS_KEY_ID", _vaultPathOverride)
            ?? Environment.GetEnvironmentVariable("ALIYUN_ACCESS_KEY_ID");
        string? accessKeySecret = CredentialStore.ResolveSecret("aliyun.access_key_secret", "ALIBABA_CLOUD_ACCESS_KEY_SECRET", _vaultPathOverride)
            ?? Environment.GetEnvironmentVariable("ALIYUN_ACCESS_KEY_SECRET");
        if (string.IsNullOrWhiteSpace(accessKeyId) || string.IsNullOrWhiteSpace(accessKeySecret))
            throw new MissingCredentialsException();

        string endpoint = cfg.GetString("aliyun.endpoint", "mt.cn-hangzhou.aliyuncs.com").Trim();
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
        string payload = JsonSerializer.Serialize(new
        {
            model,
            temperature = 0.1,
            messages = new[]
            {
                new { role = "system", content = $"You are a precise translator. Translate the user text into {targetName}. Output ONLY the translation without explanation." },
                new { role = "user", content = text }
            }
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/chat/completions");
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        string body = await SendBoundedAsync(req, ct);
        using var doc = JsonDocument.Parse(body);
        string content = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
        return content.Trim();
    }

    private async Task<string> SendBoundedAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var resp = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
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
        string text = Encoding.UTF8.GetString(ms.ToArray());
        if (!resp.IsSuccessStatusCode)
        {
            if ((int)resp.StatusCode is 401 or 403) throw new AuthFailedException($"http_{(int)resp.StatusCode}");
            throw new HttpRequestException($"http_{(int)resp.StatusCode}");
        }
        return text;
    }

    private string CachePath => Path.Combine(RepoLocator.GetLocalAppDataRoot(), "translate-cache-v2.json");

    private bool TryReadCache(string engine, string src, string tgt, string text, out string value)
    {
        value = "";
        try
        {
            if (!File.Exists(CachePath)) return false;
            string key = Sha256Hex($"{engine}|{src}|{tgt}|{text}");
            using var doc = JsonDocument.Parse(AtomicFile.ReadTextBounded(CachePath, 2 * 1024 * 1024));
            if (doc.RootElement.TryGetProperty(key, out var entry) && entry.ValueKind == JsonValueKind.String)
            {
                value = entry.GetString() ?? "";
                return !string.IsNullOrEmpty(value);
            }
        }
        catch { }
        return false;
    }

    private void WriteCache(string engine, string src, string tgt, string text, string translated)
    {
        try
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            if (File.Exists(CachePath))
            {
                try
                {
                    dict = JsonSerializer.Deserialize<Dictionary<string, string>>(AtomicFile.ReadTextBounded(CachePath, 2 * 1024 * 1024))
                        ?? new Dictionary<string, string>(StringComparer.Ordinal);
                }
                catch { }
            }
            if (dict.Count > 500)
            {
                foreach (string oldKey in dict.Keys.Take(dict.Count - 400).ToList())
                    dict.Remove(oldKey);
            }
            dict[Sha256Hex($"{engine}|{src}|{tgt}|{text}")] = translated;
            AtomicFile.WriteTextAtomic(CachePath, JsonSerializer.Serialize(dict));
        }
        catch { }
    }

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
