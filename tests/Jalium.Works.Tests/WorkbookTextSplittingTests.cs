using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;
using Versions = DocumentFormat.OpenXml.FileFormatVersions;
using static Jalium.Works.Tests.OfficeRoundTripTests;

namespace Jalium.Works.Tests;

public sealed class WorkbookTextSplittingTests
{
    [Theory]
    [InlineData("""=TEXTBEFORE("甲🧭↔乙↔丙","↔",-1)""", "甲🧭↔乙")]
    [InlineData("""=TEXTBEFORE("甲🧭↔乙↔丙","↔",2)""", "甲🧭↔乙")]
    [InlineData("""=TEXTAFTER("甲🧭↔乙↔丙","↔",-2)""", "乙↔丙")]
    [InlineData("""=TEXTAFTER("总览●附件●附表","●",2)""", "附表")]
    [InlineData("""=TEXTBEFORE("起Ä末","ä",,1)""", "起")]
    [InlineData("""=TEXTAFTER("起ä末","Ä",,1)""", "末")]
    [InlineData("""=TEXTBEFORE("a/b-c",{"-","/"})""", "a")]
    [InlineData("""=TEXTBEFORE("末尾","/",,,1)""", "末尾")]
    [InlineData("""=TEXTAFTER("末尾","/",,,1)""", "")]
    [InlineData("""=TEXTAFTER("末尾","/",-1,,1)""", "末尾")]
    [InlineData("""=TEXTBEFORE("猫🧭","")""", "")]
    [InlineData("""=TEXTBEFORE("猫🧭","",-1)""", "猫🧭")]
    [InlineData("""=TEXTAFTER("猫🧭","")""", "猫🧭")]
    [InlineData("""=TEXTAFTER("猫🧭","",-1)""", "")]
    [InlineData("""=TEXTBEFORE("","↔")""", "")]
    public void BeforeAndAfterRespectDirectionMatchingAndEmptyDelimiters(string formula, string expected)
        => Assert.Equal(FormulaValue.String(expected), Evaluate(formula));

    [Theory]
    [InlineData("""=TEXTBEFORE("起Ä末","ä")""", "#N/A")]
    [InlineData("""=TEXTAFTER("a*b","?")""", "#N/A")]
    [InlineData("""=TEXTBEFORE("abc","b",0)""", "#VALUE!")]
    [InlineData("""=TEXTAFTER("abc","b",4)""", "#VALUE!")]
    [InlineData("""=TEXTBEFORE("abc","b",2)""", "#N/A")]
    public void BeforeAndAfterDistinguishInvalidInstancesFromMissingMatches(string formula, string error)
        => Assert.Equal(FormulaValue.Error(error), Evaluate(formula));

    [Fact]
    public void BeforeAndAfterRetainTheTypeOfTheFallback()
    {
        Assert.Equal(FormulaValue.Numeric(42), Evaluate("""=TEXTBEFORE("a","b",,,,42)"""));
        Assert.Equal(FormulaValue.String("未找到"), Evaluate("""=TEXTAFTER("a","b",,,,"未找到")"""));
    }

    [Theory]
    [InlineData("""=TEXTSPLIT("甲，乙；丙、丁/戊",{"，","、"},{"；","/"},,,"垫")""", 3, 2, "甲|乙|丙|丁|戊|垫")]
    [InlineData("""=TEXTSPLIT("👩‍💻,猫🇨🇳,🚀",",")""", 1, 3, "👩‍💻|猫🇨🇳|🚀")]
    [InlineData("""=TEXTSPLIT("甲;乙;🚀",,";")""", 3, 1, "甲|乙|🚀")]
    [InlineData("""=TEXTSPLIT("a,,b;c",",",";")""", 2, 3, "a||b|c|#N/A|#N/A")]
    [InlineData("""=TEXTSPLIT("a,,b;c",",",";",TRUE,,-99)""", 2, 2, "a|b|c|-99")]
    [InlineData("""=TEXTSPLIT("甲x乙X丙","x")""", 1, 2, "甲|乙X丙")]
    [InlineData("""=TEXTSPLIT("甲x乙X丙","x",,,1)""", 1, 3, "甲|乙|丙")]
    [InlineData("""=TEXTSPLIT(A1:A2,",")""", 2, 1, "甲|丙")]
    public void TextSplitSpillsAStableRectangle(string formula, int rows, int columns, string expected)
    {
        var sheet = Sheet("Split", ("A1", "甲,乙"), ("A2", "丙,丁"), ("B2", formula));
        var calculation = new WorkbookCalculation(new(Guid.NewGuid(), [sheet]));
        var anchor = Address("B2");
        var spill = Assert.IsType<WorksheetSpill>(calculation.SpillAt(sheet.Id, anchor));
        Assert.False(spill.IsBlocked);
        Assert.Equal((rows, columns), (spill.Rows, spill.Columns));
        Assert.Equal(expected.Split('|'), Enumerable.Range(0, rows).SelectMany(row => Enumerable.Range(0, columns)
            .Select(column => calculation.Value(sheet.Id, new(anchor.Row + row, anchor.Column + column))
                .Display(culture: CultureInfo.InvariantCulture))));
    }

    [Theory]
    [InlineData("""=TEXTSPLIT("",",")""", "#VALUE!")]
    [InlineData("""=TEXTSPLIT("abc","")""", "#VALUE!")]
    [InlineData("""=TEXTSPLIT(",,",",",,TRUE)""", "#CALC!")]
    public void TextSplitReportsEmptyInputOrAnEmptyProjection(string formula, string error)
        => Assert.Equal(FormulaValue.Error(error), Evaluate(formula));

    [Fact]
    public void TextSplitKeepsNumericPaddingTypedForDependentFormulas()
        => Assert.Equal(FormulaValue.Numeric(-99), Evaluate("""=INDEX(TEXTSPLIT("a,,b;c",",",";",TRUE,,-99),2,2)"""));

    [Fact]
    public void TextJoinWalksRangesAndArraysInRowOrderAndHonorsTheTextLimit()
    {
        var sheet = Sheet("Join", ("A1", "甲"), ("A2", "乙"), ("B2", "丙"), ("C1", new string('x', 16_383)),
            ("D1", """=TEXTJOIN("·",TRUE,A1:B2,{"東","";"西","南"})"""),
            ("D2", """=TEXTJOIN(",",FALSE,A1:B2)"""),
            ("D3", """=TEXTJOIN({"-","/"},TRUE,{"甲","乙";"丙","丁"})"""),
            ("D4", """=TEXTJOIN(7,FALSE,"甲","乙")"""),
            ("D5", """=TEXTJOIN("",TRUE,"甲","🧭")"""),
            ("D6", """=TEXTJOIN(",",TRUE,NA(),"甲")"""),
            ("D7", """=TEXTJOIN("-",TRUE,C1,C1)"""),
            ("D8", """=TEXTJOIN("::",TRUE,C1,C1)"""));
        var calculation = new WorkbookCalculation(new(Guid.NewGuid(), [sheet]));
        Assert.Equal(FormulaValue.String("甲·乙·丙·東·西·南"), Value("D1"));
        Assert.Equal(FormulaValue.String("甲,,乙,丙"), Value("D2"));
        Assert.Equal(FormulaValue.String("甲-乙/丙-丁"), Value("D3"));
        Assert.Equal(FormulaValue.String("甲7乙"), Value("D4"));
        Assert.Equal(FormulaValue.String("甲🧭"), Value("D5"));
        Assert.Equal(FormulaValue.Error("#N/A"), Value("D6"));
        Assert.Equal(32_767, Value("D7").Text?.Length);
        Assert.Equal(FormulaValue.Error("#VALUE!"), Value("D8"));

        string limit = string.Join(',', Enumerable.Repeat("\"x\"", 252));
        Assert.Equal(FormulaValue.String(new string('x', 252)), Evaluate($"=TEXTJOIN(\"\",TRUE,{limit})"));
        Assert.Equal(FormulaValue.Error("#VALUE!"), Evaluate($"=TEXTJOIN(\"\",TRUE,{limit},\"x\")"));

        FormulaValue Value(string address) => calculation.Value(sheet.Id, Address(address));
    }

    [Fact]
    public async Task ClearingTheObstructionRepublishesTheTextSplitAndItsDependentJoin()
    {
        var sheet = Sheet("Split", ("A1", "甲,乙;丙,丁"), ("B2", """=TEXTSPLIT(A1,",",";")"""),
            ("C2", "挡住"), ("E2", """=TEXTJOIN("|",TRUE,B2#)"""));
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var blocked = Assert.IsType<WorksheetSpill>(ExcelSdk.GetSpill(session, sheet.Id, Address("B2")));
        Assert.Equal(WorksheetSpillBlockage.OccupiedCell, blocked.Blockage);
        Assert.Equal(Address("C2"), blocked.Obstruction);
        var calculation = new WorkbookCalculation(ExcelSdk.GetDocument(session));
        Assert.Equal(FormulaValue.Error("#SPILL!"), calculation.Value(sheet.Id, Address("B2")));

        Write(session, sheet.Id, "C2", null);
        var restored = calculation.WithDocument(ExcelSdk.GetDocument(session));
        Assert.Equal(FormulaValue.String("甲|乙|丙|丁"), restored.Value(sheet.Id, Address("E2")));
        Assert.Equal(FormulaValue.String("丁"), restored.Value(sheet.Id, Address("C3")));
        Assert.Equal(new CellRange(Address("B2"), Address("C3")), ExcelSdk.GetSpill(session, sheet.Id, Address("C3"))?.Range);
    }

    [Fact]
    public async Task XlsxStoresNativeTextFormulasAndKeepsItsOriginalPartsWhenTheSpillSourceChanges()
    {
        const string split = """=TEXTSPLIT(A1,{",","."},";")""";
        const string join = """=TEXTJOIN("|",TRUE,B2#)""";
        const string before = """=TEXTBEFORE(E2,"|")""";
        const string after = """=TEXTAFTER(E2,"|",-1)""";
        const string worksheetPart = "xl/worksheets/sheet1.xml", retainedPart = "xl/worksheets/sheet2.xml";
        const string metadataPart = "xl/metadata.xml", opaquePart = "customXml/text-splitting-proof.xml";
        var sheet = Sheet("Split", ("A1", "甲🚀,乙;丙.丁"), ("B2", split), ("E2", join), ("E3", before), ("E4", after));
        var retained = Sheet("Reference", ("A1", "保持原样"));
        string path = Path.Combine(Path.GetTempPath(), $"works-text-splitting-{Guid.NewGuid():N}.xlsx");
        try
        {
            await using (var seed = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet, retained])))
            {
                await using var output = File.Create(path);
                await seed.SaveCopyAsync(output, Format.Xlsx);
            }
            using (var native = SpreadsheetDocument.Open(path, false))
                Assert.Empty(new OpenXmlValidator(Versions.Microsoft365).Validate(native));
            byte[] nativeMetadata, retainedSheet;
            var opaque = "<metadata xmlns=\"urn:works:tests\">Keep the source part</metadata>"u8.ToArray();
            using (var original = ZipFile.Open(path, ZipArchiveMode.Update))
            {
                var cells = Xml(original, worksheetPart);
                var ns = cells.Name.Namespace;
                var anchor = NativeCell(cells, "B2");
                var formula = anchor.Element(ns + "f")!;
                Assert.Equal("1", (string?)anchor.Attribute("cm"));
                Assert.Equal("array", (string?)formula.Attribute("t"));
                Assert.Equal("B2:C3", (string?)formula.Attribute("ref"));
                Assert.Equal("_xlfn." + split[1..], formula.Value);
                Assert.Equal("""_xlfn.TEXTJOIN("|",TRUE,_xlfn.ANCHORARRAY(B2))""", NativeCell(cells, "E2").Element(ns + "f")?.Value);
                Assert.Equal("_xlfn." + before[1..], NativeCell(cells, "E3").Element(ns + "f")?.Value);
                Assert.Equal("_xlfn." + after[1..], NativeCell(cells, "E4").Element(ns + "f")?.Value);
                Assert.Equal("丁", NativeCell(cells, "C3").Element(ns + "v")?.Value);
                nativeMetadata = Bytes(original, metadataPart);
                retainedSheet = Bytes(original, retainedPart);

                using var extra = original.CreateEntry(opaquePart).Open();
                extra.Write(opaque);
            }

            await using var opened = await ExcelSdk.OpenAsync(path);
            var source = ExcelSdk.GetDocument(opened).Sheets[0];
            Assert.Equal(split, source.Cells[Address("B2")].Input);
            Assert.Equal(join, source.Cells[Address("E2")].Input);
            Assert.Equal(before, source.Cells[Address("E3")].Input);
            Assert.Equal(after, source.Cells[Address("E4")].Input);
            Assert.False(source.Cells.ContainsKey(Address("C3")));
            await CheckResults(opened, source.Id, ["甲🚀|乙|丙|丁", "甲🚀", "丁"]);

            Write(opened, source.Id, "A1", new Cell("新首,次.三"));
            var preview = opened.PreviewSave(path);
            Assert.False(preview.RequiresConfirmation);
            Assert.Contains(preview.Notices, notice => notice.Code == "XLS-PACKAGE-PRESERVED");
            Assert.True((await opened.SaveAsync(path)).SourceCommitted);
            using (var updated = ZipFile.OpenRead(path))
            {
                Assert.Equal(nativeMetadata, Bytes(updated, metadataPart));
                Assert.Equal(retainedSheet, Bytes(updated, retainedPart));
                Assert.Equal(opaque, Bytes(updated, opaquePart));
                var workbook = Xml(updated, "xl/workbook.xml");
                Assert.Contains((string?)workbook.Element(workbook.Name.Namespace + "calcPr")?.Attribute("fullCalcOnLoad"), new[] { "1", "true" });
            }

            await using var reopened = await ExcelSdk.OpenAsync(path);
            Assert.Equal(new CellRange(Address("B2"), Address("D2")), ExcelSdk.GetSpill(reopened, source.Id, Address("D2"))?.Range);
            Assert.Null(ExcelSdk.GetSpill(reopened, source.Id, Address("C3")));
            await CheckResults(reopened, source.Id, ["新首|次|三", "新首", "三"]);
        }
        finally { File.Delete(path); }

        static XElement NativeCell(XElement worksheet, string address) =>
            Assert.Single(worksheet.Descendants(worksheet.Name.Namespace + "c"), item => (string?)item.Attribute("r") == address);

        static async Task CheckResults(WorksSession session, Guid sheetId, string[] expected)
        {
            var results = await session.CalculateAsync(sheetId, new CellRange(Address("E2"), Address("E4")));
            Assert.Equal(expected, results.Cells.Select(cell => cell.Value.Text));
        }

        static XElement Xml(ZipArchive archive, string part)
        {
            using var stream = archive.GetEntry(part)!.Open();
            return XElement.Load(stream);
        }

        static byte[] Bytes(ZipArchive archive, string part)
        {
            using var stream = archive.GetEntry(part)!.Open();
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return copy.ToArray();
        }
    }

    private static FormulaValue Evaluate(string formula)
    {
        var sheet = Sheet("Text", ("A1", formula));
        return new WorkbookCalculation(new(Guid.NewGuid(), [sheet])).Value(sheet.Id, Address("A1"));
    }

    private static Worksheet Sheet(string name, params (string Cell, string Input)[] values) =>
        Worksheet.Create(name) with { Cells = values.ToImmutableDictionary(item => Address(item.Cell), item => new Cell(item.Input)) };

    private static void Write(WorksSession session, Guid sheetId, string cell, Cell? value)
    {
        var result = session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "tests.text",
            [new SetCells(sheetId, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(Address(cell), value))]));
        Assert.True(result.Changed);
    }
}
