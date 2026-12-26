using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Server;

namespace Jalium.Works.Tests;

public sealed class OfficeSearchFieldTests
{
    [Fact]
    public void FormulaDisplayPolicyChangesWithSheetProtectionAndDoesNotMaskOtherCells()
    {
        var data = Worksheet.Create("计算");
        var hidden = new CellStyle { HiddenFormula = true };
        var sheet = data with
        {
            Protection = new(),
            Cells = data.Cells.Add(default, new("=2+2", Style: hidden))
                .Add(new(0, 1), new("=3+3")).Add(new(1, 0), new("公开的值", Style: hidden))
        };
        var book = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        var fields = new OfficeSearchFields(default);
        Assert.Equal(["计算", "=3+3", "公开的值"], fields.Project(book).Select(row => row.Text));
        Assert.False(fields.Incomplete);
        var unlocked = book with { Sheets = [sheet with { Protection = null }] };
        Assert.Equal(["计算", "=2+2", "=3+3", "公开的值"], new OfficeSearchFields(default).Project(unlocked).Select(row => row.Text));
    }

    [Fact]
    public void SheetRowColumnAndFilterVisibilityAlsoApplyToNotesAndThreads()
    {
        var data = Worksheet.Create("明细");
        var at = new CellAddress(1, 0);
        var sheet = data with
        {
            Cells = data.Cells.Add(at, new("公开内容")).Add(new(1, 1), new("公开"))
                .Add(new(2, 0), new("隐藏行")).Add(new(3, 0), new("已筛除")).Add(new(3, 1), new("延期"))
                .Add(new(1, 2), new("隐藏列")),
            ManuallyHiddenRows = [2], ManuallyHiddenColumns = [2],
            AutoFilter = new WorksheetFilter(new CellRange(default, new(3, 1)),
                [new WorksheetFilterColumn(1, new WorksheetValueFilter(["公开"], IncludeBlank: true))]),
            Notes = data.Notes.Add(at, new(Guid.NewGuid(), "甲", "公开备注"))
                .Add(new(3, 0), new(Guid.NewGuid(), "甲", "筛除备注")),
            CommentThreads = data.CommentThreads.Add(new(1, 1), Thread("公开评论"))
                .Add(new(2, 0), Thread("行内评论")).Add(new(1, 2), Thread("列内评论"))
        };
        var book = new WorkbookDocument(Guid.NewGuid(), [sheet,
            sheet with { Id = Guid.NewGuid(), Name = "隐藏", Visibility = WorksheetVisibility.Hidden },
            sheet with { Id = Guid.NewGuid(), Name = "深度隐藏", Visibility = WorksheetVisibility.VeryHidden }]);
        var fields = new OfficeSearchFields(default);
        var rows = fields.Project(book).ToArray();
        Assert.False(fields.Incomplete);
        Assert.Equal(["明细", "公开备注", "公开评论", "公开内容", "公开"], rows.Select(row => row.Text));
        Assert.All(rows, row => Assert.Equal(sheet.Id, row.Location.ContainerId ?? row.Location.TargetId));
        Assert.Equal(RemoteSearchLocationKind.WorksheetComment, rows[2].Location.Kind);

        static WorksheetCommentThread Thread(string body) => new(new(Guid.NewGuid(), Guid.NewGuid(), body));
    }

    [Fact]
    public void MixedHiddenParagraphsAndSpanningReviewAnchorsStayOutOfRemoteResults()
    {
        var intro = TextParagraph.Create("项目进度");
        var mixed = new TextParagraph(Guid.NewGuid(), [new("尾款"), new("说明", new() { Hidden = true })]);
        var last = TextParagraph.Create("下周计划");
        var document = new TextDocument(Guid.NewGuid(), [intro, mixed, last], new())
        {
            CommentThreads = [
                new(Guid.NewGuid(), new(intro.Id, 0, 2, "项目"), [new(Guid.NewGuid(), "甲", "公开意见")]),
                new(Guid.NewGuid(), new(intro.Id, 0, 0, "") { End = new(last.Id, 1) }, [new(Guid.NewGuid(), "乙", "跨段意见")])
            ],
            Notes = [
                new(Guid.NewGuid(), TextNoteKind.Footnote, intro.Id, 0, "公开脚注"),
                new(Guid.NewGuid(), TextNoteKind.Endnote, mixed.Id, 0, "隐藏尾注")
            ]
        };
        var rows = new OfficeSearchFields(default).Project(document).ToArray();
        Assert.Equal(["公开意见", "项目进度", "下周计划", "公开脚注"], rows.Select(row => row.Text));
        Assert.Equal(last.Id, rows[2].Location.TargetId);
    }

    [Fact]
    public void HiddenSlidesAndObjectsOmitTheirNotesAndDiscussions()
    {
        var title = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(12, 24, 300, 48), "进度");
        var extra = title with { Id = Guid.NewGuid(), Hidden = true, Text = "暂不发布" };
        var slide = DocumentFactory.CreateSlide() with { Objects = [title, extra], Notes = "讲者提示" };
        var hidden = DocumentFactory.CreateSlide() with { Hidden = true, Notes = "暂不发布的备注" };
        var deck = new PresentationDocument(Guid.NewGuid(), [slide, hidden])
        {
            CommentThreads = [Thread(slide.Id, title.Id, "标题意见"), Thread(slide.Id, null, "整页意见"),
                Thread(slide.Id, extra.Id, "隐藏意见"), Thread(hidden.Id, null, "隐藏页批注")]
        };
        var rows = new OfficeSearchFields(default).Project(deck).Where(row => row.Text.Length > 0);
        Assert.Equal(["标题意见", "整页意见", "进度", "讲者提示"], rows.Select(row => row.Text));

        static SlideCommentThread Thread(Guid slide, Guid? shape, string text) => new(Guid.NewGuid(),
            new(slide, shape, new(12, 25)), [new(Guid.NewGuid(), "甲", text)]);
    }

    [Fact]
    public void CancelledIndexDoesNotYieldPartialDocumentContent()
    {
        var job = new OfficeSearchFields(new CancellationToken(canceled: true));
        foreach (var kind in new[] { DocumentKind.Text, DocumentKind.Workbook, DocumentKind.Presentation })
            Assert.Throws<OperationCanceledException>(() => job.Project(DocumentSession.Create(kind).Snapshot.Document).ToArray());
    }
}
