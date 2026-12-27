using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using static Jalium.Works.Output.NativePdfSyntax;

namespace Jalium.Works.Output;

/// <summary>Writes a vector PDF from positioned page operations using only the base class library.</summary>
internal sealed class NativePdfWriter(string title, string? subject = null, PdfPressJob? press = null)
{
    internal PdfPressJob? Press => press;
    private readonly List<NativePdfPage> _pages = [];
    private readonly Dictionary<NativePdfFont, NativePdfFontUse> _fonts = [];
    private readonly Dictionary<NativePdfImage, int> _images = [];
    private readonly Dictionary<(uint Left, uint Right), int> _horizontalGradients = [];
    private readonly List<(NativePdfRect Bounds, string Contents, bool Isolated)> _forms = [];
    private readonly SortedSet<byte> _alphas = [];
    private readonly SortedDictionary<string, (int Page, double X, double Y)> _destinations = new(StringComparer.Ordinal);
    private readonly List<(string Title, string Destination)> _outline = [];

    internal NativePdfPage AddPage(double width, double height)
    {
        if (_pages.Count == 1_000) throw new InvalidOperationException("The PDF exceeds the page budget.");
        var page = new NativePdfPage(this, width, height);
        press?.AddPage(width, height);
        _pages.Add(page);
        return page;
    }

    internal void AddDestination(string name, int page, double x, double y)
    {
        ValidateName(name);
        _ = Number(x);
        _ = Number(y);
        if (page < 1 || !_destinations.TryAdd(name, (page, x, y)))
            throw new ArgumentException("The PDF destination is invalid or already defined.", nameof(name));
    }

    internal void AddFirstDestination(string name, int page, double x, double y)
    {
        if (!_destinations.ContainsKey(name)) AddDestination(name, page, x, y);
    }

    internal NativePdfPage PageAt(int number) => _pages[number - 1];

    internal void AddOutlineItem(string title, string destination)
    {
        if (!_destinations.ContainsKey(destination))
            throw new ArgumentException("The outline requires a registered destination.", nameof(destination));
        _outline.Add((title, destination));
    }

    internal NativePdfFontUse RegisterFont(NativePdfFont font)
    {
        if (_fonts.TryGetValue(font, out var use)) return use;
        use = new(_fonts.Count + 1, font);
        _fonts.Add(font, use);
        return use;
    }

    internal int RegisterImage(NativePdfImage image)
    {
        if (_images.TryGetValue(image, out int index)) return index;
        index = _images.Count + 1;
        if (image.Alpha is not null) press?.ObserveOpacity(0);
        _images.Add(image, index);
        return index;
    }

    internal void RegisterAlpha(byte alpha)
    {
        press?.ObserveOpacity(alpha);
        _alphas.Add(alpha);
    }

    internal int RegisterHorizontalGradient(uint left, uint right)
    {
        press?.ObserveGradient();
        if (press?.Options.Grayscale == true)
        {
            left = FixedPageColor.Grayscale(left);
            right = FixedPageColor.Grayscale(right);
        }
        var pair = (left, right);
        if (_horizontalGradients.TryGetValue(pair, out int resource)) return resource;
        resource = _horizontalGradients.Count + 1;
        _horizontalGradients.Add(pair, resource);
        return resource;
    }

    internal int RegisterForm(NativePdfRect bounds, string contents, bool isolated = false)
    {
        _forms.Add((bounds, contents, isolated));
        return _forms.Count;
    }

    internal void Write(Stream destination, CancellationToken token = default)
    {
        if (!TryWrite(destination, int.MaxValue, token))
            throw new InvalidOperationException("The PDF exceeds its font program budget.");
    }

    internal bool TryWrite(Stream destination, int fontByteBudget, CancellationToken token, bool archival = false,
        bool preferFontSubsets = false)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegative(fontByteBudget);
        if (!destination.CanWrite || destination.CanSeek && (destination.Position != 0 || destination.Length != 0))
            throw new ArgumentException("The PDF requires an empty writable stream.", nameof(destination));
        if (_pages.Count == 0) throw new InvalidOperationException("A PDF must contain at least one page.");
        if (_destinations.Values.Any(value => value.Page > _pages.Count || value.X < 0 || value.Y < 0 ||
                value.X > _pages[value.Page - 1].Width || value.Y > _pages[value.Page - 1].Height) ||
            _pages.SelectMany(page => page.Links).Any(link => link.Destination is { } name && !_destinations.ContainsKey(name)))
            throw new InvalidOperationException("The PDF contains an unresolved destination.");
        foreach (var page in _pages)
        {
            token.ThrowIfCancellationRequested();
            page.VerifyState();
        }
        var metadata = archival ? NativePdfArchive.CreateMetadata(title, subject) : null;
        if (archival && metadata is null) return false;

        var programs = new List<(NativePdfFontUse Use, byte[] Bytes, string Name)>(_fonts.Count);
        bool subset = preferFontSubsets || _fonts.Values.Sum(font => (long)font.FullProgramSize) > fontByteBudget;
        var tags = new HashSet<string>(StringComparer.Ordinal);
        foreach (var font in _fonts.Values)
        {
            if (!font.TryPrepareProgram(subset, fontByteBudget, out var program, token)) return false;
            string name = font.Name;
            if (program.IsSubset)
            {
                string tag = SubsetTag(program.Bytes, tags);
                program.Cff?.ApplyTag(tag);
                name = tag + "+" + name;
            }
            programs.Add((font, program.Bytes, name));
            fontByteBudget -= program.Bytes.Length;
        }

        using var archiveHash = archival ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        var pdf = new NativePdfObjects(destination, token, hash: archiveHash);
        int root = pdf.Reserve(), pageTree = pdf.Reserve(), info = pdf.Reserve(), shared = pdf.Reserve();
        int[] pageIds = _pages.Select(_ => pdf.Reserve()).ToArray();
        pdf.Begin();
        int? names = _destinations.Count == 0 ? null : WriteDestinations(pdf, pageIds);
        int? outline = _outline.Count == 0 ? null : WriteOutline(pdf);
        string archiveEntries = metadata is null ? "" : NativePdfArchive.WriteCatalogEntries(pdf, metadata);
        pdf.Object(root, $"<< /Type /Catalog /Pages {pageTree} 0 R" +
            (names is { } tree ? $" /Names << /Dests {tree} 0 R >>" : "") +
            (outline is { } bookmarks ? $" /Outlines {bookmarks} 0 R" : "") + archiveEntries + " >>");
        string subjectEntry = subject is null ? "" : $" /Subject {UnicodeString(subject)}";
        pdf.Object(info, $"<< /Title {UnicodeString(title)} /Creator (Jalium Works) /Producer (Jalium Works){subjectEntry} >>");
        pdf.Object(pageTree, $"<< /Type /Pages /Count {pageIds.Length} /Kids [{References(pageIds)}] >>");
        WriteResources(pdf, shared, programs, archival);
        bool transparency = archival && (_alphas.Any(alpha => alpha != 255) || _images.Keys.Any(image => image.Alpha is not null));
        for (int index = 0; index < pageIds.Length; index++)
            WritePage(pdf, pageIds[index], _pages[index], pageTree, shared, archival, transparency);
        string? id = archiveHash is null ? null : Convert.ToHexString(archiveHash.GetHashAndReset().AsSpan(0, 16));
        pdf.Finish(root, info, id, id);
        return true;
    }

    private static string SubsetTag(ReadOnlySpan<byte> bytes, HashSet<string> used)
    {
        // Content-derived tags reduce collisions when separately exported documents are combined.
        const uint tagCount = 26 * 26 * 26 * 26 * 26 * 26;
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(bytes, digest);
        uint value = BinaryPrimitives.ReadUInt32BigEndian(digest) % tagCount;
        Span<char> letters = stackalloc char[6];
        while (true)
        {
            uint remaining = value;
            for (int index = letters.Length - 1; index >= 0; index--)
            {
                letters[index] = (char)('A' + remaining % 26);
                remaining /= 26;
            }
            string tag = new(letters);
            if (used.Add(tag)) return tag;
            value = (value + 1) % tagCount;
        }
    }

    private int WriteDestinations(NativePdfObjects pdf, int[] pageIds)
    {
        var entries = new StringBuilder("<< /Names [");
        foreach (var (name, (page, x, y)) in _destinations.OrderBy(entry => !IsAsciiString(entry.Key)))
        {
            entries.Append(DestinationString(name)).Append(" [").Append(pageIds[page - 1])
                .Append(" 0 R /XYZ ").Append(Number(x)).Append(' ').Append(Number(_pages[page - 1].Height - y)).Append(" null] ");
        }
        int id = pdf.Reserve();
        pdf.Object(id, entries.Append("] >>").ToString());
        return id;
    }

    private int WriteOutline(NativePdfObjects pdf)
    {
        int root = pdf.Reserve();
        var ids = _outline.Select(_ => pdf.Reserve()).ToArray();
        pdf.Object(root, $"<< /Type /Outlines /First {ids[0]} 0 R /Last {ids[^1]} 0 R /Count {ids.Length} >>");
        for (int index = 0; index < ids.Length; index++)
        {
            var (title, destination) = _outline[index];
            string previous = index == 0 ? "" : $" /Prev {ids[index - 1]} 0 R";
            string next = index == ids.Length - 1 ? "" : $" /Next {ids[index + 1]} 0 R";
            pdf.Object(ids[index], $"<< /Title {UnicodeString(title)} /Parent {root} 0 R /Dest {DestinationString(destination)}{previous}{next} >>");
        }
        return root;
    }

    private void WriteResources(NativePdfObjects pdf, int shared,
        List<(NativePdfFontUse Use, byte[] Bytes, string Name)> programs, bool archival)
    {
        var resources = new StringBuilder("<< ");
        press?.WriteSpaces(pdf, resources);
        resources.Append("/Font << ");
        foreach (var (font, program, name) in programs)
            resources.Append("/F").Append(font.Resource).Append(' ').Append(font.Write(pdf, program, name)).Append(" 0 R ");
        resources.Append(">> /ExtGState << ");
        foreach (byte alpha in _alphas)
        {
            int id = pdf.Reserve();
            string opacity = Number(alpha / 255d);
            pdf.Object(id, $"<< /Type /ExtGState /CA {opacity} /ca {opacity} >>");
            resources.Append("/G").Append(alpha).Append(' ').Append(id).Append(" 0 R ");
        }
        if (_horizontalGradients.Count != 0)
        {
            resources.Append(">> /Shading << ");
            foreach (var ((left, right), resource) in _horizontalGradients)
            {
                int id = pdf.Reserve();
                pdf.Object(id, "<< /ShadingType 2 /ColorSpace /DeviceRGB /Coords [0 0 1 0] /Extend [true true] " +
                    $"/Function << /FunctionType 2 /Domain [0 1] /C0 [{Components(left)}] /C1 [{Components(right)}] /N 1 >> >>");
                resources.Append("/Sh").Append(resource).Append(' ').Append(id).Append(" 0 R ");
            }
        }
        resources.Append(">> /XObject << ");
        foreach (var (image, name) in _images)
            resources.Append("/I").Append(name).Append(' ').Append(WriteImage(pdf, image, archival)).Append(" 0 R ");
        if (_forms.Count != 0)
        {
            int formResources = pdf.Reserve();
            pdf.Object(formResources, resources.ToString() + ">> >>");
            for (int index = 0; index < _forms.Count; index++)
            {
                var (bounds, contents, isolated) = _forms[index];
                string box = $"{Number(bounds.Left)} {Number(bounds.Top)} {Number(bounds.Left + bounds.Width)} {Number(bounds.Top + bounds.Height)}";
                string group = isolated ? " /Group << /S /Transparency /I true /CS /DeviceRGB >>" : "";
                int form = pdf.Reserve();
                pdf.Stream(form, $"/Type /XObject /Subtype /Form /BBox [{box}] /Resources {formResources} 0 R{group}",
                    Encoding.ASCII.GetBytes(contents));
                resources.Append("/T").Append(index + 1).Append(' ').Append(form).Append(" 0 R ");
            }
        }
        pdf.Object(shared, resources.Append(">> >>").ToString());

        static string Components(uint color)
        {
            var rgb = FixedPageColor.Pdf(color);
            return $"{Number(rgb.Red / 255d)} {Number(rgb.Green / 255d)} {Number(rgb.Blue / 255d)}";
        }
    }

    private static int WriteImage(NativePdfObjects pdf, NativePdfImage image, bool archival)
    {
        // ISO 19005-2 requires interpolation to be disabled for image XObjects.
        string geometry = $"/Type /XObject /Subtype /Image /Width {image.Width} /Height {image.Height} /BitsPerComponent 8 " +
            (archival ? "/Interpolate false" : "/Interpolate true");
        string mask = "";
        if (image.Alpha is { } alpha)
        {
            int alphaId = pdf.Reserve();
            pdf.Stream(alphaId, geometry + " /ColorSpace /DeviceGray", alpha);
            mask = $" /SMask {alphaId} 0 R";
        }
        int id = pdf.Reserve();
        pdf.Stream(id, geometry + " /ColorSpace /DeviceRGB" + mask, image.Colors, image.JpegColorTransform);
        return id;
    }

    private void WritePage(NativePdfObjects pdf, int pageId, NativePdfPage page, int pages, int shared,
        bool archival, bool transparency)
    {
        int stream = pdf.Reserve();
        pdf.Stream(stream, "", page.Content());
        var links = new int[page.Links.Count];
        for (int i = 0; i < links.Length; i++)
        {
            var link = page.Links[i];
            var rect = link.Bounds;
            string area = $"[{Number(rect.Left)} {Number(page.Height - rect.Top - rect.Height)} {Number(rect.Left + rect.Width)} {Number(page.Height - rect.Top)}]";
            string target = link.Destination is { } name
                ? $"/Dest {DestinationString(name)}"
                : $"/A << /S /URI /URI {EncodeUri(link.Uri!)} >>";
            links[i] = pdf.Reserve();
            string flags = archival ? " /F 4" : "";
            string description = string.IsNullOrWhiteSpace(link.Description) ? "" : $" /Contents {UnicodeString(link.Description)}";
            string quads = link.Quads.IsDefaultOrEmpty ? "" : LinkQuadPoints(link.Quads, page.Height);
            pdf.Object(links[i], $"<< /Type /Annot /Subtype /Link /Rect {area}{quads} /Border [0 0 0] /P {pageId} 0 R{flags}{description} {target} >>");
        }
        string annotations = links.Length == 0 ? "" : $" /Annots [{References(links)}]";
        string group = transparency ? " /Group << /Type /Group /S /Transparency /CS /DeviceRGB >>" : "";
        pdf.Object(pageId, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 {Number(page.Width)} {Number(page.Height)}] " +
            $"/Resources {shared} 0 R /Contents {stream} 0 R{annotations}{group}{press?.Boxes(page.Width, page.Height)} >>");
    }

    private static string LinkQuadPoints(IEnumerable<NativePdfRect> areas, double pageHeight)
    {
        var result = new StringBuilder(" /QuadPoints [");
        foreach (var area in areas)
        {
            string left = Number(area.Left), right = Number(area.Left + area.Width);
            string low = Number(pageHeight - area.Top - area.Height), high = Number(pageHeight - area.Top);
            result.Append(left).Append(' ').Append(low).Append(' ')
                .Append(right).Append(' ').Append(low).Append(' ')
                .Append(right).Append(' ').Append(high).Append(' ')
                .Append(left).Append(' ').Append(high).Append(' ');
        }
        return result.Append(']').ToString();
    }

    private static string References(IEnumerable<int> ids) => string.Join(' ', ids.Select(id => $"{id} 0 R"));

    private static string EncodeUri(Uri uri)
    {
        string address = uri.IsWellFormedOriginalString() && uri.Scheme is ("http" or "https")
            ? new UriBuilder(uri) { Host = uri.IdnHost }.Uri.AbsoluteUri : uri.AbsoluteUri;
        var encoded = new StringBuilder();
        foreach (Rune rune in address.EnumerateRunes())
            encoded.Append(rune.IsAscii ? rune.ToString() : Uri.EscapeDataString(rune.ToString()));
        return "<" + Convert.ToHexString(Encoding.ASCII.GetBytes(encoded.ToString())) + ">";
    }
}

internal sealed record NativePdfFontProgram(byte[] Bytes, bool IsSubset, CffSubset? Cff = null);

internal sealed class NativePdfFontUse(int resource, NativePdfFont font)
{
    private readonly Dictionary<(ushort Id, string Unicode), ushort> _ids = [];
    private readonly List<(ushort Id, string Unicode)> _characters = [];

    internal int Resource { get; } = resource;
    internal int FullProgramSize => font.FullProgramSize;
    internal string Name => font.Name;

    internal bool TryPrepareProgram(bool subset, int availableBytes, [NotNullWhen(true)] out NativePdfFontProgram? program,
        CancellationToken token)
    {
        program = null;
        if (font.IsCff)
        {
            if (!font.TryBuildCffProgram(_characters, availableBytes, out var cff, token)) return false;
            program = new(cff.Bytes, true, cff);
            return true;
        }
        subset |= font.RequireSubset;
        if (!font.TryBuildProgram(subset ? _characters.Select(character => character.Id).ToArray() : [], subset, availableBytes,
            out var bytes, out bool isSubset, token)) return false;
        program = new(bytes, isSubset);
        return true;
    }

    internal ushort CharacterId(NativePdfGlyph glyph)
    {
        if (glyph.Id >= font.GlyphCount || glyph.LogicalText is { Length: > 128 })
            throw new ArgumentException("The glyph does not belong to this PDF font or exceeds the Unicode budget.", nameof(glyph));
        var character = (glyph.Id, string.IsNullOrEmpty(glyph.LogicalText) ? "\uFEFF" : glyph.LogicalText);
        if (_ids.TryGetValue(character, out ushort cid)) return cid;
        int limit = font.IsCff ? ushort.MaxValue - 1 : ushort.MaxValue;
        if (_characters.Count == limit) throw new InvalidOperationException("This PDF font exceeds the CID budget.");
        cid = (ushort)(_characters.Count + 1);
        _characters.Add(character);
        _ids.Add(character, cid);
        return cid;
    }

    internal int Write(NativePdfObjects pdf, ReadOnlySpan<byte> fontBytes, string name)
    {
        int type0 = pdf.Reserve(), descendant = pdf.Reserve(), descriptor = pdf.Reserve();
        int program = pdf.Reserve(), cmap = pdf.Reserve(), mapping = font.IsCff ? 0 : pdf.Reserve();
        pdf.Stream(program, font.IsCff ? "/Subtype /CIDFontType0C" : $"/Length1 {fontBytes.Length}", fontBytes);
        pdf.Stream(cmap, "", Encoding.ASCII.GetBytes(UnicodeCmap()));
        byte[]? glyphMap = font.IsCff ? null : new byte[(_characters.Count + 1) * 2];
        var widths = new StringBuilder();
        for (int i = 0; i < _characters.Count; i++)
        {
            ushort id = _characters[i].Id;
            if (glyphMap is not null) BinaryPrimitives.WriteUInt16BigEndian(glyphMap.AsSpan((i + 1) * 2), id);
            widths.Append(Number(font.Width(id))).Append(' ');
        }
        string mappingEntry = "";
        if (glyphMap is not null)
        {
            pdf.Stream(mapping, "", glyphMap);
            mappingEntry = $" /CIDToGIDMap {mapping} 0 R";
        }
        var (left, bottom, right, top) = font.Bounds;
        int flags = 32 | (font.FixedPitch ? 1 : 0) | (font.ItalicAngle != 0 ? 64 : 0);
        string fontFile = font.IsCff ? "FontFile3" : "FontFile2";
        string cidSubtype = font.IsCff ? "CIDFontType0" : "CIDFontType2";
        pdf.Object(descriptor, $"<< /Type /FontDescriptor /FontName /{name} /Flags {flags} " +
            $"/FontBBox [{Number(left)} {Number(bottom)} {Number(right)} {Number(top)}] /ItalicAngle {Number(font.ItalicAngle)} " +
            $"/Ascent {Number(font.Ascent)} /Descent {Number(font.Descent)} /CapHeight {Number(font.CapHeight)} /StemV 80 /{fontFile} {program} 0 R >>");
        pdf.Object(descendant, $"<< /Type /Font /Subtype /{cidSubtype} /BaseFont /{name} " +
            "/CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> " +
            $"/FontDescriptor {descriptor} 0 R{mappingEntry} /W [1 [{widths}]] >>");
        pdf.Object(type0, $"<< /Type /Font /Subtype /Type0 /BaseFont /{name} /Encoding /Identity-H " +
            $"/DescendantFonts [{descendant} 0 R] /ToUnicode {cmap} 0 R >>");
        return type0;
    }

    private string UnicodeCmap()
    {
        var map = new StringBuilder("/CIDInit /ProcSet findresource begin\n12 dict begin\nbegincmap\n" +
            "/CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def\n" +
            "/CMapName /JaliumWorksUnicode def\n/CMapType 2 def\n1 begincodespacerange\n<0000> <FFFF>\nendcodespacerange\n");
        for (int start = 0; start < _characters.Count; start += 100)
        {
            int end = Math.Min(start + 100, _characters.Count);
            map.Append(end - start).Append(" beginbfchar\n");
            for (int i = start; i < end; i++)
            {
                map.Append('<').Append((i + 1).ToString("X4", CultureInfo.InvariantCulture)).Append("> <")
                    .Append(Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(_characters[i].Unicode))).Append(">\n");
            }
            map.Append("endbfchar\n");
        }
        return map.Append("endcmap\nCMapName currentdict /CMap defineresource pop\nend\nend\n").ToString();
    }
}

internal sealed class NativePdfObjects(Stream output, CancellationToken token, long maximumBytes = long.MaxValue,
    IncrementalHash? hash = null)
{
    private readonly List<long> _offsets = [0];
    private readonly List<int> _generations = [65_535];
    private long _position;

    internal int ObjectTableSize => _offsets.Count;

    internal int Reserve(int generation = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(generation);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(generation, 65_535);
        _offsets.Add(0);
        _generations.Add(generation);
        return _offsets.Count - 1;
    }

    internal void Begin(string version = "1.7")
    {
        Ascii($"%PDF-{version}\n");
        Bytes([0x25, 0xE2, 0xE3, 0xCF, 0xD3, 0x0A]);
    }

    internal void Object(int id, string body)
    {
        StartObject(id);
        Ascii(body);
        Ascii("\nendobj\n");
    }

    internal void RawObject(int id, ReadOnlySpan<byte> body, ReadOnlySpan<byte> content = default, bool stream = false)
    {
        StartObject(id);
        Bytes(body);
        if (stream)
        {
            Ascii("\nstream\n");
            Bytes(content);
            Ascii("\nendstream");
        }
        Ascii("\nendobj\n");
    }

    internal void Stream(int id, string dictionary, ReadOnlySpan<byte> content, int? jpegColorTransform = null)
    {
        token.ThrowIfCancellationRequested();
        if (jpegColorTransform is { } transform)
        {
            StartObject(id);
            Ascii($"<< {dictionary} /Length {content.Length} /Filter /DCTDecode /DecodeParms << /ColorTransform {transform} >> >>\nstream\n");
            Bytes(content);
            Ascii("\nendstream\nendobj\n");
            return;
        }
        Stream(id, Encoding.ASCII.GetBytes(dictionary), content);
    }

    internal void Stream(int id, ReadOnlySpan<byte> dictionaryEntries, ReadOnlySpan<byte> content)
    {
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            while (!content.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                int count = Math.Min(content.Length, 65_536);
                zlib.Write(content[..count]);
                content = content[count..];
            }
        }
        StartObject(id);
        Ascii("<< ");
        Bytes(dictionaryEntries);
        Ascii($" /Length {compressed.Length} /Filter /FlateDecode >>\nstream\n");
        Bytes(compressed.GetBuffer().AsSpan(0, checked((int)compressed.Length)));
        Ascii("\nendstream\nendobj\n");
    }

    internal void Finish(int root, int info, string? permanentFileId = null, string? currentFileId = null, bool allowFreeEntries = false,
        int encryption = 0, IReadOnlyList<NativePdfHybridAttachment>? hybridAttachments = null,
        ReadOnlySpan<byte> preservedTrailerText = default, string? staleHybridChecksum = null)
    {
        long xref = _position;
        Ascii($"xref\n0 {_offsets.Count}\n0000000000 65535 f \n");
        for (int i = 1; i < _offsets.Count; i++)
        {
            if (_offsets[i] == 0 && allowFreeEntries)
            {
                Ascii("0000000000 65535 f \n");
                continue;
            }
            if (_offsets[i] is <= 0 or > 9_999_999_999L) throw new InvalidOperationException("Invalid PDF object offset.");
            Ascii(_offsets[i].ToString("D10", CultureInfo.InvariantCulture) + " " +
                _generations[i].ToString("D5", CultureInfo.InvariantCulture) + " n \n");
        }
        string infoEntry = info == 0 ? "" : $" /Info {info} {_generations[info]} R";
        string idEntry = permanentFileId is null ? "" : $" /ID [<{permanentFileId}> <{currentFileId}>]";
        string encryptionEntry = encryption == 0 ? "" : $" /Encrypt {encryption} {_generations[encryption]} R";
        string hybridEntries = "";
        if (hybridAttachments is { Count: > 0 })
        {
            if (encryption != 0 || hash is null || hash.AlgorithmName != HashAlgorithmName.MD5)
                throw new InvalidDataException("A hybrid PDF requires an unencrypted producer checksum.");
            string checksum = Convert.ToHexString(hash.GetCurrentHash());
            if (staleHybridChecksum is not null)
            {
                // An existing stale checksum must remain stale even if it was chosen to match the rewritten bytes.
                if (checksum.Equals(staleHybridChecksum, StringComparison.OrdinalIgnoreCase))
                {
                    Ascii("\n");
                    if (Convert.ToHexString(hash.GetCurrentHash()).Equals(staleHybridChecksum, StringComparison.OrdinalIgnoreCase))
                        throw new NotSupportedException("The hybrid PDF cannot retain its stale producer checksum.");
                }
                checksum = staleHybridChecksum;
            }
            string streams = string.Join(" ", hybridAttachments.Select(attachment =>
                $"/{NativePdfSyntax.EncodeName(attachment.MediaType)} {attachment.Reference.Object} {attachment.Reference.Generation} R"));
            hybridEntries = $" /DocChecksum /{checksum} /AdditionalStreams [{streams}]";
        }
        Ascii($"trailer\n<< /Size {_offsets.Count} /Root {root} {_generations[root]} R{infoEntry}{idEntry}{encryptionEntry}{hybridEntries}");
        if (!preservedTrailerText.IsEmpty) Bytes(preservedTrailerText);
        Ascii($" >>\nstartxref\n{xref}\n%%EOF\n");
    }

    private void StartObject(int id)
    {
        if (_offsets[id] != 0) throw new InvalidOperationException("Duplicate PDF object.");
        _offsets[id] = _position;
        Ascii($"{id} {_generations[id]} obj\n");
    }

    private void Ascii(string text) => Bytes(Encoding.ASCII.GetBytes(text));

    private void Bytes(ReadOnlySpan<byte> bytes)
    {
        token.ThrowIfCancellationRequested();
        if (bytes.Length > maximumBytes - _position)
            throw new InvalidDataException("PDF 输出超过资源预算。");
        output.Write(bytes);
        hash?.AppendData(bytes);
        _position += bytes.Length;
    }
}
