using CinebenchAutomation.Core.Models;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;

namespace CinebenchAutomation.Core.Services;

public sealed record OcrOutcome(double? Score, bool Confident, string Detail, string RawText);

/// <summary>
/// Optional score extraction using the OCR engine built into Windows 10/11 (Windows.Media.Ocr).
/// Nothing to install beyond a Windows language pack, which most systems already have.
/// Runs only on a saved screenshot, after the run has finished, and never blocks the next iteration.
/// </summary>
public sealed class OcrService
{
    private readonly LoggingService _log;
    private OcrEngine? _engine;
    private bool _initialised;

    public OcrService(LoggingService log) => _log = log;

    public bool IsAvailable
    {
        get
        {
            EnsureEngine();
            return _engine is not null;
        }
    }

    private void EnsureEngine()
    {
        if (_initialised) return;
        _initialised = true;
        try
        {
            _engine = OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("en-US"))
                      ?? OcrEngine.TryCreateFromUserProfileLanguages();
            if (_engine is null) _log.Warn("Windows OCR engine unavailable (no OCR language installed). OCR disabled.");
        }
        catch (Exception ex)
        {
            _log.Warn($"Windows OCR engine could not be created: {ex.Message}");
        }
    }

    public async Task<OcrOutcome> ExtractScoreAsync(string imagePath, BenchmarkMode mode, CancellationToken ct)
    {
        EnsureEngine();
        if (_engine is null) return new(null, false, "OCR engine unavailable", "");

        try
        {
            var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(imagePath));
            using var stream = await file.OpenReadAsync();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);

            SoftwareBitmap input = bitmap;
            if (bitmap.PixelWidth > OcrEngine.MaxImageDimension || bitmap.PixelHeight > OcrEngine.MaxImageDimension)
                return new(null, false, $"Image larger than OCR limit ({OcrEngine.MaxImageDimension}px)", "");

            ct.ThrowIfCancellationRequested();
            var result = await _engine.RecognizeAsync(input);
            var lines = result.Lines
                .Where(l => l.Words.Count > 0)
                .Select(l =>
                {
                    double top = l.Words.Min(w => w.BoundingRect.Y);
                    double bottom = l.Words.Max(w => w.BoundingRect.Y + w.BoundingRect.Height);
                    return new ScoreParser.OcrLine(l.Text, l.Words.Min(w => w.BoundingRect.X), top, bottom - top);
                })
                .ToList();
            string raw = string.Join(Environment.NewLine, ScoreParser.GroupIntoRows(lines));

            var cand = ScoreParser.ParseOcr(lines, mode);
            return cand is null
                ? new(null, false, "No plausible score found in OCR text", raw)
                : new(cand.Score, cand.Confident, $"OCR line: \"{cand.SourceLine}\"", raw);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.Warn($"OCR failed for {imagePath}: {ex.Message}");
            return new(null, false, $"OCR error: {ex.Message}", "");
        }
    }
}
