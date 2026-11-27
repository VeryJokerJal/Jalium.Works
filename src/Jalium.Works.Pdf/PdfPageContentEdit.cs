using System.Collections.Immutable;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using SkiaSharp;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using ModelPdf = Jalium.Works.Engine.PdfDocument;
using PdfFile = PdfSharp.Pdf.PdfDocument;
using PdfRectangle = UglyToad.PdfPig.Core.PdfRectangle;
using ReadPdf = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Pdf;

public enum PdfContentKind { Text, Image }

/// <summary>An editable native drawing operation and its visible bounds in the rotated crop box.</summary>
public sealed record PdfContentRegion(int Number, PdfContentKind Kind, PdfAnnotationBox Bounds, string? Text = null,
    int PixelWidth = 0, int PixelHeight = 0);

/// <summary>Editable regions for the specified one-based page of the inspected revision.</summary>
public sealed record PdfContentReport(int PageNumber, ImmutableArray<PdfContentRegion> Regions, string? UnavailableReason = null);

/// <summary>A replacement identifies a region from the same source revision and carries either text or a PNG/JPEG.</summary>
public sealed record PdfContentReplacement(int PageNumber, int RegionNumber, string? Text = null,
    ImmutableArray<byte> EncodedImage = default);

internal static class PdfPageContentEdit
{
    private const int MaximumPageBytes = 12_000_000;
    private const int MaximumLetters = 65_536;
    private const int MaximumRegions = 2_048;
    internal const int MaximumEncodedImage = 24_000_000;
    private const int MaximumImagePixels = 12_000_000;

    internal static Task<PdfContentReport> ReadAsync(ModelPdf source, int pageNumber, CancellationToken token) => Task.Run(() =>
    {
        using var input = PdfEditableFile.Input(source);
        using var file = PdfEditableFile.Open(input, PdfDocumentOpenMode.Modify);
        CheckPage(file, pageNumber, token);
        if (Unavailable(file, token) is { } reason) return new PdfContentReport(pageNumber, [], reason);
        using var native = ReadPdf.Open(ImmutableCollectionsMarshal.AsArray(source.Bytes)!);
        var page = native.GetPage(pageNumber);
        try
        {
            var plan = Inspect(file.Pages[pageNumber - 1], page, token);
            return new PdfContentReport(pageNumber, plan.Targets.Select(target => target.Region).ToImmutableArray());
        }
        catch (NotSupportedException error) { return new PdfContentReport(pageNumber, [], error.Message); }
    }, token);

    internal static Task<ModelPdf> WriteAsync(ModelPdf source, PdfContentReplacement edit, CancellationToken token) => Task.Run(() =>
    {
        ArgumentNullException.ThrowIfNull(edit);
        using var input = PdfEditableFile.Input(source);
        using var file = PdfEditableFile.Open(input, PdfDocumentOpenMode.Modify);
        CheckPage(file, edit.PageNumber, token);
        if (Unavailable(file, token) is { } reason) throw new NotSupportedException(reason);
        using var native = ReadPdf.Open(ImmutableCollectionsMarshal.AsArray(source.Bytes)!);
        var before = native.GetPage(edit.PageNumber);
        PdfPage page = file.Pages[edit.PageNumber - 1];
        var plan = Inspect(page, before, token);
        if (edit.RegionNumber < 1 || edit.RegionNumber > plan.Targets.Length)
            throw new ArgumentOutOfRangeException(nameof(edit), "找不到此版本中的编辑对象。");
        var target = plan.Targets[edit.RegionNumber - 1];
        string operand = target.Region.Kind switch
        {
            PdfContentKind.Text when edit.Text is { } text && edit.EncodedImage.IsDefaultOrEmpty =>
                EncodeText(plan, target, text),
            PdfContentKind.Image when edit.Text is null && !edit.EncodedImage.IsDefaultOrEmpty =>
                AddImage(file, page, target, edit.EncodedImage, token),
            _ => throw new ArgumentException("替换内容必须与选中对象的类型一致。", nameof(edit))
        };
        var change = target.Operand;
        var updated = new byte[plan.Bytes.Length - (change.End - change.Start) + operand.Length];
        plan.Bytes.AsSpan(0, change.Start).CopyTo(updated);
        Encoding.ASCII.GetBytes(operand.AsSpan(), updated.AsSpan(change.Start));
        plan.Bytes.AsSpan(change.End).CopyTo(updated.AsSpan(change.Start + operand.Length));
        var content = new PdfContent(file);
        content.CreateStream(updated);
        file.Internals.AddObject(content);
        page.Elements.SetReference("/Contents", content);
        var result = PdfEditableFile.SaveCopy(file, token);
        using var reopened = ReadPdf.Open(ImmutableCollectionsMarshal.AsArray(result.Bytes)!);
        var after = reopened.GetPage(edit.PageNumber);
        ValidateLetters(before, after, target, edit.Text, token);
        if (edit.Text is null) ValidateImages(before, after, target.NativeOrder);
        return result;
    }, token);

    private sealed record Target(PdfContentRegion Region, PdfContentTokens.Token Operand, int NativeOrder,
        string? Font = null, int CodeWidth = 0, byte[]? Codes = null, string? XObject = null);

    private sealed record PagePlan(byte[] Bytes, Target[] Targets);

    private static PagePlan Inspect(PdfPage native, Page page, CancellationToken token)
    {
        byte[] bytes = ReadContents(native, token);
        if (page.Letters.Count > MaximumLetters) throw new NotSupportedException("此页文字超过编辑预算。");
        var resources = FindResources(native);
        var fonts = resources?.Elements.GetDictionary("/Font");
        var xobjects = resources?.Elements.GetDictionary("/XObject");
        var reader = new PdfContentTokens(bytes, token);
        var glyphs = page.Letters.ToLookup(letter => letter.TextSequence);
        var candidates = new List<Target>();
        var imageOps = new List<(PdfContentTokens.Token Operand, string Resource, PdfDictionary Image, bool Marked)>();
        var graphics = new Stack<string?>();
        string? font = null;
        int order = 0, textOperations = 0, markedDepth = 0, markedText = 0;
        var markedStack = new Stack<bool>();
        bool complexObjects = false;
        var fontWidths = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (symbol, args) in reader.Read())
        {
            if (order >= page.Operations.Count || !string.Equals(page.Operations[order++].Operator, symbol, StringComparison.Ordinal))
                throw new NotSupportedException("无法核对页面操作顺序，局部编辑不可用。");
            switch (symbol)
            {
                case "q": graphics.Push(font); break;
                case "Q": font = graphics.Count == 0 ? null : graphics.Pop(); break;
                case "gs":
                    // A graphics-state resource can set its own font independently of Tf.
                    if (args.Length == 1 && args[0].Kind == PdfContentTokens.Kind.Name &&
                        resources?.Elements.GetDictionary("/ExtGState")?.Elements.GetDictionary(reader.Name(args[0]))?
                            .Elements.ContainsKey("/Font") == true) font = null;
                    break;
                case "Tf": font = args.Length == 2 && args[0].Kind == PdfContentTokens.Kind.Name ? reader.Name(args[0]) : null; break;
                case "BMC": markedStack.Push(false); markedDepth++; break;
                case "BDC": markedStack.Push(true); markedDepth++; markedText++; break;
                case "EMC":
                    if (markedDepth == 0) throw new InvalidDataException("PDF 标记内容边界无效。");
                    markedDepth--;
                    if (markedStack.Pop()) markedText--;
                    break;
                case "Tj" or "TJ" or "'" or "\"":
                    textOperations++;
                    if (font is null || markedText != 0 || args.Length != 1) break;
                    if (!fontWidths.TryGetValue(font, out int codeWidth))
                        fontWidths.Add(font, codeWidth = CodeWidth(fonts?.Elements.GetDictionary(font)));
                    var operand = symbol == "TJ" ? reader.SinglePositionedString(args[0]) : args[0];
                    if (codeWidth == 0 || operand is not { } part || reader.Decode(part) is not { Length: > 0 } encoded ||
                        encoded.Length > 512 * codeWidth) break;
                    var letters = glyphs[textOperations].ToArray();
                    if (letters.Length == 0 || letters.Length * codeWidth != encoded.Length ||
                        letters.Any(letter => (int)letter.RenderingMode > 2 || !Rune.TryGetRuneAt(letter.Value, 0, out var scalar) ||
                            scalar.Utf16SequenceLength != letter.Value.Length)) break;
                    string value = string.Concat(letters.Select(letter => letter.Value));
                    if (!string.IsNullOrWhiteSpace(value) && Bounds(page, letters.Select(letter => letter.BoundingBox)) is { } textBox)
                        candidates.Add(new(new(0, PdfContentKind.Text, textBox, value), part, textOperations, font, codeWidth, encoded));
                    break;
                case "Do":
                    if (args.Length != 1 || args[0].Kind != PdfContentTokens.Kind.Name ||
                        xobjects?.Elements.GetDictionary(reader.Name(args[0])) is not { } xobject ||
                        xobject.Elements.GetName("/Subtype") != "/Image") complexObjects = true;
                    else imageOps.Add((args[0], reader.Name(args[0]), xobject, markedText > 0));
                    break;
            }
            if (candidates.Count + imageOps.Count > MaximumRegions)
                throw new NotSupportedException("此页对象超过局部编辑预算。");
        }
        if (markedDepth != 0 || order != page.Operations.Count)
            throw new NotSupportedException("无法核对页面操作顺序，局部编辑不可用。");
        // External Forms and patterns can contribute their own operations. Only identify direct invocations
        // when the edit addresses exactly the run or image that the reader can verify.
        if (complexObjects || page.Letters.Any(letter => letter.TextSequence > textOperations)) candidates.Clear();
        if (!complexObjects && imageOps.Count == page.NumberOfImages)
        {
            var images = page.GetImages().ToArray();
            for (int index = 0; index < images.Length; index++)
            {
                var (operand, name, image, marked) = imageOps[index];
                var drawn = images[index];
                if (marked || image.Elements.GetInteger("/Width") != drawn.WidthInSamples ||
                    image.Elements.GetInteger("/Height") != drawn.HeightInSamples || !EditableImage(image) ||
                    Bounds(page, [drawn.BoundingBox]) is not { } imageBox) continue;
                candidates.Add(new(new(0, PdfContentKind.Image, imageBox, null, drawn.WidthInSamples, drawn.HeightInSamples),
                    operand, index, XObject: name));
            }
        }
        return new(bytes, candidates.OrderBy(target => target.Operand.Start).Select((target, index) =>
            target with { Region = target.Region with { Number = index + 1 } }).ToArray());
    }

    private static string EncodeText(PagePlan plan, Target target, string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 1024 || text.Any(char.IsControl) || text == target.Region.Text)
            throw new ArgumentException("请输入不同的单行替换文字。", nameof(text));
        var codes = new Dictionary<Rune, int>();
        var ambiguous = new HashSet<Rune>();
        foreach (var run in plan.Targets)
        {
            if (run.Font != target.Font || run.Region.Text is not { } source || run.Codes is not { } raw) continue;
            int index = 0;
            foreach (Rune glyph in source.EnumerateRunes())
            {
                int code = target.CodeWidth == 1 ? raw[index] : raw[index] * 256 + raw[index + 1];
                if (!codes.TryAdd(glyph, code) && codes[glyph] != code) ambiguous.Add(glyph);
                index += target.CodeWidth;
            }
        }
        var encoded = new byte[target.Codes!.Length];
        int position = 0;
        foreach (Rune glyph in text.EnumerateRunes())
        {
            if (position == encoded.Length || !codes.TryGetValue(glyph, out int code) || ambiguous.Contains(glyph))
                throw new NotSupportedException("替换需要相同数量的字符，并使用此页相同字体中已有的明确字符映射。");
            if (target.CodeWidth == 2) encoded[position++] = (byte)(code >> 8);
            encoded[position++] = (byte)code;
        }
        if (position != encoded.Length) throw new NotSupportedException("替换需要相同数量的字符。");
        return $"<{Convert.ToHexString(encoded)}>";
    }

    private static int CodeWidth(PdfDictionary? font)
    {
        if (font?.Elements.GetDictionary("/ToUnicode")?.Stream is null) return 0;
        var subtype = font.Elements.GetName("/Subtype");
        int width = 1;
        if (subtype == "/Type0")
        {
            if (font.Elements.GetName("/Encoding") != "/Identity-H" ||
                font.Elements.GetArray("/DescendantFonts") is not { Elements.Count: 1 } descendants ||
                PdfEditableFile.Direct(descendants.Elements[0]) is not PdfDictionary descendant ||
                descendant.Elements.GetName("/Subtype") is not ("/CIDFontType0" or "/CIDFontType2")) return 0;
            font = descendant;
            width = 2;
        }
        else if (subtype is not ("/TrueType" or "/Type1")) return 0;
        return font.Elements.GetDictionary("/FontDescriptor") is { } descriptor &&
            (descriptor.Elements.GetDictionary("/FontFile")?.Stream is not null ||
             descriptor.Elements.GetDictionary("/FontFile2")?.Stream is not null ||
             descriptor.Elements.GetDictionary("/FontFile3")?.Stream is not null) ? width : 0;
    }

    private static bool EditableImage(PdfDictionary image) => !image.Elements.GetBoolean("/ImageMask") &&
        image.Elements.GetInteger("/SMaskInData") == 0 && !image.Elements.ContainsKey("/OC") &&
        !image.Elements.ContainsKey("/StructParent") && !image.Elements.ContainsKey("/Alternates");

    private static string AddImage(PdfFile file, PdfPage page, Target target, ImmutableArray<byte> encoded, CancellationToken token)
    {
        if (encoded.Length > MaximumEncodedImage) throw new InvalidDataException("替换图片超过编辑预算。");
        using var data = SKData.CreateCopy(encoded.AsSpan());
        using var codec = SKCodec.Create(data);
        if (codec is null || codec.EncodedFormat is not (SKEncodedImageFormat.Png or SKEncodedImageFormat.Jpeg) ||
            codec.EncodedOrigin != SKEncodedOrigin.TopLeft || codec.FrameCount > 1 ||
            (long)codec.Info.Width * codec.Info.Height is < 1 or > MaximumImagePixels)
            throw new InvalidDataException("请选择普通方向的静态 PNG 或 JPEG 图片。");
        int width = codec.Info.Width, height = codec.Info.Height;
        using var srgb = SKColorSpace.CreateSrgb();
        using var pixels = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888,
            codec.Info.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Unpremul, srgb));
        if (codec.GetPixels(pixels.Info, pixels.GetPixels()) != SKCodecResult.Success)
            throw new InvalidDataException("无法解码替换图片。");
        ReadOnlySpan<byte> colors = pixels.GetPixelSpan();
        var rgb = new byte[width * height * 3];
        byte[]? alpha = pixels.AlphaType == SKAlphaType.Opaque ? null : new byte[width * height];
        for (int source = 0, pixel = 0; pixel < width * height; source += 4, pixel++)
        {
            if ((pixel & 65535) == 0) token.ThrowIfCancellationRequested();
            colors.Slice(source, 3).CopyTo(rgb.AsSpan(pixel * 3, 3));
            if (alpha is not null) alpha[pixel] = colors[source + 3];
        }

        var original = FindResources(page)!;
        var originals = original.Elements.GetDictionary("/XObject")!;
        var resources = CopyDictionary(file, original);
        var xobjects = CopyDictionary(file, originals);
        resources.Elements.SetValue("/XObject", xobjects);
        page.Elements.SetValue("/Resources", resources);
        var image = MakeImage(file, width, height, "/DeviceRGB", rgb);
        if (originals.Elements.GetDictionary(target.XObject!)?.Elements.GetBoolean("/Interpolate") == true)
            image.Elements.SetBoolean("/Interpolate", true);
        if (alpha is not null && Array.Exists(alpha, value => value != 255))
            image.Elements.SetReference("/SMask", MakeImage(file, width, height, "/DeviceGray", alpha));
        int suffix = 0;
        string name;
        do { name = "/WorksEdit" + (++suffix).ToString(System.Globalization.CultureInfo.InvariantCulture); }
        while (xobjects.Elements.ContainsKey(name));
        xobjects.Elements.SetReference(name, image);
        return name;
    }

    private static PdfDictionary MakeImage(PdfFile file, int width, int height, string space, byte[] samples)
    {
        using var output = new MemoryStream();
        using (var compressor = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true)) compressor.Write(samples);
        var image = new PdfDictionary(file);
        image.Elements.SetName("/Type", "/XObject");
        image.Elements.SetName("/Subtype", "/Image");
        image.Elements.SetInteger("/Width", width);
        image.Elements.SetInteger("/Height", height);
        image.Elements.SetInteger("/BitsPerComponent", 8);
        image.Elements.SetName("/ColorSpace", space);
        image.Elements.SetName("/Filter", "/FlateDecode");
        image.CreateStream(output.ToArray());
        file.Internals.AddObject(image);
        return image;
    }

    private static PdfDictionary CopyDictionary(PdfFile file, PdfDictionary original)
    {
        var copy = new PdfDictionary(file);
        foreach (string key in original.Elements.Keys) copy.Elements[key] = original.Elements[key];
        return copy;
    }

    private static void ValidateLetters(Page before, Page after, Target target, string? replacement, CancellationToken token)
    {
        if (before.Letters.Count != after.Letters.Count) throw InvalidReplacement();
        var edited = new StringBuilder();
        int last = -1;
        for (int index = 0; index < before.Letters.Count; index++)
        {
            if ((index & 1023) == 0) token.ThrowIfCancellationRequested();
            var old = before.Letters[index];
            var next = after.Letters[index];
            if (old.TextSequence != next.TextSequence || old.FontName != next.FontName) throw InvalidReplacement();
            if (replacement is not null && old.TextSequence == target.NativeOrder)
            {
                if (edited.Length == 0 && !Close(old.StartBaseLine, next.StartBaseLine)) throw InvalidReplacement();
                edited.Append(next.Value);
                last = index;
                continue;
            }
            if (old.Value != next.Value || !Close(old.StartBaseLine, next.StartBaseLine) ||
                !Close(old.EndBaseLine, next.EndBaseLine) || !Close(old.BoundingBox, next.BoundingBox)) throw InvalidReplacement();
        }
        if (replacement is not null && (last < 0 || edited.ToString() != replacement ||
            !Close(before.Letters[last].EndBaseLine, after.Letters[last].EndBaseLine))) throw InvalidReplacement();
    }

    private static void ValidateImages(Page before, Page after, int selected)
    {
        var old = before.GetImages().ToArray();
        var next = after.GetImages().ToArray();
        if (old.Length != next.Length || selected >= next.Length) throw InvalidReplacement();
        for (int index = 0; index < old.Length; index++)
            if (!Close(old[index].BoundingBox, next[index].BoundingBox) || index != selected &&
                (old[index].WidthInSamples != next[index].WidthInSamples || old[index].HeightInSamples != next[index].HeightInSamples ||
                 !old[index].RawBytes.SequenceEqual(next[index].RawBytes))) throw InvalidReplacement();
    }

    private static bool Close(PdfPoint first, PdfPoint second) => Math.Abs(first.X - second.X) < .001 && Math.Abs(first.Y - second.Y) < .001;
    private static bool Close(PdfRectangle first, PdfRectangle second) => Close(first.TopLeft, second.TopLeft) &&
        Close(first.TopRight, second.TopRight) && Close(first.BottomLeft, second.BottomLeft) && Close(first.BottomRight, second.BottomRight);

    private static PdfAnnotationBox? Bounds(Page page, IEnumerable<PdfRectangle> values)
    {
        double left = double.PositiveInfinity, right = double.NegativeInfinity;
        double bottom = double.PositiveInfinity, top = double.NegativeInfinity;
        foreach (var box in values)
        {
            left = Math.Min(left, Math.Min(Math.Min(box.BottomLeft.X, box.TopLeft.X), Math.Min(box.BottomRight.X, box.TopRight.X)));
            right = Math.Max(right, Math.Max(Math.Max(box.BottomLeft.X, box.TopLeft.X), Math.Max(box.BottomRight.X, box.TopRight.X)));
            bottom = Math.Min(bottom, Math.Min(Math.Min(box.BottomLeft.Y, box.TopLeft.Y), Math.Min(box.BottomRight.Y, box.TopRight.Y)));
            top = Math.Max(top, Math.Max(Math.Max(box.BottomLeft.Y, box.TopLeft.Y), Math.Max(box.BottomRight.Y, box.TopRight.Y)));
        }
        if (!double.IsFinite(left + right + top + bottom + page.Width + page.Height) || page.Width <= 0 || page.Height <= 0) return null;
        left = Math.Clamp(left / page.Width, 0, 1);
        right = Math.Clamp(right / page.Width, 0, 1);
        top = Math.Clamp(1 - top / page.Height, 0, 1);
        bottom = Math.Clamp(1 - bottom / page.Height, 0, 1);
        return left < right && top < bottom ? new(left, top, right, bottom) : null;
    }

    private static byte[] ReadContents(PdfPage page, CancellationToken token)
    {
        var content = PdfEditableFile.Direct(page.Elements["/Contents"]);
        if (content is PdfDictionary single) return ReadStream(single);
        if (content is null) return [];
        if (content is not PdfArray streams || streams.Elements.Count > 512)
            throw new NotSupportedException("无法读取当前页面的内容流。");
        using var result = new MemoryStream();
        foreach (var stream in streams.Elements)
        {
            token.ThrowIfCancellationRequested();
            if (PdfEditableFile.Direct(stream) is not PdfDictionary dictionary) throw new InvalidDataException("PDF 页面内容流无效。");
            var bytes = ReadStream(dictionary);
            if (bytes.Length + result.Length + 1 > MaximumPageBytes) throw new NotSupportedException("此页内容流超过编辑预算。");
            result.Write(bytes);
            result.WriteByte((byte)'\n');
        }
        return result.ToArray();

        static byte[] ReadStream(PdfDictionary dictionary) => dictionary.Stream?.UnfilteredValue is { Length: <= MaximumPageBytes } bytes
            ? bytes : throw new NotSupportedException("此页内容流无法解码或超过编辑预算。");
    }

    private static PdfDictionary? FindResources(PdfPage page)
    {
        PdfDictionary? current = page;
        for (int level = 0; level < 32 && current is not null; level++)
        {
            if (current.Elements.GetDictionary("/Resources") is { } resources) return resources;
            current = PdfEditableFile.Direct(current.Elements["/Parent"]) as PdfDictionary;
        }
        return null;
    }

    private static string? Unavailable(PdfFile file, CancellationToken token)
    {
        if (PdfEditableFile.ContainsSignatures(file, token)) return "签名 PDF 的页面内容不可编辑。";
        return file.Internals.Catalog.Elements.ContainsKey("/StructTreeRoot") ? "此 PDF 使用语义标签，页面内容暂不可编辑。" : null;
    }

    private static void CheckPage(PdfFile file, int pageNumber, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfLessThan(pageNumber, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageNumber, file.PageCount);
    }

    private static NotSupportedException InvalidReplacement() =>
        new("替换后无法保持字符映射或页面对象的位置。请选择相同宽度的文字或另一张图片。");
}
