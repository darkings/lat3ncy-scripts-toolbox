using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Lat3ncyToolbox.Core.Config;
using Lat3ncyToolbox.Core.SystemInfra;

namespace Lat3ncyToolbox.Core.Translate;

/// <summary>
/// Optional, privacy-first local translation history and bilingual Markdown exporter.
/// Disabled by default (opt-in); stored only under `%LOCALAPPDATA%\lat3ncy-toolbox\`
/// (never inside the Git repository), bounded to 50 entries and 256 KiB.
/// </summary>
public static class TranslationHistoryService
{
    public const int MaxEntries = 50;
    private const int MaxFileBytes = 256 * 1024;
    private const int MaxTextChars = 4000;
    private static readonly object Gate = new();

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public sealed record HistoryEntry(
        string Id,
        string CreatedUtc,
        string Source,
        string Result,
        bool Favorite = false);

    public sealed record HistoryStoreModel(
        int Version,
        bool Enabled,
        List<HistoryEntry> Entries);

    public static string GetDefaultStorePath() =>
        Path.Combine(RepoLocator.GetLocalAppDataRoot(), "translation-history.json");

    public static HistoryStoreModel Load(string? storePath = null)
    {
        string path = storePath ?? GetDefaultStorePath();
        lock (Gate)
        {
            if (!File.Exists(path))
                return new HistoryStoreModel(1, false, []);
            try
            {
                byte[] raw = AtomicFile.ReadBytesBounded(path, MaxFileBytes);
                bool hasBom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
                string text = Encoding.UTF8.GetString(raw, hasBom ? 3 : 0, raw.Length - (hasBom ? 3 : 0));
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return new HistoryStoreModel(1, false, []);
                bool enabled = root.TryGetProperty("enabled", out var eEl) && eEl.ValueKind == JsonValueKind.True;
                var entries = new List<HistoryEntry>();
                if (root.TryGetProperty("entries", out var arrEl) && arrEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in arrEl.EnumerateArray())
                    {
                        if (entries.Count >= MaxEntries) break;
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        string id = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() ?? "" : "";
                        string utc = item.TryGetProperty("created_utc", out var uEl) && uEl.ValueKind == JsonValueKind.String ? uEl.GetString() ?? "" : "";
                        string src = item.TryGetProperty("source", out var sEl) && sEl.ValueKind == JsonValueKind.String ? sEl.GetString() ?? "" : "";
                        string res = item.TryGetProperty("result", out var rEl) && rEl.ValueKind == JsonValueKind.String ? rEl.GetString() ?? "" : "";
                        bool fav = item.TryGetProperty("favorite", out var fEl) && fEl.ValueKind == JsonValueKind.True;
                        if (!string.IsNullOrWhiteSpace(src) && !string.IsNullOrWhiteSpace(res))
                            entries.Add(new HistoryEntry(id, utc, src, res, fav));
                    }
                }
                return new HistoryStoreModel(1, enabled, entries);
            }
            catch
            {
                return new HistoryStoreModel(1, false, []);
            }
        }
    }

    public static bool IsEnabled(string? storePath = null) => Load(storePath).Enabled;

    public static void SetEnabled(bool enabled, string? storePath = null)
    {
        string path = storePath ?? GetDefaultStorePath();
        lock (Gate)
        {
            var cur = Load(path);
            SaveCore(path, enabled, cur.Entries);
        }
    }

    public static bool TryRecord(string source, string result, string? storePath = null)
    {
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(result))
            return false;
        string path = storePath ?? GetDefaultStorePath();
        lock (Gate)
        {
            var cur = Load(path);
            if (!cur.Enabled)
                return false;

            string trimmedSrc = Truncate(source.Trim(), MaxTextChars);
            string trimmedRes = Truncate(result.Trim(), MaxTextChars);

            // Deduplicate consecutive identical translations.
            if (cur.Entries.Count > 0
                && cur.Entries[0].Source == trimmedSrc
                && cur.Entries[0].Result == trimmedRes)
            {
                return true;
            }

            var updated = new List<HistoryEntry>(cur.Entries.Count + 1)
            {
                new(Guid.NewGuid().ToString("N")[..12], DateTimeOffset.UtcNow.ToString("O"), trimmedSrc, trimmedRes, false)
            };
            updated.AddRange(cur.Entries);
            EvictOverflowPreservingFavorites(updated, MaxEntries);

            SaveCore(path, true, updated);
            return true;
        }
    }

    public static bool ToggleFavorite(string id, string? storePath = null)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        string path = storePath ?? GetDefaultStorePath();
        lock (Gate)
        {
            var cur = Load(path);
            int idx = cur.Entries.FindIndex(e => string.Equals(e.Id, id, StringComparison.Ordinal));
            if (idx < 0) return false;
            var e = cur.Entries[idx];
            bool next = !e.Favorite;
            cur.Entries[idx] = e with { Favorite = next };
            SaveCore(path, cur.Enabled, cur.Entries);
            return next;
        }
    }

    public static bool DeleteEntry(string id, string? storePath = null)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        string path = storePath ?? GetDefaultStorePath();
        lock (Gate)
        {
            var cur = Load(path);
            int removed = cur.Entries.RemoveAll(e => string.Equals(e.Id, id, StringComparison.Ordinal));
            if (removed == 0) return false;
            SaveCore(path, cur.Enabled, cur.Entries);
            return true;
        }
    }

    public static List<HistoryEntry> Search(string? query = null, bool favoritesOnly = false, string? storePath = null)
    {
        var all = Load(storePath).Entries;
        IEnumerable<HistoryEntry> q = all;
        if (favoritesOnly)
            q = q.Where(e => e.Favorite);
        if (!string.IsNullOrWhiteSpace(query))
        {
            string needle = query.Trim();
            q = q.Where(e => e.Source.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || e.Result.Contains(needle, StringComparison.OrdinalIgnoreCase));
        }
        return q.ToList();
    }

    public static string ExportBatchMarkdown(IEnumerable<HistoryEntry> entries, DateTimeOffset? nowLocal = null)
    {
        DateTimeOffset ts = nowLocal ?? DateTimeOffset.Now;
        var sb = new StringBuilder();
        sb.AppendLine($"# 翻译历史导出 ({ts:yyyy-MM-dd HH:mm:ss})");
        sb.AppendLine();
        foreach (var e in entries)
        {
            sb.AppendLine($"## {(e.Favorite ? "★ " : "")}{e.CreatedUtc}");
            sb.AppendLine();
            sb.AppendLine("**原文**");
            sb.AppendLine();
            sb.AppendLine(e.Source.Trim());
            sb.AppendLine();
            sb.AppendLine("**译文**");
            sb.AppendLine();
            sb.AppendLine(e.Result.Trim());
            sb.AppendLine();
            sb.AppendLine("---");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    public static string ExportAnkiCsv(IEnumerable<HistoryEntry> entries)
    {
        var sb = new StringBuilder();
        sb.Append('\uFEFF'); // UTF-8 BOM for Excel / Anki compatibility
        sb.AppendLine("Source,Translation,CreatedUtc,Favorite");
        foreach (var e in entries)
        {
            sb.Append(CsvQuote(e.Source));
            sb.Append(',');
            sb.Append(CsvQuote(e.Result));
            sb.Append(',');
            sb.Append(CsvQuote(e.CreatedUtc));
            sb.Append(',');
            sb.AppendLine(e.Favorite ? "true" : "false");
        }
        return sb.ToString();
    }

    private static string CsvQuote(string value) =>
        "\"" + (value ?? "").Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static void EvictOverflowPreservingFavorites(List<HistoryEntry> entries, int maxEntries)
    {
        while (entries.Count > maxEntries)
        {
            int removeIdx = entries.FindLastIndex(e => !e.Favorite);
            if (removeIdx < 0)
                removeIdx = entries.Count - 1;
            entries.RemoveAt(removeIdx);
        }
    }

    public static void Clear(string? storePath = null)
    {
        string path = storePath ?? GetDefaultStorePath();
        lock (Gate)
        {
            var cur = Load(path);
            SaveCore(path, cur.Enabled, []);
        }
    }

    public static string FormatBilingualPlain(string source, string result) =>
        $"原文：\r\n{source.Trim()}\r\n\r\n译文：\r\n{result.Trim()}";

    public static string FormatBilingualMarkdown(string source, string result, DateTimeOffset? nowLocal = null)
    {
        DateTimeOffset ts = nowLocal ?? DateTimeOffset.Now;
        var sb = new StringBuilder();
        sb.AppendLine($"# 翻译对照 ({ts:yyyy-MM-dd HH:mm:ss})");
        sb.AppendLine();
        sb.AppendLine("## 原文");
        sb.AppendLine();
        sb.AppendLine(source.Trim());
        sb.AppendLine();
        sb.AppendLine("## 译文");
        sb.AppendLine();
        sb.AppendLine(result.Trim());
        sb.AppendLine();
        return sb.ToString();
    }

    public static string ExportMarkdownFile(string source, string result, string? directory = null, DateTimeOffset? nowLocal = null)
    {
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(result))
            throw new InvalidOperationException("empty_translation");
        DateTimeOffset ts = nowLocal ?? DateTimeOffset.Now;
        string targetDir = string.IsNullOrWhiteSpace(directory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
            : directory;
        Directory.CreateDirectory(targetDir);
        string fileName = $"translation-{ts:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.md";
        string fullPath = Path.Combine(targetDir, fileName);
        AtomicFile.WriteTextAtomic(fullPath, FormatBilingualMarkdown(source, result, ts));
        return fullPath;
    }

    private static void SaveCore(string path, bool enabled, List<HistoryEntry> entries)
    {
        var payload = new
        {
            version = 1,
            enabled,
            entries = entries.Select(e => new
            {
                id = e.Id,
                created_utc = e.CreatedUtc,
                source = e.Source,
                result = e.Result,
                favorite = e.Favorite
            }).ToArray()
        };
        string json = JsonSerializer.Serialize(payload, CompactJson);
        while (Encoding.UTF8.GetByteCount(json) > MaxFileBytes - 1024 && entries.Count > 1)
        {
            int removeIdx = entries.FindLastIndex(e => !e.Favorite);
            entries.RemoveAt(removeIdx >= 0 ? removeIdx : entries.Count - 1);
            payload = new
            {
                version = 1,
                enabled,
                entries = entries.Select(e => new
                {
                    id = e.Id,
                    created_utc = e.CreatedUtc,
                    source = e.Source,
                    result = e.Result,
                    favorite = e.Favorite
                }).ToArray()
            };
            json = JsonSerializer.Serialize(payload, CompactJson);
        }
        AtomicFile.WriteTextAtomic(path, json);
    }

    private static string Truncate(string text, int maxChars) =>
        text.Length <= maxChars ? text : text[..maxChars];
}
