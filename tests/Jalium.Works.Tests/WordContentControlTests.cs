using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using SkiaSharp;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;
using PdfDocument = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class WordContentControlTests
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace W15 = "http://schemas.microsoft.com/office/word/2012/wordml";

    [Fact]
    public async Task SevenTypedControlsRoundTripInNativeFormatsWithImageAndEditableValues()
    {
        using var surface = SKSurface.Create(new SKImageInfo(12, 8));
        surface.Canvas.Clear(new SKColor(40, 108, 67));
        using var image = surface.Snapshot();
        using var bytes = image.Encode(SKEncodedImageFormat.Png, 100);
        var asset = RasterAsset.Read(bytes.ToArray());
        var items = new TextContentControl[]
        {
            new(Guid.NewGuid(), TextControlKind.PlainText, "Name", "user-name") { Placeholder = "Enter name", Required = true, Lock = TextControlLock.Control },
            new(Guid.NewGuid(), TextControlKind.RichText, "Rich") { RichRuns = [new("Alpha", new TextFormat(Bold: true)), new(" beta", new TextFormat(Italic: true))] },
            new(Guid.NewGuid(), TextControlKind.Date, "Date") { Date = new DateOnly(2026, 11, 27), DateFormat = "yyyy-MM-dd" },
            new(Guid.NewGuid(), TextControlKind.DropDown, "Priority") { Text = "m", Choices = [new("High", "h"), new("Medium", "m")] },
            new(Guid.NewGuid(), TextControlKind.ComboBox, "City") { Text = "Custom", Choices = [new("Shanghai", "sh")] },
            new(Guid.NewGuid(), TextControlKind.CheckBox, "Ready") { Checked = true },
            new(Guid.NewGuid(), TextControlKind.Picture, "Picture") { Picture = new(Guid.NewGuid(), asset.Id, 24, 16, AlternateText: "Evidence image") }
        };
        var paragraphs = items.Select(item => TextParagraph.Create(item.Title + " ")).ToImmutableArray();
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), paragraphs, new PageSetup()));
        for (int index = 0; index < items.Length; index++)
            Assert.True(WordSdk.SetContentControl(session, paragraphs[index].Id, items[index], paragraphs[index].Text.Length,
                items[index].Picture is null ? null : asset).Changed);

        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works })
        {
            using var output = new MemoryStream();
            await session.SaveCopyAsync(output, format);
            if (format == EngineFormat.Docx)
            {
                using var package = WordprocessingDocument.Open(new MemoryStream(output.ToArray()), false);
                Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2013).Validate(package));
                Assert.NotNull(package.MainDocumentPart!.GlossaryDocumentPart);
                Assert.Single(package.MainDocumentPart.ImageParts);
            }
            output.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(output, new WorksOpenOptions("forms" + DocumentStore.Extension(format)));
            Assert.Empty(reopened.Compatibility);
            var restored = WordSdk.GetDocument(reopened);
            var controls = restored.Paragraphs.SelectMany(paragraph => paragraph.Runs).Select(run => run.ContentControl).OfType<TextContentControl>().ToArray();
            Assert.Equal(items.Select(item => item.Kind), controls.Select(item => item.Kind));
            Assert.Equal(items.Select(item => item.Id), controls.Select(item => item.Id));
            Assert.True(controls[0].Required);
            Assert.Equal("Enter name", controls[0].Placeholder);
            Assert.Equal(TextControlLock.Control, controls[0].Lock);
            Assert.True(controls[1].RichRuns[0].Format.Bold);
            Assert.True(controls[1].RichRuns[1].Format.Italic);
            Assert.Equal(new DateOnly(2026, 11, 27), controls[2].Date);
            Assert.Equal("Medium", controls[3].DisplayText());
            Assert.Equal("Custom", controls[4].Text);
            Assert.True(controls[5].Checked);
            Assert.Equal(asset.Id, controls[6].Picture?.AssetId);
            Assert.Equal(items[0].Id, Assert.Single(WordSdk.GetUnfilledRequiredControls(reopened)).Id);
            Assert.True(WordSdk.SetContentControl(reopened, paragraphs[0].Id, controls[0] with { Text = "Visitor" }).Changed);
            Assert.Empty(WordSdk.GetUnfilledRequiredControls(reopened));
        }
    }

    [Fact]
    public async Task InspectedButUnmodeledCustomXmlPropertiesStillRequirePreservingTheSource()
    {
        var paragraph = TextParagraph.Create("Example");
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], new PageSetup()));
        WordSdk.SetCustomXmlItem(session, new(Guid.NewGuid(), "<form><value>sample</value></form>"));
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, EngineFormat.Docx);
        using (var package = new ZipArchive(output, ZipArchiveMode.Update, leaveOpen: true))
        {
            var part = package.GetEntry("customXml/itemProps1.xml")!;
            XElement properties;
            using (var input = part.Open()) properties = XElement.Load(input);
            properties.SetAttributeValue(properties.Name.Namespace + "itemID", "malformed");
            part.Delete();
            using var target = package.CreateEntry("customXml/itemProps1.xml").Open();
            properties.Save(target);
        }
        output.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(output, new WorksOpenOptions("unmodeled.docx"));
        Assert.Empty(WordSdk.GetDocument(reopened).CustomXmlItems);
        Assert.Contains(reopened.Compatibility, notice => notice.Code == "OOXML-PART" &&
            notice.Location == "customXml/itemProps1.xml" && notice.Impact == CompatibilityImpact.PotentialLoss);
    }

    [Fact]
    public async Task ScalarCustomXmlBindingsPropagateAndCommitAtomically()
    {
        Guid store = Guid.NewGuid();
        var binding = new TextControlBinding(store, "/f:form/f:name", "xmlns:f='urn:sample'");
        var first = TextParagraph.Create("Client ");
        var second = TextParagraph.Create("Repeat ");
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [first, second], new PageSetup()));
        WordSdk.SetCustomXmlItem(session, new(store, "<f:form xmlns:f='urn:sample'><f:name>Original</f:name></f:form>"));
        var control = new TextContentControl(Guid.NewGuid(), TextControlKind.PlainText, "Client") { Binding = binding, Text = "Original" };
        WordSdk.SetContentControl(session, first.Id, control, first.Text.Length);
        WordSdk.SetContentControl(session, second.Id, control with { Id = Guid.NewGuid() }, second.Text.Length);
        WordSdk.SetContentControl(session, first.Id, control with { Text = "Updated" });
        var updated = WordSdk.GetDocument(session);
        Assert.Equal("Updated", XElement.Parse(Assert.Single(updated.CustomXmlItems).Xml).Value);
        Assert.Equal("Updated", Assert.Single(updated.Paragraphs[1].Runs, run => run.ContentControl is not null).ContentControl!.Text);
        Assert.True(session.Undo());
        Assert.Contains("Original", Assert.Single(WordSdk.GetDocument(session).CustomXmlItems).Xml);
        Assert.True(session.Redo());
        using var native = new MemoryStream();
        await session.SaveCopyAsync(native, EngineFormat.Docx);
        using (var package = WordprocessingDocument.Open(new MemoryStream(native.ToArray()), false))
        {
            Assert.Single(package.MainDocumentPart!.CustomXmlParts);
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2013).Validate(package));
        }
        native.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(native, new WorksOpenOptions("binding.docx"));
        Assert.Empty(reopened.Compatibility);
        var restored = WordSdk.GetDocument(reopened);
        Assert.Equal(store, Assert.Single(restored.CustomXmlItems).Id);
        Assert.Equal(binding, Assert.Single(restored.Paragraphs[0].Runs, run => run.ContentControl is not null).ContentControl!.Binding);
    }

    [Fact]
    public async Task LocksSurviveAndPreventBothDirectAndGenericChanges()
    {
        var paragraph = TextParagraph.Create("Field ");
        var control = new TextContentControl(Guid.NewGuid(), TextControlKind.PlainText) { Text = "Fixed", Lock = TextControlLock.Both };
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], new PageSetup()));
        WordSdk.SetContentControl(session, paragraph.Id, control, paragraph.Text.Length);
        long revision = session.GetSnapshot().Revision;
        Assert.Throws<WorksSdkException>(() => WordSdk.SetContentControl(session, paragraph.Id, control with { Text = "Changed" }));
        Assert.Throws<WorksSdkException>(() => WordSdk.RemoveContentControl(session, paragraph.Id, control.Id));
        Assert.Throws<WorksSdkException>(() => session.ApplyCommands(new ApplyRequest(session.DocumentId, revision, Guid.NewGuid(), "edit",
            [new ReplaceParagraphs([paragraph])])));
        Assert.Equal(revision, session.GetSnapshot().Revision);
        WordSdk.SetContentControl(session, paragraph.Id, control with { Lock = TextControlLock.None });
        Assert.True(WordSdk.RemoveContentControl(session, paragraph.Id, control.Id).Changed);
    }

    [Fact]
    public async Task RepeatingSectionRetainsNativeStructureAndShowsCachedTextInFixedOutput()
    {
        var xml = new XElement(W + "sdt", new XElement(W + "sdtPr", new XElement(W + "id", new XAttribute(W + "val", 100)),
            new XElement(W15 + "repeatingSection")), new XElement(W + "sdtContent",
            new XElement(W + "sdt", new XElement(W + "sdtPr", new XElement(W15 + "repeatingSectionItem")),
                new XElement(W + "sdtContent", new XElement(W + "p", new XElement(W + "r", new XElement(W + "t", "Cached row")))))));
        var control = new TextContentControl(Guid.NewGuid(), TextControlKind.RepeatingSection) { Text = "Cached row", PreservedMarkup = xml.ToString(), Block = true };
        var paragraph = new TextParagraph(Guid.NewGuid(), [TextRun.FromContentControl(control)]);
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], new PageSetup()));
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, EngineFormat.Docx);
        output.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(output, new WorksOpenOptions("repeating.docx"));
        Assert.Contains(reopened.Compatibility, notice => notice.Code == "DOC-SDT-PRESERVED" && notice.Impact == CompatibilityImpact.Limited);
        var restored = Assert.Single(Assert.Single(WordSdk.GetDocument(reopened).Paragraphs).Runs).ContentControl!;
        Assert.Equal(TextControlKind.RepeatingSection, restored.Kind);
        Assert.True(restored.Block);
        var original = XElement.Parse(xml.ToString(System.Xml.Linq.SaveOptions.DisableFormatting));
        var preserved = XElement.Parse(restored.PreservedMarkup!);
        original.DescendantsAndSelf().Attributes().Where(attribute => attribute.IsNamespaceDeclaration).Remove();
        preserved.DescendantsAndSelf().Attributes().Where(attribute => attribute.IsNamespaceDeclaration).Remove();
        Assert.True(XNode.DeepEquals(original, preserved));
        var pdf = await DocumentOutput.RenderPdfAsync(reopened.GetSnapshot(), "Repeating section");
        using var result = PdfDocument.Open(pdf.Bytes);
        Assert.Equal("Cachedrow", string.Concat(result.GetPage(1).GetWords().Select(word => word.Text)));
    }
}
