using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Jalium.Works.Output;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using ModelPdf = Jalium.Works.Engine.PdfDocument;
using PdfFile = PdfSharp.Pdf.PdfDocument;
using PigFile = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Pdf;

internal static partial class PdfOcrLayer
{
    private const int MaximumPages = 64;
    private const int MaximumCharacters = 1_000_000;
    private const int CharactersPerFont = 254;
    private const string GlyphProcedure = "1000 0 0 -200 1000 800 d1\n";
    private static readonly Encoding StrictUnicode = new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true);

    internal static string Fingerprint(ImmutableArray<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes.AsSpan()));

    internal static Task<ModelPdf> WriteAsync(ModelPdf source, IEnumerable<PdfOcrPage> recognizedPages, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(recognizedPages);
        var pages = recognizedPages.Take(MaximumPages + 1).ToArray();
        if (pages.Length is 0 or > MaximumPages)
            throw new ArgumentException($"每份副本可写入 1 至 {MaximumPages} 页识别结果。", nameof(recognizedPages));
        return Task.Run(() => Write(source, pages, token), token);
    }

    private static ModelPdf Write(ModelPdf source, PdfOcrPage[] pages, CancellationToken token)
    {
        if (source.Bytes.IsDefaultOrEmpty || source.Bytes.Length > PdfPageComposer.MaximumBytes)
            throw new InvalidDataException("输入无效或超过 PDF 文件预算。");
        string fingerprint = Fingerprint(source.Bytes);
        var numbers = new HashSet<int>();
        foreach (var result in pages)
        {
            token.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(result);
            if (!string.Equals(result.SourceSha256, fingerprint, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("识别结果与当前 PDF 版本不匹配。");
            if (!numbers.Add(result.PageNumber))
                throw new ArgumentException("同一页只能写入一组识别结果。");
            if (result.Lines.IsDefaultOrEmpty || result.Lines.Length > 4096 || !Enum.IsDefined(result.InputRotation))
                throw new ArgumentException("所选页面的识别结果为空或超出预算。");
        }

        var byNumber = pages.ToDictionary(result => result.PageNumber);
        int characters = 0;
        if (NativePdfStructure.TryWriteOcrCopy(source.Bytes.AsMemory(), numbers,
                (page, frame, fontNames, objects) => WriteManagedPage(byNumber[page], frame, fontNames, objects, ref characters, token),
                out var bytes, token))
            return new ModelPdf(Guid.NewGuid(), ImmutableCollectionsMarshal.AsImmutableArray(bytes));
        return WriteCompatibilityCopy(source, pages, numbers, token);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ModelPdf WriteCompatibilityCopy(ModelPdf source, PdfOcrPage[] pages, HashSet<int> numbers, CancellationToken token)
    {
        using var input = PdfEditableFile.Input(source);
        using var file = PdfEditableFile.Open(input, PdfDocumentOpenMode.Modify);
        if (PdfEditableFile.ContainsSignatures(file, token))
            throw new NotSupportedException("此 PDF 含签名或认证权限，无法写入识别文字层。");
        if (NativePdfStructure.TryReadOcrTextPresence(source.Bytes.AsMemory(), numbers, file.PageCount, out var pagesWithText, token))
            return WriteChecked(file, pages, file.PageCount, pagesWithText.Contains, token);
        return WriteWithCompatibilityTextCheck(source, file, pages, token);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ModelPdf WriteWithCompatibilityTextCheck(ModelPdf source, PdfFile file, PdfOcrPage[] pages, CancellationToken token)
    {
        using var textCheck = PigFile.Open(source.Bytes.ToArray(), new UglyToad.PdfPig.ParsingOptions { UseActualText = true });
        return WriteChecked(file, pages, textCheck.NumberOfPages,
            number => textCheck.GetPage(number).Letters.Any(letter => !string.IsNullOrWhiteSpace(letter.Value)), token);
    }

    private static ModelPdf WriteChecked(PdfFile file, PdfOcrPage[] pages, int inspectedPageCount,
        Func<int, bool> hasText, CancellationToken token)
    {
        int characters = 0;
        foreach (var result in pages.OrderBy(page => page.PageNumber))
        {
            token.ThrowIfCancellationRequested();
            var number = result.PageNumber;
            if (number < 1 || number > file.PageCount || number > inspectedPageCount)
                throw new ArgumentOutOfRangeException(nameof(result.PageNumber));
            if (hasText(number))
                throw new InvalidOperationException($"第 {number} 页已有可提取的文字层。");
            WritePage(file, file.Pages[number - 1], result, ref characters, token);
        }
        return PdfEditableFile.SaveCopy(file, token);
    }

    private static void WritePage(PdfFile file, PdfPage page, PdfOcrPage result, ref int characters, CancellationToken token)
    {
        var resources = page.Resources.Elements;
        var fonts = resources.GetDictionary("/Font");
        var layer = BuildPageLayer(result, new PdfAnnotationGeometry(page).Transform,
            name => fonts?.Elements.ContainsKey("/" + name) == true, ref characters, token);
        if (fonts is null)
        {
            if (resources.ContainsKey("/Font"))
                throw new InvalidDataException("原 PDF 的页面字体资源无法保留。");
            fonts = new PdfDictionary(file);
            resources.SetValue("/Font", fonts);
        }
        var glyph = Stream(file, GlyphProcedure);
        for (int offset = 0; offset < layer.Runes.Count; offset += CharactersPerFont)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(CharactersPerFont, layer.Runes.Count - offset);
            fonts.Elements.SetValue("/" + layer.FontNames[offset / CharactersPerFont], AddFont(file, glyph, layer.Runes, offset, count));
        }
        PrependContent(file, page, Stream(file, layer.Commands));
    }

    private static OcrPageLayer BuildPageLayer(PdfOcrPage result, PdfAnnotationPageTransform geometry, Func<string, bool> fontExists,
        ref int characters, CancellationToken token)
    {
        var alphabet = new Dictionary<Rune, int>();
        var runes = new List<Rune>();
        var lines = new List<(string Text, int[] Codes, TextPlacement Placement)>();
        foreach (var line in result.Lines)
        {
            token.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(line);
            ArgumentNullException.ThrowIfNull(line.RecognizedText);
            string text = (line.Correction ?? PdfOcrPage.RemoveHanSpacing(line.RecognizedText)).Trim();
            if (text.Length == 0) continue;
            if (text.Length > 4096 || text.Any(char.IsControl) || (characters += text.Length) > MaximumCharacters)
                throw new ArgumentException("识别文字含控制字符或超出文字层预算。");
            if (line.Bounds.Left >= line.Bounds.Right || line.Bounds.Top >= line.Bounds.Bottom)
                throw new ArgumentException("识别文字行的原图区域无效。");
            _ = StrictUnicode.GetByteCount(text);
            var codes = new List<int>();
            foreach (var rune in text.EnumerateRunes())
            {
                if (!alphabet.TryGetValue(rune, out int code))
                {
                    code = runes.Count;
                    alphabet.Add(rune, code);
                    runes.Add(rune);
                }
                codes.Add(code);
            }
            lines.Add((text, codes.ToArray(), Place(geometry, line.Bounds, result.InputRotation, codes.Count)));
        }
        if (lines.Count == 0)
            throw new ArgumentException($"第 {result.PageNumber} 页没有可写入的文字。");

        var names = new List<string>();
        int resourceNumber = 0;
        for (int offset = 0; offset < runes.Count; offset += CharactersPerFont)
        {
            token.ThrowIfCancellationRequested();
            string name;
            do name = "WorksOCR" + (resourceNumber++).ToString(CultureInfo.InvariantCulture);
            while (fontExists(name));
            names.Add(name);
        }
        var content = new StringBuilder("q\n");
        foreach (var (text, codes, placement) in lines)
        {
            token.ThrowIfCancellationRequested();
            content.Append("/Span << /ActualText <FEFF")
                .Append(Convert.ToHexString(StrictUnicode.GetBytes(text))).Append("> >> BDC\n");
            content.Append(CultureInfo.InvariantCulture, $"BT 3 Tr {placement.A:0.########} {placement.B:0.########} {placement.C:0.########} {placement.D:0.########} {placement.X:0.########} {placement.Y:0.########} Tm\n");
            for (int index = 0; index < codes.Length;)
            {
                int font = codes[index] / CharactersPerFont;
                content.Append('/').Append(names[font]).Append(" 1 Tf <");
                do content.Append(CultureInfo.InvariantCulture, $"{codes[index++] % CharactersPerFont + 1:X2}");
                while (index < codes.Length && codes[index] / CharactersPerFont == font);
                content.Append("> Tj\n");
            }
            content.Append("ET\nEMC\n");
        }
        content.Append("Q\n");
        return new(content.ToString(), runes, names);
    }

    private sealed record OcrPageLayer(string Commands, List<Rune> Runes, List<string> FontNames);

    private static void PrependContent(PdfFile file, PdfPage page, PdfReference text)
    {
        // A new first stream has the default page graphics state. Keep all original streams and their order.
        var contents = new PdfArray(file, text);
        var original = page.Elements["/Contents"];
        if (PdfEditableFile.Direct(original) is PdfArray array)
        {
            foreach (var entry in array.Elements)
                if (entry is PdfReference { Value: PdfDictionary { Stream: not null } } reference) contents.Elements.Add(reference);
                else throw new InvalidDataException("PDF 含无法保留的页面内容项。");
        }
        else if (original is PdfReference { Value: PdfDictionary { Stream: not null } } single)
            contents.Elements.Add(single);
        else if (original is not null and not PdfNull)
            throw new InvalidDataException("PDF 含无法保留的页面内容流。");
        page.Elements.SetValue("/Contents", contents);
    }

    private static PdfReference AddFont(PdfFile file, PdfReference glyph, List<Rune> runes, int offset, int count)
    {
        // The Type 3 glyph has metrics and no painting operations, so it remains invisible even for readers
        // that ignore text rendering mode for Type 3. ToUnicode carries the exact Unicode text.
        var font = new PdfDictionary(file);
        font.Elements.SetName("/Type", "/Font");
        font.Elements.SetName("/Subtype", "/Type3");
        font.Elements.SetValue("/FontBBox", new PdfArray(file, new PdfInteger(0), new PdfInteger(-200), new PdfInteger(1000), new PdfInteger(800)));
        font.Elements.SetValue("/FontMatrix", new PdfArray(file, new PdfReal(.001), new PdfInteger(0), new PdfInteger(0),
            new PdfReal(.001), new PdfInteger(0), new PdfInteger(0)));
        font.Elements.SetInteger("/FirstChar", 1);
        font.Elements.SetInteger("/LastChar", count);
        var charProcs = new PdfDictionary(file);
        charProcs.Elements.SetValue("/.notdef", glyph);
        var differences = new PdfArray(file, new PdfInteger(1));
        var widths = new PdfArray(file);
        for (int code = 1; code <= count; code++)
        {
            string name = "/g" + code.ToString("X2", CultureInfo.InvariantCulture);
            differences.Elements.Add(new PdfName(name));
            charProcs.Elements.SetValue(name, glyph);
            widths.Elements.Add(new PdfInteger(1000));
        }
        var encoding = new PdfDictionary(file);
        encoding.Elements.SetName("/Type", "/Encoding");
        encoding.Elements.SetValue("/Differences", differences);
        font.Elements.SetValue("/CharProcs", charProcs);
        font.Elements.SetValue("/Encoding", encoding);
        font.Elements.SetValue("/Widths", widths);
        font.Elements.SetValue("/Resources", new PdfDictionary(file));
        font.Elements.SetValue("/ToUnicode", Stream(file, UnicodeMap(runes, offset, count)));
        file.Internals.AddObject(font);
        return font.Reference!;
    }

    private static string UnicodeMap(List<Rune> runes, int offset, int count)
    {
        var map = new StringBuilder("/CIDInit /ProcSet findresource begin\n12 dict begin\nbegincmap\n" +
            "/CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def\n" +
            "/CMapName /WorksOCRUnicode def\n/CMapType 2 def\n1 begincodespacerange\n<01> <FE>\nendcodespacerange\n");
        Span<char> utf16 = stackalloc char[2];
        for (int start = 0; start < count; start += 100)
        {
            int end = Math.Min(start + 100, count);
            map.Append(CultureInfo.InvariantCulture, $"{end - start} beginbfchar\n");
            for (int index = start; index < end; index++)
            {
                int length = runes[offset + index].EncodeToUtf16(utf16);
                map.Append(CultureInfo.InvariantCulture, $"<{index + 1:X2}> <");
                foreach (char code in utf16[..length]) map.Append(CultureInfo.InvariantCulture, $"{(int)code:X4}");
                map.Append(">\n");
            }
            map.Append("endbfchar\n");
        }
        map.Append("endcmap\nCMapName currentdict /CMap defineresource pop\nend\nend\n");
        return map.ToString();
    }

    private static PdfReference Stream(PdfFile file, string text)
    {
        var stream = new PdfDictionary(file);
        stream.CreateStream(Encoding.ASCII.GetBytes(text));
        file.Internals.AddObject(stream);
        return stream.Reference!;
    }

    private static TextPlacement Place(PdfAnnotationPageTransform geometry, PdfAnnotationBox bounds, PdfOcrRotation rotation, int length)
    {
        double fifthWidth = (bounds.Right - bounds.Left) / 5;
        double fifthHeight = (bounds.Bottom - bounds.Top) / 5;
        var (start, end, upper) = rotation switch
        {
            PdfOcrRotation.Clockwise90 => (new PdfAnnotationPoint(bounds.Right - fifthWidth, bounds.Bottom),
                new PdfAnnotationPoint(bounds.Right - fifthWidth, bounds.Top), new PdfAnnotationPoint(bounds.Left, bounds.Bottom)),
            PdfOcrRotation.Clockwise180 => (new PdfAnnotationPoint(bounds.Right, bounds.Top + fifthHeight),
                new PdfAnnotationPoint(bounds.Left, bounds.Top + fifthHeight), new PdfAnnotationPoint(bounds.Right, bounds.Bottom)),
            PdfOcrRotation.Clockwise270 => (new PdfAnnotationPoint(bounds.Left + fifthWidth, bounds.Top),
                new PdfAnnotationPoint(bounds.Left + fifthWidth, bounds.Bottom), new PdfAnnotationPoint(bounds.Right, bounds.Top)),
            _ => (new PdfAnnotationPoint(bounds.Left, bounds.Bottom - fifthHeight),
                new PdfAnnotationPoint(bounds.Right, bounds.Bottom - fifthHeight), new PdfAnnotationPoint(bounds.Left, bounds.Top))
        };
        var origin = geometry.ToPdf(start);
        var baselineEnd = geometry.ToPdf(end);
        var ascender = geometry.ToPdf(upper);
        if (Math.Abs(baselineEnd.X - origin.X) + Math.Abs(baselineEnd.Y - origin.Y) < .25 ||
            Math.Abs(ascender.X - origin.X) + Math.Abs(ascender.Y - origin.Y) < .2)
            throw new ArgumentException("识别文字行的原图区域太小。");
        return new((baselineEnd.X - origin.X) / length, (baselineEnd.Y - origin.Y) / length,
            (ascender.X - origin.X) / .8, (ascender.Y - origin.Y) / .8, origin.X, origin.Y);
    }

    private readonly record struct TextPlacement(double A, double B, double C, double D, double X, double Y);
}
