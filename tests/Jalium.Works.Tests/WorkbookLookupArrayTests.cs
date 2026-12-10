using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorkbookLookupArrayTests
{
    [Theory]
    [InlineData("=XLOOKUP(20,'Lookup Data'!A1:A4,'Lookup Data'!B1:D4)", 1, 3, "two|2|200")]
    [InlineData("=XLOOKUP(20,'Lookup Data'!A1:A4,'Lookup Data'!B1:D4,,0,-1)", 1, 3, "last|4|400")]
    [InlineData("=XLOOKUP(\"Q2\",'Lookup Data'!A8:C8,'Lookup Data'!A9:C10)", 2, 1, "May|0")]
    [InlineData("=XLOOKUP(20,'Lookup Data'!A2,'Lookup Data'!C2:C4)", 3, 1, "2|3|4")]
    [InlineData("=XLOOKUP({20;30},'Lookup Data'!A1:A4,'Lookup Data'!B1:D4)", 2, 1, "two|three")]
    [InlineData("=XLOOKUP({20;20},'Lookup Data'!A1:A4,'Lookup Data'!B1:D4,,0,{1;-1})", 2, 1, "two|last")]
    [InlineData("=XLOOKUP({10,20;30,20},'Lookup Data'!A1:A4,'Lookup Data'!B1:B4)", 2, 2, "one|two|three|two")]
    [InlineData("=XLOOKUP(99,'Lookup Data'!A1:A4,'Lookup Data'!B1:D4,{\"miss\",\"other\"})", 1, 2, "miss|other")]
    [InlineData("=XLOOKUP(\"b\",{\"a\";\"b\";\"c\"},{10,20;30,40;50,60})", 1, 2, "30|40")]
    [InlineData("=INDEX(XLOOKUP(\"b\",{\"a\";\"b\";\"c\"},{10,20;30,40;50,60}),0,0)", 1, 2, "30|40")]
    [InlineData("=XMATCH({20;30;99},'Lookup Data'!A1:A4,0,-1)", 3, 1, "4|3|#N/A")]
    [InlineData("=XMATCH({20;30},'Lookup Data'!A1:A4,{0;0;0},-1)", 3, 1, "4|3|#N/A")]
    [InlineData("=MATCH({20;30},'Lookup Data'!A1:A4,0)", 2, 1, "2|3")]
    [InlineData("=VLOOKUP({20;30},'Lookup Data'!A1:D4,{2;4},FALSE)", 2, 1, "two|three")]
    [InlineData("=VLOOKUP(20,'Lookup Data'!A1:D4,{2,4},FALSE)", 1, 2, "two|200")]
    [InlineData("=LOOKUP({10;30},'Lookup Data'!A1:A3,'Lookup Data'!C1:C3)", 2, 1, "1|3")]
    public void LookupsHaveTheSameResultShapeAsNativeExcel(string formula, int rows, int columns, string expected)
    {
        var book = Create(("G2", formula));
        var report = book.Sheets[1];
        var calc = new WorkbookCalculation(book);
        var anchor = A("G2");
        var spill = Assert.IsType<WorksheetSpill>(calc.SpillAt(report.Id, anchor));
        Assert.False(spill.IsBlocked);
        Assert.Equal((rows, columns), (spill.Rows, spill.Columns));
        Assert.Equal(expected, string.Join('|', Enumerable.Range(0, rows).SelectMany(row => Enumerable.Range(0, columns)
            .Select(column => calc.Value(report.Id, new(anchor.Row + row, anchor.Column + column)).Display()))));
    }

    [Theory]
    [InlineData("=XLOOKUP(,'Lookup Data'!A5:A7,'Lookup Data'!B5:B7,\"miss\")", "empty")]
    [InlineData("=XLOOKUP(0,'Lookup Data'!A6:A7,'Lookup Data'!B6:B7,\"miss\")", "miss")]
    [InlineData("=XLOOKUP(20,'Lookup Data'!A1:A4,'Lookup Data'!B1:E1)", "#VALUE!")]
    [InlineData("=XLOOKUP({20},'Lookup Data'!A1:A4,'Lookup Data'!B1:D4)", "two")]
    [InlineData("=XLOOKUP(1,FILTER('Lookup Data'!C1:C4,'Lookup Data'!A1:A4<=20),FILTER('Lookup Data'!D1:D4,'Lookup Data'!A1:A4<=20))", "100")]
    [InlineData("=SUM(XLOOKUP(10,'Lookup Data'!A1:A4,'Lookup Data'!C1:D4):XLOOKUP(30,'Lookup Data'!A1:A4,'Lookup Data'!C1:D4))", "606")]
    [InlineData("=SUM('Lookup Data'!C1:XLOOKUP(30,'Lookup Data'!A1:A4,'Lookup Data'!C1:C4))", "6")]
    [InlineData("=SUM(XLOOKUP(\"b\",{\"a\";\"b\";\"c\"},{10,20;30,40;50,60}))", "70")]
    [InlineData("=ISREF(XLOOKUP(20,'Lookup Data'!A1:A4,'Lookup Data'!B1:D4))", "TRUE")]
    [InlineData("=ISREF(XLOOKUP(99,'Lookup Data'!A1:A4,'Lookup Data'!C1:C4,'Lookup Data'!C1))", "TRUE")]
    [InlineData("=ISREF(XLOOKUP({20;30},'Lookup Data'!A1:A4,'Lookup Data'!C1:C4))", "FALSE")]
    [InlineData("=ISREF(XLOOKUP(20,'Lookup Data'!A1:A4,{1,2;3,4;5,6;7,8}))", "FALSE")]
    [InlineData("=INDEX(XLOOKUP(\"b\",{\"a\";\"b\";\"c\"},{10,20;30,40;50,60}),1,2)", "40")]
    [InlineData("=ISREF(INDEX(XLOOKUP(20,'Lookup Data'!A1:A4,'Lookup Data'!B1:D4),1,2))", "TRUE")]
    [InlineData("=COLUMNS(XLOOKUP(20,'Lookup Data'!A1:A4,'Lookup Data'!B1:D4))", "3")]
    [InlineData("=COUNTA(XLOOKUP(\"Q2\",'Lookup Data'!A8:C8,'Lookup Data'!A9:C10))", "1")]
    [InlineData("=@XLOOKUP(20,'Lookup Data'!A1:A4,'Lookup Data'!B1:D4)", "#VALUE!")]
    [InlineData("=@XLOOKUP(20,'Lookup Data'!A1:A4,'Lookup Data'!C1:C4)", "2")]
    [InlineData("=INDIRECT(\"'Lookup Data'!R2C4\",FALSE)", "200")]
    [InlineData("=INDEX(INDIRECT(\"'Lookup Data'!R2\",FALSE),1,4)", "200")]
    [InlineData("=SUM(INDIRECT(\"'Lookup Data'!R1C3:R3C3\",FALSE))", "6")]
    [InlineData("=INDIRECT(\"R[-1]C[-1]\",FALSE)", "801")]
    [InlineData("=INDIRECT(\"R[-9]C\",FALSE)", "#REF!")]
    [InlineData("=INDIRECT(\"[1]Lookup Data!R1C1\",FALSE)", "#REF!")]
    public void EvaluationPreservesReferenceIdentityAndR1C1Offsets(string formula, string expected)
    {
        var book = Create(("G2", formula), ("F1", "801"));
        var calc = new WorkbookCalculation(book);
        Assert.Equal(expected, calc.Value(book.Sheets[1].Id, A("G2")).Display());
    }

    [Fact]
    public async Task NativeXlsxAndJworkPreserveTheSpillAnchorAndDynamicReferenceFormula()
    {
        const string row = "=XLOOKUP(20,'Lookup Data'!A1:A4,'Lookup Data'!B1:D4)";
        const string total = "=SUM(XLOOKUP(10,'Lookup Data'!A1:A4,'Lookup Data'!C1:D4):XLOOKUP(30,'Lookup Data'!A1:A4,'Lookup Data'!C1:D4))";
        var book = Create(("G2", row), ("G7", total), ("G8", "=SUM(G2#)"));
        var report = book.Sheets[1];
        var anchor = A("G2");
        await using var session = ExcelSdk.FromDocument(book);
        var revision = session.GetSnapshot().Revision;
        var denied = Assert.Throws<WorksSdkException>(() => session.ApplyCommands(new(book.Id, revision,
            Guid.NewGuid(), "test", [new SetCells(report.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A("I2"), new("no")))])));
        Assert.Equal("SPILL_DESTINATION_READ_ONLY", denied.Diagnostic.Code);

        foreach (var format in new[] { Format.Xlsx, Format.Works })
        {
            using var bytes = new MemoryStream();
            await session.SaveCopyAsync(bytes, format);
            bytes.Position = 0;
            if (format == Format.Xlsx)
            {
                using (var package = SpreadsheetDocument.Open(bytes, false))
                    Assert.Empty(new OpenXmlValidator(DocumentFormat.OpenXml.FileFormatVersions.Office2021)
                        .Validate(package).Select(error => error.Description));
                bytes.Position = 0;
                using var archive = new ZipArchive(bytes, ZipArchiveMode.Read, leaveOpen: true);
                using var xml = archive.GetEntry("xl/worksheets/sheet2.xml")!.Open();
                var doc = XElement.Load(xml);
                XNamespace spreadsheet = doc.Name.Namespace;
                var formula = Assert.Single(doc.Descendants(spreadsheet + "f"), f => f.Parent?.Attribute("r")?.Value == "G2");
                Assert.Equal("array", (string?)formula.Attribute("t"));
                Assert.Equal("G2:I2", (string?)formula.Attribute("ref"));
                Assert.StartsWith("_xlfn.XLOOKUP(", formula.Value);
            }
            bytes.Position = 0;
            await using var restored = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("report" + DocumentStore.Extension(format)));
            var actual = ExcelSdk.GetDocument(restored);
            Assert.Equal(row, actual.Sheets[1].Cells[anchor].Input);
            Assert.Equal(total, actual.Sheets[1].Cells[A("G7")].Input);
            var calc = new WorkbookCalculation(actual);
            Assert.Equal(new CellRange(anchor, A("I2")), calc.SpillAt(report.Id, A("I2"))?.Range);
            Assert.Equal(606, calc.Value(report.Id, A("G7")).Number);
            Assert.Equal(202, calc.Value(report.Id, A("G8")).Number);
        }
    }

    [Fact]
    public async Task ExternalLookupRecalculatesAgainstAnExplicitlyRefreshedSnapshot()
    {
        var target = "inventory-source.xlsx";
        var cache = new WorkbookExternalSheetCache("Input Data", new Dictionary<CellAddress, FormulaValue>
        {
            [A("A1")] = FormulaValue.Numeric(20), [A("B1")] = FormulaValue.String("cached"), [A("C1")] = FormulaValue.Numeric(200),
            [A("A2")] = FormulaValue.Numeric(25), [A("B2")] = FormulaValue.String("next"), [A("C2")] = FormulaValue.Numeric(250)
        }.ToImmutableDictionary());
        var connection = new WorkbookExternalLink(Guid.NewGuid(), target, [cache]);
        var book = Create(("G2", "=XLOOKUP(20,'[1]Input Data'!A1:A2,'[1]Input Data'!B1:C2)"),
            ("G8", "=SUM(XLOOKUP(20,'[1]Input Data'!A1:A2,'[1]Input Data'!C1:C2))"));
        book = book with { ExternalLinks = [connection] };
        Guid report = book.Sheets[1].Id;
        await using var session = ExcelSdk.FromDocument(book);
        var original = new WorkbookCalculation(book);
        Assert.Equal("cached", original.Value(report, A("G2")).Text);
        Assert.Equal(200, original.Value(report, A("H2")).Number);
        Assert.Equal(200, original.Value(report, A("G8")).Number);
        var next = cache with { Cells = cache.Cells.SetItem(A("C1"), FormulaValue.Numeric(225)) };
        ExcelSdk.ApplyExternalLinkSnapshot(session, connection.Id, new WorkbookExternalLinkSnapshot(
            "inventory-rev2", DateTimeOffset.UnixEpoch, [next]));
        var refreshed = original.WithDocument(ExcelSdk.GetDocument(session));
        Assert.Equal(225, refreshed.Value(report, A("H2")).Number);
        Assert.Equal(225, refreshed.Value(report, A("G8")).Number);
    }

    private static WorkbookDocument Create(params (string Address, string Input)[] formulas)
    {
        var data = Sheet("Lookup Data", ("A1", "10"), ("A2", "20"), ("A3", "30"), ("A4", "20"),
            ("B1", "one"), ("B2", "two"), ("B3", "three"), ("B4", "last"),
            ("C1", "1"), ("C2", "2"), ("C3", "3"), ("C4", "4"), ("D1", "100"), ("D2", "200"), ("D3", "300"), ("D4", "400"),
            ("A5", "0"), ("B5", "zero"), ("B6", "empty"), ("A7", "=\"\""), ("B7", "text"),
            ("A8", "Q1"), ("B8", "Q2"), ("C8", "Q3"), ("A9", "April"), ("B9", "May"), ("C9", "June"), ("A10", "111"), ("C10", "333"));
        return new(Guid.NewGuid(), [data, Sheet("Report", formulas)]);
    }

    private static Worksheet Sheet(string name, params (string Address, string Input)[] cells) =>
        Worksheet.Create(name) with { Cells = cells.ToImmutableDictionary(item => A(item.Address), item => new Cell(item.Input)) };

    private static CellAddress A(string value) => CellAddress.TryParse(value, out var position) ? position :
        throw new ArgumentException(nameof(value));
}
