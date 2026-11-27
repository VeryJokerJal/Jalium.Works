using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using PdfSharp.Pdf;
using PdfSharp.Pdf.Advanced;
using PdfSharp.Pdf.IO;
using PdfModel = Jalium.Works.Engine.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class NativePdfPageCompositionTests
{
    [Fact]
    public async Task MergesClassicSourcesWithInheritedResourcesAndGenerationAwareReferences()
    {
        var alpha = MakeClassic("Alpha");
        var beta = MakeClassic("Beta");
        var placements = ImmutableArray.Create(new PdfPagePlacement(1, 2, -2, new(3, 4, 5, 6)), new PdfPagePlacement(0, 1));
        Assert.True(NativePdfStructure.TryComposePages([alpha, beta], placements, "组合表", out var composed, default));
        Assert.Equal(2, composed!.PageCount);
        Assert.False(composed.Compatibility.RequiresConfirmation);

        byte[] result = composed.Document.Bytes.ToArray();
        var publicResult = await PdfPageComposer.ComposeAsync([alpha, beta], placements, "组合表");
        Assert.Equal(result, publicResult.Document.Bytes.ToArray());
        Assert.True(NativePdfStructure.TryReadUnencrypted(result, out var geometry));
        Assert.Equal(new NativePdfPageMetadata(new(10, 20, 190, 280), new(16, 31, 170, 251), 270), geometry!.Pages[0]);
        Assert.Equal(new NativePdfPageMetadata(new(10, 20, 190, 280), new(13, 25, 175, 255), 90), geometry.Pages[1]);
        Assert.Contains("Beta second 7 3 R", await DocumentOutput.ReadPdfTextAsync(composed.Document.Bytes, 1));
        Assert.Contains("Alpha first 7 3 R", await DocumentOutput.ReadPdfTextAsync(composed.Document.Bytes, 2));
        int hitPage = Assert.Single(await DocumentOutput.FindPdfAsync(composed.Document.Bytes, "Alpha first")).PageNumber;
        Assert.Equal(2, hitPage);

        string raw = Encoding.Latin1.GetString(result);
        Assert.Contains(Content("Beta second"), raw);
        Assert.Contains(Content("Alpha first"), raw);
        Assert.DoesNotContain(Content("Alpha second"), raw);
        Assert.DoesNotContain(Content("Beta first"), raw);
        Assert.DoesNotContain("Unreachable", raw);
        using var oracle = PdfReader.Open(new MemoryStream(result), PdfDocumentOpenMode.Import);
        Assert.Equal("组合表", oracle.Info.Title);
        Assert.Equal("Jalium Works", oracle.Info.Creator);
        Assert.Equal(string.Empty, oracle.Info.Author);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetainsOriginalBytesForIdentityAndPreservesInformationWhileReordering(bool literalId)
    {
        const string fileId = "00112233445566778899AABBCCDDEEFF";
        const string literal = @"(\000\021\042\063\104\125\146\167\210\231\252\273\314\335\356\377)";
        string firstId = literalId ? literal : $"<{fileId}>";
        var original = MakeClassic("Ledger", trailerEntry: $"/ID [{firstId} <{fileId}>]");
        Assert.True(NativePdfStructure.TryComposePages([original], [new(0, 1), new(0, 2)], "Ignored",
            out var identity, default));
        Assert.Equal(original.Bytes, identity!.Document.Bytes);

        Assert.True(NativePdfStructure.TryComposePages([original], [new(0, 2), new(0, 1, -1)], "Ignored",
            out var reordered, default));
        using var oracle = PdfReader.Open(new MemoryStream(reordered!.Document.Bytes.ToArray()), PdfDocumentOpenMode.Import);
        Assert.Equal("Ledger original", oracle.Info.Title);
        Assert.Equal("Publication 7 3 R", oracle.Info.Subject);
        Assert.Equal(90, oracle.Pages[0].Rotate);
        Assert.Equal(0, oracle.Pages[1].Rotate);
        string reorderedBytes = Encoding.ASCII.GetString(reordered.Document.Bytes.AsSpan());
        Assert.Matches($"/ID \\[<{fileId}> <[A-F0-9]{{32}}>\\]", reorderedBytes);
        Assert.DoesNotContain($"/ID [<{fileId}> <{fileId}>]", reorderedBytes);

        Assert.True(NativePdfStructure.TryComposePages([original], [new(0, 2)], "Excerpt", out var excerpt, default));
        using var partial = PdfReader.Open(new MemoryStream(excerpt!.Document.Bytes.ToArray()), PdfDocumentOpenMode.Import);
        Assert.Equal("Excerpt", partial.Info.Title);
        Assert.Equal("Publisher", partial.Info.Author);
        Assert.Equal("Publication 7 3 R", partial.Info.Subject);
        Assert.Equal("Scope", partial.Info.Keywords);
        Assert.DoesNotContain("/ID [", Encoding.ASCII.GetString(excerpt.Document.Bytes.AsSpan()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IndirectDocumentInfoAndIdentifiersRoundTripWithoutACompatibilityReader(bool indirectArray)
    {
        const string permanent = "102030405060708090A0B0C0D0E0F000";
        const string current = "8899AABBCCDDEEFF0011223344556677";
        string identifiers = indirectArray ? "17 0 R" : "[18 0 R 19 0 R]";
        var source = MakeClassic("Ledger", trailerEntry: $"/ID {identifiers}", infoEntry: "/Info 13 0 R",
            additionalObjects:
            [
                (0, "<< /Title (Original) /Author 14 0 R /Subject 15 0 R /Keywords 16 0 R >>"),
                (0, "<FEFF005000750062006C0069007300680065007200204E2D6587>"),
                (0, "(Market \\(draft\\) Q2)"),
                (0, "<7072696E7420706466>"),
                (0, $"[<{permanent}> <{current}>]"),
                (0, $"<{permanent}>"),
                (0, $"<{current}>"),
            ]);
        ImmutableArray<PdfPagePlacement> selection = [new(0, 2, 1)];
        Assert.True(NativePdfStructure.TryComposePages([source], selection, "Excerpt", out var native, default));
        var excerpt = await PdfPageComposer.ComposeAsync([source], selection, "Excerpt");
        Assert.Equal(native!.Document.Bytes.ToArray(), excerpt.Document.Bytes.ToArray());
        using (var reopened = PdfReader.Open(new MemoryStream(excerpt.Document.Bytes.ToArray()), PdfDocumentOpenMode.Import))
        {
            Assert.Equal("Publisher 中文", reopened.Info.Author);
            Assert.Equal("Market (draft) Q2", reopened.Info.Subject);
            Assert.Equal("print pdf", reopened.Info.Keywords);
            Assert.Equal("Excerpt", reopened.Info.Title);
        }
        var reordered = await PdfPageComposer.ComposeAsync([source], [new(0, 2), new(0, 1)], "Ignored title");
        string rewritten = Encoding.Latin1.GetString(reordered.Document.Bytes.AsSpan());
        Assert.Contains($"/ID [<{permanent}> <", rewritten);
        Assert.DoesNotContain($"/ID [<{permanent}> <{current}>]", rewritten);
        using var full = PdfReader.Open(new MemoryStream(reordered.Document.Bytes.ToArray()), PdfDocumentOpenMode.Import);
        Assert.Equal("Publisher 中文", full.Info.Author);
        Assert.Equal("Original", full.Info.Title);
    }

    [Theory]
    [InlineData("/Info null")]
    [InlineData("/Info 13 0 R")]
    public async Task NullTrailerInfoIsTreatedAsAbsentForBothWriters(string info)
    {
        var source = MakeClassic("Missing Info", infoEntry: info, additionalObjects: [(0, "null")]);
        ImmutableArray<PdfPagePlacement> full = [new(0, 2), new(0, 1)];
        ImmutableArray<PdfPagePlacement> part = [new(0, 2)];
        Assert.True(NativePdfStructure.TryComposePages([source], full, "Reorder", out var complete, default));
        Assert.DoesNotContain("/Info ", Encoding.Latin1.GetString(complete!.Document.Bytes.AsSpan()));
        Assert.True(NativePdfStructure.TryComposePages([source], part, "Excerpt", out var excerpt, default));
        using var pdf = PdfReader.Open(new MemoryStream(excerpt!.Document.Bytes.ToArray()), PdfDocumentOpenMode.Import);
        Assert.Equal(string.Empty, pdf.Info.Author);
        Assert.Equal("Excerpt", pdf.Info.Title);
        Assert.Contains("Missing Info second", await DocumentOutput.ReadPdfTextAsync(excerpt.Document.Bytes, 1));
    }

    [Fact]
    public async Task FullReorderPreservesDirectPdf20TrailerInfoAndItsDates()
    {
        const string info = "/Info << /CreationDate (D:20200101000000Z) /ModDate (D:20240202000000Z) >>";
        var source = MakeClassic("Modern dates", pdfVersion: "2.0", infoEntry: info,
            trailerEntry: "/ID [<102030405060708090A0B0C0D0E0F000> <8899AABBCCDDEEFF0011223344556677>]");
        ImmutableArray<PdfPagePlacement> order = [new(0, 2, 1), new(0, 1)];
        Assert.True(NativePdfStructure.TryComposePages([source], order, "Ignored title", out var native, default));
        var reordered = await PdfPageComposer.ComposeAsync([source], order, "Ignored title");
        Assert.Equal(native!.Document.Bytes.ToArray(), reordered.Document.Bytes.ToArray());
        using var pdf = PdfReader.Open(new MemoryStream(reordered.Document.Bytes.ToArray()), PdfDocumentOpenMode.Import);
        Assert.Equal(20, pdf.Version);
        Assert.Equal(2020, pdf.Info.CreationDate.Year);
        Assert.Equal(2024, pdf.Info.ModificationDate.Year);
        Assert.Equal(180, pdf.Pages[0].Rotate);
    }

    [Fact]
    public async Task OfficeProducerChecksumDoesNotForceCompatibilityOrSurviveRewrittenBytes()
    {
        const string checksum = "/DocChecksum /9E0081F915D48934DE65DA5F70BF6D1D";
        var original = MakeClassic("Ordinary LibreOffice PDF", trailerEntry: checksum);
        var identity = await PdfPageComposer.ComposeAsync([original], [new(0, 1), new(0, 2)], "Identity");
        Assert.Equal(original.Bytes, identity.Document.Bytes);
        foreach (ImmutableArray<PdfPagePlacement> plan in new[]
        {
            ImmutableArray.Create(new PdfPagePlacement(0, 2, 1)),
            ImmutableArray.Create(new PdfPagePlacement(0, 2), new PdfPagePlacement(0, 1)),
        })
        {
            Assert.True(NativePdfStructure.TryComposePages([original], plan, "PDF pages", out var managed, default));
            Assert.DoesNotContain("/DocChecksum", Encoding.Latin1.GetString(managed!.Document.Bytes.AsSpan()));
        }
        var unknown = MakeClassic("Other producer state", trailerEntry: "/DocChecksum /not-an-office-checksum");
        Assert.False(NativePdfStructure.TryComposePages([unknown], [new(0, 2)], "PDF pages", out _, default));
    }

    [Fact]
    public async Task HybridOfficeExcerptRequiresConsentAndDoesNotKeepTheEditablePayload()
    {
        const string payload = "Embedded OpenDocument payload";
        const string stream = $"<< /Type /EmbeddedFile /Length 29 >>\nstream\n{payload}\nendstream";
        const string trailer = "/DocChecksum /43EEAA744777AEA43E1173D7166D3633 /AdditionalStreams [/application#2Fvnd#2Eoasis#2Eopendocument#2Etext 13 0 R]";
        var hybrid = MakeClassic("Hybrid PDF", trailerEntry: trailer, additionalObjects: [(0, stream)]);
        ImmutableArray<PdfPagePlacement> plan = [new(0, 2)];
        var warning = await Assert.ThrowsAsync<CompatibilityException>(() =>
            PdfPageComposer.ComposeAsync([hybrid], plan, "Portable excerpt"));
        Assert.Equal("PDF-EDITABLE-SOURCE", Assert.Single(warning.Preview.Notices).Code);
        Assert.True(NativePdfStructure.TryComposePages([hybrid], plan, "Portable excerpt", out var managed, default, allowLoss: true));
        var excerpt = await PdfPageComposer.ComposeAsync([hybrid], plan, "Portable excerpt", allowLoss: true);
        Assert.Equal(managed!.Document.Bytes.ToArray(), excerpt.Document.Bytes.ToArray());
        Assert.Equal<CompatibilityNotice>(warning.Preview.Notices, excerpt.Compatibility.Notices);
        string raw = Encoding.Latin1.GetString(excerpt.Document.Bytes.AsSpan());
        Assert.DoesNotContain("/AdditionalStreams", raw);
        Assert.DoesNotContain(payload, raw);
        Assert.Contains("Hybrid PDF second", await DocumentOutput.ReadPdfTextAsync(excerpt.Document.Bytes, 1));
        var aliased = MakeClassic("Hybrid with content alias", trailerEntry: trailer, additionalObjects: [(0, stream)],
            extraResources: "/JL_EditableAlias 13 0 R");
        Assert.False(NativePdfStructure.TryComposePages([aliased], plan, "Portable excerpt", out _, default, allowLoss: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HybridOfficeFullReorderKeepsAttachmentAndChecksumStatus(bool checksumMatches)
    {
        const string stamp = "00000000000000000000000000000000";
        const string mediaType = "/application#2Fvnd.oasis.opendocument.text";
        const string payload = "Embedded OpenDocument payload";
        string stream = $"<< /Type /EmbeddedFile /Length {payload.Length} >>\nstream\n{payload}\nendstream";
        var initial = MakeClassic("Hybrid document", trailerEntry: $"/DocChecksum /{stamp} /AdditionalStreams [{mediaType} 13 0 R]",
            additionalObjects: [(0, stream)]);
        byte[] original = initial.Bytes.ToArray();
        int boundary = original.AsSpan().LastIndexOf("\ntrailer\n"u8) + 1;
        int checksumOffset = original.AsSpan().IndexOf(Encoding.ASCII.GetBytes(stamp));
        Assert.True(boundary > 0 && checksumOffset > boundary);
        string before = Convert.ToHexString(MD5.HashData(original.AsSpan(0, boundary)));
        if (checksumMatches) Encoding.ASCII.GetBytes(before).CopyTo(original.AsSpan(checksumOffset, 32));
        else Assert.NotEqual(stamp, before);
        var source = new PdfModel(initial.Id, ImmutableArray.Create(original));
        ImmutableArray<PdfPagePlacement> plan = [new(0, 2), new(0, 1, 1)];
        Assert.True(NativePdfStructure.TryComposePages([source], plan, "Hybrid complete", out var native, default));
        var result = await PdfPageComposer.ComposeAsync([source], plan, "Hybrid complete");
        Assert.Equal(native!.Document.Bytes.ToArray(), result.Document.Bytes.ToArray());
        Assert.Empty(result.Compatibility.Notices);
        byte[] rewritten = result.Document.Bytes.ToArray();
        int newBoundary = rewritten.AsSpan().LastIndexOf("\ntrailer\n"u8) + 1;
        string after = Convert.ToHexString(MD5.HashData(rewritten.AsSpan(0, newBoundary)));
        Assert.NotEqual(before, after);
        string trailer = Encoding.ASCII.GetString(rewritten.AsSpan(newBoundary));
        Assert.Contains($"/DocChecksum /{(checksumMatches ? after : stamp)}", trailer);
        if (!checksumMatches) Assert.NotEqual(stamp, after);
        Assert.Contains($"/AdditionalStreams [{mediaType} 13 0 R]", trailer);
        Assert.Contains(stream, Encoding.ASCII.GetString(rewritten));
        Assert.Contains("Hybrid document second", await DocumentOutput.ReadPdfTextAsync(result.Document.Bytes, 1));

        if (checksumMatches) return;
        // A stale value chosen to match exactly the first output must remain stale after another rewrite.
        Encoding.ASCII.GetBytes(after).CopyTo(original.AsSpan(checksumOffset, 32));
        Assert.True(NativePdfStructure.TryComposePages([new(source.Id, ImmutableArray.Create(original))], plan, "Hybrid complete",
            out var guarded, default));
        var guardedBytes = guarded!.Document.Bytes.AsSpan();
        int guardedBoundary = guardedBytes.LastIndexOf("\ntrailer\n"u8) + 1;
        Assert.True(guardedBoundary > 0);
        Assert.NotEqual(after, Convert.ToHexString(MD5.HashData(guardedBytes[..guardedBoundary])));
        Assert.Contains($"/DocChecksum /{after}", Encoding.ASCII.GetString(guardedBytes[guardedBoundary..]));
    }

    [Fact]
    public async Task CertificationStillBlocksChangesAndEmptyAnnotationArraysRequireAcknowledgement()
    {
        var certified = MakeClassic("Certified", catalogEntry: "/Pe#72ms << >>");
        var selection = ImmutableArray.Create(new PdfPagePlacement(0, 2));
        Assert.Throws<NotSupportedException>(() => NativePdfStructure.TryComposePages([certified], selection, "Excerpt", out _, default));
        await Assert.ThrowsAsync<NotSupportedException>(() => PdfPageComposer.ComposeAsync([certified], selection, "Excerpt", allowLoss: true));
        var annotated = MakeClassic("Annotated", pageEntry: "/Annots []");
        Assert.Throws<CompatibilityException>(() => NativePdfStructure.TryComposePages([annotated], [new(0, 1)], "Excerpt", out _, default));
        var preview = await Assert.ThrowsAsync<CompatibilityException>(() =>
            PdfPageComposer.ComposeAsync([annotated], [new(0, 1)], "Excerpt"));
        Assert.Equal("PDF-ANNOTATIONS", Assert.Single(preview.Preview.Notices).Code);
    }

    [Fact]
    public async Task ExcerptsAndMergesKeepTheOrderedLossPreviewWithIndirectPrivateMetadata()
    {
        var rich = MakeExcerptFixture();
        var link = MakeClassic("Second source", pageEntry: "/Annots [13 0 R]", additionalObjects:
            [(0, "<< /Type /Annot /Subtype /Link /Rect [25 40 80 60] /Dest [5 0 R /Fit] >>")]);
        ImmutableArray<PdfPagePlacement> pages = [new(1, 1), new(0, 1, -1, new(3, 4, 5, 6))];
        var blocked = await Assert.ThrowsAsync<CompatibilityException>(() => PdfPageComposer.ComposeAsync([rich, link], pages, "Excerpt"));
        var withPrivateMetadata = MakeExcerptFixture("/JL_StructuralState 12 0 R");
        var blockedWithMetadata = await Assert.ThrowsAsync<CompatibilityException>(() =>
            PdfPageComposer.ComposeAsync([withPrivateMetadata, link], pages, "Excerpt"));
        Assert.Equal<CompatibilityNotice>(blocked.Preview.Notices, blockedWithMetadata.Preview.Notices);
        Assert.Equal(new[]
        {
            ("源文件 2", "PDF-ANNOTATIONS", CompatibilityImpact.PotentialLoss),
            ("源文件 1", "PDF-NAVIGATION", CompatibilityImpact.PotentialLoss),
            ("源文件 1", "PDF-ANNOTATIONS", CompatibilityImpact.PotentialLoss),
            ("源文件 1", "PDF-STRUCTURE", CompatibilityImpact.PotentialLoss),
            ("源文件 1", "PDF-XMP", CompatibilityImpact.Limited)
        }, blocked.Preview.Notices.Select(notice => (notice.Location, notice.Code, notice.Impact)));
        Assert.True(NativePdfStructure.TryComposePages([withPrivateMetadata, link], pages, "Excerpt",
            out var managed, default, allowLoss: true));
        var merged = await PdfPageComposer.ComposeAsync([withPrivateMetadata, link], pages, "Excerpt", allowLoss: true);
        Assert.Equal<CompatibilityNotice>(blocked.Preview.Notices, merged.Compatibility.Notices);
        Assert.True(managed!.Document.Bytes.AsSpan().SequenceEqual(merged.Document.Bytes.AsSpan()));
        Assert.Contains("Second source first", await DocumentOutput.ReadPdfTextAsync(merged.Document.Bytes, 1));
        Assert.Contains("Loss fixture first", await DocumentOutput.ReadPdfTextAsync(merged.Document.Bytes, 2));
        using var pdf = PdfReader.Open(new MemoryStream(merged.Document.Bytes.ToArray()), PdfDocumentOpenMode.Import);
        var catalog = pdf.Internals.Catalog.Elements;
        Assert.False(catalog.ContainsKey("/Outlines"));
        Assert.False(catalog.ContainsKey("/AcroForm"));
        Assert.False(catalog.ContainsKey("/PageLabels"));
        Assert.All(pdf.Pages.Cast<PdfPage>(), page => Assert.False(page.Elements.ContainsKey("/Annots")));
        Assert.Equal(0, pdf.Pages[1].Rotate);
        Assert.Equal(154, pdf.Pages[1].EffectiveCropBoxReadOnly.Width);
        string result = Encoding.Latin1.GetString(merged.Document.Bytes.AsSpan());
        Assert.Contains(Content("Loss fixture first"), result);
        Assert.DoesNotContain("Private widget value", result);
        Assert.DoesNotContain("/JL_StructuralState", result);
        Assert.DoesNotContain("(Unreachable)", result);
    }

    [Theory]
    [InlineData("<< /Marked false >>", false)]
    [InlineData("<< /Marked false /UserProperties false >>", false)]
    [InlineData("<< >>", true)]
    public async Task ExcerptMatchesPdfSharpWithDefaultUntaggedMarkInfo(string dictionary, bool indirect)
    {
        var source = MakeClassic("Untagged review", catalogEntry: "/MarkInfo " + (indirect ? "13 0 R" : dictionary),
            additionalObjects: indirect ? [(0, dictionary)] : null);
        ImmutableArray<PdfPagePlacement> selection = [new(0, 1, 1)];
        Assert.True(NativePdfStructure.TryComposePages([source], selection, "Review excerpt", out var managed, default));
        var excerpt = await PdfPageComposer.ComposeAsync([source], selection, "Review excerpt");
        Assert.Empty(excerpt.Compatibility.Notices);
        Assert.Equal(managed!.Document.Bytes.ToArray(), excerpt.Document.Bytes.ToArray());

        using var input = PdfReader.Open(new MemoryStream(source.Bytes.ToArray()), PdfDocumentOpenMode.Import);
        using var legacy = new PdfSharp.Pdf.PdfDocument();
        var expected = legacy.AddPage(input.Pages[0]);
        expected.Rotate = (expected.Rotate + 90) % 360;
        using var actual = PdfReader.Open(new MemoryStream(excerpt.Document.Bytes.ToArray()), PdfDocumentOpenMode.Import);
        Assert.Equal(1, actual.PageCount);
        Assert.Equal(expected.Rotate, actual.Pages[0].Rotate);
        Assert.Equal(expected.EffectiveCropBoxReadOnly, actual.Pages[0].EffectiveCropBoxReadOnly);
        Assert.Equal(expected.Contents.CreateSingleContent().Stream!.UnfilteredValue,
            actual.Pages[0].Contents.CreateSingleContent().Stream!.UnfilteredValue);
        Assert.False(actual.Internals.Catalog.Elements.ContainsKey("/MarkInfo"));
    }

    [Theory]
    [InlineData("<< /Marked true >>")]
    [InlineData("<< /Marked 0 >>")]
    [InlineData("<< /UserProperties true >>")]
    [InlineData("<< /Suspects true >>")]
    [InlineData("<< /Suspects false >>")]
    [InlineData("<< /Unknown false >>")]
    [InlineData("(Not a dictionary)")]
    public void ExcerptDeclinesUnsupportedMarkInfoWithoutATree(string markInfo)
    {
        var source = MakeClassic("Marked review", catalogEntry: "/MarkInfo " + markInfo);
        Assert.False(NativePdfStructure.TryComposePages([source], [new(0, 1)], "Review excerpt", out _, default, allowLoss: true));
    }

    [Fact]
    public async Task XmpOnlyIsInformationalAndAnnotationsOnExcludedPagesAreAbsentFromPreview()
    {
        const string xmp = "<custom>Preview fixture</custom>";
        var source = MakeClassic("Informational", catalogEntry: "/Metadata 13 0 R", pageEntry: "/Annots [14 0 R]", additionalObjects:
            [
                (0, $"<< /Type /Metadata /Subtype /XML /Length {xmp.Length} >>\nstream\n{xmp}\nendstream"),
                (0, "<< /Subtype /Text /Rect [10 10 20 20] /Contents (Excluded note) >>")
            ]);
        var result = await PdfPageComposer.ComposeAsync([source], [new(0, 2)], "Information");
        Assert.False(result.Compatibility.RequiresConfirmation);
        Assert.Equal("PDF-XMP", Assert.Single(result.Compatibility.Notices).Code);
        Assert.Contains("Informational second", await DocumentOutput.ReadPdfTextAsync(result.Document.Bytes, 1));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NativeExcerptRefusesSignedFormsBeforeAnyAllowLossDecision(bool useSignatureFlags)
    {
        var signed = MakeClassic("Signature fixture",
            catalogEntry: useSignatureFlags ? "/AcroForm << /SigFlags 3 /Fields [13 0 R] >>" : "/AcroForm << /Fields [13 0 R] >>",
            additionalObjects:
            [
                (0, "<< /FT /Sig /T (Approval) /V 14 0 R >>"),
                (0, "<< /Type /Sig /ByteRange [0 10 11 50] /Contents <00> >>")
            ]);
        Assert.Throws<NotSupportedException>(() =>
            NativePdfStructure.TryComposePages([signed], [new(0, 1)], "Signed", out _, default, allowLoss: true));
        await Assert.ThrowsAsync<NotSupportedException>(() => PdfPageComposer.ComposeAsync([signed], [new(0, 1)], "Signed", allowLoss: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptySignatureWidgetsFollowApprovedFormLossAndSurviveFullReorder(bool mergedWidget)
    {
        var source = MakeUnsignedSignatureForm(mergedWidget);
        ImmutableArray<PdfPagePlacement> extraction = [new(0, 1, 1, new(3, 4, 5, 6))];
        var blocked = await Assert.ThrowsAsync<CompatibilityException>(() =>
            PdfPageComposer.ComposeAsync([source], extraction, "Unsigned excerpt"));
        Assert.Equal("PDF-ANNOTATIONS", Assert.Single(blocked.Preview.Notices).Code);
        Assert.True(NativePdfStructure.TryComposePages([source], extraction, "Unsigned excerpt", out var native,
            default, allowLoss: true));
        var excerpt = await PdfPageComposer.ComposeAsync([source], extraction, "Unsigned excerpt", allowLoss: true);
        Assert.Equal(native!.Document.Bytes.ToArray(), excerpt.Document.Bytes.ToArray());
        Assert.Equal<CompatibilityNotice>(blocked.Preview.Notices, excerpt.Compatibility.Notices);
        Assert.DoesNotContain("/AcroForm", Encoding.Latin1.GetString(excerpt.Document.Bytes.AsSpan()));
        Assert.Contains("Approval form first", await DocumentOutput.ReadPdfTextAsync(excerpt.Document.Bytes, 1));
        using (var pdf = PdfReader.Open(new MemoryStream(excerpt.Document.Bytes.ToArray()), PdfDocumentOpenMode.Import))
        {
            Assert.False(pdf.Pages[0].Elements.ContainsKey("/Annots"));
            Assert.Equal(180, pdf.Pages[0].Rotate);
        }

        var full = await PdfPageComposer.ComposeAsync([source], [new(0, 2), new(0, 1, 1)], "Full reorder");
        Assert.Empty(full.Compatibility.Notices);
        using var reordered = PdfReader.Open(new MemoryStream(full.Document.Bytes.ToArray()), PdfDocumentOpenMode.Import);
        var form = reordered.Internals.Catalog.Elements.GetDictionary("/AcroForm")!.Elements;
        var signatureField = form.GetArray("/Fields")!.Elements.GetDictionary(0)!;
        Assert.Equal("/Sig", signatureField.Elements.GetName("/FT"));
        var widget = reordered.Pages[1].Elements.GetArray("/Annots")!.Elements.GetDictionary(0)!;
        Assert.NotNull(widget.Elements.GetDictionary("/AP")!.Elements.GetDictionary("/N")!.Stream);
    }

    [Fact]
    public async Task EmptySignatureSupportDoesNotAcceptSignatureFlagsOrAnUnresolvedInheritedValue()
    {
        var flags = MakeUnsignedSignatureForm(mergedWidget: false, signatureFlags: true);
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            PdfPageComposer.ComposeAsync([flags], [new(0, 1)], "Flagged", allowLoss: true));
        var uncertain = MakeClassic("Widget value", pageEntry: "/Annots [13 0 R]", additionalObjects:
            [
                (0, "<< /Subtype /Widget /Rect [10 20 60 40] /Parent 14 0 R /V (Unresolved signer data) >>"),
                (0, "<< /T (Approval) /FT /Sig /Kids [13 0 R] >>"),
            ]);
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            PdfPageComposer.ComposeAsync([uncertain], [new(0, 1)], "Unresolved", allowLoss: true));
    }

    [Theory]
    [InlineData("/StructTreeRoot << >>")]
    [InlineData("/OCProperties << >>")]
    [InlineData("/OutputIntents []")]
    [InlineData("/Names << /JavaScript << >> >>")]
    [InlineData("/OpenAction << /S /JavaScript /JS (noop) /Next << /S /Named >> >>")]
    [InlineData("/AcroForm << /Fields [] /XFA (placeholder) >>")]
    [InlineData("/JL_StructuralState 3 0 R")]
    [InlineData("/JL_StructuralState 6 7 R")]
    [InlineData("/JL_StructuralState 8 4 R")]
    [InlineData("/JL_StructuralState 12 1 R")]
    [InlineData("/JL_StructuralState 99 0 R")]
    [InlineData("/Requirements 12 0 R")]
    [InlineData("/Extensions << >>")]
    public void DeclinesDocumentFeaturesOutsideTheProvenExcerptProfile(string catalogValue)
    {
        var source = MakeClassic("Unsupported", catalogEntry: catalogValue);
        Assert.False(NativePdfStructure.TryComposePages([source], [new(0, 1)], "Excerpt", out _, default, allowLoss: true));
    }

    [Fact]
    public async Task ExcerptOmitsNameTreeScriptActionChainAndPagePresentationOnlyAfterConsent()
    {
        var source = MakeClassic("Read only",
            catalogEntry: "/Names << /JavaScript 13 0 R >> /OpenAction 15 0 R /URI << /Base (https://example.org/) >>",
            pageEntry: "/PresSteps 16 0 R /AA << /O 15 0 R >>",
            additionalObjects:
            [
                (0, "<< /Kids [14 0 R] >>"),
                (0, "<< /Limits [(At open) (At open)] /Names [(At open) 15 0 R] >>"),
                (0, "<< /Type /Action /S /JavaScript /JS (PDF private script) /Next [<< /S /Named /N /NextPage >> << /S /GoTo /D [5 0 R /Fit] >>] >>"),
                (0, "<< /Type /NavNode /NA 15 0 R /Next 17 0 R >>"),
                (0, "<< /Type /NavNode /Prev 16 0 R /PA << /S /URI /URI (destination) >> >>"),
            ]);
        var selection = ImmutableArray.Create(new PdfPagePlacement(0, 1));
        var warning = await Assert.ThrowsAsync<CompatibilityException>(() =>
            PdfPageComposer.ComposeAsync([source], selection, "Approved excerpt"));
        Assert.Equal("PDF-NAVIGATION", Assert.Single(warning.Preview.Notices).Code);
        Assert.True(NativePdfStructure.TryComposePages([source], selection, "Approved excerpt", out var managed,
            default, allowLoss: true));
        var result = await PdfPageComposer.ComposeAsync([source], selection, "Approved excerpt", allowLoss: true);
        Assert.Equal<CompatibilityNotice>(warning.Preview.Notices, result.Compatibility.Notices);
        Assert.Equal(managed!.Document.Bytes.ToArray(), result.Document.Bytes.ToArray());
        string body = Encoding.Latin1.GetString(result.Document.Bytes.AsSpan());
        Assert.DoesNotContain("/JavaScript", body);
        Assert.DoesNotContain("/OpenAction", body);
        Assert.DoesNotContain("/PresSteps", body);
        Assert.DoesNotContain("PDF private script", body);
        Assert.Contains("Read only first", await DocumentOutput.ReadPdfTextAsync(result.Document.Bytes, 1));

        var malformed = MakeClassic("Cyclic action", catalogEntry: "/OpenAction 13 0 R",
            additionalObjects: [(0, "<< /S /JavaScript /JS (noop) /Next 13 0 R >>")]);
        Assert.False(NativePdfStructure.TryComposePages([malformed], selection, "Rejected cycle", out _, default, allowLoss: true));
    }

    [Fact]
    public async Task StandardCatalogNameTreesAreOmittedOnlyAfterConsentAndExcerptMatchesLegacyImport()
    {
        const string appearance = "0 0 15 15 re f\n";
        var source = MakeClassic("Named page", catalogEntry: "/Names 13 0 R", additionalObjects:
        [
            (0, "<< /AP << /Kids [14 0 R] >> /Pages << /Names [(Page label) 4 0 R] >> " +
                "/Templates << /Names [(Blank template) 16 0 R] >> >>"),
            (0, "<< /Limits [(Private appearance) (Private appearance)] /Names [(Private appearance) 15 0 R] >>"),
            (0, $"<< /Type /XObject /Subtype /Form /BBox [0 0 15 15] /Resources << >> /Length {appearance.Length} >>\nstream\n{appearance}endstream"),
            (0, "<< /Type /Template /MediaBox [0 0 72 72] /Resources << >> >>")
        ]);
        ImmutableArray<PdfPagePlacement> placement = [new(0, 1)];
        var blocked = Assert.Throws<CompatibilityException>(() =>
            NativePdfStructure.TryComposePages([source], placement, "Named excerpt", out _, default));
        Assert.Equal("PDF-NAVIGATION", Assert.Single(blocked.Preview.Notices).Code);
        Assert.True(NativePdfStructure.TryComposePages([source], placement, "Named excerpt", out var native,
            default, allowLoss: true));
        var excerpt = await PdfPageComposer.ComposeAsync([source], placement, "Named excerpt", allowLoss: true);
        Assert.Equal(native!.Document.Bytes.ToArray(), excerpt.Document.Bytes.ToArray());
        Assert.Equal<CompatibilityNotice>(blocked.Preview.Notices, excerpt.Compatibility.Notices);

        using var input = PdfReader.Open(new MemoryStream(source.Bytes.ToArray()), PdfDocumentOpenMode.Import);
        using var legacy = new PdfSharp.Pdf.PdfDocument();
        var expected = legacy.AddPage(input.Pages[0]);
        using var actual = PdfReader.Open(new MemoryStream(excerpt.Document.Bytes.ToArray()), PdfDocumentOpenMode.Import);
        Assert.False(actual.Internals.Catalog.Elements.ContainsKey("/Names"));
        Assert.Equal(expected.Rotate, actual.Pages[0].Rotate);
        Assert.Equal(expected.EffectiveCropBoxReadOnly.ToString(), actual.Pages[0].EffectiveCropBoxReadOnly.ToString());
        Assert.Equal(expected.Contents.CreateSingleContent().Stream!.UnfilteredValue,
            actual.Pages[0].Contents.CreateSingleContent().Stream!.UnfilteredValue);
        Assert.DoesNotContain("Private appearance", Encoding.ASCII.GetString(excerpt.Document.Bytes.AsSpan()));

        Assert.True(NativePdfStructure.TryComposePages([source], [new(0, 2), new(0, 1)], "Reorder", out var full, default));
        using var reordered = PdfReader.Open(new MemoryStream(full!.Document.Bytes.ToArray()), PdfDocumentOpenMode.Import);
        Assert.NotNull(reordered.Internals.Catalog.Elements.GetDictionary("/Names")?.Elements.GetDictionary("/Templates"));
    }

    [Theory]
    [InlineData("/AP 13 0 R", "<< /Kids [13 0 R] >>")]
    [InlineData("/Renditions 13 0 R", "<< /Names [(Dangling) 14 0 R] >>")]
    [InlineData("/URLs 13 0 R", "<< /Names [(Incomplete)] >>")]
    [InlineData("/PrivateState 13 0 R", "<< /Names [] >>")]
    public void ExcerptRejectsUnprovenNameTrees(string dictionary, string tree)
    {
        var source = MakeClassic("Invalid names", catalogEntry: $"/Names << {dictionary} >>", additionalObjects: [(0, tree)]);
        Assert.False(NativePdfStructure.TryComposePages([source], [new(0, 1)], "Named excerpt", out _, default, allowLoss: true));
    }

    [Fact]
    public async Task RetainsPageSpecificMetadataColorAndViewportThroughRotatedPdf20Excerpt()
    {
        const string xmp = "<xmp>Per-page metadata</xmp>";
        var modern = MakeClassic("Survey", pdfVersion: "2.0", pageEntry: "/Metadata 13 0 R /VP [14 0 R] /OutputIntents [15 0 R]",
            additionalObjects:
            [
                (0, $"<< /Type /Metadata /Subtype /XML /Length {xmp.Length} >>\nstream\n{xmp}\nendstream"),
                (0, "<< /Type /Viewport /BBox [18 29 174 244] /Name (Survey outline) >>"),
                (0, "<< /Type /OutputIntent /S /GTS_PDFX /OutputConditionIdentifier (FOGRA39) /RegistryName (http://www.color.org) >>"),
            ]);
        ImmutableArray<PdfPagePlacement> selected = [new(0, 1, 1, new(1, 2, 3, 4))];
        Assert.True(NativePdfStructure.TryComposePages([modern], selected, "Survey excerpt", out var managed, default));
        var result = await PdfPageComposer.ComposeAsync([modern], selected, "Survey excerpt");
        Assert.Empty(result.Compatibility.Notices);
        Assert.Equal(managed!.Document.Bytes.ToArray(), result.Document.Bytes.ToArray());
        using var reopened = PdfReader.Open(new MemoryStream(result.Document.Bytes.ToArray()), PdfDocumentOpenMode.Import);
        Assert.Equal(20, reopened.Version);
        var page = reopened.Pages[0];
        Assert.Equal(180, page.Rotate);
        var viewport = page.Elements.GetArray("/VP")!.Elements.GetDictionary(0)!;
        Assert.Equal("Survey outline", viewport.Elements.GetString("/Name"));
        var intent = page.Elements.GetArray("/OutputIntents")!.Elements.GetDictionary(0)!;
        Assert.Equal("FOGRA39", intent.Elements.GetString("/OutputConditionIdentifier"));
        Assert.Contains(xmp, Encoding.Latin1.GetString(result.Document.Bytes.AsSpan()));
        Assert.Contains("Survey first", await DocumentOutput.ReadPdfTextAsync(result.Document.Bytes, 1));
    }

    [Fact]
    public async Task ExcerptDisclosesPortfolioAndSourceDocumentStructureLossWithoutDroppingSelectedContent()
    {
        var source = MakeClassic("Print record", pdfVersion: "2.0",
            catalogEntry: "/DPartRoot 13 0 R /Collection << /Type /Collection /View /D >> /Legal << /JavaScriptActions 0 >>",
            pageEntry: "/DPart 15 0 R", secondPageEntry: "/DPart 16 0 R", additionalObjects:
            [
                (0, "<< /Type /DPartRoot /DPartRootNode 14 0 R >>"),
                (0, "<< /Type /DPart /Parent 13 0 R /DParts [[15 0 R 16 0 R]] >>"),
                (0, "<< /Type /DPart /Parent 14 0 R /Start 4 0 R /End 4 0 R >>"),
                (0, "<< /Type /DPart /Parent 14 0 R /Start 5 0 R /End 5 0 R >>"),
            ]);
        ImmutableArray<PdfPagePlacement> selected = [new(0, 2)];
        var warning = await Assert.ThrowsAsync<CompatibilityException>(() =>
            PdfPageComposer.ComposeAsync([source], selected, "Print record"));
        Assert.Equal(new[] { "PDF-NAVIGATION", "PDF-STRUCTURE" }, warning.Preview.Notices.Select(item => item.Code));
        Assert.True(NativePdfStructure.TryComposePages([source], selected, "Print record", out var managed, default, allowLoss: true));
        var output = await PdfPageComposer.ComposeAsync([source], selected, "Print record", allowLoss: true);
        Assert.Equal(managed!.Document.Bytes.ToArray(), output.Document.Bytes.ToArray());
        Assert.Equal<CompatibilityNotice>(warning.Preview.Notices, output.Compatibility.Notices);
        string body = Encoding.Latin1.GetString(output.Document.Bytes.AsSpan());
        Assert.DoesNotContain("/DPart", body);
        Assert.DoesNotContain("/Collection", body);
        Assert.DoesNotContain("/Legal", body);
        Assert.Contains("Print record second", await DocumentOutput.ReadPdfTextAsync(output.Document.Bytes, 1));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task XfaExcerptKeepsTheBasePdfPageAfterFormLossConfirmation(bool needsRendering, bool packetStream)
    {
        string xfa = packetStream ? "13 0 R" : "[(template) 13 0 R]";
        var source = MakeClassic("XFA", catalogEntry: $"/AcroForm << /Fields [] /XFA {xfa} >> /NeedsRendering {(needsRendering ? "true" : "false")}",
            additionalObjects: [(0, "<< /Length 6 >>\nstream\n<xdp/>\nendstream")]);
        ImmutableArray<PdfPagePlacement> selected = [new(0, packetStream ? 2 : 1, 1, new(3, 4, 5, 6))];
        Assert.True(NativePdfStructure.TryComposePages([source], selected, "No form", out var managed, default, allowLoss: true));
        var warning = await Assert.ThrowsAsync<CompatibilityException>(() =>
            PdfPageComposer.ComposeAsync([source], selected, "No form"));
        Assert.Equal("PDF-ANNOTATIONS", Assert.Single(warning.Preview.Notices).Code);
        var output = await PdfPageComposer.ComposeAsync([source], selected, "No form", allowLoss: true);
        Assert.Equal(managed!.Document.Bytes.ToArray(), output.Document.Bytes.ToArray());
        var plain = await PdfPageComposer.ComposeAsync([MakeClassic("XFA")], selected, "No form");
        Assert.Equal(plain.Document.Bytes.ToArray(), output.Document.Bytes.ToArray());
        string raw = Encoding.Latin1.GetString(output.Document.Bytes.AsSpan());
        Assert.DoesNotContain("/XFA", raw);
        Assert.DoesNotContain("/NeedsRendering", raw);
        Assert.DoesNotContain("<xdp/>", raw);
        Assert.Contains(packetStream ? "XFA second" : "XFA first", await DocumentOutput.ReadPdfTextAsync(output.Document.Bytes, 1));
    }

    [Fact]
    public async Task DynamicXfaCanKeepABlankBasePageAfterConfirmationWithoutCopyingTheXfaPayload()
    {
        const string dynamicXfa = "/AcroForm << /Fields [] /XFA 13 0 R >> /NeedsRendering true";
        (int Generation, string Body)[] package = [(0, "<< /Length 6 >>\nstream\n<xdp/>\nendstream")];
        var blank = MakeClassic("Blank second page", catalogEntry: dynamicXfa, additionalObjects: package,
            secondPageContents: "");
        var blocked = await Assert.ThrowsAsync<CompatibilityException>(() =>
            PdfPageComposer.ComposeAsync([blank], [new(0, 2)], "Blank"));
        Assert.Equal("PDF-ANNOTATIONS", Assert.Single(blocked.Preview.Notices).Code);
        Assert.True(NativePdfStructure.TryComposePages([blank], [new(0, 2)], "Blank", out var excerpt, default, allowLoss: true));
        Assert.Empty(await DocumentOutput.ReadPdfTextAsync(excerpt.Document.Bytes, 1));
        Assert.DoesNotContain("<xdp/>", Encoding.Latin1.GetString(excerpt.Document.Bytes.AsSpan()));
        var alias = MakeClassic("Package alias", catalogEntry: dynamicXfa, additionalObjects: package,
            extraResources: "/JL_PackageAlias 13 0 R");
        Assert.False(NativePdfStructure.TryComposePages([alias], [new(0, 1)], "Alias", out _, default, allowLoss: true));
        var missingXfa = MakeClassic("Missing package", catalogEntry: "/AcroForm << /Fields [] >> /NeedsRendering true");
        Assert.False(NativePdfStructure.TryComposePages([missingXfa], [new(0, 1)], "Missing", out _, default, allowLoss: true));
    }

    [Theory]
    [InlineData("2.0", "")]
    [InlineData("1.7", "/Version /2.0")]
    public async Task ExcerptAndMergeKeepTheEffectivePdfVersion(string header, string catalog)
    {
        var modern = MakeClassic("Modern", catalogEntry: catalog, pdfVersion: header, pageEntry: "/Tabs /A");
        var legacy = MakeClassic("Legacy");
        foreach (ImmutableArray<PdfPagePlacement> placements in new[]
        {
            ImmutableArray.Create(new PdfPagePlacement(1, 1)),
            ImmutableArray.Create(new PdfPagePlacement(0, 1)),
            ImmutableArray.Create(new PdfPagePlacement(1, 2), new PdfPagePlacement(0, 1)),
        })
        {
            Assert.True(NativePdfStructure.TryComposePages([legacy, modern], placements, "PDF 2.0 excerpt",
                out var managed, default));
            var result = await PdfPageComposer.ComposeAsync([legacy, modern], placements, "PDF 2.0 excerpt");
            Assert.True(result.Document.Bytes.AsSpan().StartsWith("%PDF-2.0"u8));
            Assert.Equal(managed!.Document.Bytes.ToArray(), result.Document.Bytes.ToArray());
            Assert.Equal(placements.Length, await PdfPageComposer.GetPageCountAsync(result.Document));
            string first = await DocumentOutput.ReadPdfTextAsync(result.Document.Bytes, 1);
            Assert.Contains(placements[0].SourceIndex == 1 ? "Modern" : "Legacy", first);
        }
    }

    [Fact]
    public async Task SelectedCompatibleExtensionDeclarationsSurviveWithoutCopyingTheUnselectedVendor()
    {
        var legacy = MakeClassic("Legacy", catalogEntry: "/Extensions << /ADBE << /BaseVersion /1.7 /ExtensionLevel 3 >> >>");
        var modern = MakeClassic("Modern", pdfVersion: "2.0", catalogEntry: """
            /Extensions << /Type /Extensions /ISO_ [
                << /Type /DeveloperExtensions /BaseVersion /2.0 /ExtensionLevel 32001 /ExtensionRevision (2022) /URL (https://www.iso.org/standard/45874.html) >>
                << /BaseVersion /2.0 /ExtensionLevel 32002 /URL (https://www.iso.org/standard/45875.html) >>
            ] >>
            """);
        const string unselectedVendor = "JLM_";
        var unselected = MakeClassic("Unselected", catalogEntry: $"/Extensions << /{unselectedVendor} << /BaseVersion /1.7 /ExtensionLevel 4 >> >>");
        ImmutableArray<PdfPagePlacement> placements = [new(1, 2), new(0, 1), new(2, 1)];
        Assert.True(NativePdfStructure.TryComposePages([legacy, modern, legacy, unselected], placements, "Extension catalog",
            out var managed, default));
        var output = await PdfPageComposer.ComposeAsync([legacy, modern, legacy, unselected], placements, "Extension catalog");
        Assert.Equal(managed!.Document.Bytes.ToArray(), output.Document.Bytes.ToArray());
        Assert.False(output.Compatibility.RequiresConfirmation);
        using var reopened = PdfReader.Open(new MemoryStream(output.Document.Bytes.ToArray()), PdfDocumentOpenMode.Import);
        var extensions = reopened.Internals.Catalog.Elements.GetDictionary("/Extensions")!.Elements;
        Assert.Equal("/Extensions", extensions.GetName("/Type"));
        Assert.Equal(3, extensions.GetDictionary("/ADBE")!.Elements.GetInteger("/ExtensionLevel"));
        Assert.Equal(2, extensions.GetArray("/ISO_")!.Elements.Count);
        Assert.False(extensions.ContainsKey("/" + unselectedVendor));
    }

    [Fact]
    public async Task MergesPdf20DeveloperLevelsUnderOnePrefixAndCoalescesEquivalentDeclarations()
    {
        const string shaUrl = "https://www.iso.org/standard/45874.html";
        const string signatureUrl = "https://www.iso.org/standard/45875.html";
        string hexadecimalUrl = Convert.ToHexString(Encoding.ASCII.GetBytes(shaUrl));
        var sha = MakeClassic("SHA3 sample", pdfVersion: "2.0",
            catalogEntry: $"/Extensions << /ISO_ << /BaseVersion /2.0 /ExtensionLevel 32001 /URL ({shaUrl}) /ExtensionRevision (2022) >> >>");
        var signature = MakeClassic("Signature extension sample", pdfVersion: "2.0", catalogEntry: $"""
            /Extensions << /ISO_ [
                << /ExtensionLevel 32002 /BaseVersion /2.0 /URL ({signatureUrl}) >>
                << /Type /DeveloperExtensions /URL <{hexadecimalUrl}> /ExtensionRevision <32303232> /ExtensionLevel +32001 /BaseVersion /2.0 >>
            ] >>
            """);
        ImmutableArray<PdfPagePlacement> placements = [new(1, 2, 1), new(0, 1)];
        Assert.True(NativePdfStructure.TryComposePages([sha, signature], placements, "Mixed declarations", out var managed, default));
        var output = await PdfPageComposer.ComposeAsync([sha, signature], placements, "Mixed declarations");
        Assert.Equal(managed!.Document.Bytes.ToArray(), output.Document.Bytes.ToArray());
        using var reopened = PdfReader.Open(new MemoryStream(output.Document.Bytes.ToArray()), PdfDocumentOpenMode.Import);
        Assert.Equal(20, reopened.Version);
        var entries = reopened.Internals.Catalog.Elements.GetDictionary("/Extensions")!.Elements.GetArray("/ISO_")!.Elements;
        Assert.Equal(2, entries.Count);
        Assert.Equal(32001, entries.GetDictionary(0)!.Elements.GetInteger("/ExtensionLevel"));
        Assert.Equal(32002, entries.GetDictionary(1)!.Elements.GetInteger("/ExtensionLevel"));
        Assert.Contains("Signature extension sample second", await DocumentOutput.ReadPdfTextAsync(output.Document.Bytes, 1));
        Assert.Contains("SHA3 sample first", await DocumentOutput.ReadPdfTextAsync(output.Document.Bytes, 2));

        var conflicting = MakeClassic("Conflicting URL", pdfVersion: "2.0",
            catalogEntry: $"/Extensions << /ISO_ << /BaseVersion /2.0 /ExtensionLevel 32001 /URL ({signatureUrl}) /ExtensionRevision (2022) >> >>");
        Assert.False(NativePdfStructure.TryComposePages([sha, conflicting], [new(0, 1), new(1, 1)],
            "Conflicting declaration", out _, default, allowLoss: true));
    }

    [Fact]
    public async Task DisclosesUnsignedValidationCacheLossAndProtectsSignedSources()
    {
        using var key = RSA.Create(2048);
        using var certificate = new CertificateRequest("CN=Jalium PDF test fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddYears(100));
        string der = Convert.ToHexString(certificate.Export(X509ContentType.Cert));
        string encodedData = der + ">";
        string cert = $"<< /Length {encodedData.Length} /Filter /ASCIIHexDecode >>\nstream\n{encodedData}\nendstream";
        (int Generation, string Body)[] cache =
        [
            (0, "<< /Type /DSS /Certs 14 0 R >>"),
            (0, "[15 0 R]"),
            (0, cert)
        ];
        var unsigned = MakeClassic("Validation sample", pdfVersion: "2.0", catalogEntry: "/DSS 13 0 R", additionalObjects: cache);
        ImmutableArray<PdfPagePlacement> selected = [new(0, 2)];
        var blocked = await Assert.ThrowsAsync<CompatibilityException>(() =>
            PdfPageComposer.ComposeAsync([unsigned], selected, "Validation excerpt"));
        Assert.Equal("PDF-VALIDATION-DATA", Assert.Single(blocked.Preview.Notices).Code);
        Assert.True(NativePdfStructure.TryComposePages([unsigned], selected, "Validation excerpt", out var managed,
            default, allowLoss: true));
        var output = await PdfPageComposer.ComposeAsync([unsigned], selected, "Validation excerpt", allowLoss: true);
        Assert.Equal(managed!.Document.Bytes.ToArray(), output.Document.Bytes.ToArray());
        string raw = Encoding.Latin1.GetString(output.Document.Bytes.AsSpan());
        Assert.DoesNotContain("/DSS", raw);
        Assert.DoesNotContain(der, raw);
        Assert.Contains("Validation sample second", await DocumentOutput.ReadPdfTextAsync(output.Document.Bytes, 1));

        var complete = await PdfPageComposer.ComposeAsync([unsigned], [new(0, 2), new(0, 1)], "Keep validation data");
        Assert.Empty(complete.Compatibility.Notices);
        Assert.Contains(der, Encoding.Latin1.GetString(complete.Document.Bytes.AsSpan()));
        var signed = MakeClassic("Signed validation sample", pdfVersion: "2.0",
            catalogEntry: "/DSS 13 0 R /AcroForm << /Fields [16 0 R] >>",
            additionalObjects: [.. cache, (0, "<< /FT /Sig /V 17 0 R >>"),
                (0, "<< /Type /Sig /ByteRange [0 10 20 30] /Contents <00> >>")]);
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            PdfPageComposer.ComposeAsync([signed], selected, "Signed excerpt", allowLoss: true));
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            PdfPageComposer.ComposeAsync([signed], [new(0, 2), new(0, 1)], "Signed reorder", allowLoss: true));
        var identity = await PdfPageComposer.ComposeAsync([signed], [new(0, 1), new(0, 2)], "Signed identity");
        Assert.Equal(signed.Bytes, identity.Document.Bytes);

        var alias = MakeClassic("Referenced cache", pdfVersion: "2.0", catalogEntry: "/DSS 13 0 R", additionalObjects: cache,
            extraResources: "/JL_ValidationCache 15 0 R");
        Assert.False(NativePdfStructure.TryComposePages([alias], selected, "Referenced cache", out _, default, allowLoss: true));
        var linked = MakeClassic("Signature-linked cache", pdfVersion: "2.0", catalogEntry: "/DSS 13 0 R",
            additionalObjects: [(0, "<< /Type /DSS /VRI << /0123456789012345678901234567890123456789 << /Cert [14 0 R] >> >> >>"), (0, cert)]);
        Assert.False(NativePdfStructure.TryComposePages([linked], selected, "Signature-linked cache", out _, default, allowLoss: true));
    }

    [Fact]
    public async Task Pdf17MergeRequiresApprovalBeforeOmittingOnlyTheConflictingExtensionPrefix()
    {
        var first = MakeClassic("First source", catalogEntry: """
            /Extensions << /ADBE << /BaseVersion /1.7 /ExtensionLevel 3 >> /GLGR << /BaseVersion /1.7 /ExtensionLevel 1002 >> >>
            """);
        var second = MakeClassic("Second source",
            catalogEntry: "/Extensions << /ADBE << /BaseVersion /1.7 /ExtensionLevel 5 >> >>");
        ImmutableArray<PdfPagePlacement> placements = [new(0, 2, 1, new(3, 4, 5, 6)), new(1, 1)];
        var warning = await Assert.ThrowsAsync<CompatibilityException>(() =>
            PdfPageComposer.ComposeAsync([first, second], placements, "Mixed PDF 1.7"));
        var notice = Assert.Single(warning.Preview.Notices);
        Assert.Equal("PDF-EXTENSIONS", notice.Code);
        Assert.Equal(CompatibilityImpact.PotentialLoss, notice.Impact);
        Assert.Contains("/ADBE", notice.Message);
        Assert.True(NativePdfStructure.TryComposePages([first, second], placements, "Mixed PDF 1.7", out var managed,
            default, allowLoss: true));
        var output = await PdfPageComposer.ComposeAsync([first, second], placements, "Mixed PDF 1.7", allowLoss: true);
        Assert.Equal(managed!.Document.Bytes.ToArray(), output.Document.Bytes.ToArray());
        Assert.Equal<CompatibilityNotice>(warning.Preview.Notices, output.Compatibility.Notices);
        using var reopened = PdfReader.Open(new MemoryStream(output.Document.Bytes.ToArray()), PdfDocumentOpenMode.Import);
        Assert.Equal(17, reopened.Version);
        var extensions = reopened.Internals.Catalog.Elements.GetDictionary("/Extensions")!.Elements;
        Assert.False(extensions.ContainsKey("/ADBE"));
        Assert.Equal(1002, extensions.GetDictionary("/GLGR")!.Elements.GetInteger("/ExtensionLevel"));
        Assert.Equal(180, reopened.Pages[0].Rotate);
        Assert.Contains("First source second", await DocumentOutput.ReadPdfTextAsync(output.Document.Bytes, 1));
        Assert.Contains("Second source first", await DocumentOutput.ReadPdfTextAsync(output.Document.Bytes, 2));
    }

    [Fact]
    public void DeclinesBrokenArticleLinks()
    {
        Assert.False(NativePdfStructure.TryComposePages([MakeArticleExcerpt(broken: true)], [new(0, 1)], "Broken article",
            out _, default, allowLoss: true));
    }

    [Fact]
    public async Task ExcerptsAndMergesRequireConsentForPlateGroupingLossWhileFullReorderKeepsIt()
    {
        var plates = MakeSeparationPlates();
        var plain = MakeClassic("Ordinary source");
        ImmutableArray<PdfPagePlacement> placements = [new(1, 1), new(0, 2, 1, new(3, 4, 5, 6)), new(0, 1)];
        var warning = await Assert.ThrowsAsync<CompatibilityException>(() =>
            PdfPageComposer.ComposeAsync([plates, plain], placements, "Print plates"));
        var notice = Assert.Single(warning.Preview.Notices);
        Assert.Equal("PDF-STRUCTURE", notice.Code);
        Assert.Equal(CompatibilityImpact.PotentialLoss, notice.Impact);
        Assert.Equal("源文件 1", notice.Location);
        Assert.Contains("印前分色组", notice.Message);
        Assert.True(NativePdfStructure.TryComposePages([plates, plain], placements, "Print plates", out var managed,
            default, allowLoss: true));
        var merged = await PdfPageComposer.ComposeAsync([plates, plain], placements, "Print plates", allowLoss: true);
        Assert.Equal(managed!.Document.Bytes.ToArray(), merged.Document.Bytes.ToArray());
        Assert.Equal<CompatibilityNotice>(warning.Preview.Notices, merged.Compatibility.Notices);
        Assert.DoesNotContain("/SeparationInfo", Encoding.Latin1.GetString(merged.Document.Bytes.AsSpan()));
        Assert.Contains("Separated print second", await DocumentOutput.ReadPdfTextAsync(merged.Document.Bytes, 2));
        Assert.Contains("Separated print first", await DocumentOutput.ReadPdfTextAsync(merged.Document.Bytes, 3));
        var excerpt = await PdfPageComposer.ComposeAsync([plates], [new(0, 1)], "First plate", allowLoss: true);
        Assert.Equal("PDF-STRUCTURE", Assert.Single(excerpt.Compatibility.Notices).Code);
        Assert.Contains("Separated print first", await DocumentOutput.ReadPdfTextAsync(excerpt.Document.Bytes, 1));

        var reordered = await PdfPageComposer.ComposeAsync([plates], [new(0, 2), new(0, 1)], "Preserve plates");
        Assert.Empty(reordered.Compatibility.Notices);
        using var source = PdfReader.Open(new MemoryStream(reordered.Document.Bytes.ToArray()), PdfDocumentOpenMode.Import);
        var firstSeparation = source.Pages[0].Elements.GetDictionary("/SeparationInfo")!.Elements;
        var secondSeparation = source.Pages[1].Elements.GetDictionary("/SeparationInfo")!.Elements;
        Assert.Equal("Orange spot", firstSeparation.GetString("/DeviceColorant"));
        Assert.Equal("/Cyan", secondSeparation.GetName("/DeviceColorant"));
        var groups = new[] { firstSeparation.GetArray("/Pages")!, secondSeparation.GetArray("/Pages")! };
        foreach (var group in groups)
            Assert.Equal(new[] { source.Pages[1].Reference!.ObjectID, source.Pages[0].Reference!.ObjectID },
                group.Elements.Select(value => Assert.IsType<PdfReference>(value).ObjectID));
    }

    [Fact]
    public void RefusesAnExcerptWhenSeparationPagesDisagreeAboutGroupMembershipOrOrder()
    {
        Assert.False(NativePdfStructure.TryComposePages([MakeSeparationPlates(inconsistent: true)], [new(0, 1)],
            "Invalid plate group", out _, default, allowLoss: true));
    }

    [Fact]
    public async Task OmittedArticlesAndAttachmentsAskForConfirmationAndFullReorderKeepsBoth()
    {
        var source = MakeArticleExcerpt();
        var preview = await Assert.ThrowsAsync<CompatibilityException>(() =>
            PdfPageComposer.ComposeAsync([source], [new(0, 1)], "Article excerpt"));
        var notice = Assert.Single(preview.Preview.Notices);
        Assert.Equal("PDF-NAVIGATION", notice.Code);
        Assert.Equal(CompatibilityImpact.PotentialLoss, notice.Impact);
        Assert.True(NativePdfStructure.TryComposePages([source], [new(0, 1)], "Article excerpt", out var managed,
            default, allowLoss: true));
        var result = await PdfPageComposer.ComposeAsync([source], [new(0, 1)], "Article excerpt", allowLoss: true);
        Assert.Equal<CompatibilityNotice>(preview.Preview.Notices, result.Compatibility.Notices);
        Assert.Equal(managed!.Document.Bytes.ToArray(), result.Document.Bytes.ToArray());
        string raw = Encoding.Latin1.GetString(result.Document.Bytes.AsSpan());
        Assert.DoesNotContain("/Threads", raw);
        Assert.DoesNotContain("/B [", raw);
        Assert.DoesNotContain("/AF [", raw);
        Assert.DoesNotContain("Attachment data", raw);
        Assert.DoesNotContain("Private application data", raw);
        Assert.Contains("Article first", await DocumentOutput.ReadPdfTextAsync(result.Document.Bytes, 1));

        var complete = await PdfPageComposer.ComposeAsync([source], [new(0, 2), new(0, 1)], "Full reorder");
        Assert.Empty(complete.Compatibility.Notices);
        using var reopened = PdfReader.Open(new MemoryStream(complete.Document.Bytes.ToArray()), PdfDocumentOpenMode.Import);
        Assert.True(reopened.Internals.Catalog.Elements.ContainsKey("/Threads"));
        Assert.True(reopened.Internals.Catalog.Elements.ContainsKey("/AF"));
        Assert.True(reopened.Pages[1].Elements.ContainsKey("/B"));
        Assert.True(reopened.Pages[1].Elements.ContainsKey("/AF"));
        Assert.True(reopened.Pages[1].Elements.ContainsKey("/PieceInfo"));
        Assert.Contains("Article second", await DocumentOutput.ReadPdfTextAsync(complete.Document.Bytes, 1));
    }

    [Fact]
    public async Task PageAssociatedFilesOnlyWarnWhenTheirPageIsSelected()
    {
        var source = MakeClassic("Page files", pdfVersion: "2.0",
            pageEntry: "/AF [13 0 R]", additionalObjects:
            [(0, "<< /Type /Filespec /F (attachment.txt) /UF (attachment.txt) /AFRelationship /Supplement >>")]);
        var result = await PdfPageComposer.ComposeAsync([source], [new(0, 2)], "Excluded attachment");
        Assert.Empty(result.Compatibility.Notices);
        var warning = await Assert.ThrowsAsync<CompatibilityException>(() =>
            PdfPageComposer.ComposeAsync([source], [new(0, 1)], "Selected attachment"));
        Assert.Equal("PDF-NAVIGATION", Assert.Single(warning.Preview.Notices).Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExcerptReportsAndOmitsSupportedDocumentAndPageActions(bool documentActions)
    {
        const string scriptMarker = "action-fixture-text";
        var source = MakeClassic("Action source",
            catalogEntry: documentActions
                ? $"/OpenAction << /S /JavaScript /JS ({scriptMarker}) >> /AA << /WC << /S /JavaScript /JS ({scriptMarker}) >> >>"
                : "",
            pageEntry: $"/AA << /O << /S /JavaScript /JS ({scriptMarker}) >> >>");
        var warning = await Assert.ThrowsAsync<CompatibilityException>(() =>
            PdfPageComposer.ComposeAsync([source], [new(0, 1)], "Excerpt"));
        var notice = Assert.Single(warning.Preview.Notices);
        Assert.Equal("PDF-NAVIGATION", notice.Code);
        Assert.Contains("动作", notice.Message);
        Assert.True(NativePdfStructure.TryComposePages([source], [new(0, 1)], "Excerpt", out var output, default, allowLoss: true));
        Assert.DoesNotContain(scriptMarker, Encoding.Latin1.GetString(output.Document.Bytes.AsSpan()));
        Assert.Contains("Action source first", await DocumentOutput.ReadPdfTextAsync(output.Document.Bytes, 1));

        var reordered = await PdfPageComposer.ComposeAsync([source], [new(0, 2), new(0, 1)], "Reorder");
        Assert.Contains(scriptMarker, Encoding.Latin1.GetString(reordered.Document.Bytes.AsSpan()));
        if (!documentActions)
        {
            var unaffected = await PdfPageComposer.ComposeAsync([source], [new(0, 2)], "Unselected page action");
            Assert.Empty(unaffected.Compatibility.Notices);
        }
    }

    [Fact]
    public async Task CompleteManagedReorderKeepsBookmarksNamedDestinationsAndDirectLinks()
    {
        var input = MakeClassic("Navigation", catalogEntry: "/Names << /Dests 13 0 R >> /Outlines 14 0 R /PageMode /UseOutlines",
            pageEntry: "/Annots [16 0 R 17 0 R 18 0 R]", additionalObjects:
            [
                (0, "<< /Names [(Named last) [5 0 R /XYZ 22 170 null]] >>"),
                (0, "<< /Type /Outlines /First 15 0 R /Last 15 0 R /Count 1 >>"),
                (0, "<< /Title (First heading) /Parent 14 0 R /Dest [4 0 R /Fit] >>"),
                (0, "<< /Type /Annot /Subtype /Link /Rect [15 40 75 60] /P 4 0 R /Dest [5 0 R /Fit] >>"),
                (0, "<< /Subtype /Link /Rect [15 65 75 85] /P 4 0 R /A << /S /URI /URI (https://example.com/) >> >>"),
                (0, "<< /Type /Annot /Subtype /Link /Rect [15 90 75 110] /P 4 0 R /A << /S /GoTo /D (Named last) >> >>")
            ]);
        ImmutableArray<PdfPagePlacement> placements = [new(0, 2, 1, new(1, 2, 3, 4)), new(0, 1)];
        Assert.True(NativePdfStructure.TryComposePages([input], placements, "Ignored", out var managed, default));
        var publicResult = await PdfPageComposer.ComposeAsync([input], placements, "Ignored");
        Assert.False(publicResult.Compatibility.RequiresConfirmation);
        Assert.Equal(managed!.Document.Bytes.ToArray(), publicResult.Document.Bytes.ToArray());
        using var reopened = PdfReader.Open(new MemoryStream(managed.Document.Bytes.ToArray()), PdfDocumentOpenMode.Import);
        Assert.Equal(180, reopened.Pages[0].Rotate);
        Assert.Equal("Navigation original", reopened.Info.Title);
        var catalog = reopened.Internals.Catalog.Elements;
        var firstPage = reopened.Pages[0].Reference!.ObjectID;
        var secondPage = reopened.Pages[1].Reference!.ObjectID;
        var names = catalog.GetDictionary("/Names")!.Elements.GetDictionary("/Dests")!.Elements.GetArray("/Names")!;
        Assert.Equal("Named last", Assert.IsType<PdfString>(names.Elements[0]).Value);
        Assert.Equal(firstPage, Assert.IsType<PdfReference>(Assert.IsType<PdfArray>(names.Elements[1]).Elements[0]).ObjectID);
        var bookmark = catalog.GetDictionary("/Outlines")!.Elements.GetDictionary("/First")!;
        Assert.Equal("First heading", bookmark.Elements.GetString("/Title"));
        Assert.Equal(secondPage, Assert.IsType<PdfReference>(bookmark.Elements.GetArray("/Dest")!.Elements[0]).ObjectID);

        var links = reopened.Pages[1].Elements.GetArray("/Annots")!;
        var direct = Assert.IsAssignableFrom<PdfDictionary>(Assert.IsType<PdfReference>(links.Elements[0]).Value);
        Assert.Equal(secondPage, Assert.IsType<PdfReference>(direct.Elements["/P"]).ObjectID);
        Assert.Equal(firstPage, Assert.IsType<PdfReference>(direct.Elements.GetArray("/Dest")!.Elements[0]).ObjectID);
        var external = Assert.IsAssignableFrom<PdfDictionary>(Assert.IsType<PdfReference>(links.Elements[1]).Value);
        Assert.Equal("https://example.com/", external.Elements.GetDictionary("/A")!.Elements.GetString("/URI"));
        var named = Assert.IsAssignableFrom<PdfDictionary>(Assert.IsType<PdfReference>(links.Elements[2]).Value);
        Assert.Equal("Named last", named.Elements.GetDictionary("/A")!.Elements.GetString("/D"));

        var partial = await Assert.ThrowsAsync<CompatibilityException>(() =>
            PdfPageComposer.ComposeAsync([input], [new(0, 1)], "Excerpt"));
        Assert.Contains(partial.Preview.Notices, notice => notice.Code == "PDF-NAVIGATION");
        Assert.Contains(partial.Preview.Notices, notice => notice.Code == "PDF-ANNOTATIONS");
    }

    [Fact]
    public async Task CompleteRewriteKeepsOpaqueCatalogStateWidgetsAndInheritedPageGeometry()
    {
        var source = CompleteLayoutFixture();
        ImmutableArray<PdfPagePlacement> pages = [new(0, 2, 1), new(0, 1, 0, new(2, 3, 4, 5))];
        var blocked = await Assert.ThrowsAsync<CompatibilityException>(() => PdfPageComposer.ComposeAsync([source], pages, "Ignore"));
        const string trailerText = @"/ReviewFixture (private \(approval\) 7 3 R) /ReviewId <FEFF4E2D>";
        var opaqueTrailer = CompleteLayoutFixture(trailerText);
        var blockedOpaque = await Assert.ThrowsAsync<CompatibilityException>(() =>
            PdfPageComposer.ComposeAsync([opaqueTrailer], pages, "Ignore"));
        Assert.Equal<CompatibilityNotice>(blockedOpaque.Preview.Notices, blocked.Preview.Notices);
        Assert.True(NativePdfStructure.TryComposePages([opaqueTrailer], pages, "Ignore", out var managedOpaque, default, allowLoss: true));
        var preservedOpaque = await PdfPageComposer.ComposeAsync([opaqueTrailer], pages, "Ignore", allowLoss: true);
        Assert.Equal(managedOpaque!.Document.Bytes.ToArray(), preservedOpaque.Document.Bytes.ToArray());
        Assert.Contains(trailerText, Encoding.Latin1.GetString(preservedOpaque.Document.Bytes.AsSpan()));
        Assert.Contains("Root state second", await DocumentOutput.ReadPdfTextAsync(preservedOpaque.Document.Bytes, 1));
        Assert.False(NativePdfStructure.TryComposePages([CompleteLayoutFixture("/ReviewFixture 7 2 R")], pages, "Ignore",
            out _, default, allowLoss: true));
        Assert.False(NativePdfStructure.TryComposePages([CompleteLayoutFixture("/DocChecksum (opaque)")], pages, "Ignore",
            out _, default, allowLoss: true));
        Assert.Equal(new[] { "PDF-PAGE-LABELS", "PDF-STRUCTURE-ORDER" }, blocked.Preview.Notices.Select(item => item.Code));

        Assert.True(NativePdfStructure.TryComposePages([source], pages, "Ignore", out var managed, default, allowLoss: true));
        var emptyTrailerValue = CompleteLayoutFixture("/ReviewFixture null");
        var blockedEmpty = Assert.Throws<CompatibilityException>(() =>
            NativePdfStructure.TryComposePages([emptyTrailerValue], pages, "Ignore", out _, default));
        Assert.Equal<CompatibilityNotice>(blocked.Preview.Notices, blockedEmpty.Preview.Notices);
        Assert.True(NativePdfStructure.TryComposePages([emptyTrailerValue], pages, "Ignore", out var emptyTrailerRewrite,
            default, allowLoss: true));
        Assert.Equal(managed!.Document.Bytes.ToArray(), emptyTrailerRewrite!.Document.Bytes.ToArray());
        var result = await PdfPageComposer.ComposeAsync([source], pages, "Ignore", allowLoss: true);
        Assert.True(managed.Document.Bytes.AsSpan().SequenceEqual(result.Document.Bytes.AsSpan()));
        Assert.Equal<CompatibilityNotice>(blocked.Preview.Notices, result.Compatibility.Notices);
        Assert.True(NativePdfStructure.TryReadUnencrypted(result.Document.Bytes.AsMemory(), out var geometry));
        Assert.Equal(new[]
        {
            new NativePdfPageMetadata(new(10, 20, 190, 280), new(13, 25, 175, 255), 180),
            new NativePdfPageMetadata(new(0, 0, 220, 260), new(9, 16, 207, 249), 180)
        }, geometry!.Pages.ToArray());
        Assert.Contains("Root state second", await DocumentOutput.ReadPdfTextAsync(result.Document.Bytes, 1));
        Assert.Contains("Root state first", await DocumentOutput.ReadPdfTextAsync(result.Document.Bytes, 2));

        using var pdf = PdfReader.Open(new MemoryStream(result.Document.Bytes.ToArray()), PdfDocumentOpenMode.Import);
        var catalog = pdf.Internals.Catalog.Elements;
        Assert.True(catalog.ContainsKey("/OCProperties"));
        Assert.Equal("Root state original", pdf.Info.Title);
        Assert.Equal(new[] { 5, 4 }, pdf.Pages.Cast<PdfPage>().Select(page => page.Reference!.ObjectNumber));
        var taggedParagraph = catalog.GetDictionary("/StructTreeRoot")!.Elements.GetDictionary("/K")!;
        Assert.Equal(pdf.Pages[1].Reference!.ObjectID, taggedParagraph.Elements.GetReference("/Pg")!.ObjectID);
        var widget = catalog.GetDictionary("/AcroForm")!.Elements.GetArray("/Fields")!.Elements.GetDictionary(0)!;
        Assert.Equal("Retained value", widget.Elements.GetString("/V"));
        Assert.Equal(pdf.Pages[1].Reference!.ObjectID, widget.Elements.GetReference("/P")!.ObjectID);
        Assert.Equal(widget.Reference!.ObjectID, pdf.Pages[1].Elements.GetArray("/Annots")!.Elements.GetReference(0)!.ObjectID);
        string bytes = Encoding.Latin1.GetString(result.Document.Bytes.AsSpan());
        Assert.Contains("7 3 obj", bytes);
        Assert.Contains(Content("Root state first"), bytes);
    }

    [Fact]
    public async Task IndirectPageTreeGeometryIsReadAndRewrittenNatively()
    {
        var source = MakeClassic("Indirect",
            rootValues: "/Kids 13 0 R /Count 14 0 R /MediaBox 15 0 R /CropBox 16 0 R /Rotate 17 0 R",
            additionalObjects: [(0, "[3 0 R 5 0 R]"), (0, "2"), (0, "[10 20 190 280]"), (0, "[13 25 175 255]"), (0, "90")]);
        Assert.Equal(2, await PdfPageComposer.GetPageCountAsync(source));
        ImmutableArray<PdfPagePlacement> pages = [new(0, 2, 1), new(0, 1, -1)];
        Assert.True(NativePdfStructure.TryComposePages([source], pages, "Ignored", out var complete, default));
        Assert.True(NativePdfStructure.TryReadUnencrypted(complete!.Document.Bytes.AsMemory(), out var geometry));
        Assert.Equal(new[] { 180, 0 }, geometry!.Pages.Select(page => page.Rotation));
        Assert.True(NativePdfStructure.TryComposePages([source], [new(0, 1, Crop: new(1, 2, 3, 4))], "Excerpt", out var partial, default));
        Assert.True(NativePdfStructure.TryReadUnencrypted(partial!.Document.Bytes.AsMemory(), out var excerpt));
        Assert.Equal(new NativePdfBox(14, 29, 172, 253), Assert.Single(excerpt!.Pages).CropBox);
    }

    [Theory]
    [InlineData(false, 16, 31, 170, 251)]
    [InlineData(true, -2, 7, 195, 286)]
    public async Task ScaledPageCropUsesDeclaredCoordinatesAndTheExistingImportUnitPolicy(bool beyondMedia,
        double left, double bottom, double right, double top)
    {
        string page = beyondMedia ? "/UserUnit 2.5 /CropBox [-5 1 200 290]" : "/UserUnit 2.5";
        var source = MakeClassic("Scaled", pageEntry: page);
        Assert.True(NativePdfStructure.TryReadPageCount(source.Bytes.AsMemory(), out int count, default));
        Assert.Equal(2, count);
        Assert.False(NativePdfStructure.TryReadUnencrypted(source.Bytes.AsMemory(), out _));
        var selected = new PdfPagePlacement(0, 1, 1, new(3, 4, 5, 6));
        ImmutableArray<PdfPagePlacement> complete = [selected, new(0, 2)];
        ImmutableArray<PdfPagePlacement> excerpt = [selected];
        await Verify(complete, 2, keepUnit: true);
        await Verify(excerpt, 1, keepUnit: false);

        async Task Verify(ImmutableArray<PdfPagePlacement> placements, int pages, bool keepUnit)
        {
            Assert.True(NativePdfStructure.TryComposePages([source], placements, "Crop", out var managed, default));
            var result = await PdfPageComposer.ComposeAsync([source], placements, "Crop");
            Assert.True(managed!.Document.Bytes.AsSpan().SequenceEqual(result.Document.Bytes.AsSpan()));
            Assert.Equal(pages, await PdfPageComposer.GetPageCountAsync(result.Document));
            using var opened = PdfReader.Open(new MemoryStream(result.Document.Bytes.ToArray()), PdfDocumentOpenMode.Import);
            var first = opened.Pages[0];
            var box = first.EffectiveCropBoxReadOnly;
            Assert.Equal((left, bottom, right, top), (box.X1, box.Y1, box.X2, box.Y2));
            Assert.Equal(180, first.Rotate);
            Assert.Equal(keepUnit, first.Elements.ContainsKey("/UserUnit"));
            if (keepUnit) Assert.Equal(2.5, first.Elements.GetReal("/UserUnit"));
        }
    }

    [Fact]
    public async Task NativeExcerptDropsTheSameStandalonePresentationAndPrivateValuesAsImport()
    {
        var source = MakeClassic("Viewer",
            catalogEntry: "/PageLayout /TwoColumnLeft /PageMode /UseThumbs /Lang (en-GB) /ViewerPreferences << /HideToolbar true >> /JL_Memo << /Name (Source only) >>",
            pageEntry: "/Tabs /S /JL_PageInfo [(private) 7 << /Author (Source only) >>]");
        ImmutableArray<PdfPagePlacement> pages = [new(0, 1)];
        Assert.True(NativePdfStructure.TryComposePages([source], pages, "Excerpt", out var managed, default));
        var result = await PdfPageComposer.ComposeAsync([source], pages, "Excerpt");
        Assert.True(managed!.Document.Bytes.AsSpan().SequenceEqual(result.Document.Bytes.AsSpan()));
        Assert.Empty(result.Compatibility.Notices);
        using var pdf = PdfReader.Open(new MemoryStream(result.Document.Bytes.ToArray()), PdfDocumentOpenMode.Import);
        var catalog = pdf.Internals.Catalog.Elements;
        foreach (var key in new[] { "/PageLayout", "/PageMode", "/Lang", "/ViewerPreferences", "/JL_Memo" })
            Assert.False(catalog.ContainsKey(key));
        Assert.False(pdf.Pages[0].Elements.ContainsKey("/Tabs"));
        Assert.False(pdf.Pages[0].Elements.ContainsKey("/JL_PageInfo"));
        Assert.Contains("Viewer first", await DocumentOutput.ReadPdfTextAsync(result.Document.Bytes, 1));
    }

    [Fact]
    public async Task MixedImportReportsLayerAndColorStateLossWhileRetainingTheLayerPaintStream()
    {
        var optional = MakeClassic("Overlay",
            catalogEntry: "/OCProperties << /OCGs [13 0 R] /D << /BaseState /OFF >> >> " +
                "/OutputIntents [<< /Type /OutputIntent /S /GTS_PDFX /OutputConditionIdentifier (sRGB) >>]",
            pageEntry: "/UserUnit 2.5",
            additionalObjects: [(0, "<< /Type /OCG /Name (Layer colors) >>")],
            extraResources: "/Properties << /Overlay 13 0 R >>",
            firstPrefix: "/OC /Overlay BDC\n1 0 0 rg 15 25 40 25 re f\nEMC\n");
        var other = MakeClassic("Other");
        ImmutableArray<PdfPagePlacement> pages = [new(1, 2), new(0, 1, 1, new(3, 4, 5, 6))];
        var blocked = await Assert.ThrowsAsync<CompatibilityException>(() => PdfPageComposer.ComposeAsync([optional, other], pages, "Combined"));
        var notice = Assert.Single(blocked.Preview.Notices);
        Assert.Equal("PDF-STRUCTURE", notice.Code);
        Assert.Equal("源文件 1", notice.Location);

        Assert.True(NativePdfStructure.TryComposePages([optional, other], pages, "Combined", out var managed, default, allowLoss: true));
        var result = await PdfPageComposer.ComposeAsync([optional, other], pages, "Combined", allowLoss: true);
        Assert.True(managed!.Document.Bytes.AsSpan().SequenceEqual(result.Document.Bytes.AsSpan()));
        using var pdf = PdfReader.Open(new MemoryStream(result.Document.Bytes.ToArray()), PdfDocumentOpenMode.Import);
        var catalog = pdf.Internals.Catalog.Elements;
        Assert.False(catalog.ContainsKey("/OCProperties"));
        Assert.False(catalog.ContainsKey("/OutputIntents"));
        var page = pdf.Pages[1];
        Assert.False(page.Elements.ContainsKey("/UserUnit"));
        Assert.Equal(180, page.Rotate);
        Assert.Equal("Layer colors", page.Resources.Elements.GetDictionary("/Properties")!
            .Elements.GetDictionary("/Overlay")!.Elements.GetString("/Name"));
        Assert.Contains("/OC /Overlay BDC", Encoding.ASCII.GetString(page.Contents.CreateSingleContent().Stream!.UnfilteredValue));
    }

    [Theory]
    [InlineData("7 2 R")]
    [InlineData("4 0 R")]
    public void DeclinesInvalidGenerationOrReferencesIntoThePageTree(string reference)
    {
        var source = MakeClassic("Reference", resourceReference: reference);
        Assert.False(NativePdfStructure.TryComposePages([source], [new(0, 1, 1)], "Rotate", out _, default));
    }

    [Theory]
    [InlineData("/F (external.dat)")]
    [InlineData("/F#46ilter /ASCII85Decode")]
    [InlineData("/FDecodeParms << >>")]
    public void DeclinesExternalStreamKeysBeforePublishingAComposition(string externalFields)
    {
        var source = MakeClassic("External stream", streamEntry: externalFields);
        Assert.False(NativePdfStructure.TryComposePages([source], [new(0, 1, 1)], "Rotate", out var composition, default));
        Assert.Null(composition);
    }

    [Theory]
    [InlineData("42")]
    [InlineData("7 3 R")]
    [InlineData("[42 (Review) 7 3 R]")]
    [InlineData("<< /Title (Review) /Font 7 3 R >>")]
    public async Task PrivateTrailerValuesArePreservedForFullRewritesAndOmittedForExcerpts(string value)
    {
        string entry = "/ReviewFixture " + value;
        var source = MakeClassic("Private trailer", trailerEntry: entry);
        ImmutableArray<PdfPagePlacement> reorder = [new(0, 2, 1), new(0, 1)];
        Assert.True(NativePdfStructure.TryComposePages([source], reorder, "Complete", out var managed, default));
        var complete = await PdfPageComposer.ComposeAsync([source], reorder, "Complete");
        Assert.Equal(managed!.Document.Bytes.ToArray(), complete.Document.Bytes.ToArray());
        Assert.Empty(complete.Compatibility.Notices);
        Assert.Contains(entry, Encoding.Latin1.GetString(complete.Document.Bytes.AsSpan()));
        Assert.Contains("Private trailer second", await DocumentOutput.ReadPdfTextAsync(complete.Document.Bytes, 1));
        Assert.Contains("Private trailer first", await DocumentOutput.ReadPdfTextAsync(complete.Document.Bytes, 2));

        ImmutableArray<PdfPagePlacement> excerptPlan = [new(0, 2, 1)];
        Assert.True(NativePdfStructure.TryComposePages([source], excerptPlan, "Excerpt", out var managedExcerpt, default));
        var excerpt = await PdfPageComposer.ComposeAsync([source], excerptPlan, "Excerpt");
        Assert.Equal(managedExcerpt!.Document.Bytes.ToArray(), excerpt.Document.Bytes.ToArray());
        Assert.Empty(excerpt.Compatibility.Notices);
        Assert.DoesNotContain("/ReviewFixture", Encoding.Latin1.GetString(excerpt.Document.Bytes.AsSpan()));
        Assert.Contains("Private trailer second", await DocumentOutput.ReadPdfTextAsync(excerpt.Document.Bytes, 1));
    }

    [Theory]
    [InlineData("7 2 R")]
    [InlineData("[42 7 2 R]")]
    [InlineData("<< /Value 99 0 R >>")]
    public void PrivateTrailerEntriesCannotReferenceTheWrongGenerationOrMissingObjects(string value)
    {
        var source = MakeClassic("Invalid trailer", trailerEntry: "/ReviewFixture " + value);
        Assert.False(NativePdfStructure.TryComposePages([source], [new(0, 2, 1), new(0, 1)], "Complete", out _, default));
        Assert.False(NativePdfStructure.TryComposePages([source], [new(0, 2, 1)], "Excerpt", out _, default));
    }

    private static PdfModel MakeClassic(string value, string catalogEntry = "", string pageEntry = "",
        string resourceReference = "7 3 R", string streamEntry = "", (int Generation, string Body)[]? additionalObjects = null,
        string trailerEntry = "", string middleEntry = "",
        string rootValues = "/Kids [3 0 R 5 0 R] /Count 2 /MediaBox [10 20 190 280] /CropBox [13 25 175 255] /Rotate 90",
        string extraResources = "", string firstPrefix = "", string pdfVersion = "1.7", string secondPageEntry = "",
        string secondPageContents = "/Contents 10 6 R", string infoEntry = "/Info 11 1 R")
    {
        string first = firstPrefix + Content(value + " first"), second = Content(value + " second");
        (int Generation, string Body)[] objects =
        [
            (0, $"<< /Type /Catalog /Pages 2 0 R {catalogEntry} >>"),
            (0, $"<< /Type /Pages {rootValues} /Resources 6 7 R >>"),
            (0, $"<< /Type /Pages /Parent 2 0 R /Kids [4 0 R] /Count 1 {middleEntry} >>"),
            (0, $"<< /Type /Page /Parent 3 0 R /Contents [8 4 R] {pageEntry} >>"),
            (0, $"<< /Type /Page /Parent 2 0 R {secondPageContents} {secondPageEntry} >>"),
            (7, $"<< /ProcSet [/PDF /Text] /Font << /F1 {resourceReference} >> {extraResources} >>"),
            (3, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"),
            (4, $"<< /Length 9 2 R {streamEntry} >>\nstream\n{first}endstream"),
            (2, first.Length.ToString(CultureInfo.InvariantCulture)),
            (6, $"<< /Length {second.Length} >>\nstream\n{second}endstream"),
            (1, $"<< /Title ({value} original) /Author (Publisher) /Subject (Publication 7 3 R) /Keywords (Scope) >>"),
            (0, "(Unreachable)"),
            .. (additionalObjects ?? [])
        ];
        var pdf = new StringBuilder($"%PDF-{pdfVersion}\n");
        var offsets = new int[objects.Length];
        for (int index = 0; index < offsets.Length; index++)
        {
            offsets[index] = pdf.Length;
            var item = objects[index];
            pdf.Append(index + 1).Append(' ').Append(item.Generation).Append(" obj\n").Append(item.Body).Append("\nendobj\n");
        }
        int xref = pdf.Length;
        pdf.Append("xref\n0 ").Append(offsets.Length + 1).Append("\n0000000000 65535 f \n");
        for (int index = 0; index < offsets.Length; index++)
            pdf.Append(offsets[index].ToString("D10", CultureInfo.InvariantCulture)).Append(' ')
                .Append(objects[index].Generation.ToString("D5", CultureInfo.InvariantCulture)).Append(" n \n");
        pdf.Append("trailer\n<< /Size ").Append(objects.Length + 1).Append(" /Root 1 0 R ")
            .Append(infoEntry).Append(' ').Append(trailerEntry).Append(" >>\nstartxref\n")
            .Append(xref).Append("\n%%EOF\n");
        return new(Guid.NewGuid(), ImmutableArray.Create(Encoding.ASCII.GetBytes(pdf.ToString())));
    }

    private static string Content(string text) =>
        $"% fake reference 7 3 R /Length 999 endstream\n0 0 1 rg 22 50 130 80 re f\n1 1 1 rg BT /F1 12 Tf 30 95 Td ({text} 7 3 R) Tj ET\n";

    private static PdfModel MakeUnsignedSignatureForm(bool mergedWidget, bool signatureFlags = false)
    {
        const string widget = "/Type /Annot /Subtype /Widget /Rect [25 32 143 61] /F 4 /P 4 0 R /AP << /N 16 0 R >>";
        const string appearance = "0.8 g 0 0 118 29 re f";
        return MakeClassic("Approval form", catalogEntry: "/AcroForm 13 0 R",
            pageEntry: $"/Annots [{(mergedWidget ? 14 : 15)} 0 R]", additionalObjects:
            [
                (0, $"<< /Fields [14 0 R] {(signatureFlags ? "/SigFlags 1" : "")} >>"),
                (0, $"<< /FT /Sig /T (Approval) {(mergedWidget ? widget + " /V null" : "/Kids [15 0 R]")} >>"),
                (0, $"<< {widget} /Parent 14 0 R >>"),
                (0, $"<< /Type /XObject /Subtype /Form /BBox [0 0 118 29] /Length {appearance.Length} >>\nstream\n{appearance}\nendstream"),
            ]);
    }

    private static PdfModel MakeSeparationPlates(bool inconsistent = false) =>
        MakeClassic("Separated print", pageEntry: "/SeparationInfo 13 0 R", secondPageEntry: "/SeparationInfo 14 0 R",
            additionalObjects:
            [
                (0, "<< /Pages 15 0 R /DeviceColorant /Cyan /ColorSpace [/Separation /Cyan /DeviceCMYK 16 0 R] >>"),
                (0, $"<< /Pages [{(inconsistent ? "5 0 R 4 0 R" : "4 0 R 5 0 R")}] /DeviceColorant (Orange spot) >>"),
                (0, "[4 0 R 5 0 R]"),
                (0, "<< /FunctionType 2 /Domain [0 1] /C0 [0 0 0 0] /C1 [1 0 0 0] /N 1 >>"),
            ]);

    private static PdfModel MakeArticleExcerpt(bool broken = false)
    {
        const string attachment = "Attachment data";
        return MakeClassic("Article", pdfVersion: "2.0", catalogEntry: "/Threads [13 0 R] /AF [16 0 R]",
            pageEntry: """
                /B [14 0 R] /AF [16 0 R] /Dur 3 /Trans << /S /Dissolve >> /LastModified (D:20250101000000Z)
                /PieceInfo << /Maker << /LastModified (D:20250101000000Z) /Private 18 0 R >> >>
                """, secondPageEntry: "/B [15 0 R]",
            additionalObjects:
            [
                (0, "<< /Type /Thread /F 14 0 R /I << /Title (Across two pages) >> >>"),
                (0, "<< /Type /Bead /T 13 0 R /N 15 0 R /V 15 0 R /P 4 0 R /R [10 100 180 220] >>"),
                (0, $"<< /Type /Bead /N 14 0 R /V {(broken ? 15 : 14)} 0 R /P 5 0 R /R [10 100 180 220] >>"),
                (0, "<< /Type /Filespec /F (note.txt) /UF (note.txt) /AFRelationship /Supplement /EF << /F 17 0 R >> >>"),
                (0, $"<< /Type /EmbeddedFile /Subtype /text#2Fplain /Length {attachment.Length} >>\nstream\n{attachment}\nendstream"),
                (0, "(Private application data)"),
            ]);
    }

    private static PdfModel MakeExcerptFixture(string extraCatalogEntry = "")
    {
        const string xmp = "<custom>Private XML value</custom>";
        return MakeClassic("Loss fixture",
            catalogEntry: $"/AcroForm << /Fields [13 0 R] >> /Outlines 15 0 R /PageMode /UseOutlines /PageLabels 16 0 R /Metadata 17 0 R {extraCatalogEntry}",
            pageEntry: "/Annots 19 0 R /Tabs /S",
            additionalObjects:
            [
                (0, "<< /FT /Tx /T (Response) /Kids [14 0 R] /V (Private widget value) >>"),
                (0, "<< /Type /Annot /Subtype /Widget /Parent 13 0 R /P 4 0 R /Rect [18 44 50 64] >>"),
                (0, "<< /Type /Outlines /First 18 0 R /Last 18 0 R /Count 1 >>"),
                (0, "<< /Nums [0 << /S /D /P (Inventory-) >>] >>"),
                (0, $"<< /Type /Metadata /Subtype /XML /Length {xmp.Length} >>\nstream\n{xmp}\nendstream"),
                (0, "<< /Parent 15 0 R /Title (Private bookmark) /Dest [4 0 R /Fit] >>"),
                (0, "[14 0 R 20 0 R]"),
                (0, "<< /Type /Annot /Subtype /Link /Rect [20 70 60 90] /Dest [5 0 R /Fit] >>")
            ]);
    }

    private static PdfModel CompleteLayoutFixture(string trailerEntry = "") => MakeClassic("Root state",
        catalogEntry: "/PageLabels 13 0 R /StructTreeRoot 14 0 R /AcroForm << /Fields [15 0 R] >> /OCProperties << /OCGs [] /D << >> >>",
        pageEntry: "/StructParents 0 /Annots [15 0 R]",
        additionalObjects:
        [
            (0, "<< /Nums [0 << /S /D /P (Ordered-) >>] >>"),
            (0, "<< /Type /StructTreeRoot /K 16 0 R /ParentTree << /Nums [0 [16 0 R]] >> >>"),
            (0, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (Field) /V (Retained value) /Rect [20 22 80 42] /P 4 0 R >>"),
            (0, "<< /Type /StructElem /S /P /P 14 0 R /Pg 4 0 R /K [] >>")
        ], trailerEntry: trailerEntry,
        middleEntry: "/MediaBox [0 0 220 260] /CropBox [7 11 211 252] /Rotate 180 /Resources << /Font << /F1 7 3 R >> >>");
}
