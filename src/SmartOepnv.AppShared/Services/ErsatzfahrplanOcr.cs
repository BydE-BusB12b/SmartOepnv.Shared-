using System.IO;
using System.Text.RegularExpressions;
using SmartOepnv.Core.Dienstvorlagen;
using Windows.Data.Pdf;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace SmartOepnv.AppShared.Services;

public static class ErsatzfahrplanOcr
{
    public static bool IsImage(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".tif" or ".tiff";

    public static async Task<DutyTemplateImportResult> ReadAsync(string path)
    {
        var engine = OcrEngine.TryCreateFromLanguage(new Language("de-DE"))
            ?? OcrEngine.TryCreateFromUserProfileLanguages()
            ?? throw new InvalidOperationException("Für die Texterkennung muss in Windows ein OCR-Sprachpaket installiert sein.");
        using var file = File.OpenRead(path);
        using var input = file.AsRandomAccessStream();
        var lines = new List<string>();
        if (IsImage(path))
        {
            await ReadPageAsync(engine, input, lines);
        }
        else
        {
            var pdf = await PdfDocument.LoadFromStreamAsync(input);
            for (uint index = 0; index < pdf.PageCount; index++)
            {
                using var page = pdf.GetPage(index);
                using var stream = new InMemoryRandomAccessStream();
                const double renderSize = 1800;
                var scale = Math.Min(3.0, renderSize / Math.Max(page.Size.Width, page.Size.Height));
                await page.RenderToStreamAsync(stream, new PdfPageRenderOptions
                {
                    DestinationWidth = (uint)(page.Size.Width * scale),
                    DestinationHeight = (uint)(page.Size.Height * scale)
                });
                stream.Seek(0);
                await ReadPageAsync(engine, stream, lines);
            }
        }

        return DutyTemplateErsatzfahrplanParser.ParseTextLines(lines, path);
    }

    private static async Task ReadPageAsync(OcrEngine engine, IRandomAccessStream stream, List<string> lines)
    {
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var scale = Math.Min(2.0, OcrEngine.MaxImageDimension / (double)Math.Max(decoder.PixelWidth, decoder.PixelHeight));
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)(decoder.PixelWidth * scale),
            ScaledHeight = (uint)(decoder.PixelHeight * scale),
            InterpolationMode = BitmapInterpolationMode.Fant
        };
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
            transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        var result = await engine.RecognizeAsync(bitmap);
        var words = result.Lines.SelectMany(line => line.Words)
            .OrderBy(word => word.BoundingRect.Y + word.BoundingRect.Height / 2).ToList();
        if (words.Count == 0)
        {
            return;
        }

        var heights = words.Select(word => word.BoundingRect.Height).Order().ToArray();
        var tolerance = Math.Max(2, heights[heights.Length / 2] * 0.42);
        var row = new List<OcrWord>();
        var center = double.NegativeInfinity;
        foreach (var word in words)
        {
            var wordCenter = word.BoundingRect.Y + word.BoundingRect.Height / 2;
            if (wordCenter - center > tolerance)
            {
                AddRow(row, lines);
                row.Clear();
                center = wordCenter;
            }

            row.Add(word);
        }

        AddRow(row, lines);

        if (lines.Take(12).Any(line => Regex.IsMatch(line, @"\b(?:S|RE|RB)\s*\d+[A-Z]?\b", RegexOptions.IgnoreCase)))
        {
            return;
        }

        // Liniennummern stehen häufig in weißer Schrift auf einer farbigen Plakette.
        const int sampleStep = 3;
        var headerWidth = Math.Max(1, bitmap.PixelWidth / (4 * sampleStep));
        var headerHeight = Math.Max(1, bitmap.PixelHeight / (4 * sampleStep));
        var pixelCount = checked((uint)(bitmap.PixelWidth * bitmap.PixelHeight * 4));
        var source = new Windows.Storage.Streams.Buffer(pixelCount);
        bitmap.CopyToBuffer(source);
        using var pixels = DataReader.FromBuffer(source);
        var sourceRow = new byte[bitmap.PixelWidth * 4];
        var inverted = new byte[headerWidth * headerHeight * 4];
        for (var y = 0; y < headerHeight; y++)
        {
            pixels.ReadBytes(sourceRow);
            for (var x = 0; x < headerWidth; x++)
            {
                var sourceOffset = x * sampleStep * 4;
                var targetOffset = (y * headerWidth + x) * 4;
                for (var channel = 0; channel < 3; channel++)
                {
                    inverted[targetOffset + channel] = (byte)(255 - sourceRow[sourceOffset + channel]);
                }

                inverted[targetOffset + 3] = 255;
            }

            for (var skipped = 1; skipped < sampleStep && y + 1 < headerHeight; skipped++)
            {
                pixels.ReadBytes(sourceRow);
            }
        }

        using var writer = new DataWriter();
        writer.WriteBytes(inverted);
        using var header = SoftwareBitmap.CreateCopyFromBuffer(writer.DetachBuffer(), BitmapPixelFormat.Bgra8,
            headerWidth, headerHeight, BitmapAlphaMode.Ignore);
        var headerText = await engine.RecognizeAsync(header);
        var lineNumber = Regex.Match(headerText.Text, @"\b(?:S|RE|RB)\s*\d+[A-Z]?\b", RegexOptions.IgnoreCase);
        if (lineNumber.Success)
        {
            lines.Insert(0, lineNumber.Value);
        }
    }

    private static void AddRow(List<OcrWord> row, List<string> lines)
    {
        if (row.Count > 0)
        {
            var text = string.Join(" ", row.OrderBy(word => word.BoundingRect.X).Select(word => word.Text));
            lines.Add(Regex.Replace(text, @"(?<=\d)\s*:\s*(?=\d)", ":"));
        }
    }
}
