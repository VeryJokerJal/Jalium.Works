using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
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
                <dataValidations xmlns="{ns}" count="3">
                  <dataValidation type="list" showDropDown="1" showErrorMessage="1" sqref="A1:A4 C1:C4">
                    <formula1>"Red,Green"</formula1>
                  </dataValidation>
                  <dataValidation type="custom" showErrorMessage="1" sqref="B1:B4 B6:B7">
                    <formula1>B1&lt;A1</formula1>
                  </dataValidation>
                  <dataValidation type="custom" imeMode="hiragana" sqref="D1:D4">
                    <formula1>D1&lt;A1</formula1>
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
        Assert.Equal(new[] { "A1:A4", "C1:C4", "B1:B4", "B6:B7" }, rules.Select(rule => rule.Range.ToString()));
        Assert.Equal("=B1<A1", rules[2].FirstFormula);
        Assert.Equal("=B6<A6", rules[3].FirstFormula);
        Assert.All(rules.Take(2), rule => Assert.False(rule.ShowDropDown));
        Assert.All(rules, rule => { Assert.True(rule.ShowError); Assert.False(rule.AllowBlank); });
        Assert.NotEqual(rules[0].Id, rules[1].Id);
        Assert.Contains(opened.Compatibility, notice => notice.Code == "XLS-VALIDATION" && notice.Impact == CompatibilityImpact.PotentialLoss);
    }

    [Fact]
    public async Task CustomRulesReviewTheWholeCandidateAndKeepAllChangesAtomic()
    {
        CellAddress target = new(2, 1), source = new(2, 0), warning = new(2, 2), information = new(2, 3);
        var stop = new WorksheetValidation(Guid.NewGuid(), new(new(1, 1), new(5, 1)), WorksheetValidationKind.Custom)
        {
            FirstFormula = "=AND(ISNUMBER(B2),B2<A2)", Error = "数量应低于限额。", AllowBlank = false
        };
        var caution = new WorksheetValidation(Guid.NewGuid(), new(new(1, 2), new(5, 2)), WorksheetValidationKind.Decimal,
            WorksheetValidationOperator.LessOrEqual)
        {
            FirstFormula = "=A2", Alert = WorksheetValidationAlert.Warning, ErrorTitle = "调整预算"
        };
        var message = caution with { Id = Guid.NewGuid(), Range = new(new(1, 3), new(5, 3)), Alert = WorksheetValidationAlert.Information };
        var sheet = Worksheet.Create("预算") with { Validations = [stop, caution, message] };
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var snapshot = session.GetSnapshot();
        var proposed = new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty
            .Add(source, new("20")).Add(target, new("19")).Add(warning, new("21")).Add(information, new("25")));
        var notices = ExcelSdk.PreviewDataValidation(session, proposed);
        Assert.Equal(new[] { warning, information }, notices.Select(issue => issue.Address));
        Assert.Equal(new[] { WorksheetValidationAlert.Warning, WorksheetValidationAlert.Information }, notices.Select(issue => issue.Alert));
        Assert.All(notices, issue => Assert.Equal("调整预算", issue.Title));
        Assert.Equal(snapshot, session.GetSnapshot());
        var blocked = proposed with { Values = proposed.Values.SetItem(target, new("50")) };
        Assert.Equal(WorksheetValidationAlert.Stop, ExcelSdk.PreviewDataValidation(session, blocked)[0].Alert);
        Assert.Equal("CELL_VALIDATION_FAILED", Assert.Throws<WorksSdkException>(() => Apply(blocked)).Diagnostic.Code);
        Assert.Equal(snapshot, session.GetSnapshot());
        Assert.Equal(snapshot.Revision + 1, Apply(proposed).Revision);
        var audit = await ExcelSdk.AuditDataValidationAsync(session, sheet.Id);
        Assert.Equal(new[] { warning, information }, audit.Issues.Select(issue => issue.Address));
        Assert.True(session.Undo());
        Assert.Empty((await ExcelSdk.AuditDataValidationAsync(session, sheet.Id)).Issues);
        Assert.NotNull(new WorkbookCalculation(ExcelSdk.GetDocument(session)).ValidateCell(sheet.Id, target));

        EditResult Apply(SetCells edit) => session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "test", [edit]));
    }

    [Fact]
    public async Task NativeAndWorksFilesKeepLocalNamedAndCrossSheetListRulesAndStableIds()
    {
        var choices = Worksheet.Create("Lookup Lists") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(new(0, 0), new("01", CellValueKind.Text))
                .Add(new(2, 0), new("2", CellValueKind.Number))
        };
        var direct = new WorksheetValidation(Guid.NewGuid(), new(new(0, 1), new(3, 1)), WorksheetValidationKind.List)
        {
            FirstFormula = "='Lookup Lists'!$A$1:$A$3", AllowBlank = false
        };
        var named = direct with { Id = Guid.NewGuid(), Range = new(default, new(3, 0)), FirstFormula = "=ValidStates" };
        var custom = new WorksheetValidation(Guid.NewGuid(), new(new(0, 2), new(3, 2)), WorksheetValidationKind.Custom)
        {
            FirstFormula = "=LEN(C1)>0", ShowPrompt = true, PromptTitle = "入库", Prompt = "填写货架编号。"
        };
        var sheet = Worksheet.Create("数据") with { Validations = [direct, named, custom] };
        var name = new WorkbookDefinedName(Guid.NewGuid(), "ValidStates", null, "='Lookup Lists'!$A$1:$A$3");
        await using var session = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet, choices]) { DefinedNames = [name] });

        foreach (var format in new[] { EngineFormat.Xlsx, EngineFormat.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            stream.Position = 0;
            if (format == EngineFormat.Xlsx)
            {
                using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
                using var contents = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
                var part = XDocument.Load(contents).Root!;
                XNamespace ns = part.Name.Namespace;
                XNamespace x14 = "http://schemas.microsoft.com/office/spreadsheetml/2009/9/main";
                Assert.Equal(2, part.Element(ns + "dataValidations")!.Elements(ns + "dataValidation").Count());
                Assert.Single(part.Element(ns + "extLst")!.Descendants(x14 + "dataValidation"));
            }
            stream.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(stream, new WorksOpenOptions("validation" + DocumentStore.Extension(format)));
            Assert.False(reopened.Compatibility.Any(notice => notice.Code == "XLS-VALIDATION"));
            var rules = ExcelSdk.GetDocument(reopened).Sheets[0].Validations;
            Assert.Equal(new[] { direct.Id, named.Id, custom.Id }.Order(), rules.Select(rule => rule.Id).Order());
            Assert.Equal(direct.FirstFormula, rules.Single(rule => rule.Id == direct.Id).FirstFormula);
            var expected = new[] { FormulaValue.String("01"), FormulaValue.Numeric(2) };
            Assert.Equal(expected, ExcelSdk.GetValidationList(reopened, sheet.Id, default).Values);
            Assert.Equal(expected, ExcelSdk.GetValidationList(reopened, sheet.Id, new(0, 1)).Values);
        }
    }

    [Fact]
    public void StructureEditsRebaseValidationAnchorsAndCrossSheetSources()
    {
        var catalog = Worksheet.Create("目录");
        var source = Worksheet.Create("采购");
        var referenced = new WorksheetValidation(Guid.NewGuid(), new(new(1, 2), new(4, 2)), WorksheetValidationKind.List)
        {
            FirstFormula = "='目录'!$A$1:$A$3"
        };
        var relative = new WorksheetValidation(Guid.NewGuid(), new(new(1, 0), new(4, 0)), WorksheetValidationKind.Custom)
        {
            FirstFormula = "=AND(A2>B2,A2<$D$1)"
        };
        var session = DocumentSession.FromDocument(new WorkbookDocument(Guid.NewGuid(), [source with { Validations = [referenced, relative] }, catalog]));
        session.Execute(new InsertWorksheetAxis(catalog.Id, WorksheetAxis.Row, 1, 1));
        Assert.Equal("='目录'!$A$1:$A$4", Rule(referenced.Id).FirstFormula);
        session.Execute(new RenameWorksheet(catalog.Id, "采购目录"));
        Assert.Equal("='采购目录'!$A$1:$A$4", Rule(referenced.Id).FirstFormula);
        session.Execute(new InsertWorksheetAxis(source.Id, WorksheetAxis.Column, 1, 1));
        Assert.Equal("=AND(A2>C2,A2<$E$1)", Rule(relative.Id).FirstFormula);
        session.Execute(new DeleteWorksheetAxis(source.Id, WorksheetAxis.Row, 1, 1));
        Assert.Equal("A2:A4", Rule(relative.Id).Range.ToString());
        Assert.Equal("=AND(A2>C2,A2<$E$1)", Rule(relative.Id).FirstFormula);
        session.Execute(new DeleteWorksheet(catalog.Id));
        Assert.Equal("=#REF!", Rule(referenced.Id).FirstFormula);
        Assert.True(session.Undo());
        Assert.Equal("='采购目录'!$A$1:$A$4", Rule(referenced.Id).FirstFormula);

        WorksheetValidation Rule(Guid id) => ((WorkbookDocument)session.Snapshot.Document).Sheets[0].Validations.Single(rule => rule.Id == id);
    }
}
