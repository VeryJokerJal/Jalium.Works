using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class DocumentTemplateTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("works-library-").FullName;
    private string Mine => Path.Combine(_root, "personal");
    private string Team => Path.Combine(_root, "organization");
    private WorksTemplateLibrary Library => new(Mine, Team);

    [Fact]
    public async Task OrganizationCopiesPreserveStylesAndStartIndependentHistories()
    {
        var caption = new TextParagraph(Guid.NewGuid(),
            [new TextRun("{{客", new TextFormat("Noto Sans", Bold: true)), new TextRun("户}} · {{项目|年报}}")]);
        var tableCell = new TextTableCell(Guid.NewGuid(), [TextParagraph.Create("收件人 {{客户}}")]);
        var table = new TextTable(Guid.NewGuid(), caption.Id, [180], [new(Guid.NewGuid(), [tableCell])]);
        var source = new TextDocument(Guid.NewGuid(), [caption], new PageSetup()) { Tables = [table] };
        await using var author = WorksSdk.FromDocument(source);
        await new WorksTemplateLibrary(Team).PublishAsync(author, "客户.报告", 1);
        string file = Assert.Single(Directory.GetFiles(Team));
        byte[] original = await File.ReadAllBytesAsync(file);

        var id = Assert.Single(await Library.ListAsync(WorksTemplateScope.Organization));
        Assert.Equal("客户.报告", id.Title);
        var template = await Library.OpenAsync(id);
        Assert.Equal("Noto Sans", Assert.Single(template.Resources.Fonts));
        Assert.Equal(2, template.Fields.Single(field => field.Name == "客户").Occurrences);
        Assert.Throws<ArgumentException>(() => template.Create());
        Assert.Throws<ArgumentException>(() => template.Create(new Dictionary<string, string> { ["不存在"] = "值" }));
        await using var first = template.Create(new Dictionary<string, string> { ["客户"] = "北岸" });
        await using var other = template.Create(new Dictionary<string, string> { ["客户"] = "{{项目}}" });
        Assert.True(Text(first).Paragraphs[0].Runs[0].Format.Bold);
        Assert.Equal("收件人 北岸", Text(first).Tables[0].Rows[0].Cells[0].Paragraphs[0].Text);
        Assert.NotEqual(first.DocumentId, other.DocumentId);
        Assert.NotEqual(first.DocumentId, source.Id);
        Assert.Null(first.GetEditorSession().Path);
        Assert.False(first.GetEditorSession().CanUndo);
        Assert.True(first.IsDirty);
        first.ApplyCommands(new(first.DocumentId, 0, Guid.NewGuid(), "editor",
            [new ReplaceTextRanges([new(caption.Id, 0, "北岸", "海港")], "editor", DateTimeOffset.UtcNow)]));
        Assert.Equal("海港 · 年报", Text(first).Paragraphs[0].Text);
        Assert.Equal("{{项目}} · 年报", Text(other).Paragraphs[0].Text);
        Assert.Equal(0, other.GetSnapshot().Revision);
        Assert.Equal("{{客户}} · {{项目|年报}}", Text(author).Paragraphs[0].Text);
        Assert.Equal(original, await File.ReadAllBytesAsync(file));
        Assert.False(Directory.Exists(Mine));
    }

    [Fact]
    public async Task PublishingDoesNotSaveOrRebindAndVersionsDoNotOverwrite()
    {
        var library = Library;
        await using var original = Word("一");
        await using var edited = Word("二");
        var first = await library.PublishAsync(original, "周报", 1);
        var second = await library.PublishAsync(edited, "周报", 2);
        var conflict = await Assert.ThrowsAsync<WorksSdkException>(() => library.PublishAsync(edited, "周报", 1));
        Assert.Equal("REVISION_CONFLICT", conflict.Diagnostic.Code);
        Assert.Equal(new[] { second, first }, (await library.ListAsync(WorksTemplateScope.Personal)).ToArray());
        Assert.Null(original.SourceFormat);
        Assert.True(original.IsDirty);
        Assert.Equal(2, Directory.GetFiles(Mine).Length);
        var old = await library.OpenAsync(first);
        await using var fresh = (await library.OpenAsync(second)).Create();
        Assert.Equal("二", Text(fresh).Paragraphs[0].Text);
        File.Delete(Path.Combine(Mine, "周报.word.v1.jwork"));
        await using var pinned = old.Create();
        Assert.Equal("一", Text(pinned).Paragraphs[0].Text);
        await Assert.ThrowsAsync<WorksSdkException>(() => library.OpenAsync(first));
    }

    [Fact]
    public async Task WorkbookFieldsRemainLiteralWhileFormulasAndStylesSurvive()
    {
        var rich = new WorksheetRichText([new("{{部门}}", new WorksheetCharacterStyle(FontFamily: "Aptos", Bold: true))]);
        var style = new CellStyle(Bold: true);
        var sheet = Worksheet.Create("说明");
        sheet = sheet with { Cells = sheet.Cells.Add(new(0, 0), new Cell("", Style: style).WithRichText(rich))
            .Add(new(0, 1), new Cell("=\"{{不要替换}}\"")).Add(new(1, 0), new Cell("{{部门}}")) };
        await using var source = WorksSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var id = await Library.PublishAsync(source, "预算", 1);
        var template = await Library.OpenAsync(id);
        Assert.Equal("部门", Assert.Single(template.Fields).Name);
        Assert.Contains("Aptos", template.Resources.Fonts);
        await using var copy = template.Create(new Dictionary<string, string> { ["部门"] = "=1+2" });
        var cells = ((WorkbookDocument)copy.GetSnapshot().Document).Sheets[0].Cells;
        Assert.True(cells[new(0, 0)].Style!.Bold);
        Assert.True(cells[new(0, 0)].RichText!.Runs[0].Style!.Bold);
        Assert.Equal("=1+2", cells[new(0, 0)].Input);
        Assert.False(cells[new(0, 0)].IsFormula);
        Assert.False(cells[new(1, 0)].IsFormula);
        Assert.Equal("=\"{{不要替换}}\"", cells[new(0, 1)].Input);
    }

    [Fact]
    public async Task LockedWorksheetValuesCannotBeReplacedByTemplateInput()
    {
        var sheet = Worksheet.Create("签字");
        var locked = sheet with { Cells = sheet.Cells.Add(new(0, 0), new Cell("{{签字}}")), Protection = new WorksheetProtection() };
        await using var source = WorksSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [locked]));
        var model = await Library.OpenAsync(await Library.PublishAsync(source, "签字", 1));
        Assert.Throws<SpreadsheetProtectionException>(() => model.Create(new Dictionary<string, string> { ["签字"] = "测试" }));
        Assert.Equal("{{签字}}", ((WorkbookDocument)source.GetSnapshot().Document).Sheets[0].Cells[new(0, 0)].Input);
    }

    [Fact]
    public async Task ConcurrentPublicationsCommitOnlyOneCompleteVersion()
    {
        var library = Library;
        await using var source = Word("报告");
        async Task<bool> SaveAsync()
        {
            try { await library.PublishAsync(source, "周报", 1); return true; }
            catch (WorksSdkException ex) when (ex.Diagnostic.Code is "REVISION_CONFLICT" or "IO_FAILED") { return false; }
        }
        var results = await Task.WhenAll(SaveAsync(), SaveAsync());
        Assert.Equal(1, results.Count(saved => saved));
        var id = Assert.Single(await library.ListAsync(WorksTemplateScope.Personal));
        await using var copy = (await library.OpenAsync(id)).Create();
        Assert.Equal("报告", Text(copy).Paragraphs[0].Text);
        Assert.Single(Directory.GetFiles(Mine));
    }

    [Fact]
    public async Task PresentationUsesTheSameFieldsInShapesTablesAndNotes()
    {
        var logo = RasterAsset.Read(Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a5ioAAAAASUVORK5CYII="));
        var table = SlideTable.Create(2, 2, 400, 160).WithCell(0, 0, new SlideTableCell("{{客户}}"));
        var slide = new Slide(Guid.NewGuid(), null,
            [new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(20, 20, 400, 60))
                .WithRichText(SlideRichText.FromPlainText("{{客户}}计划")),
             new SlideObject(Guid.NewGuid(), SlideObjectKind.Table, new(20, 120, 400, 160)) { Table = table },
             new SlideObject(Guid.NewGuid(), SlideObjectKind.Image, new(810, 80, 64, 64), AssetId: logo.Id)], "致 {{客户}}");
        var deck = new PresentationDocument(Guid.NewGuid(), [slide]);
        await using var source = WorksSdk.FromDocument(deck with { Assets = deck.Assets.Add(logo.Id, logo) });
        var template = await Library.OpenAsync(await Library.PublishAsync(source, "会议", 1));
        Assert.Equal(3, Assert.Single(template.Fields).Occurrences);
        await using var copy = template.Create(new Dictionary<string, string> { ["客户"] = "首屿" });
        Assert.Equal(1, template.Resources.Pictures);
        var created = (PresentationDocument)copy.GetSnapshot().Document;
        Assert.Equal(logo.Bytes.ToArray(), created.Assets[logo.Id].Bytes.ToArray());
        var result = created.Slides[0];
        Assert.Equal("首屿计划", result.Objects[0].RichText!.PlainText);
        Assert.Equal("首屿", result.Objects[1].Table!.Rows[0].Cells[0].Text);
        Assert.Equal("致 首屿", result.Notes);
    }

    [Fact]
    public async Task SystemTemplatesCreateCoversAndNewSessionsWithoutDiskCaches()
    {
        var library = Library;
        var builtIn = await library.ListAsync(WorksTemplateScope.System);
        Assert.Equal(4, builtIn.Length);
        foreach (var id in builtIn)
        {
            var template = await library.OpenAsync(id);
            Assert.NotEmpty(template.Fields);
            await using var copy = template.Create(template.Fields.ToDictionary(f => f.Name, f => f.DefaultValue ?? "样例"));
            Assert.Equal(id.Kind, copy.Kind);
            using var png = new MemoryStream();
            var cover = await template.RenderCoverAsync(png);
            Assert.True(cover.PixelWidth > 0 && cover.PixelHeight > 0);
            Assert.True(png.ToArray().AsSpan().StartsWith(new byte[] { 137, 80, 78, 71 }));
        }
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public async Task RejectsMismatchesTraversalAndCancelledOrInvalidPublications()
    {
        var library = Library;
        await using var source = Word("报告");
        foreach (var title in new[] { "../别处", "..\\别处", "/文件夹", " ", "x:y" })
        {
            await Assert.ThrowsAsync<WorksSdkException>(() => library.PublishAsync(source, title, 1));
            await Assert.ThrowsAsync<WorksSdkException>(() =>
                library.OpenAsync(new WorksTemplateId(WorksTemplateScope.Organization, title, DocumentKind.Text, 1)));
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            library.PublishAsync(source, "报告", 1, new CancellationToken(true)));
        await using var invalid = Word("{{项目|甲}}{{项目|乙}}");
        await Assert.ThrowsAsync<WorksSdkException>(() => library.PublishAsync(invalid, "冲突", 1));
        Assert.Empty(Directory.GetFileSystemEntries(_root));
        await new WorksTemplateLibrary(Team).PublishAsync(source, "成员", 1);
        File.Move(Directory.GetFiles(Team).Single(), Path.Combine(Team, "成员.excel.v1.jwork"));
        await File.WriteAllTextAsync(Path.Combine(Team, "伪装.word.v3.jwork"), "plain text");
        await File.WriteAllTextAsync(Path.Combine(Team, "unrelated.jwork"), "");
        var items = await library.ListAsync(WorksTemplateScope.Organization);
        Assert.Equal(2, items.Length);
        foreach (var id in items)
            await Assert.ThrowsAsync<WorksSdkException>(() => library.OpenAsync(id));
        Assert.Empty(await new WorksTemplateLibrary(Mine).ListAsync(WorksTemplateScope.Organization));
    }

    private static WorksSession Word(string content) => WorksSdk.FromDocument(new TextDocument(Guid.NewGuid(),
        [TextParagraph.Create(content)], new PageSetup()));

    private static TextDocument Text(WorksSession session) => (TextDocument)session.GetSnapshot().Document;

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
