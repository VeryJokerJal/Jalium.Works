using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Jalium.Works.Output;

internal sealed record NativePdfOcrPageLayer(int ContentObject, IReadOnlyDictionary<string, int> Fonts);

internal sealed class NativePdfOcrObjects(NativePdfObjects writer, int maximumObjects)
{
    private readonly Dictionary<int, bool> _payloads = [];

    internal int AddObject(string body)
    {
        int id = Reserve();
        writer.Object(id, body);
        _payloads.Add(id, false);
        return id;
    }

    internal int AddStream(string contents)
    {
        int id = Reserve();
        writer.Stream(id, "", Encoding.ASCII.GetBytes(contents));
        _payloads.Add(id, true);
        return id;
    }

    internal bool HasPayload(int id, bool stream) =>
        _payloads.TryGetValue(id, out bool isStream) && isStream == stream;

    internal int AddResourceDictionary(ReadOnlySpan<byte> body)
    {
        int id = Reserve();
        writer.RawObject(id, body);
        return id;
    }

    private int Reserve() =>
        writer.ObjectTableSize < maximumObjects ? writer.Reserve() : throw NativePdfStructure.Invalid();
}

internal sealed partial class NativePdfStructure
{
    internal static bool TryWriteOcrCopy(ReadOnlyMemory<byte> bytes, IReadOnlySet<int> selectedPages,
        Func<int, NativePdfPageMetadata, IReadOnlySet<string>, NativePdfOcrObjects, NativePdfOcrPageLayer> render,
        [NotNullWhen(true)] out byte[]? output, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        output = null;
        if (bytes.Length is < 20 or > MaximumBytes || selectedPages.Count is < 1 or > 64) return false;
        var document = new NativePdfStructure(bytes, token, allowPageUnits: true);
        try
        {
            _ = document.Read();
            if (document._signatureSensitive) throw SignedOcr();
            var catalog = document.ReadCompositionCatalog(allowHistory: true, allowPdf20: true, allowHybridAttachments: true);
            if (catalog is null || document.HasObjectStreamCollections) return false;
            if (document.HasCompleteSignatureRestrictions(catalog, requireExistingSignature: true)) throw SignedOcr();
            var attachments = document.ReadHybridAttachments();
            if (attachments.Count != 0 && !document.HasValidOfficeHybridChecksum()) return false;
            if (catalog.TryGetValue("AcroForm", out var form) && document.ReadDictionary(form).ContainsKey("XFA")) return false;
            var numbers = selectedPages.Order().ToArray();
            if (numbers[0] < 1 || numbers[^1] > document._pages.Count) throw new ArgumentOutOfRangeException("PageNumber");
            var pages = numbers.Select(number => document.ReadOcrPage(number)).ToArray();
            var edits = new Dictionary<int, Dictionary<string, PageValue>>();
            string? headerVersion = document.ReadEffectiveCompositionVersion(catalog) < 14 ? "1.4" : null;
            output = new PreservingCompositionWriter(document, attachments).Write(edits, AppendLayers, headerVersion);
            return true;

            void AppendLayers(NativePdfObjects writer)
            {
                var objects = new NativePdfOcrObjects(writer, MaximumObjects);
                var dictionary = new ArrayBufferWriter<byte>();
                foreach (var page in pages)
                {
                    token.ThrowIfCancellationRequested();
                    var layer = render(page.Number, page.Geometry, page.Fonts.Keys.ToHashSet(StringComparer.Ordinal), objects);
                    edits.Add(page.Reference.Object, document.WriteOcrPage(page, layer, objects, dictionary));
                }
            }
        }
        catch (Exception error) when (error is InvalidDataException or DecoderFallbackException)
        {
            if (document._signatureSensitive) throw SignedOcr();
            return false;
        }
    }

    private static NotSupportedException SignedOcr() =>
        new("此 PDF 含签名或认证权限，无法写入识别文字层。");

    private OcrCopyPage ReadOcrPage(int number)
    {
        _token.ThrowIfCancellationRequested();
        var reference = _pageReferences[number - 1];
        var fields = GetPageObject(reference);
        var geometry = _pages[number - 1];
        var cropValue = InheritedPageValue(fields, "CropBox") ?? InheritedPageValue(fields, "MediaBox") ?? throw Invalid();
        var crop = OpenPageValue(cropValue, out bool indirect);
        crop.OpenArray();
        var orderedCrop = new NativePdfBox(crop.ReadReal(), crop.ReadReal(), crop.ReadReal(), crop.ReadReal());
        if (!crop.TryCloseArray()) throw Invalid();
        FinishPageValue(ref crop, indirect);
        // The existing OCR coordinate mapping uses the declared crop box, which may extend beyond MediaBox.
        if (orderedCrop != geometry.CropBox || orderedCrop.Right - orderedCrop.Left > 1e6 ||
            orderedCrop.Top - orderedCrop.Bottom > 1e6) throw Invalid();
        if (ReadProgram(reference, clip: null, allowAdvancingFonts: true, inspectOcrText: true)?.ReadOcrTextPresence() == true)
            throw new InvalidOperationException($"第 {number} 页已有可提取的文字层。");
        var resources = ReadTextResources(fields);
        var fonts = ReadResourceGroup(resources, "Font");
        var contents = new List<NativePdfReference>();
        if (fields.TryGetValue("Contents", out var value))
        {
            var cursor = OpenPageValue(value, out indirect);
            if (cursor.TryKeyword("null"u8)) FinishPageValue(ref cursor, indirect);
            else if (cursor.Next == '[')
            {
                cursor.OpenArray();
                while (!cursor.TryCloseArray()) AddContent(cursor.ReadReference());
                FinishPageValue(ref cursor, indirect);
            }
            else AddContent(ReadReference(value));
        }
        return new(number, reference, geometry, resources, fonts, contents);

        void AddContent(NativePdfReference stream)
        {
            if (contents.Count == 64) throw Invalid();
            _ = ReadExcerptInlineStream(stream);
            contents.Add(stream);
        }
    }

    private Dictionary<string, PageValue> WriteOcrPage(OcrCopyPage page, NativePdfOcrPageLayer layer,
        NativePdfOcrObjects objects, ArrayBufferWriter<byte> dictionary)
    {
        if (!objects.HasPayload(layer.ContentObject, stream: true) || layer.Fonts.Count == 0) throw Invalid();
        dictionary.Clear();
        dictionary.Write("<<"u8);
        foreach (var (name, value) in page.Fonts) WriteOriginal(name, value);
        foreach (var (name, id) in layer.Fonts)
        {
            if (!objects.HasPayload(id, stream: false) || page.Fonts.ContainsKey(name) || name.Length is 0 or > 256)
                throw Invalid();
            WriteKey(name);
            dictionary.Write(Encoding.ASCII.GetBytes($"{id} 0 R"));
        }
        dictionary.Write(" >>"u8);
        int fontDictionary = objects.AddResourceDictionary(dictionary.WrittenSpan);

        dictionary.Clear();
        dictionary.Write("<<"u8);
        foreach (var (name, value) in page.Resources)
            if (name != "Font") WriteOriginal(name, value);
        dictionary.Write(Encoding.ASCII.GetBytes($" /Font {fontDictionary} 0 R >>"));
        int resourceDictionary = objects.AddResourceDictionary(dictionary.WrittenSpan);

        var contents = new StringBuilder();
        contents.Append('[').Append(layer.ContentObject).Append(" 0 R");
        foreach (var stream in page.Contents)
            AppendReference(contents.Append(' '), stream);
        return new(StringComparer.Ordinal)
        {
            ["Resources"] = PageValue.New($"{resourceDictionary} 0 R"),
            ["Contents"] = PageValue.New(contents.Append(']').ToString())
        };

        void WriteKey(string name) => dictionary.Write(Encoding.ASCII.GetBytes(" /" + NativePdfSyntax.EncodeName(name) + " "));

        void WriteOriginal(string name, NativePdfValueRange value)
        {
            WriteKey(name);
            if (value.End - value.Start > 2 * 1024 * 1024 - dictionary.WrittenCount) throw Invalid();
            dictionary.Write(_input.Span[value.Start..value.End]);
        }
    }

    private sealed record OcrCopyPage(int Number, NativePdfReference Reference, NativePdfPageMetadata Geometry,
        Dictionary<string, NativePdfValueRange> Resources, Dictionary<string, NativePdfValueRange> Fonts,
        List<NativePdfReference> Contents);
}
