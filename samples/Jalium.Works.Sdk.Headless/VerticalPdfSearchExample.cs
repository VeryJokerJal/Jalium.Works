using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Pdf;

internal static class VerticalPdfSearchExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        foreach (bool mappedEncoding in new[] { false, true })
        {
            var bytes = CreatePdf(mappedEncoding);
            if (await DocumentOutput.ReadPdfTextAsync(bytes, 1, token) != $"中文書{Environment.NewLine}書中文")
                throw new InvalidDataException("Vertical PDF copy did not preserve right-to-left columns and top-to-bottom reading.");

            var document = new PdfDocument(Guid.NewGuid(), bytes);
            await using var session = PdfSdk.FromDocument(document);
            var recovered = await PdfSdk.RecoverTextAsync(session, cancellationToken: token);
            if (recovered.Document is not { } text ||
                !text.Paragraphs.Select(paragraph => paragraph.Text).SequenceEqual(new[] { "中文書", "書中文" }) ||
                recovered.Pages.Single().ReadingOrder != PdfTextRecoveryOrder.Geometric)
                throw new InvalidDataException("Vertical PDF recovery did not preserve column order in editable paragraphs.");

            var report = await PdfSdk.SearchTextAsync(session, "文書書中", cancellationToken: token);
            var boxes = report.Hits.Single().Occurrences.Single().Bounds;
            if (report.PageCount != 1 || report.PagesWithText != 1 || boxes.Length != 2 || boxes[0].X <= boxes[1].X)
                throw new InvalidDataException("Vertical PDF search did not preserve separate highlight columns.");

            var textPage = await PdfSdk.ReadTextPageAsync(session, 1, cancellationToken: token);
            if (!textPage.HasText || textPage.GlyphCount != 6)
                throw new InvalidDataException("The PDF selection layer did not expose all visible vertical glyphs.");
            var index = await PdfSdk.ReadTextIndexAsync(session, cancellationToken: token);
            if (index.Incomplete || index.DocumentId != document.Id || index.Pages.Single() is not
                    { PageNumber: 1, Text: "中文書\n書中文" } indexed || indexed.Text != textPage.Text ||
                textPage.SelectText(1, 5) is not { Text: "文書\n書中", Bounds.Length: 2 })
                throw new InvalidDataException("Indexed vertical text no longer maps to the two visible columns.");
            var first = textPage.Select(0, 0).Bounds.Single();
            if (textPage.HitTest(first.X + first.Width / 2, first.Y + first.Height / 2) != 0)
                throw new InvalidDataException("The normalized glyph position did not hit the first character.");
            var selection = textPage.Select(4, 1);
            if (selection.Text != "文書\n書中" || selection.Bounds.Length != 2 ||
                selection.Bounds[0].X <= selection.Bounds[1].X)
                throw new InvalidDataException("A backwards selection did not retain partial text in right-to-left column order.");

            var cropped = CreatePdf(mappedEncoding, rotatedAndCropped: true);
            var rotated = await DocumentOutput.SearchPdfTextAsync(cropped, "中文書", token);
            var bounds = rotated.Hits.Single().Occurrences.Single().Bounds.Single();
            if (Math.Abs(bounds.X - (96.54 - 10) / 140) > 0.0001 ||
                Math.Abs(bounds.Y - (200.14 - 20) / 194) > 0.0001 ||
                Math.Abs(bounds.X + bounds.Width - 1) > 0.0001 ||
                Math.Abs(bounds.Y + bounds.Height - 1) > 0.0001)
                throw new InvalidDataException("Vertical PDF search did not clip and rotate the true glyph outlines.");
        }
        Console.WriteLine("WORKS_PDF_VERTICAL_CJK_OK: copied and recovered vertical CJK text and located its cropped, rotated glyphs.");
        Console.WriteLine("WORKS_PDF_TEXT_SELECTION_OK");
        Console.WriteLine("WORKS_PDF_TEXT_INDEX_OK");
    }

    internal static ImmutableArray<byte> CreatePdf(bool mappedEncoding, bool rotatedAndCropped = false,
        bool defaultVerticalMetrics = false)
    {
        string[] codes = mappedEncoding ? ["41", "A002", "A0CC"] : ["0032", "01F4", "0309"];
        string codeSpace = mappedEncoding ? "2 begincodespacerange\n<20> <7F>\n<A000> <A0FF>" : "1 begincodespacerange\n<0000> <FFFF>";
        string crop = rotatedAndCropped ? "/CropBox [20 10 214 150] /Rotate 90" : "";
        string encoding = mappedEncoding ? "11 0 R" : "/Identity-V";
        string verticalMetrics = defaultVerticalMetrics ? "" : "/DW2 [750 -1050] /W2 [50 [-800 470 820] 500 500 -1200 540 880]";
        // Write the left column first. The text reader cannot use content-stream order as the reading order.
        string left = rotatedAndCropped ? "" : $"BT /F1 20 Tf 154 153 Td <{codes[2]}{codes[0]}{codes[1]}> Tj ET\n";
        string right = $"BT /F1 20 Tf 210 153 Td <{codes[0]}{codes[1]}{codes[2]}> Tj ET";
        byte[] font = Convert.FromBase64String(Subset);
        var glyphMap = new byte[(777 + 1) * 2];
        BinaryPrimitives.WriteUInt16BigEndian(glyphMap.AsSpan(50 * 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(glyphMap.AsSpan(500 * 2), 2);
        BinaryPrimitives.WriteUInt16BigEndian(glyphMap.AsSpan(777 * 2), 3);
        const string fontName = "WORKSV+WorksVerticalFixture";
        const string cidSystem = "/CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >>";

        var objects = new List<byte[]>
        {
            Ascii("<< /Type /Catalog /Pages 2 0 R >>"),
            Ascii("<< /Type /Pages /Count 1 /Kids [3 0 R] >>"),
            Ascii($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 260 200] {crop} /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>"),
            Stream("", Ascii(left + right)),
            Ascii($"<< /Type /Font /Subtype /Type0 /BaseFont /{fontName} /Encoding {encoding} /DescendantFonts [6 0 R] /ToUnicode 10 0 R >>"),
            Ascii($"<< /Type /Font /Subtype /CIDFontType2 /BaseFont /{fontName} {cidSystem} /FontDescriptor 7 0 R /CIDToGIDMap 9 0 R " +
                $"/DW 900 /W [50 [800] 500 500 1000 777 [600]] {verticalMetrics} >>"),
            Ascii($"<< /Type /FontDescriptor /FontName /{fontName} /Flags 4 /FontBBox [-991 -1050 2930 1810] /Ascent 880 " +
                "/Descent -120 /CapHeight 832 /StemV 80 /ItalicAngle 0 /FontFile2 8 0 R >>"),
            Stream($"/Length1 {font.Length}", font),
            Stream("", glyphMap),
            Stream("", Ascii(CMap("WorksVerticalUnicode", 2, mappedEncoding ? "" : "/WMode 1 def", $"""
                {codeSpace}
                endcodespacerange
                3 beginbfchar
                <{codes[0]}> <4E2D>
                <{codes[1]}> <6587>
                <{codes[2]}> <66F8>
                endbfchar
                """)))
        };
        if (mappedEncoding)
            objects.Add(Stream($"/Type /CMap /CMapName /WorksVertical /WMode 1 {cidSystem}", Ascii(CMap("WorksVertical", 1, "/WMode 1 def", $"""
                {codeSpace}
                endcodespacerange
                3 begincidchar
                <41> 50
                <A002> 500
                <A0CC> 777
                endcidchar
                """))));

        using var pdf = new MemoryStream();
        pdf.Write("%PDF-1.7\n"u8);
        var offsets = new List<long>(objects.Count);
        foreach (byte[] item in objects)
        {
            offsets.Add(pdf.Position);
            pdf.Write(Ascii($"{offsets.Count} 0 obj\n"));
            pdf.Write(item);
            pdf.Write("\nendobj\n"u8);
        }
        long xref = pdf.Position;
        pdf.Write(Ascii($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n"));
        foreach (long offset in offsets)
            pdf.Write(Ascii(offset.ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n"));
        pdf.Write(Ascii($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n"));
        return [.. pdf.ToArray()];
    }

    private static string CMap(string name, int type, string writingMode, string mapping)
    {
        string ordering = type == 1 ? "Identity" : "UCS";
        return $"""
            /CIDInit /ProcSet findresource begin
            12 dict begin
            begincmap
            /CIDSystemInfo << /Registry (Adobe) /Ordering ({ordering}) /Supplement 0 >> def
            /CMapName /{name} def
            /CMapType {type} def
            {writingMode}
            {mapping}
            endcmap
            CMapName currentdict /CMap defineresource pop
            end
            end
            """;
    }

    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);
    private static byte[] Stream(string entries, byte[] bytes) =>
        [.. Ascii($"<< /Length {bytes.Length} {entries} >>\nstream\n"), .. bytes, .. "\nendstream"u8];

    // Contains the default-master outlines of 中, 文, and 書 from Noto Sans SC 2.04,
    // renamed and subset for this fixture. See VerticalPdfFont.OFL.txt.
    // The input sfnt SHA-256 is 763146584CF0710223441356B4395E279021B0806C196614377A7A0174AE074A.
    private const string Subset = """
        AAEAAAAKAIAAAwAgT1MvMuD3ZH4AAACsAAAAYGNtYXAAETWsAAABDAAAAEBnbHlmo6TwawAAAUwAAAFcaGVhZCa3iGsAAAKo
        AAAANmhoZWELfgjuAAAC4AAAACRobXR4D6ABOgAAAwQAAAAQbG9jYQAAAmwAAAMUAAAAFG1heHAAWQJJAAADKAAAACBuYW1l
        aGWHCwAAA0gAAASscG9zdP+GADIAAAf0AAAAIAADA90BkAAFAAACigJYAAAASwKKAlgAAAFeADIBRQAAAgsCAAAAAAAAACAA
        AIMq3zwQAAAAFgAAAABBREJPAABOLWb4A3D/iAAABIgBIGAGAQcAAAAAAh8C3QAAACAABgAAAAEAAwAKAAAADAAMAAAAAAA0
        AAAAAAAAAAMAAE4tAABOLQAAAAEAAGWHAABlhwAAAAIAAGb4AABm+AAAAAMAAwBp/7wDegM/AAcACwAPAAATIREjESERIzch
        FSEBMxEjaQMRHf0pHREC9/0JAWgeHgKH/kkBmv5hYh0CL/x9AAQAL/+9A7sDQQAMABkAHQAlAAABFwYCBAcuAic2JBIlFhIE
        Fw4CByYkAicnIRUhJTcWFhcHJiYC9h5Dx/7utAIHCAS0ARDD/jU+zQEXrgMICAOv/ujOQJgDfPyEAXocGjINHQwyAnoLtP75
        uD8DCwsDO7UBAq6j/vPALwMKCQUywwETqBcdzwkkWB8LH1kAAAgAPv+3A6wDPwAHAAsADwATABsAHwAjACcAADchESMRIREj
        NyEVIRUhFSEBMxEjASEVITUhNSEHIRUhFyEVIQchFSHBAm0e/c8eDgJQ/bACUP2wARMeHv7LAnz9eAJq/aJtA2r8lkAC7v0S
        QgNu/JLh/tkBCf70uB1ZHQNj/e8Bw/kdvk8dvB1RHgAAAQAAAAIKPUgJNolfDzz1AAMD6AAAAADcsCSnAAAAAONcFav8Ifvm
        C3IHEgAAAAYAAgABAAAAAAABAAAD6P84AAALuPwh/fkLcgABAAAAAAAAAAAAAAAAAAAABAPoAGQD6ABpA+gALwPoAD4AAAAA
        AAAAAAAAAEAAAADQAAABXAABAAAABAJIAFQAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAACQByAAMAAQQJAAAAmAAAAAMAAQQJ
        AAEALACYAAMAAQQJAAIADgDEAAMAAQQJAAMANADSAAMAAQQJAAQALAEGAAMAAQQJAAUAFgEyAAMAAQQJAAYAKAFIAAMAAQQJ
        AA0ClgFwAAMAAQQJAA4ANAQGAKkAIAAyADAAMQA0AC0AMgAwADIAMQAgAEEAZABvAGIAZQAgACgAaAB0AHQAcAA6AC8ALwB3
        AHcAdwAuAGEAZABvAGIAZQAuAGMAbwBtAC8AKQAsACAAdwBpAHQAaAAgAFIAZQBzAGUAcgB2AGUAZAAgAEYAbwBuAHQAIABO
        AGEAbQBlACAAJwBTAG8AdQByAGMAZQAnAC4AVwBvAHIAawBzACAAVgBlAHIAdABpAGMAYQBsACAARgBpAHgAdAB1AHIAZQBS
        AGUAZwB1AGwAYQByAFcAbwByAGsAcwAgAFYAZQByAHQAaQBjAGEAbAAgAEYAaQB4AHQAdQByAGUAIAAxAC4AMABXAG8AcgBr
        AHMAIABWAGUAcgB0AGkAYwBhAGwAIABGAGkAeAB0AHUAcgBlAFYAZQByAHMAaQBvAG4AIAAxAC4AMABXAG8AcgBrAHMAVgBl
        AHIAdABpAGMAYQBsAEYAaQB4AHQAdQByAGUAVABoAGkAcwAgAEYAbwBuAHQAIABTAG8AZgB0AHcAYQByAGUAIABpAHMAIABs
        AGkAYwBlAG4AcwBlAGQAIAB1AG4AZABlAHIAIAB0AGgAZQAgAFMASQBMACAATwBwAGUAbgAgAEYAbwBuAHQAIABMAGkAYwBl
        AG4AcwBlACwAIABWAGUAcgBzAGkAbwBuACAAMQAuADEALgAgAFQAaABpAHMAIABGAG8AbgB0ACAAUwBvAGYAdAB3AGEAcgBl
        ACAAaQBzACAAZABpAHMAdAByAGkAYgB1AHQAZQBkACAAbwBuACAAYQBuACAAIgBBAFMAIABJAFMAIgAgAEIAQQBTAEkAUwAs
        ACAAVwBJAFQASABPAFUAVAAgAFcAQQBSAFIAQQBOAFQASQBFAFMAIABPAFIAIABDAE8ATgBEAEkAVABJAE8ATgBTACAATwBG
        ACAAQQBOAFkAIABLAEkATgBEACwAIABlAGkAdABoAGUAcgAgAGUAeABwAHIAZQBzAHMAIABvAHIAIABpAG0AcABsAGkAZQBk
        AC4AIABTAGUAZQAgAHQAaABlACAAUwBJAEwAIABPAHAAZQBuACAARgBvAG4AdAAgAEwAaQBjAGUAbgBzAGUAIABmAG8AcgAg
        AHQAaABlACAAcwBwAGUAYwBpAGYAaQBjACAAbABhAG4AZwB1AGEAZwBlACwAIABwAGUAcgBtAGkAcwBzAGkAbwBuAHMAIABh
        AG4AZAAgAGwAaQBtAGkAdABhAHQAaQBvAG4AcwAgAGcAbwB2AGUAcgBuAGkAbgBnACAAeQBvAHUAcgAgAHUAcwBlACAAbwBm
        ACAAdABoAGkAcwAgAEYAbwBuAHQAIABTAG8AZgB0AHcAYQByAGUALgBoAHQAdABwADoALwAvAHMAYwByAGkAcAB0AHMALgBz
        AGkAbAAuAG8AcgBnAC8ATwBGAEwAAwAAAAAAAP+DADIAAAAAAAAAAAAAAAAAAAAAAAAAAA==
        """;
}
