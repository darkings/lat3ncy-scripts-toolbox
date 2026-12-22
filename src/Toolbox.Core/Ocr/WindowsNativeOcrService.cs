using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace Lat3ncyToolbox.Core.Ocr;

/// <summary>
/// Zero-dependency Windows 11 native OCR engine (`Windows.Media.Ocr` WinRT API).
/// Runs offline in &lt;100ms with no Python venv or ONNX models; serves as fast-tier OCR or RapidOCR fallback.
/// </summary>
public static class WindowsNativeOcrService
{
    public static async Task<string> RecognizeImageFileAsync(string imagePath, string? preferredLanguageTag = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
            throw new FileNotFoundException("Image file not found.", imagePath);

        byte[] bytes = await File.ReadAllBytesAsync(imagePath, ct);
        return await RecognizeImageBytesAsync(bytes, preferredLanguageTag);
    }

    public static async Task<(string Text, int LineCount, long ElapsedMs)> RecognizeWithMetricsAsync(
        byte[] imageBytes,
        string? preferredLanguageTag = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        OcrEngine? engine = CreateEngine(preferredLanguageTag);
        if (engine == null)
            throw new InvalidOperationException("No Windows OCR language pack is installed.");

        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(imageBytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        stream.Seek(0);

        var decoder = await BitmapDecoder.CreateAsync(stream);
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        OcrResult result = await engine.RecognizeAsync(bitmap);
        sw.Stop();
        string text = string.Join(Environment.NewLine, result.Lines.Select(l => l.Text)).Trim();
        return (text, result.Lines.Count, sw.ElapsedMilliseconds);
    }

    public static async Task<string> RecognizeImageBytesAsync(byte[] imageBytes, string? preferredLanguageTag = null)
    {
        var (text, _, _) = await RecognizeWithMetricsAsync(imageBytes, preferredLanguageTag);
        return text;
    }

    public static OcrEngine? CreateEngine(string? preferredLanguageTag = null)
    {
        if (!string.IsNullOrWhiteSpace(preferredLanguageTag))
        {
            var lang = new Language(preferredLanguageTag);
            if (OcrEngine.IsLanguageSupported(lang))
                return OcrEngine.TryCreateFromLanguage(lang);
        }

        // Prefer zh-Hans-CN for CJK+English mixed screenshots if installed, else user profile languages.
        foreach (string tag in new[] { "zh-Hans-CN", "zh-CN", "en-US" })
        {
            var lang = new Language(tag);
            if (OcrEngine.IsLanguageSupported(lang))
                return OcrEngine.TryCreateFromLanguage(lang);
        }
        return OcrEngine.TryCreateFromUserProfileLanguages();
    }
}
