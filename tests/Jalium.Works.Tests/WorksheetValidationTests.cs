using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorksheetValidationTests
{
    [Fact]
    public async Task StopRulesRejectWholeBatchesAndCalculateAgainstAllProposedEdits()
    {
        var input = new CellAddress(1, 0);
        var target = new CellAddress(1, 1);
        var other = new CellAddress(1, 2);
        var rule = new WorksheetValidation(Guid.NewGuid(), new(target, new(8, 1)), WorksheetValidationKind.Whole, First: 1, Second: 10)
        {
            AllowBlank = false, Error = "请输入 1 到 10 的整数。"
        };
        var sheet = Worksheet.Create("输入") with { Validations = [rule] };
        var workbook = new WorkbookDocument(Guid.NewGuid(), [sheet]);
        await using var session = WorksSdk.FromDocument(workbook);

        Apply((input, new("6")), (target, new("=A2+1")), (other, new("初稿")));
        var before = session.GetSnapshot();
        Assert.Equal(7, new WorkbookCalculation((WorkbookDocument)before.Document).Value(sheet.Id, target).Number);
        var invalid = Assert.Throws<WorksSdkException>(() =>
            Apply((input, new("11")), (target, new("=A2+2")), (other, new("终稿"))));
        Assert.Equal("CELL_VALIDATION_FAILED", invalid.Diagnostic.Code);
        Assert.Equal("B2", invalid.Diagnostic.Location);
        Assert.Contains(rule.Error, invalid.Diagnostic.Message);
        Assert.Same(before, session.GetSnapshot());
        Assert.Throws<WorksSdkException>(() => Apply((target, null)));
        Assert.Throws<WorksSdkException>(() => Apply((target, new("2.5"))));

        // A style-only change on an empty cell leaves the existing contents alone.
        Apply((new(2, 1), new("", Style: new CellStyle(Bold: true))));
        Assert.Equal(before.Revision + 1, session.GetSnapshot().Revision);

        void Apply(params (CellAddress Address, Cell? Contents)[] changes)
        {
            var updates = changes.ToImmutableDictionary(change => change.Address, change => change.Contents);
            session.ApplyCommands(new(workbook.Id, session.GetSnapshot().Revision, Guid.NewGuid(), "test", [new SetCells(sheet.Id, updates)]));
        }
    }

    [Fact]
    public void ValidationRangesExpandShrinkAndDisappearWithWorksheetStructure()
    {
        var sheet = Worksheet.Create("数据");
        var rule = new WorksheetValidation(Guid.NewGuid(), new(new(1, 1), new(4, 1)), WorksheetValidationKind.TextLength,
            WorksheetValidationOperator.LessOrEqual, 1);
        var session = DocumentSession.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        session.Execute(new SetWorksheetValidation(sheet.Id, rule));
        var conflicting = rule with { Id = Guid.NewGuid(), Range = new(new(4, 1), new(5, 2)) };
        Assert.Throws<InvalidDataException>(() => session.Execute(new SetWorksheetValidation(sheet.Id, conflicting)));

        session.Execute(new InsertWorksheetAxis(sheet.Id, WorksheetAxis.Row, 3, 2));
        Assert.Equal(rule with { Range = new(new(1, 1), new(6, 1)) }, Assert.Single(Current().Validations));
        session.Execute(new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty
            .Add(new(3, 0), new("过长")).Add(new(3, 1), new("𠀀"))));
        long revision = session.Snapshot.Revision;
        Assert.Throws<WorksheetValidationException>(() => session.Execute(new FillRange(sheet.Id, new(new(3, 0), new(3, 1)), FillDirection.Right)));
        Assert.Equal(revision, session.Snapshot.Revision);

        session.Execute(new DeleteWorksheetAxis(sheet.Id, WorksheetAxis.Row, 2, 3));
        Assert.Equal(rule with { Range = new(new(1, 1), new(3, 1)) }, Assert.Single(Current().Validations));
        session.Execute(new DeleteWorksheetAxis(sheet.Id, WorksheetAxis.Column, 1, 1));
        Assert.Empty(Current().Validations);
        Assert.True(session.Undo());
        Assert.Equal(rule.Id, Assert.Single(Current().Validations).Id);

        Worksheet Current() => ((WorkbookDocument)session.Snapshot.Document).Sheets[0];
    }

    [Fact]
    public async Task ValidationRulesAndPromptsRoundTripInBothEditableFormats()
    {
        var list = new WorksheetValidation(Guid.NewGuid(), new(new(0, 0), new(1, 0)), WorksheetValidationKind.List)
        {
            Choices = ["草稿", "复核", "01"],
            AllowBlank = false, ShowDropDown = false,
            ShowPrompt = true, PromptTitle = "核验", Prompt = "选择流程状态。",
            ErrorTitle = "输入有误", Error = "请从列表选择。"
        };
        var decimalRule = new WorksheetValidation(Guid.NewGuid(), new(new(2, 2), new(5, 3)),
            WorksheetValidationKind.Decimal, WorksheetValidationOperator.GreaterOrEqual, 0.5)
        {
            Alert = WorksheetValidationAlert.Warning, ShowError = true
        };
        var sheet = Worksheet.Create("数据") with { Validations = [list, decimalRule] };
        await using var session = WorksSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        foreach (var format in new[] { EngineFormat.Xlsx, EngineFormat.Works })
        {
            using var output = new MemoryStream();
            var saved = await session.SaveCopyAsync(output, format);
            output.Position = 0;
            await using var reopened = await WorksSdk.OpenAsync(output, new WorksOpenOptions("test" + DocumentStore.Extension(format)));
            var book = Assert.IsType<WorkbookDocument>(reopened.GetSnapshot().Document);
            var current = Assert.Single(book.Sheets).Validations;
            Assert.Equal(list.Choices.ToArray(), current[0].Choices.ToArray());
            Assert.Equal(list, current[0] with { Choices = list.Choices });
            Assert.Equal(decimalRule, current[1]);
            Assert.False(saved.Preview.RequiresConfirmation);
            var changes = ImmutableDictionary<CellAddress, Cell?>.Empty
                .Add(default, new("01", CellValueKind.Text)).Add(new(2, 2), new("0"));
            Assert.True(reopened.ApplyCommands(new(book.Id, 0, Guid.NewGuid(), "test", [new SetCells(sheet.Id, changes)])).Changed);
        }
    }

    [Fact]
    public async Task ExcelRangesExpandIntoIndependentRulesAndUnsupportedConditionsReportLoss()
    {
        await using var session = WorksSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [Worksheet.Create("数据")]));
        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, EngineFormat.Xlsx);
        stream.Position = 0;
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = archive.GetEntry("xl/worksheets/sheet1.xml")!;
            XDocument sheet;
            using (var reader = entry.Open()) sheet = XDocument.Load(reader);
            var root = sheet.Root!;
            XNamespace ns = root.Name.Namespace;
            root.Add(XElement.Parse($"""
                <dataValidations xmlns="{ns}" count="2">
                  <dataValidation type="list" showDropDown="1" showErrorMessage="1" sqref="A1:A4 C1:C4">
                    <formula1>"Red,Green"</formula1>
                  </dataValidation>
                  <dataValidation type="custom" showErrorMessage="1" sqref="B1:B4">
                    <formula1>B1&lt;A1</formula1>
                  </dataValidation>
                </dataValidations>
                """));
            entry.Delete();
            using var writer = archive.CreateEntry("xl/worksheets/sheet1.xml").Open();
            sheet.Save(writer);
        }

        stream.Position = 0;
        await using var opened = await WorksSdk.OpenAsync(stream, new WorksOpenOptions("excel.xlsx"));
        var workbook = Assert.IsType<WorkbookDocument>(opened.GetSnapshot().Document);
        var rules = Assert.Single(workbook.Sheets).Validations;
        Assert.Equal(new[] { "A1:A4", "C1:C4" }, rules.Select(rule => rule.Range.ToString()));
        Assert.All(rules, rule => { Assert.False(rule.ShowDropDown); Assert.True(rule.ShowError); Assert.False(rule.AllowBlank); });
        Assert.NotEqual(rules[0].Id, rules[1].Id);
        Assert.Contains(opened.Compatibility, notice => notice.Code == "XLS-VALIDATION" && notice.Impact == CompatibilityImpact.PotentialLoss);
    }
}
