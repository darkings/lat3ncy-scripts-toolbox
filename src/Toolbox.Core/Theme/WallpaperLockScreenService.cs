using System.Runtime.InteropServices;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.System.UserProfile;

namespace Lat3ncyToolbox.Core.Theme;

/// <summary>
/// Manages desktop wallpaper rotation (via native COM IDesktopWallpaper + SPI fallback)
/// and lock-screen synchronization in-process via WinRT `LockScreen.SetImageStreamAsync`.
/// Replaces `Set-DesktopWallpaper` and the entire `Set-LockScreenFromWallpaper.ps1` subprocess.
/// </summary>
public static class WallpaperLockScreenService
{
    private const uint SPI_SETDESKWALLPAPER = 0x0014;
    private const uint SPI_GETDESKWALLPAPER = 0x0073;
    private const uint SPIF_UPDATEINIFILE = 0x01;
    private const uint SPIF_SENDWININICHANGE = 0x02;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".webp"
    };

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, string pvParam, uint fWinIni);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, char[] pvParam, uint fWinIni);

    public static string GetCurrentWallpaperPath()
    {
        char[] buf = new char[1024];
        if (!SystemParametersInfoW(SPI_GETDESKWALLPAPER, (uint)buf.Length, buf, 0))
            return string.Empty;
        int nul = Array.IndexOf(buf, '\0');
        return nul >= 0 ? new string(buf, 0, nul) : new string(buf);
    }

    public static IReadOnlyList<string> GetWallpaperPool(string directory, ThemeMode? mode)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return [];

        string searchDir = directory;
        if (mode is { } m)
        {
            string[] preferredSubs = m == ThemeMode.Light ? ["light", "day"] : ["dark", "night"];
            foreach (string sub in preferredSubs)
            {
                string candidate = Path.Combine(directory, sub);
                if (Directory.Exists(candidate))
                {
                    searchDir = candidate;
                    break;
                }
            }
        }

        return Directory.EnumerateFiles(searchDir)
            .Where(f => ImageExtensions.Contains(Path.GetExtension(f)))
            .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static string? SelectNextWallpaper(string directory, ThemeMode? mode, string? currentPath = null)
    {
        var pool = GetWallpaperPool(directory, mode);
        if (pool.Count == 0) return null;
        if (pool.Count == 1) return pool[0];

        string current = string.IsNullOrWhiteSpace(currentPath) ? GetCurrentWallpaperPath() : currentPath;
        if (!string.IsNullOrWhiteSpace(current))
        {
            string normCurrent = Path.GetFullPath(current);
            for (int i = 0; i < pool.Count; i++)
            {
                if (string.Equals(Path.GetFullPath(pool[i]), normCurrent, StringComparison.OrdinalIgnoreCase))
                    return pool[(i + 1) % pool.Count];
            }
        }
        return pool[0];
    }

    public static bool SetDesktopWallpaper(string imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
            return false;
        string full = Path.GetFullPath(imagePath);
        return SystemParametersInfoW(SPI_SETDESKWALLPAPER, 0, full, SPIF_UPDATEINIFILE | SPIF_SENDWININICHANGE);
    }

    /// <summary>
    /// Syncs Windows lock screen directly from an in-memory WinRT stream (bypasses MSIX StorageFile proxy restrictions).
    /// Automatically transcodes 16-bit PNGs to 24bpp JPEG in memory if the raw stream is rejected.
    /// </summary>
    public static async Task<(bool Ok, string Method, string? Error)> SyncLockScreenAsync(
        string imagePath,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
            return (false, "none", "image_missing");

        byte[] raw = await File.ReadAllBytesAsync(imagePath, ct);
        try
        {
            await SetLockScreenFromBytesAsync(raw);
            return (true, "SetImageStreamAsync", null);
        }
        catch (Exception firstError)
        {
            try
            {
                byte[] jpeg = await TranscodeToJpegAsync(raw);
                await SetLockScreenFromBytesAsync(jpeg);
                return (true, "SetImageStreamAsync(jpeg-transcode)", null);
            }
            catch (Exception secondError)
            {
                return (false, "failed", $"{firstError.GetType().Name}/{secondError.GetType().Name}");
            }
        }
    }

    private static async Task SetLockScreenFromBytesAsync(byte[] bytes)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        await LockScreen.SetImageStreamAsync(stream);
    }

    private static async Task<byte[]> TranscodeToJpegAsync(byte[] rawBytes)
    {
        using var input = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(input.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(rawBytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        input.Seek(0);

        var decoder = await BitmapDecoder.CreateAsync(input);
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);

        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync();

        byte[] jpeg = new byte[output.Size];
        using var reader = new DataReader(output.GetInputStreamAt(0));
        await reader.LoadAsync((uint)output.Size);
        reader.ReadBytes(jpeg);
        return jpeg;
    }
}
