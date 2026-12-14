using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordPackageFormatTests
{
    [Theory]
    [InlineData(WorksFormat.Docx, WordprocessingDocumentType.Document)]
    [InlineData(WorksFormat.Dotx, WordprocessingDocumentType.Template)]
    [InlineData(WorksFormat.Docm, WordprocessingDocumentType.MacroEnabledDocument)]
    [InlineData(WorksFormat.Dotm, WordprocessingDocumentType.MacroEnabledTemplate)]
    public async Task WritesAndRecognizesNativeFormatByMainPart(WorksFormat format, WordprocessingDocumentType type)
    {
        await using var session = WordSdk.FromDocument(Document());
        byte[] bytes = await Copy(session, format);
        using (var package = WordprocessingDocument.Open(new MemoryStream(bytes), false))
        {
            Assert.Equal(type, package.DocumentType);
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(package));
        }
        await using var opened = await WordSdk.OpenAsync(new MemoryStream(bytes), new("unspecified.data"));
        Assert.Equal(format, opened.SourceFormat);
        Assert.Equal(format, DocumentStore.FormatForPath("Document" + DocumentStore.Extension(format).ToUpperInvariant()));
        Assert.Equal(session.DocumentId, opened.DocumentId);
        Assert.Equal(bytes, await Copy(opened, format));
    }

    [Fact]
    public async Task MacroProjectAndSupplementSurviveEditsAndJworkWhileDerivedTemplateIsIndependent()
    {
        var project = Project();
        await using var seed = WordSdk.FromDocument(Document() with { VbaProject = project });
        byte[] bytes = await Copy(seed, WorksFormat.Dotm);
        using (var pkg = WordprocessingDocument.Open(new MemoryStream(bytes), false))
        {
            Assert.NotNull(pkg.MainDocumentPart?.VbaProjectPart?.VbaDataPart);
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(pkg));
        }
        await using var template = await WordSdk.OpenAsync(new MemoryStream(bytes), new("Source.dotm"));
        Assert.DoesNotContain(template.Compatibility, item => item.Impact == CompatibilityImpact.PotentialLoss);
        await using var instance = WordSdk.CreateFromTemplate(template);
        Assert.NotEqual(template.DocumentId, instance.DocumentId);
        Assert.Null(instance.SourceFormat);
        Assert.Null(WordSdk.GetDocument(instance).VbaProject);
        Assert.Contains(instance.Compatibility, notice => notice.Code == "DOC-TEMPLATE-VBA");
        Replace(instance, 7, "draft", "final");
        Assert.Equal("Budget draft review", WordSdk.GetDocument(template).Paragraphs[0].Text);
        Assert.Equal("Budget final review", WordSdk.GetDocument(instance).Paragraphs[0].Text);
        Assert.Equal(bytes, await Copy(template, WorksFormat.Dotm));

        Replace(template, 7, "draft", "approved");
        Assert.Contains(template.PreviewSave(WorksFormat.Dotm).Notices, notice => notice.Code == "DOC-PACKAGE-PRESERVED");
        foreach (var format in new[] { WorksFormat.Docm, WorksFormat.Dotm, WorksFormat.Works })
        {
            await using var opened = await WordSdk.OpenAsync(new MemoryStream(await Copy(template, format)), new("edited.data"));
            var result = WordSdk.GetDocument(opened);
            Assert.Equal("Budget approved review", result.Paragraphs[0].Text);
            Assert.NotNull(result.VbaProject);
            Assert.Equal(project.Bytes.ToArray(), result.VbaProject.Bytes.ToArray());
            Assert.Equal(project.SupplementalData.ToArray(), result.VbaProject.SupplementalData.ToArray());
        }

        foreach (var format in new[] { WorksFormat.Docx, WorksFormat.Dotx, WorksFormat.Text })
        {
            Assert.Contains(template.PreviewSave(format).Notices, notice => notice.Code == "EXPORT-DOC-VBA");
            using var destination = new MemoryStream();
            await Assert.ThrowsAsync<WorksSdkException>(() => template.SaveCopyAsync(destination, format));
            Assert.Equal(0, destination.Length);
        }
        using var plain = WordprocessingDocument.Open(new MemoryStream(await Copy(template, WorksFormat.Docx, allowLoss: true)), false);
        Assert.Null(plain.MainDocumentPart?.VbaProjectPart);
    }

    [Fact]
    public async Task PlainBodyReplacementPreservesNativePartBytesAndCanSaveAgain()
    {
        string file = Path.Combine(Path.GetTempPath(), $"works-word-{Guid.NewGuid():N}.docm");
        try
        {
            await using var seed = WordSdk.FromDocument(Document() with { VbaProject = Project() });
            byte[] bytes = await Copy(seed, WorksFormat.Docm);
            await File.WriteAllBytesAsync(file, bytes);
            using (var package = ZipFile.Open(file, ZipArchiveMode.Update))
            {
                using var opaque = package.CreateEntry("customXml/opaque.xml").Open();
                opaque.Write("<keep xmlns=\"urn:works:test\">opaque</keep>"u8);
            }
            var before = Parts(file);
            await using var edit = await WordSdk.OpenAsync(file);
            Assert.Contains(edit.Compatibility, item => item.Code == "OOXML-EMBEDDED");
            Guid paragraph = WordSdk.GetDocument(edit).Paragraphs[0].Id;
            Replace(edit, 3, "get dra", "GET re🧭");
            Assert.False(edit.PreviewSave(file).RequiresConfirmation);
            await edit.SaveAsync(file);
            var edited = WordSdk.GetDocument(edit).Paragraphs;
            var replacement = edited[0] with
            {
                Runs = TextFields.ReplaceRuns(edited[0], 0, "BudGET".Length, "季度"),
                Links = ImmutableCollectionsMarshal.AsImmutableArray(new ParagraphLink[0]),
                Bookmarks = ImmutableCollectionsMarshal.AsImmutableArray(new ParagraphBookmark[0]),
                Fields = ImmutableCollectionsMarshal.AsImmutableArray(new TextField[0])
            };
            Apply(edit, new ReplaceParagraphs(edited.SetItem(0, replacement), UseSuppliedFields: true, UseSuppliedNavigation: true));
            Assert.Contains(edit.PreviewSave(file).Notices, item => item.Code == "DOC-PACKAGE-PRESERVED");
            await edit.SaveAsync(file);

            var after = Parts(file);
            Assert.Equal(before.Keys.Order(), after.Keys.Order());
            foreach (var part in after)
                if (part.Key is not ("word/document.xml" or "jalium/identities.xml")) Assert.Equal(before[part.Key], part.Value);
            await using var reopened = await WordSdk.OpenAsync(file);
            var body = WordSdk.GetDocument(reopened).Paragraphs[0];
            Assert.Equal(paragraph, body.Id);
            Assert.Equal("季度 re🧭ft review", body.Text);
            Assert.True(body.Runs[0].Format.Bold);
            Assert.True(body.Runs[^1].Format.Italic);

            Apply(reopened, new SetTextSectionBreak(new(body.Id)));
            Assert.True(reopened.PreviewSave(file).RequiresConfirmation);
            var current = await File.ReadAllBytesAsync(file);
            await Assert.ThrowsAsync<WorksSdkException>(() => reopened.SaveAsync(file));
            Assert.Equal(current, await File.ReadAllBytesAsync(file));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task PastedFigureAndChartUseTheOriginalMacroPackageAndKeepLaterParagraphEdits()
    {
        string file = Path.Combine(Path.GetTempPath(), $"works-word-object-paste-{Guid.NewGuid():N}.docm");
        var title = TextParagraph.Create("Delivery review");
        var tail = TextParagraph.Create("End of the review");
        var originalFigure = new TextFigureNode(Guid.NewGuid(), TextFigureKind.Rectangle, new(0, 0, 120, 54),
            "Source drawing", Fill: "#E5E9F5", Text: "Existing note");
        const string mainPart = "word/document.xml";
        const string relations = "word/_rels/document.xml.rels";
        const string foreignPart = "customXml/review-metadata.xml";
        XNamespace wp = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
        try
        {
            await using (var initial = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [title, tail], new())
            {
                VbaProject = Project(),
                Figures = [new(title.Id, new(), originalFigure)]
            }))
                await File.WriteAllBytesAsync(file, await Copy(initial, WorksFormat.Docm));
            using (var zip = ZipFile.Open(file, ZipArchiveMode.Update))
            using (var stream = zip.CreateEntry(foreignPart).Open())
                stream.Write("<review xmlns=\"urn:example:retained\">preserve the original review</review>"u8);
            var original = Parts(file);
            var drawing = ReadXml(original[mainPart]).Descendants(wp + "anchor").Single();
            await using var session = await WordSdk.OpenAsync(file);
            var figure = WordSdk.PreviewPasteShape(session, title.Id, new(new(Guid.NewGuid(), TextFigureKind.Ellipse,
                new(0, 0, 72, 58), "Milestone", Fill: "#7359C8", Text: "里程碑"), []));
            Assert.True(WordSdk.PasteShape(session, figure, WorksPasteFormatting.KeepSource).Changed);
            var addedParagraph = TextParagraph.Create("Results");
            Apply(session, new ReplaceParagraphs(WordSdk.GetDocument(session).Paragraphs.Insert(1, addedParagraph)));
            var chart = new SlideChart(WorksheetChartKind.Column, "Delivery totals", ["Pilot", "Launch"],
                [new("Completed", [19, 34], "#7257BD")]);
            var chartPreview = WordSdk.PreviewPasteChart(session, addedParagraph.Id, new(chart, 340, 202, "Delivery chart", []));
            Assert.True(WordSdk.PasteChart(session, chartPreview, WorksPasteFormatting.KeepSource).Changed);
            AssertNativeSave(session, file);
            Assert.True((await session.SaveAsync(file)).SourceCommitted);
            var first = Parts(file);
            foreach (var (name, bytes) in original)
                if (name is not (mainPart or relations or "[Content_Types].xml" or "jalium/identities.xml"))
                    Assert.Equal(bytes, first[name]);
            var savedRelationships = ReadXml(first[relations]).Elements().ToArray();
            foreach (var prior in ReadXml(original[relations]).Elements())
                Assert.Contains(savedRelationships, candidate => XNode.DeepEquals(candidate, prior));
            Assert.True(XNode.DeepEquals(drawing, ReadXml(first[mainPart]).Descendants(wp + "anchor").First()));
            string embedded = Assert.Single(first.Keys, key => key == $"word/embeddings/works-chart-{chartPreview.FigureId:N}.xlsx");
            await using (var workbook = await ExcelSdk.OpenAsync(new MemoryStream(first[embedded]), new("chart-data.xlsx")))
                Assert.Equal("34", ExcelSdk.GetDocument(workbook).Sheets[0].Cells[new(2, 1)].Input);
            using (var package = WordprocessingDocument.Open(file, false))
                Assert.Single(package.MainDocumentPart!.ChartParts);

            Replace(session, 0, "Delivery", "Launch");
            var body = WordSdk.GetDocument(session).Paragraphs;
            Apply(session, new ReplaceParagraphs(body.Replace(addedParagraph, addedParagraph with { Runs = [new("Confirmed results")] })));
            AssertNativeSave(session, file);
            await session.SaveAsync(file);
            var saved = Parts(file);
            foreach (var (name, bytes) in first)
                if (name != mainPart) Assert.Equal(bytes, saved[name]);
            await using var reopened = await WordSdk.OpenAsync(file);
            var loaded = WordSdk.GetDocument(reopened);
            Assert.Equal(["Launch review", "Confirmed results", "End of the review"], loaded.Paragraphs.Select(paragraph => paragraph.Text));
            Assert.Equal([originalFigure.Id, figure.Shape.Id, chartPreview.FigureId], loaded.Figures.Select(item => item.Root.Id));
            Assert.Equal(title.Id, loaded.Figures[1].AnchorParagraphId);
            Assert.Equal("里程碑", loaded.Figures[1].Root.Text);
            Assert.Equal(addedParagraph.Id, loaded.Figures[2].AnchorParagraphId);
            Assert.True(chart.HasSameData(loaded.Figures[2].Root.Chart));
            Assert.Equal(original[foreignPart], saved[foreignPart]);
        }
        finally { File.Delete(file); }

        static XElement ReadXml(byte[] bytes) => XElement.Load(new MemoryStream(bytes), LoadOptions.PreserveWhitespace);
    }

    [Fact]
    public async Task BodyParagraphEditsPreserveTheOriginalPackageAndRebaseSubsequentSaves()
    {
        string file = Path.Combine(Path.GetTempPath(), $"works-word-paragraphs-{Guid.NewGuid():N}.docm");
        try
        {
            var document = Document();
            var opening = document.Paragraphs[0];
            var left = TextParagraph.Create("First half ");
            var right = new TextParagraph(Guid.NewGuid(), [new("second half", new TextFormat(Italic: true))]);
            var sectionEnd = TextParagraph.Create("End of section");
            var tableAnchor = TextParagraph.Create("Project register");
            var cell = new TextTableCell(Guid.NewGuid(), [TextParagraph.Create("Open")]);
            var table = new TextTable(Guid.NewGuid(), tableAnchor.Id, [95], [new(Guid.NewGuid(), [cell])]);
            await using var seed = WordSdk.FromDocument(document with
            {
                Paragraphs = [opening, left, right, sectionEnd, tableAnchor],
                SectionBreaks = [new(sectionEnd.Id, TextSectionStart.NextPage)],
                Tables = [table],
                VbaProject = Project()
            });
            await File.WriteAllBytesAsync(file, await Copy(seed, WorksFormat.Docm));
            using (var package = ZipFile.Open(file, ZipArchiveMode.Update))
            {
                using var part = package.CreateEntry("customXml/paragraph-metadata.xml").Open();
                part.Write("<record xmlns=\"urn:works:test\">Original metadata</record>"u8);
            }
            var original = Parts(file);
            await using var session = await WordSdk.OpenAsync(file);
            var loaded = WordSdk.GetDocument(session);
            var first = loaded.Paragraphs[0];
            var splitOff = new TextParagraph(Guid.NewGuid(), [first.Runs[^1]]);
            var lead = TextParagraph.Create("Opening note");
            var closing = TextParagraph.Create("Next\tstep");
            Apply(session, new ReplaceParagraphs(
            [
                lead, first with { Runs = first.Runs.RemoveAt(first.Runs.Length - 1) }, splitOff,
                loaded.Paragraphs[1] with { Runs = loaded.Paragraphs[1].Runs.AddRange(loaded.Paragraphs[2].Runs) },
                loaded.Paragraphs[3], loaded.Paragraphs[4], closing
            ]));
            AssertNativeSave(session, file);
            await session.SaveAsync(file);

            var afterFirstSave = WordSdk.GetDocument(session).Paragraphs;
            Apply(session, new ReplaceParagraphs(afterFirstSave.SetItem(afterFirstSave.Length - 1, closing with { Runs = [new("Next\taction")] })));
            Assert.True(WordSdk.SetTableCellText(session, table.Id, new(0, 0), "Closed").Changed);
            AssertNativeSave(session, file);
            await session.SaveAsync(file);

            await using var reopened = await WordSdk.OpenAsync(file);
            var result = WordSdk.GetDocument(reopened);
            Assert.Equal(new[] { lead.Id, opening.Id, splitOff.Id, left.Id, sectionEnd.Id, tableAnchor.Id, closing.Id },
                result.Paragraphs.Select(paragraph => paragraph.Id));
            Assert.Equal(new[] { "Opening note", "Budget draft", " review", "First half second half", "End of section", "Project register", "Next\taction" },
                result.Paragraphs.Select(paragraph => paragraph.Text));
            Assert.True(result.Paragraphs[1].Runs[0].Format.Bold);
            Assert.True(result.Paragraphs[2].Runs[0].Format.Italic);
            Assert.True(result.Paragraphs[3].Runs[^1].Format.Italic);
            Assert.Equal(sectionEnd.Id, Assert.Single(result.SectionBreaks).AfterParagraphId);
            var restoredTable = Assert.Single(result.Tables);
            Assert.Equal(tableAnchor.Id, restoredTable.AfterParagraphId);
            Assert.Equal(cell.Id, restoredTable.Rows[0].Cells[0].Id);
            Assert.Equal("Closed", restoredTable.Rows[0].Cells[0].Paragraphs[0].Text);
            var saved = Parts(file);
            Assert.Equal(original.Keys.Order(), saved.Keys.Order());
            foreach (var part in original)
                if (part.Key is not ("word/document.xml" or "jalium/identities.xml")) Assert.Equal(part.Value, saved[part.Key]);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task TableCellEditsKeepNativeMergesNestedAnchorsAndOpaqueParts()
    {
        string file = Path.Combine(Path.GetTempPath(), $"works-word-table-{Guid.NewGuid():N}.docm");
        try
        {
            var document = Document();
            var merged = TextParagraph.Create("Merged draft");
            var host = TextParagraph.Create("Nested host");
            var originalBlank = TextTableCell.Create();
            var clear = TextParagraph.Create("Clear this");
            var container = new TextTableCell(Guid.NewGuid(), [host]);
            var outer = new TextTable(Guid.NewGuid(), document.Paragraphs[0].Id, [90, 160],
            [
                new(Guid.NewGuid(), [new(Guid.NewGuid(), [merged]), container], true),
                new(Guid.NewGuid(), [TextTableCell.Create(), originalBlank])
            ]) { VerticalMerges = [new(new(0, 0), new(1, 0))] };
            var nested = new TextTable(Guid.NewGuid(), host.Id, [110],
                [new(Guid.NewGuid(), [new(Guid.NewGuid(), [clear])])]) { ParentCellId = container.Id };
            await using var seed = WordSdk.FromDocument(document with { Tables = [outer, nested], VbaProject = Project() });
            await File.WriteAllBytesAsync(file, await Copy(seed, WorksFormat.Docm));
            using (var package = ZipFile.Open(file, ZipArchiveMode.Update))
            {
                using var opaque = package.CreateEntry("customXml/table-metadata.xml").Open();
                opaque.Write("<tableMetadata xmlns=\"urn:works:test\">Keep the source XML</tableMetadata>"u8);
            }
            var before = Parts(file);

            await using var session = await WordSdk.OpenAsync(file);
            Assert.True(WordSdk.SetTableCellText(session, outer.Id, new(1, 0), "Merged approved").Changed);
            Assert.True(WordSdk.SetTableCellText(session, outer.Id, new(1, 1), "Backlog").Changed);
            Assert.True(WordSdk.SetTableCellText(session, nested.Id, new(0, 0), "").Changed);
            AssertNativeSave(session, file);
            await session.SaveAsync(file);

            await using var second = await WordSdk.OpenAsync(file);
            var cleared = WordSdk.GetDocument(second).Tables.Single(table => table.Id == nested.Id).Rows[0].Cells[0].Paragraphs[0];
            Assert.Equal(clear.Id, cleared.Id);
            Assert.Empty(cleared.Text);
            Assert.True(WordSdk.SetTableCellText(second, nested.Id, new(0, 0), "Ready for review").Changed);
            AssertNativeSave(second, file);
            await second.SaveAsync(file);

            var after = Parts(file);
            Assert.Equal(before.Keys.Order(), after.Keys.Order());
            foreach (var part in before)
                if (part.Key is not ("word/document.xml" or "jalium/identities.xml")) Assert.Equal(part.Value, after[part.Key]);
            await using var reopened = await WordSdk.OpenAsync(file);
            var tables = WordSdk.GetDocument(reopened).Tables;
            Assert.Equal(outer.VerticalMerges.ToArray(), tables[0].VerticalMerges.ToArray());
            Assert.Equal(merged.Id, tables[0].Rows[0].Cells[0].Paragraphs[0].Id);
            Assert.Equal("Merged approved", tables[0].Rows[0].Cells[0].Paragraphs[0].Text);
            Assert.Equal(originalBlank.Paragraphs[0].Id, tables[0].Rows[1].Cells[1].Paragraphs[0].Id);
            Assert.Equal("Backlog", tables[0].Rows[1].Cells[1].Paragraphs[0].Text);
            Assert.Equal(container.Id, tables[1].ParentCellId);
            Assert.Equal(host.Id, tables[1].AfterParagraphId);
            Assert.Equal("Ready for review", tables[1].Rows[0].Cells[0].Paragraphs[0].Text);

            Assert.True(WordSdk.SetTableCellText(reopened, nested.Id, new(0, 0), "A new\nparagraph").Changed);
            Assert.True(reopened.PreviewSave(file).RequiresConfirmation);
            Assert.DoesNotContain(reopened.PreviewSave(file).Notices, notice => notice.Code == "DOC-PACKAGE-PRESERVED");
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task EastAsianTypographyPatchesOnlyItsParagraphPropertiesOrDocumentSetting()
    {
        const string bodyPart = "word/document.xml", settingsPart = "word/settings.xml";
        const string opaquePart = "customXml/east-asian-proof.xml";
        string file = Path.Combine(Path.GetTempPath(), $"works-word-east-asian-{Guid.NewGuid():N}.docx");
        try
        {
            var document = Document();
            var first = document.Paragraphs[0] with
            {
                Typography = new(UseKinsoku: true, SpaceLatin: false) { SnapToGrid = false },
                Layout = new(LeftIndent: 12)
            };
            var second = TextParagraph.Create("原有段落A2") with { Typography = new(SpaceDigits: false) };
            await using var seed = WordSdk.FromDocument(document with
            {
                Paragraphs = [first, second],
                PunctuationCompression = TextPunctuationCompression.Punctuation,
                HeaderFooter = new PageHeaderFooter(EvenHeader: new RunningPageText("Even"), DifferentEvenPages: true)
            });
            await File.WriteAllBytesAsync(file, await Copy(seed, WorksFormat.Docx));
            using (var package = ZipFile.Open(file, ZipArchiveMode.Update))
            {
                var entry = package.GetEntry(bodyPart)!;
                XDocument native;
                using (var input = entry.Open()) native = XDocument.Load(input);
                var properties = FirstParagraphProperties(native);
                var ns = properties.Name.Namespace;
                properties.Add(new XElement(ns + "contextualSpacing", new XAttribute(ns + "val", "1")));
                entry.Delete();
                using (var updatedBody = package.CreateEntry(bodyPart).Open()) native.Save(updatedBody);
                using var opaque = package.CreateEntry(opaquePart).Open();
                opaque.Write("<metadata xmlns=\"urn:works:tests\">Keep the source part</metadata>"u8);
            }
            var original = Parts(file);

            await using var session = await WordSdk.OpenAsync(file);
            Assert.Equal(WorksFormat.Docx, session.SourceFormat);
            var paragraphId = WordSdk.GetDocument(session).Paragraphs[0].Id;
            Assert.True(WordSdk.SetEastAsianTypography(session, [paragraphId], useKinsoku: TextTypographyChange.Disabled,
                spaceLatin: TextTypographyChange.Default, spaceDigits: TextTypographyChange.Enabled).Changed);
            AssertNativeSave(session, file);
            await session.SaveAsync(file);

            var paragraphSave = Parts(file);
            AssertPartsUnchangedExcept(original, paragraphSave, bodyPart);
            var originalBody = Xml(original[bodyPart]);
            var editedBody = Xml(paragraphSave[bodyPart]);
            var originalProperties = FirstParagraphProperties(originalBody);
            var editedProperties = FirstParagraphProperties(editedBody);
            var word = originalProperties.Name.Namespace;
            Assert.Equal("0", (string?)editedProperties.Element(word + "kinsoku")?.Attribute(word + "val"));
            Assert.Null(editedProperties.Element(word + "autoSpaceDE"));
            Assert.Equal("1", (string?)editedProperties.Element(word + "autoSpaceDN")?.Attribute(word + "val"));
            foreach (var name in new[] { "kinsoku", "autoSpaceDE", "autoSpaceDN" })
            {
                originalProperties.Element(word + name)?.Remove();
                editedProperties.Element(word + name)?.Remove();
            }
            Assert.True(XNode.DeepEquals(originalBody, editedBody), "The in-place paragraph edit replaced unrelated native markup.");

            Assert.True(WordSdk.SetEastAsianTypography(session, [],
                punctuationCompression: TextPunctuationCompressionChange.None).Changed);
            AssertNativeSave(session, file);
            await session.SaveAsync(file);

            var compressionSave = Parts(file);
            AssertPartsUnchangedExcept(paragraphSave, compressionSave, settingsPart);
            var originalSettings = Xml(paragraphSave[settingsPart]);
            var editedSettings = Xml(compressionSave[settingsPart]);
            Assert.Equal("doNotCompress", (string?)editedSettings.Root!.Element(word + "characterSpacingControl")?.Attribute(word + "val"));
            originalSettings.Root!.Element(word + "characterSpacingControl")!.Remove();
            editedSettings.Root!.Element(word + "characterSpacingControl")!.Remove();
            Assert.True(XNode.DeepEquals(originalSettings, editedSettings), "Changing punctuation compression replaced unrelated Word settings.");

            using (var native = WordprocessingDocument.Open(file, false))
            {
                Assert.Equal(WordprocessingDocumentType.Document, native.DocumentType);
                Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(native));
            }
            await using var reopened = await WordSdk.OpenAsync(file);
            var restored = WordSdk.GetDocument(reopened);
            Assert.Equal(new TextTypography(UseKinsoku: false, SpaceDigits: true) { SnapToGrid = false }, restored.Paragraphs[0].Typography);
            Assert.Equal(second.Typography, restored.Paragraphs[1].Typography);
            Assert.Equal(TextPunctuationCompression.None, restored.PunctuationCompression);
        }
        finally { File.Delete(file); }

        static XElement FirstParagraphProperties(XDocument native)
        {
            var root = native.Root!;
            var ns = root.Name.Namespace;
            return root.Element(ns + "body")!.Elements(ns + "p").First().Element(ns + "pPr")!;
        }

        static XDocument Xml(byte[] bytes)
        {
            using var input = new MemoryStream(bytes);
            return XDocument.Load(input);
        }

        static void AssertPartsUnchangedExcept(Dictionary<string, byte[]> before, Dictionary<string, byte[]> after, string updated)
        {
            Assert.Equal(before.Keys.Order(), after.Keys.Order());
            foreach (var (name, bytes) in before)
                if (name != updated && name != "jalium/identities.xml") Assert.Equal(bytes, after[name]);
        }
    }

    private static void AssertNativeSave(WorksSession session, string path)
    {
        var preview = session.PreviewSave(path);
        Assert.DoesNotContain(preview.Notices, item => item.Impact == CompatibilityImpact.PotentialLoss);
        Assert.Contains(preview.Notices, item => item.Code == "DOC-PACKAGE-PRESERVED");
    }

    private static TextDocument Document() => new(Guid.NewGuid(),
        [new(Guid.NewGuid(), [new("Budget ", new TextFormat(Bold: true)), new("draft", new TextFormat(Bold: true)),
            new(" review", new TextFormat(Italic: true))])], new PageSetup());

    private static WordVbaProject Project() => new([.. WorkbookPackageFormatTests.OpaqueProject()],
        [.. "<vbaSuppData xmlns=\"http://schemas.microsoft.com/office/word/2006/wordml\"/>"u8]);

    private static void Replace(WorksSession session, int offset, string expected, string replacement) =>
        Apply(session, new ReplaceTextRanges([new(WordSdk.GetDocument(session).Paragraphs[0].Id, offset, expected, replacement)],
            "Test author", DateTimeOffset.UnixEpoch));

    private static void Apply(WorksSession session, DocumentEdit edit) =>
        Assert.True(session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision,
            Guid.NewGuid(), "word-package-test", [edit])).Changed);

    private static async Task<byte[]> Copy(WorksSession session, WorksFormat format, bool allowLoss = false)
    {
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, format, allowLoss);
        return output.ToArray();
    }

    private static Dictionary<string, byte[]> Parts(string file)
    {
        using var zip = ZipFile.OpenRead(file);
        return zip.Entries.ToDictionary(item => item.FullName, item =>
        {
            using var stream = item.Open();
            using var output = new MemoryStream();
            stream.CopyTo(output);
            return output.ToArray();
        }, StringComparer.Ordinal);
    }
}
