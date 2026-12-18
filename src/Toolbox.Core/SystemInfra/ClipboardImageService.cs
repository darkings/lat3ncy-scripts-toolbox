using System.Runtime.InteropServices;

namespace Lat3ncyToolbox.Core.SystemInfra;

/// <summary>
/// Native Win32 clipboard image saver (PNG/DIBv5/DIB) replacing `ahk/features/smart-paste/save-clipboard-image.ps1`.
/// Executes in ~30ms without PowerShell/System.Drawing cold-start.
/// </summary>
public static class ClipboardImageService
{
    private const uint CF_DIB = 8;
    private const uint CF_DIBV5 = 17;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterClipboardFormatW(string lpszFormat);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr GlobalSize(IntPtr hMem);

    public static bool HasImage()
    {
        uint cfPng = RegisterClipboardFormatW("PNG");
        return (cfPng != 0 && IsClipboardFormatAvailable(cfPng))
            || IsClipboardFormatAvailable(CF_DIBV5)
            || IsClipboardFormatAvailable(CF_DIB);
    }

    /// <summary>
    /// Saves clipboard PNG directly (lossless) or converts CF_DIB/CF_DIBV5 to PNG via WinRT BitmapEncoder.
    /// </summary>
    public static async Task<bool> SaveImageAsync(string outputPath)
    {
        byte[]? pngBytes = null;
        byte[]? dibBytes = null;

        uint cfPng = RegisterClipboardFormatW("PNG");
        if (!TryOpenClipboardWithRetry())
            return false;

        try
        {
            if (cfPng != 0 && IsClipboardFormatAvailable(cfPng))
                pngBytes = ReadGlobalBytes(GetClipboardData(cfPng));
            else if (IsClipboardFormatAvailable(CF_DIBV5))
                dibBytes = ReadGlobalBytes(GetClipboardData(CF_DIBV5));
            else if (IsClipboardFormatAvailable(CF_DIB))
                dibBytes = ReadGlobalBytes(GetClipboardData(CF_DIB));
        }
        finally
        {
            CloseClipboard();
        }

        if (pngBytes is { Length: > 8 })
        {
            AtomicFile.WriteBytesAtomic(outputPath, pngBytes);
            return true;
        }

        if (dibBytes is { Length: >= 40 })
        {
            byte[] bmp = WrapDibAsBmp(dibBytes);
            byte[] encodedPng = await TranscodeToPngAsync(bmp);
            AtomicFile.WriteBytesAtomic(outputPath, encodedPng);
            return true;
        }

        return false;
    }

    private static bool TryOpenClipboardWithRetry()
    {
        for (int i = 0; i < 6; i++)
        {
            if (OpenClipboard(IntPtr.Zero)) return true;
            Thread.Sleep(15);
        }
        return false;
    }

    private static byte[]? ReadGlobalBytes(IntPtr hGlobal)
    {
        if (hGlobal == IntPtr.Zero) return null;
        ulong size = GlobalSize(hGlobal).ToUInt64();
        if (size == 0 || size > 64 * 1024 * 1024) return null;
        IntPtr ptr = GlobalLock(hGlobal);
        if (ptr == IntPtr.Zero) return null;
        try
        {
            byte[] buf = new byte[(int)size];
            Marshal.Copy(ptr, buf, 0, buf.Length);
            return buf;
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }
    }

    private static byte[] WrapDibAsBmp(byte[] dib)
    {
        int headerSize = BitConverter.ToInt32(dib, 0);
        int bitCount = BitConverter.ToUInt16(dib, 14);
        int compression = BitConverter.ToInt32(dib, 16);
        int clrUsed = BitConverter.ToInt32(dib, 32);

        int paletteBytes = 0;
        if (bitCount <= 8)
            paletteBytes = (clrUsed > 0 ? clrUsed : (1 << bitCount)) * 4;
        else if (compression == 3 /* BI_BITFIELDS */ && headerSize == 40)
            paletteBytes = 12;

        int pixelOffset = 14 + headerSize + paletteBytes;
        byte[] bmp = new byte[14 + dib.Length];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BitConverter.GetBytes(bmp.Length).CopyTo(bmp, 2);
        BitConverter.GetBytes(pixelOffset).CopyTo(bmp, 10);
        Buffer.BlockCopy(dib, 0, bmp, 14, dib.Length);
        return bmp;
    }

    private static async Task<byte[]> TranscodeToPngAsync(byte[] bmpBytes)
    {
        using var inputStream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        using (var writer = new Windows.Storage.Streams.DataWriter(inputStream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(bmpBytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        inputStream.Seek(0);

        var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(inputStream);
        using var softwareBitmap = await decoder.GetSoftwareBitmapAsync();

        using var outputStream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
            Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, outputStream);
        encoder.SetSoftwareBitmap(softwareBitmap);
        await encoder.FlushAsync();

        byte[] result = new byte[outputStream.Size];
        using var reader = new Windows.Storage.Streams.DataReader(outputStream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)outputStream.Size);
        reader.ReadBytes(result);
        return result;
    }
}
