using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

internal static class WorksSystemTemplates
{
    internal static readonly ImmutableArray<WorksTemplateId> Items =
    [
        new(WorksTemplateScope.System, "项目交付简报", DocumentKind.Text, 1),
        new(WorksTemplateScope.System, "会议纪要", DocumentKind.Text, 1),
        new(WorksTemplateScope.System, "年度经营预算", DocumentKind.Workbook, 1),
        new(WorksTemplateScope.System, "品牌方案评审", DocumentKind.Presentation, 1)
    ];

    internal static OfficeDocument Load(WorksTemplateId id) => Items.IndexOf(id) switch
    {
        0 => Brief(template: true),
        1 => Meeting(),
        2 => Budget(template: true),
        3 => Proposal(template: true),
        _ => throw new FileNotFoundException("没有找到该系统模板。")
    };

    internal static TextDocument Brief(bool template = false) => new(Guid.NewGuid(),
    [
        TextParagraph.Create(template ? "{{项目名称|项目}}交付简报" : "项目交付简报", ParagraphRole.Title),
        new(Guid.NewGuid(), [new TextRun(template ? "{{团队|北岸工作室}}  /  交付与复盘" : "北岸工作室  /  交付与复盘", new TextFormat(Color: "#226349", Bold: true))]),
        TextParagraph.Create("本次交付", ParagraphRole.Heading),
        TextParagraph.Create("本阶段完成工作区设计、文档示例与首轮可用性检查。交付件包括设计规范、可运行的工作流和验收记录，供产品、工程与支持团队共同复核。"),
        TextParagraph.Create("验收重点", ParagraphRole.Heading),
        TextParagraph.Create("• 验证新建、编辑、保存与重新打开的完整流程。"),
        TextParagraph.Create("• 检查键盘导航、中文输入和页面输出。"),
        TextParagraph.Create("• 对格式转换中的差异进行审阅并保留原始文件。"),
        TextParagraph.Create("后续安排", ParagraphRole.Heading),
        TextParagraph.Create("收集试用反馈，按影响范围归类问题，并在下一次评审时确认修复和回归测试计划。")
    ], new PageSetup());

    private static TextDocument Meeting() => new(Guid.NewGuid(),
    [
        TextParagraph.Create("{{会议主题}} · 会议纪要", ParagraphRole.Title),
        TextParagraph.Create("{{会议日期}}   ·   {{参与人}}"),
        TextParagraph.Create("议题", ParagraphRole.Heading),
        TextParagraph.Create("记录本次讨论的目标和背景。"),
        TextParagraph.Create("已确认的决定", ParagraphRole.Heading),
        TextParagraph.Create("逐条记录决定，以及需要补充的信息。"),
        TextParagraph.Create("后续行动", ParagraphRole.Heading),
        TextParagraph.Create("行动  ·  负责人  ·  完成日期")
    ], new PageSetup());

    internal static WorkbookDocument Budget(bool template = false)
    {
        var sheet = Worksheet.Create("经营预算");
        var data = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        var heading = new CellStyle(Bold: true, Color: "#1D4937", Fill: "#E1EFE3");
        var metric = new CellStyle(NumberFormat: CellNumberFormat.Decimal);
        var summary = new CellStyle(Bold: true, Color: "#1D4937", Fill: "#EAF3ED", NumberFormat: CellNumberFormat.Decimal);
        string[] labels = ["项目", "第一季度", "第二季度", "第三季度", "第四季度", "全年合计"];
        for (int i = 0; i < labels.Length; i++)
            data[new CellAddress(0, i)] = new Cell(labels[i], CellValueKind.Text, heading);
        string[] names = ["产品收入", "服务收入", "日常运营", "项目采购", "市场活动"];
        int[,] figures = { { 128000, 138000, 142000, 155000 }, { 62000, 71000, 72500, 78000 },
            { 41500, 42300, 44600, 47200 }, { 21800, 24000, 19800, 26100 }, { 14900, 16200, 17800, 21200 } };
        for (int row = 0; row < names.Length; row++)
        {
            data[new CellAddress(row + 1, 0)] = new Cell(names[row], CellValueKind.Text);
            for (int col = 0; col < 4; col++)
                data[new CellAddress(row + 1, col + 1)] = new Cell(figures[row, col].ToString(System.Globalization.CultureInfo.InvariantCulture), CellValueKind.Number, metric);
            data[new CellAddress(row + 1, 5)] = new Cell($"=SUM(B{row + 2}:E{row + 2})", Style: metric);
        }
        data[new CellAddress(7, 0)] = new Cell("预计结余", CellValueKind.Text, summary);
        for (int col = 1; col <= 5; col++)
        {
            string key = CellAddress.ColumnLabel(col);
            data[new CellAddress(7, col)] = new Cell($"=SUMIF($A$2:$A$6,\"*收入\",{key}2:{key}6)-SUMIF($A$2:$A$6,\"<>*收入\",{key}2:{key}6)", Style: summary);
        }
        var notes = Worksheet.Create("预算说明");
        notes = notes with
        {
            Cells = notes.Cells.Add(new CellAddress(0, 0), new Cell(template ? "{{部门|经营部}}预算说明" : "预算说明", CellValueKind.Text, heading))
                .Add(new CellAddress(1, 0), new Cell("金额以本币计。请将实际发生金额与季度计划对照。", CellValueKind.Text))
                .Add(new CellAddress(3, 0), new Cell("全年预计结余", CellValueKind.Text, heading))
                .Add(new CellAddress(3, 1), new Cell("='经营预算'!F8", Style: metric))
        };
        return new WorkbookDocument(Guid.NewGuid(), [sheet with { Cells = data.ToImmutable() }, notes]);
    }

    internal static PresentationDocument Proposal(bool template = false) => new(Guid.NewGuid(),
    [
        new(Guid.NewGuid(), "#123228",
        [
            Shape(614, 0, 346, 540, "#1D4739"),
            Shape(718, 70, 195, 104, "#B7CF9F", -13),
            Shape(679, 203, 234, 109, "#E6D0A7", -13),
            Shape(633, 337, 280, 116, "#BC794D", -13),
            Label(template ? "{{团队|北岸工作室}}" : "北岸工作室", 63, 70, 480, 38, 20, "#B7CF9F", true),
            Label(template ? "{{方案名称|品牌方案评审}}" : "品牌方案评审", 63, 182, 546, 88, 56, "#FFFFFF", true),
            Label("视觉方向与交付计划", 66, 289, 470, 45, 24, "#DBE9E0")
        ], "介绍品牌目标、方向和本次要确认的事项。"),
        new(Guid.NewGuid(), "#F5F5EE",
        [
            Shape(60, 162, 260, 278, "#E5EFE2"),
            Shape(350, 162, 260, 278, "#E9E0CB"),
            Shape(640, 162, 260, 278, "#F0DED0"),
            Label("设计方向", 62, 55, 760, 66, 44, "#19372C", true),
            Label("信息清晰", 87, 202, 190, 50, 27, "#19372C", true),
            Label("内容与关键动作拥有确定的阅读顺序。", 87, 274, 199, 119, 21, "#365449"),
            Label("材质克制", 377, 202, 190, 50, 27, "#19372C", true),
            Label("用纸张、留白和自然色形成统一表达。", 377, 274, 199, 119, 21, "#365449"),
            Label("系统一致", 667, 202, 190, 50, 27, "#19372C", true),
            Label("版式与交互覆盖各个客户接触点。", 667, 274, 199, 119, 21, "#365449")
        ]),
        new(Guid.NewGuid(), "#EAF1E5",
        [
            Label("评审事项", 62, 60, 790, 70, 44, "#19372C", true),
            ReviewTable()
        ])
    ]);

    private static SlideObject Shape(double x, double y, double width, double height, string fill, double rotation = 0)
        => new(Guid.NewGuid(), SlideObjectKind.Rectangle, new(x, y, width, height), Fill: fill, Rotation: rotation);

    private static SlideObject Label(string text, double x, double y, double width, double height, double size, string color, bool bold = false)
        => new(Guid.NewGuid(), SlideObjectKind.Text, new(x, y, width, height), text, size, color, Bold: bold);

    private static SlideObject ReviewTable()
    {
        var table = SlideTable.Create(4, 2, 828, 272).WithColumnWidth(0, 568).WithColumnWidth(1, 260);
        string[][] content =
        [
            ["评审范围", "决策"],
            ["主配色与字体", "确认方向"],
            ["关键触点的应用示例", "现场审阅"],
            ["交付物与验收范围", "冻结范围"]
        ];
        for (int row = 0; row < table.RowCount; row++)
            for (int column = 0; column < table.ColumnCount; column++)
                table = table.WithCell(row, column, table.Rows[row].Cells[column] with
                {
                    Text = content[row][column], PointSize = row == 0 ? 19 : 24,
                    Fill = row == 0 ? "#24533F" : row % 2 == 0 ? "#F2F6ED" : "#FCFDF9",
                    Color = row == 0 ? "#FFFFFF" : "#19372C", Margins = new(20, 6, 20, 6)
                });
        return new SlideObject(Guid.NewGuid(), SlideObjectKind.Table, new(64, 157, table.Width, table.Height),
            AlternateText: "评审范围和对应的决策一览") { Table = table };
    }
}
