using System.Collections.Immutable;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordMailMergeTests
{
    [Fact]
    public async Task PreviewAndBatchMatchAndKeepTheTemplateAndIndependentFormBindings()
    {
        string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string csv = Path.Combine(directory, "recipients.csv");
            await File.WriteAllTextAsync(csv, "Name,Postal,Group\n\"Chen, Maya\",00192,North\nOmar,00282,South\nMalformed,00001,South,unexpected\n");
            var data = (await WordSdk.ReadMailMergeSourceAsync(csv)) with { GroupBy = "Group" };
            Assert.Equal("00192", data.Rows[0].Values[1]);
            Assert.Equal(4, Assert.Single(data.Rows[2].Problems).SourceRow);
            var identity = TextParagraph.Create("Recipient ");
            var rule = TextParagraph.Create("Route ");
            var form = TextParagraph.Create("Acknowledged ");
            await using var document = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [identity, rule, form], new PageSetup()));
            Guid store = Guid.NewGuid();
            WordSdk.SetCustomXmlItem(document, new(store, "<form><signed>Signature</signed></form>"));
            var control = new TextContentControl(Guid.NewGuid(), TextControlKind.PlainText, "Signature")
            { Text = "Signature", Binding = new(store, "/form/signed") };
            WordSdk.SetContentControl(document, form.Id, control, form.Text.Length);
            WordSdk.BindMailMergeSource(document, data);
            WordSdk.InsertMailMergeField(document, identity.Id, identity.Text.Length, new("Name"));
            WordSdk.InsertMailMergeField(document, rule.Id, rule.Text.Length,
                new("Group", new(WordMergeTest.Equal, "North", "Dock A", "Dock B")));
            WordSdk.InsertMailMergeField(document, rule.Id, WordSdk.GetDocument(document).Paragraphs[1].Text.Length, new("Postal"));
            var frozen = document.GetSnapshot();

            foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works })
            {
                using var archive = new MemoryStream();
                await document.SaveCopyAsync(archive, format);
                if (format == EngineFormat.Docx)
                {
                    using var native = WordprocessingDocument.Open(new MemoryStream(archive.ToArray()), false);
                    Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2013).Validate(native));
                }
                archive.Position = 0;
                await using var source = await WordSdk.OpenAsync(archive, new WorksOpenOptions("template" + DocumentStore.Extension(format)));
                Assert.Equal("Group", WordSdk.GetMailMergeSource(source)?.GroupBy);
                Assert.Equal(3, WordSdk.GetFields(source).Length);
                Assert.Single(WordSdk.GetFields(source).Single(field => field.Field.Definition.Code.TrimStart().StartsWith("IF ")).Field.Definition.Arguments);
                var preview = WordSdk.PreviewMailMerge(source, 2);
                Assert.Empty(preview.Problems);
                Assert.Equal("Recipient Chen, Maya", preview.Document!.Paragraphs[0].Text);
                Assert.Equal("Route Dock A00192", preview.Document.Paragraphs[1].Text);
                var result = await WordSdk.ExportMailMergeAsync(source, Path.Combine(directory, format.ToString()), format);
                Assert.Equal(["North", "South"], result.Files.Select(file => file.Group));
                Assert.NotEqual(Path.GetDirectoryName(result.Files[0].Path), Path.GetDirectoryName(result.Files[1].Path));
                Assert.Equal(4, Assert.Single(result.Problems).SourceRow);
                await using var merged = await WordSdk.OpenAsync(result.Files[0].Path);
                Assert.NotEqual(source.DocumentId, merged.DocumentId);
                Assert.Equal(preview.Document.Paragraphs.Select(item => item.Text), WordSdk.GetDocument(merged).Paragraphs.Select(item => item.Text));
                Assert.Null(WordSdk.GetMailMergeSource(merged));
                Assert.Empty(WordSdk.GetFields(merged));
                Assert.Equal(store, Assert.Single(WordSdk.GetDocument(merged).CustomXmlItems).Id);
                Assert.Equal("Signature", WordSdk.GetDocument(merged).Paragraphs[2].Runs.Single(run => run.ContentControl is not null).ContentControl!.Text);
                var retry = await WordSdk.ExportMailMergeAsync(source, Path.Combine(directory, format.ToString()), format);
                Assert.Empty(retry.Files);
                Assert.Equal(2, retry.Problems.Count(problem => problem.Code == "MERGE_OUTPUT_EXISTS"));
                var layout = format == EngineFormat.Docx ? WordMergePageLayout.EnvelopeNumberTen : WordMergePageLayout.LabelFourBySix;
                WordSdk.BindMailMergeSource(source, data with { PageLayout = layout });
                var media = WordSdk.PreviewMailMerge(source, 2).Document!;
                Assert.Equal(format == EngineFormat.Docx ? (684d, 297d) : (288d, 432d), (media.Page.Width, media.Page.Height));
                var sized = await WordSdk.ExportMailMergeAsync(source, Path.Combine(directory, layout.ToString()), format);
                await using var sheet = await WordSdk.OpenAsync(sized.Files[0].Path);
                Assert.Equal(media.Page, WordSdk.GetDocument(sheet).Page);
            }
            Assert.Equal(frozen, document.GetSnapshot());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task WorksheetSelectionUsesFormattedValuesAndReportsCellErrorsBySourceRow()
    {
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.xlsx");
        try
        {
            var tab = Worksheet.Create("Recipients");
            tab = tab with
            {
                Cells = new Dictionary<CellAddress, Cell>
                {
                    [new(0, 0)] = new("Name", CellValueKind.Text),
                    [new(0, 1)] = new("Total", CellValueKind.Text),
                    [new(1, 0)] = new("Maya", CellValueKind.Text),
                    [new(1, 1)] = new("=2*6", Style: new CellStyle(NumberFormat: CellNumberFormat.Decimal)),
                    [new(3, 0)] = new("Bad", CellValueKind.Text),
                    [new(3, 1)] = new("=1/0")
                }.ToImmutableDictionary()
            };
            await using var workbook = WorksSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [Worksheet.Create("Intro"), tab]));
            await workbook.SaveAsync(path);
            var data = await WordSdk.ReadMailMergeSourceAsync(path, "Recipients");
            Assert.Equal([2, 4], data.Rows.Select(row => row.SourceRow));
            Assert.Equal("12.00", data.Rows[0].Values[1]);
            var failure = Assert.Single(data.Rows[1].Problems);
            Assert.Equal((4, "Total", "MERGE_SOURCE_CELL"), (failure.SourceRow, failure.Column, failure.Code));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task MissingColumnsAndExternalNativeFieldRulesAreNeverSilentlyMerged()
    {
        var paragraph = TextParagraph.Create("Sample");
        var data = new WordMergeSource("data.csv", null, ["Name"], [new(2, ["Maya"])]);
        await using var absent = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], new PageSetup()));
        WordSdk.BindMailMergeSource(absent, data);
        WordSdk.InsertMailMergeField(absent, paragraph.Id, 6, new("Postal"));
        var result = WordSdk.PreviewMailMerge(absent, 2);
        Assert.Null(result.Document);
        Assert.Equal("Postal", Assert.Single(result.Problems).Column);

        var unsafeCode = paragraph with { Fields = [new(Guid.NewGuid(), 0, 6, new(" DDEAUTO \"untrusted\" "))] };
        await using var external = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [unsafeCode], new PageSetup()));
        WordSdk.BindMailMergeSource(external, data);
        Assert.Throws<InvalidDataException>(() => WordSdk.PreviewMailMerge(external, 2));
    }
}
