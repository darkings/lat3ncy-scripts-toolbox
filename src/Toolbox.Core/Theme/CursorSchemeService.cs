using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Lat3ncyToolbox.Core.SystemInfra;
using Microsoft.Win32;

namespace Lat3ncyToolbox.Core.Theme;

/// <summary>
/// Serialized cursor scheme installer + encoding-preserving `.theme` synchronizer.
/// Replaces `Ensure-CursorNative`, `Sync-ThemeFileCursors`, `Test-ThemeFileCursorPaths`,
/// and `Set-WindowsCursorScheme` from ThemeUtils.ps1 while fixing ANSI encoding drift and write races.
/// </summary>
public static class CursorSchemeService
{
    private const uint SPI_SETCURSORS = 0x0057;
    private const uint SPIF_SENDCHANGE = 0x0002;
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private static readonly (string Role, string FileName)[] CursorRoles =
    [
        ("Arrow", "arrow.cur"),
        ("Help", "help.cur"),
        ("AppStarting", "appstarting.ani"),
        ("Wait", "wait.ani"),
        ("Crosshair", "crosshair.cur"),
        ("IBeam", "ibeam.cur"),
        ("NWPen", "nwpen.cur"),
        ("No", "no.cur"),
        ("SizeNS", "sizens.cur"),
        ("SizeWE", "sizewe.cur"),
        ("SizeNWSE", "sizenwse.cur"),
        ("SizeNESW", "sizenesw.cur"),
        ("SizeAll", "sizeall.cur"),
        ("UpArrow", "uparrow.cur"),
        ("Hand", "hand.cur"),
        ("Pin", "pin.cur"),
        ("Person", "person.cur")
    ];

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);

    static CursorSchemeService()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static async Task<bool> ApplySchemeAsync(string cursorDir, string schemeName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cursorDir) || !Directory.Exists(cursorDir))
            return false;

        await Gate.WaitAsync(ct);
        try
        {
            var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (role, fileName) in CursorRoles)
            {
                string full = Path.Combine(cursorDir, fileName);
                if (File.Exists(full))
                    resolved[role] = full;
            }
            if (resolved.Count == 0)
                return false;

            using (var cursorsKey = Registry.CurrentUser.CreateSubKey(@"Control Panel\Cursors", writable: true))
            {
                if (cursorsKey == null) return false;
                cursorsKey.SetValue("", schemeName, RegistryValueKind.String);
                cursorsKey.SetValue("Scheme Source", 1, RegistryValueKind.DWord);
                foreach (var (role, path) in resolved)
                    cursorsKey.SetValue(role, path, RegistryValueKind.ExpandString);

                using var schemesKey = cursorsKey.CreateSubKey("Schemes", writable: true);
                if (schemesKey != null)
                {
                    string[] ordered = CursorRoles.Select(r => resolved.GetValueOrDefault(r.Role, "")).ToArray();
                    schemesKey.SetValue(schemeName, string.Join(",", ordered), RegistryValueKind.ExpandString);
                }
            }

            SyncCurrentThemeFileCursors(resolved, schemeName);
            return SystemParametersInfoW(SPI_SETCURSORS, 0, IntPtr.Zero, SPIF_SENDCHANGE);
        }
        finally
        {
            Gate.Release();
        }
    }

    public static bool SyncThemeFileCursors(string themePath, IReadOnlyDictionary<string, string> rolePaths, string schemeName)
    {
        if (string.IsNullOrWhiteSpace(themePath) || !File.Exists(themePath))
            return false;

        byte[] raw = AtomicFile.ReadBytesBounded(themePath, 512 * 1024);
        var (encoding, preambleLen) = DetectThemeEncoding(raw);
        string text = encoding.GetString(raw, preambleLen, raw.Length - preambleLen);
        string newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = new List<string>(text.Replace("\r\n", "\n").Split('\n'));

        var wanted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (role, path) in rolePaths)
            wanted[role] = path;
        wanted["DefaultValue"] = schemeName;

        int start = lines.FindIndex(l => l.Trim().Equals("[Control Panel\\Cursors]", StringComparison.OrdinalIgnoreCase));
        bool changed = false;

        if (start < 0)
        {
            if (lines.Count > 0 && !string.IsNullOrWhiteSpace(lines[^1]))
                lines.Add("");
            lines.Add("[Control Panel\\Cursors]");
            foreach (var (k, v) in wanted)
                lines.Add($"{k}={v}");
            changed = true;
        }
        else
        {
            int end = start + 1;
            while (end < lines.Count && !lines[end].TrimStart().StartsWith('['))
                end++;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = start + 1; i < end; i++)
            {
                int eq = lines[i].IndexOf('=');
                if (eq <= 0) continue;
                string key = lines[i][..eq].Trim();
                if (wanted.TryGetValue(key, out string? desired))
                {
                    seen.Add(key);
                    string targetLine = $"{key}={desired}";
                    if (!string.Equals(lines[i], targetLine, StringComparison.Ordinal))
                    {
                        lines[i] = targetLine;
                        changed = true;
                    }
                }
            }

            int insertPos = end;
            while (insertPos > start + 1 && string.IsNullOrWhiteSpace(lines[insertPos - 1]))
                insertPos--;

            foreach (var (k, v) in wanted)
            {
                if (!seen.Contains(k))
                {
                    lines.Insert(insertPos++, $"{k}={v}");
                    changed = true;
                }
            }
        }

        if (!changed)
            return true;

        string updated = string.Join(newline, lines);
        byte[] body = encoding.GetBytes(updated);
        byte[] preamble = preambleLen > 0 ? encoding.GetPreamble() : [];
        byte[] outBytes = new byte[preamble.Length + body.Length];
        if (preamble.Length > 0) Buffer.BlockCopy(preamble, 0, outBytes, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, outBytes, preamble.Length, body.Length);

        AtomicFile.WriteBytesAtomic(themePath, outBytes);
        return true;
    }

    public static (Encoding Encoding, int PreambleLength) DetectThemeEncoding(byte[] raw)
    {
        if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE)
            return (new UnicodeEncoding(bigEndian: false, byteOrderMark: true), 2);
        if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
            return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), 3);
        int ansiCodePage = CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
        return (Encoding.GetEncoding(ansiCodePage), 0);
    }

    private static void SyncCurrentThemeFileCursors(IReadOnlyDictionary<string, string> rolePaths, string schemeName)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes", writable: false);
            if (key?.GetValue("CurrentTheme") is string themePath
                && !string.IsNullOrWhiteSpace(themePath)
                && File.Exists(themePath))
            {
                SyncThemeFileCursors(themePath, rolePaths, schemeName);
            }
        }
        catch { }
    }
}
