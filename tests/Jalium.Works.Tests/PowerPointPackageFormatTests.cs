using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class PowerPointPackageFormatTests
{
    [Theory]
    [InlineData(WorksFormat.Pptx, PresentationDocumentType.Presentation)]
    [InlineData(WorksFormat.Potx, PresentationDocumentType.Template)]
    [InlineData(WorksFormat.Ppsx, PresentationDocumentType.Slideshow)]
    [InlineData(WorksFormat.Pptm, PresentationDocumentType.MacroEnabledPresentation)]
    [InlineData(WorksFormat.Potm, PresentationDocumentType.MacroEnabledTemplate)]
    [InlineData(WorksFormat.Ppsm, PresentationDocumentType.MacroEnabledSlideshow)]
    public async Task UsesTheNativeMainPartTypeAndDetectsItIndependentlyOfTheFileSuffix(WorksFormat format, PresentationDocumentType type)
    {
        var deck = Deck();
        await using var source = PowerPointSdk.FromDocument(deck);
        using var output = new MemoryStream();
        var receipt = await source.SaveCopyAsync(output, format);
        Assert.Equal(format, receipt.Format);
        output.Position = 0;
        Assert.Equal(format, DocumentStore.FormatForPath("My Deck" + DocumentStore.Extension(format).ToUpperInvariant()));
        using (var native = Pptx.Open(output, false))
        {
            Assert.Equal(type, native.DocumentType);
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(native));
            Assert.NotNull(native.PresentationPart!.SlideParts.Single().NotesSlidePart);
        }

        output.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(output, new("unknown.data"));
        Assert.Equal(format, reopened.SourceFormat);
        Assert.Empty(reopened.Compatibility);
        var actual = PowerPointSdk.GetDocument(reopened);
        Assert.Equal(deck.Id, actual.Id);
        Assert.Equal(deck.Slides[0].Notes, actual.Slides[0].Notes);
        Assert.Equal(deck.Slides[0].Objects[0].Text, actual.Slides[0].Objects[0].Text);
        using var exact = new MemoryStream();
        await reopened.SaveCopyAsync(exact, format);
        Assert.Equal(output.ToArray(), exact.ToArray());
    }

    [Theory]
    [InlineData(WorksFormat.Pptm)]
    [InlineData(WorksFormat.Potm)]
    [InlineData(WorksFormat.Ppsm)]
    public async Task AtomicEditsPreserveTheVbaPartAndMacroFreeCopiesRequireConfirmation(WorksFormat format)
    {
        var deck = Deck() with { VbaProject = Project() };
        await using var source = PowerPointSdk.FromDocument(deck);
        using var original = new MemoryStream();
        await source.SaveCopyAsync(original, format);

        string directory = Path.Combine(Path.GetTempPath(), "JaliumWorks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "source" + DocumentStore.Extension(format));
        try
        {
            await File.WriteAllBytesAsync(path, original.ToArray());
            await using var opened = await PowerPointSdk.OpenAsync(path);
            Assert.Equal(format, opened.SourceFormat);
            Assert.DoesNotContain(opened.Compatibility, notice => notice.Impact == CompatibilityImpact.PotentialLoss);
            UpdateTitle(opened, "Edited");
            var saved = await opened.SaveAsync(path);
            Assert.Equal(format, saved.Format);
            Assert.True(saved.SourceCommitted);
            using (var native = Pptx.Open(path, false))
            using (var project = native.PresentationPart!.VbaProjectPart!.GetStream())
            using (var bytes = new MemoryStream())
            {
                await project.CopyToAsync(bytes);
                Assert.Equal(deck.VbaProject.Bytes.ToArray(), bytes.ToArray());
            }
            byte[] edited = await File.ReadAllBytesAsync(path);
            await using var roundTrip = await PowerPointSdk.OpenAsync(path);
            Assert.Equal("Edited", PowerPointSdk.GetDocument(roundTrip).Slides[0].Objects[0].Text);
            Assert.Equal(deck.VbaProject.Bytes.ToArray(), PowerPointSdk.GetDocument(roundTrip).VbaProject!.Bytes.ToArray());

            using var works = new MemoryStream();
            await roundTrip.SaveCopyAsync(works, WorksFormat.Works);
            works.Position = 0;
            await using var recovered = await PowerPointSdk.OpenAsync(works, new("copy.jwork"));
            Assert.Equal(deck.VbaProject.Bytes.ToArray(), PowerPointSdk.GetDocument(recovered).VbaProject!.Bytes.ToArray());

            using var macroFree = new MemoryStream();
            var loss = await Assert.ThrowsAsync<WorksSdkException>(() => recovered.SaveCopyAsync(macroFree, WorksFormat.Ppsx));
            Assert.Contains(loss.Notices, notice => notice.Code == "EXPORT-PPT-VBA" && notice.Impact == CompatibilityImpact.PotentialLoss);
            Assert.Equal(0, macroFree.Length);
            await recovered.SaveCopyAsync(macroFree, WorksFormat.Ppsx, allowLoss: true);
            macroFree.Position = 0;
            using var clean = Pptx.Open(macroFree, false);
            Assert.Equal(PresentationDocumentType.Slideshow, clean.DocumentType);
            Assert.Null(clean.PresentationPart!.VbaProjectPart);
            Assert.Equal(edited, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(directory);
        }
    }

    [Theory]
    [InlineData(WorksFormat.Potx)]
    [InlineData(WorksFormat.Potm)]
    public async Task NewPresentationFromATemplateGetsItsOwnIdentityAndLeavesTemplateBytesUntouched(WorksFormat format)
    {
        var original = Deck() with { VbaProject = format == WorksFormat.Potm ? Project() : null };
        await using var session = PowerPointSdk.FromDocument(original);
        string path = Path.Combine(Path.GetTempPath(), "JaliumWorks-" + Guid.NewGuid().ToString("N") + ".data");
        try
        {
            await using (var file = File.Create(path)) await session.SaveCopyAsync(file, format);
            byte[] templateBytes = await File.ReadAllBytesAsync(path);
            await using var template = await PowerPointSdk.OpenAsync(path);
            await using var first = PowerPointSdk.CreateFromTemplate(template);
            await using var second = await PowerPointSdk.CreateFromTemplateAsync(path);
            Assert.NotEqual(original.Id, first.DocumentId);
            Assert.NotEqual(first.DocumentId, second.DocumentId);
            Assert.True(first.IsDirty);
            Assert.Null(first.SourceFormat);
            Assert.Null(PowerPointSdk.GetDocument(first).VbaProject);
            if (format == WorksFormat.Potm)
                Assert.Contains(first.Compatibility, notice => notice.Code == "PPT-TEMPLATE-VBA" && notice.Impact == CompatibilityImpact.Information);
            Assert.Equal(original.Slides[0].Id, PowerPointSdk.GetDocument(first).Slides[0].Id);
            UpdateTitle(first, "From template");
            Assert.NotEqual("From template", PowerPointSdk.GetDocument(second).Slides[0].Objects[0].Text);
            using var result = new MemoryStream();
            await first.SaveCopyAsync(result, WorksFormat.Pptx);
            result.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(result, new("independent.pptx"));
            Assert.Equal(first.DocumentId, reopened.DocumentId);
            Assert.Equal("From template", PowerPointSdk.GetDocument(reopened).Slides[0].Objects[0].Text);
            Assert.Equal(templateBytes, await File.ReadAllBytesAsync(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task AProjectWithTheWrongPartTypeIsReportedAndTheUnmodifiedFileCanBeCopiedVerbatim()
    {
        await using var source = PowerPointSdk.FromDocument(Deck() with { VbaProject = Project() });
        using var output = new MemoryStream();
        await source.SaveCopyAsync(output, WorksFormat.Pptm);
        XDocument types;
        using (var package = new ZipArchive(output, ZipArchiveMode.Update, leaveOpen: true))
        {
            var part = package.GetEntry("[Content_Types].xml")!;
            using (var input = part.Open()) types = XDocument.Load(input);
            types.Descendants().Single(element => (string?)element.Attribute("PartName") == "/ppt/vbaProject.bin")
                .SetAttributeValue("ContentType", "application/octet-stream");
            part.Delete();
            using var destination = package.CreateEntry("[Content_Types].xml").Open();
            types.Save(destination);
        }
        output.Position = 0;
        await using var opened = await PowerPointSdk.OpenAsync(output, new("mismatch.pptm"));
        Assert.Equal(WorksFormat.Pptm, opened.SourceFormat);
        Assert.Null(PowerPointSdk.GetDocument(opened).VbaProject);
        Assert.Contains(opened.Compatibility, notice => notice.Code == "OOXML-MACRO");
        using var preserved = new MemoryStream();
        await opened.SaveCopyAsync(preserved, WorksFormat.Pptm);
        Assert.Equal(output.ToArray(), preserved.ToArray());
        UpdateTitle(opened, "Needs copy");
        using var edited = new MemoryStream();
        await Assert.ThrowsAsync<WorksSdkException>(() => opened.SaveCopyAsync(edited, WorksFormat.Pptm));
    }

    private static PresentationDocument Deck() => new(Guid.NewGuid(), [new(Guid.NewGuid(), "#FFFFFF",
        [new(Guid.NewGuid(), SlideObjectKind.Text, new(44, 32, 260, 55), "Quarterly plan")], "A note for the presenter")], 720, 405);

    private static PresentationVbaProject Project()
    {
        // Inert payload for part-level preservation. The test host does not load VBA.
        var bytes = new byte[512];
        byte[] header = [0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1];
        header.CopyTo(bytes, 0);
        bytes[^1] = 85;
        return new(ImmutableArray.Create(bytes));
    }

    private static void UpdateTitle(WorksSession session, string title)
    {
        var snapshot = session.GetSnapshot();
        var deck = (PresentationDocument)snapshot.Document;
        var slide = deck.Slides[0];
        var updated = slide with { Objects = slide.Objects.SetItem(0, slide.Objects[0] with { Text = title }) };
        Assert.True(session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "format-test",
            [new SetSlides(deck.Slides.SetItem(0, updated))])).Changed);
    }
}
