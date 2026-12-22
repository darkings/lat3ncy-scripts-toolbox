using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lat3ncyToolbox.Core.SystemInfra;

namespace Lat3ncyToolbox.Core.Config;

/// <summary>
/// Comment- and layout-preserving TOML parser and updater used across all Toolbox modules.
/// Replaces the 6 divergent hand-rolled PowerShell/C#/Python regex parsers with one strict parser.
/// </summary>
public static partial class TomlDocumentStore
{
    private static readonly JsonSerializerOptions RelaxedJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public sealed record Entry(string Key, object Value, int StartLine, int EndLine);

    public sealed class TomlDocument
    {
        public required byte[] RawBytes { get; init; }
        public required bool HasUtf8Bom { get; init; }
        public required string NewLine { get; init; }
        public required Dictionary<string, Entry> Entries { get; init; }

        public string GetString(string key, string fallback = "") =>
            Entries.TryGetValue(key, out var e) && e.Value is string s ? s : fallback;

        public bool GetBool(string key, bool fallback = false) =>
            Entries.TryGetValue(key, out var e) && e.Value is bool b ? b : fallback;

        public int GetInt(string key, int fallback = 0) =>
            Entries.TryGetValue(key, out var e)
                ? e.Value switch
                {
                    int i => i,
                    long l => (int)l,
                    double d => (int)d,
                    _ => fallback
                }
                : fallback;

        public double GetDouble(string key, double fallback = 0.0) =>
            Entries.TryGetValue(key, out var e)
                ? e.Value switch
                {
                    double d => d,
                    long l => l,
                    int i => i,
                    _ => fallback
                }
                : fallback;

        public string[] GetStringArray(string key, string[]? fallback = null) =>
            Entries.TryGetValue(key, out var e) && e.Value is List<string> list
                ? list.ToArray()
                : (fallback ?? []);
    }

    public static TomlDocument LoadFile(string path, bool literalBackslashStrings = false)
    {
        byte[] raw = File.Exists(path) ? AtomicFile.ReadBytesBounded(path) : [];
        return Parse(raw, literalBackslashStrings);
    }

    public static TomlDocument Parse(byte[] rawBytes, bool literalBackslashStrings = false)
    {
        bool hasBom = rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF;
        string text = Encoding.UTF8.GetString(rawBytes, hasBom ? 3 : 0, rawBytes.Length - (hasBom ? 3 : 0));
        string newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string[] lines = text.Replace("\r\n", "\n").Split('\n');

        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        string currentSection = "";

        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
                continue;

            if (trimmed.StartsWith("[["))
            {
                currentSection = "\0__array_table__";
                continue;
            }
            if (trimmed.StartsWith('['))
            {
                int close = trimmed.IndexOf(']');
                if (close <= 1)
                    throw new FormatException($"Invalid TOML table header at line {i + 1}");
                currentSection = trimmed[1..close].Trim();
                continue;
            }
            if (currentSection == "\0__array_table__")
                continue;

            int eq = FindTopLevelEquals(lines[i]);
            if (eq <= 0)
                continue;

            string rawKey = lines[i][..eq].Trim().Trim('"', '\'');
            if (string.IsNullOrEmpty(rawKey))
                continue;

            string fullKey = string.IsNullOrEmpty(currentSection) ? rawKey : $"{currentSection}.{rawKey}";
            int startLine = i;
            string valuePart = StripTrailingComment(lines[i][(eq + 1)..], literalBackslashStrings).Trim();

            // Support multi-line arrays `[ ... ]`
            if (valuePart.StartsWith('[') && !IsBalancedBrackets(valuePart, literalBackslashStrings))
            {
                var sb = new StringBuilder(valuePart);
                while (i + 1 < lines.Length && !IsBalancedBrackets(sb.ToString(), literalBackslashStrings))
                {
                    i++;
                    sb.Append(' ');
                    sb.Append(StripTrailingComment(lines[i], literalBackslashStrings).Trim());
                }
                valuePart = sb.ToString();
            }

            if (TryParseValue(valuePart, literalBackslashStrings, out object? parsed) && parsed != null)
            {
                entries[fullKey] = new Entry(fullKey, parsed, startLine, i);
            }
        }

        return new TomlDocument
        {
            RawBytes = rawBytes,
            HasUtf8Bom = hasBom,
            NewLine = newline,
            Entries = entries
        };
    }

    public static byte[] RenderUpdates(
        byte[] originalBytes,
        IReadOnlyDictionary<string, object> updates,
        bool literalBackslashStrings = false)
    {
        bool hasBom = originalBytes.Length >= 3 && originalBytes[0] == 0xEF && originalBytes[1] == 0xBB && originalBytes[2] == 0xBF;
        string text = Encoding.UTF8.GetString(originalBytes, hasBom ? 3 : 0, originalBytes.Length - (hasBom ? 3 : 0));
        string newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = new List<string>(text.Replace("\r\n", "\n").Split('\n'));

        foreach (var (key, value) in updates)
        {
            var doc = Parse(Encoding.UTF8.GetBytes(string.Join("\n", lines)), literalBackslashStrings);
            string serialized = SerializeValue(value, literalBackslashStrings);

            if (doc.Entries.TryGetValue(key, out var existing))
            {
                string firstLine = lines[existing.StartLine];
                int eq = FindTopLevelEquals(firstLine);
                string prefix = firstLine[..(eq + 1)];
                string comment = ExtractTrailingComment(lines[existing.EndLine], literalBackslashStrings);
                string replacement = string.IsNullOrEmpty(comment)
                    ? $"{prefix} {serialized}"
                    : $"{prefix} {serialized}  {comment}";

                lines[existing.StartLine] = replacement;
                if (existing.EndLine > existing.StartLine)
                    lines.RemoveRange(existing.StartLine + 1, existing.EndLine - existing.StartLine);
            }
            else
            {
                int dot = key.LastIndexOf('.');
                string section = dot > 0 ? key[..dot] : "";
                string leaf = dot > 0 ? key[(dot + 1)..] : key;
                string newLine = $"{leaf} = {serialized}";

                if (string.IsNullOrEmpty(section))
                {
                    int insertAt = 0;
                    while (insertAt < lines.Count && !lines[insertAt].TrimStart().StartsWith('['))
                        insertAt++;
                    lines.Insert(insertAt, newLine);
                }
                else
                {
                    int secIdx = FindSectionHeaderLine(lines, section);
                    if (secIdx >= 0)
                    {
                        int insertAt = secIdx + 1;
                        while (insertAt < lines.Count && !lines[insertAt].TrimStart().StartsWith('['))
                            insertAt++;
                        while (insertAt > secIdx + 1 && string.IsNullOrWhiteSpace(lines[insertAt - 1]))
                            insertAt--;
                        lines.Insert(insertAt, newLine);
                    }
                    else
                    {
                        if (lines.Count > 0 && !string.IsNullOrWhiteSpace(lines[^1]))
                            lines.Add("");
                        lines.Add($"[{section}]");
                        lines.Add(newLine);
                    }
                }
            }
        }

        string rendered = string.Join(newline, lines);
        var enc = new UTF8Encoding(hasBom);
        byte[] preamble = enc.GetPreamble();
        byte[] body = enc.GetBytes(rendered);
        if (preamble.Length == 0) return body;
        byte[] result = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, result, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, result, preamble.Length, body.Length);
        return result;
    }

    public static string SerializeValue(object value, bool literalBackslashStrings = false) =>
        value switch
        {
            bool b => b ? "true" : "false",
            int i => i.ToString(CultureInfo.InvariantCulture),
            long l => l.ToString(CultureInfo.InvariantCulture),
            double d => d.ToString(CultureInfo.InvariantCulture),
            string s => SerializeString(s, literalBackslashStrings),
            IEnumerable<string> arr => "[" + string.Join(", ", arr.Select(x => SerializeString(x, literalBackslashStrings))) + "]",
            IReadOnlyDictionary<string, int> map => "{ " + string.Join(", ", map.Select(kv => $"{kv.Key} = {kv.Value}")) + " }",
            _ => JsonSerializer.Serialize(value, RelaxedJson)
        };

    private static string SerializeString(string s, bool literalBackslashStrings)
    {
        if (!literalBackslashStrings)
            return JsonSerializer.Serialize(s, RelaxedJson);
        if (s.Contains('"') || s.Contains('\r') || s.Contains('\n'))
            throw new ArgumentException("Literal TOML string cannot contain quotes or newlines.");
        return $"\"{s}\"";
    }

    private static int FindSectionHeaderLine(List<string> lines, string section)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            string t = lines[i].Trim();
            if (t.StartsWith('[') && !t.StartsWith("[["))
            {
                int close = t.IndexOf(']');
                if (close > 1 && string.Equals(t[1..close].Trim(), section, StringComparison.Ordinal))
                    return i;
            }
        }
        return -1;
    }

    private static int FindTopLevelEquals(string line)
    {
        char quote = '\0';
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                continue;
            }
            if (c is '"' or '\'') quote = c;
            else if (c == '#') return -1;
            else if (c == '=') return i;
        }
        return -1;
    }

    private static string StripTrailingComment(string text, bool literalBackslash)
    {
        int idx = FindCommentIndex(text, literalBackslash);
        return idx >= 0 ? text[..idx] : text;
    }

    private static string ExtractTrailingComment(string text, bool literalBackslash)
    {
        int idx = FindCommentIndex(text, literalBackslash);
        return idx >= 0 ? text[idx..].Trim() : "";
    }

    private static int FindCommentIndex(string text, bool literalBackslash)
    {
        char quote = '\0';
        bool escaped = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quote != '\0')
            {
                if (escaped) { escaped = false; continue; }
                if (c == '\\' && quote == '"' && !literalBackslash) { escaped = true; continue; }
                if (c == quote) quote = '\0';
                continue;
            }
            if (c is '"' or '\'') quote = c;
            else if (c == '#') return i;
        }
        return -1;
    }

    private static bool IsBalancedBrackets(string text, bool literalBackslash)
    {
        int depth = 0;
        char quote = '\0';
        bool escaped = false;
        foreach (char c in text)
        {
            if (quote != '\0')
            {
                if (escaped) { escaped = false; continue; }
                if (c == '\\' && quote == '"' && !literalBackslash) { escaped = true; continue; }
                if (c == quote) quote = '\0';
                continue;
            }
            if (c is '"' or '\'') quote = c;
            else if (c == '[') depth++;
            else if (c == ']') depth--;
        }
        return depth <= 0;
    }

    private static bool TryParseValue(string raw, bool literalBackslash, out object? value)
    {
        value = null;
        if (string.IsNullOrEmpty(raw)) return false;

        if (raw == "true") { value = true; return true; }
        if (raw == "false") { value = false; return true; }

        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"')
        {
            value = literalBackslash ? raw[1..^1] : UnescapeBasicString(raw[1..^1]);
            return true;
        }
        if (raw.Length >= 2 && raw[0] == '\'' && raw[^1] == '\'')
        {
            value = raw[1..^1];
            return true;
        }
        if (raw.StartsWith('[') && raw.EndsWith(']'))
        {
            var items = new List<string>();
            string inner = raw[1..^1].Trim();
            if (!string.IsNullOrEmpty(inner))
            {
                foreach (string token in SplitTopLevel(inner, ',', literalBackslash))
                {
                    string t = token.Trim();
                    if (t.Length >= 2 && t[0] == '"' && t[^1] == '"')
                        items.Add(literalBackslash ? t[1..^1] : UnescapeBasicString(t[1..^1]));
                    else if (t.Length >= 2 && t[0] == '\'' && t[^1] == '\'')
                        items.Add(t[1..^1]);
                }
            }
            value = items;
            return true;
        }
        if (raw.StartsWith('{') && raw.EndsWith('}'))
        {
            var map = new Dictionary<string, int>(StringComparer.Ordinal);
            string inner = raw[1..^1].Trim();
            if (!string.IsNullOrEmpty(inner))
            {
                foreach (string part in SplitTopLevel(inner, ',', literalBackslash))
                {
                    int eq = part.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = part[..eq].Trim().Trim('"', '\'');
                    if (int.TryParse(part[(eq + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
                        map[k] = v;
                }
            }
            value = map;
            return true;
        }
        if (long.TryParse(raw.Replace("_", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out long l))
        {
            value = l is >= int.MinValue and <= int.MaxValue ? (int)l : l;
            return true;
        }
        if (double.TryParse(raw.Replace("_", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
        {
            value = d;
            return true;
        }
        return false;
    }

    private static List<string> SplitTopLevel(string text, char sep, bool literalBackslash)
    {
        var parts = new List<string>();
        int start = 0;
        char quote = '\0';
        bool escaped = false;
        int depth = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quote != '\0')
            {
                if (escaped) { escaped = false; continue; }
                if (c == '\\' && quote == '"' && !literalBackslash) { escaped = true; continue; }
                if (c == quote) quote = '\0';
                continue;
            }
            if (c is '"' or '\'') quote = c;
            else if (c is '[' or '{') depth++;
            else if (c is ']' or '}') depth--;
            else if (c == sep && depth == 0)
            {
                parts.Add(text[start..i]);
                start = i + 1;
            }
        }
        if (start < text.Length)
            parts.Add(text[start..]);
        return parts;
    }

    private static string UnescapeBasicString(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                char next = s[i + 1];
                if (next == 'u' && i + 5 < s.Length
                    && int.TryParse(s.AsSpan(i + 2, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int u16))
                {
                    sb.Append((char)u16);
                    i += 5;
                    continue;
                }
                if (next == 'U' && i + 9 < s.Length
                    && int.TryParse(s.AsSpan(i + 2, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int u32)
                    && u32 >= 0 && u32 <= 0x10FFFF && u32 is not (>= 0xD800 and <= 0xDFFF))
                {
                    sb.Append(char.ConvertFromUtf32(u32));
                    i += 9;
                    continue;
                }
                i++;
                sb.Append(next switch
                {
                    'b' => '\b',
                    'f' => '\f',
                    'n' => '\n',
                    'r' => '\r',
                    't' => '\t',
                    '\\' => '\\',
                    '"' => '"',
                    _ => next
                });
            }
            else sb.Append(s[i]);
        }
        return sb.ToString();
    }
}
