using System.IO.Compression;
using System.Xml.Linq;
using Jalium.Works.Engine;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorkbookLookupTests
{
    [Theory]
    [InlineData("=XLOOKUP(20,'Source Data'!A1:A4,'Source Data'!B1:B4,1/0,0,-1)", "last")]
    [InlineData("=XLOOKUP(25,'Source Data'!A1:A4,'Source Data'!B1:B4,,1)", "third")]
    [InlineData("=XLOOKUP(25,'Source Data'!A1:A4,'Source Data'!B1:B4,,-1)", "second")]
    [InlineData("=XLOOKUP(50,'Source Data'!A1:A4,'Source Data'!B1:B4,\"Missing\")", "Missing")]
    [InlineData("=XLOOKUP(40,'Source Data'!E1:E5,'Source Data'!G1:G5)", "0")]
    [InlineData("=XMATCH(20,'Source Data'!A1:A4,0,-1)", "4")]
    [InlineData("=XMATCH(25,'Source Data'!E1:E5,1,2)", "4")]
    [InlineData("=XMATCH(15,'Source Data'!L1:L3,-1,-2)", "3")]
    [InlineData("=XMATCH(\"Gra*\",'Source Data'!C1:C4,2,-1)", "4")]
    [InlineData("=MATCH(\"grape~*\",'Source Data'!C1:C4,0)", "4")]
    [InlineData("=MATCH(25,'Source Data'!E1:E4,1)", "3")]
    [InlineData("=VLOOKUP(17,'Source Data'!E1:F4,2,TRUE)", "ten")]
    [InlineData("=VLOOKUP(20,'Source Data'!A1:B4,2,FALSE)", "second")]
    [InlineData("=VLOOKUP(99,'Source Data'!A1:B4,2,FALSE)", "#N/A")]
    [InlineData("=HLOOKUP(20,'Source Data'!H1:J2,2,FALSE)", "twenty")]
    [InlineData("=LOOKUP(25,'Source Data'!E1:E4,'Source Data'!F1:F4)", "twenty duplicate")]
    [InlineData("=INDEX('Source Data'!A1:B4,3,2)", "second")]
    [InlineData("=INDEX('Source Data'!H2:J2,2)", "twenty")]
    [InlineData("=SUM(INDEX('Source Data'!E1:F4,0,1))", "80")]
    [InlineData("=SUM(OFFSET('Source Data'!E1,1,0,2,1))", "40")]
    [InlineData("=SUM(INDIRECT(\"'Source Data'!E1:E4\"))", "80")]
    [InlineData("=INDIRECT(\"[External.xlsx]Data!A1\")", "#REF!")]
    [InlineData("=XLOOKUP(20,'No Sheet'!A1:A4,'Source Data'!B1:B4,\"Missing\")", "#REF!")]
    [InlineData("=OFFSET('Source Data'!E1,-1,0)", "#REF!")]
    public void LookupAndReferenceFunctionsProduceDeterministicScalarResults(string formula, string expected)
    {
        var book = Workbook(formula);
        Assert.Equal(expected, new WorkbookCalculation(book).Value(book.Sheets[1].Id, Address("A1")).Display());
    }

    [Theory]
    [InlineData("=SUMIF('Source Data'!A1:A4,\">20\")", "30")]
    [InlineData("=SUMIF('Source Data'!C1:C4,\"gra*\",'Source Data'!A1)", "40")]
    [InlineData("=SUMIF('Source Data'!C1:C4,\"<>gra*\",'Source Data'!A1:A4)", "40")]
    [InlineData("=SUMIFS('Source Data'!A1:A4,'Source Data'!C1:C4,\"g*\",'Source Data'!A1:A4,\">=20\")", "70")]
    [InlineData("=COUNTIF('Source Data'!C1:C4,\"grape~*\")", "1")]
    [InlineData("=COUNTIF('Source Data'!C1:C5,\"\")", "1")]
    [InlineData("=COUNTIFS('Source Data'!A1:A4,\">=20\",'Source Data'!C1:C4,\"gra*\")", "2")]
    [InlineData("=AVERAGEIF('Source Data'!C1:C4,\"GALA\",'Source Data'!A1)", "30")]
    [InlineData("=AVERAGEIFS('Source Data'!A1:A4,'Source Data'!A1:A4,\">=20\",'Source Data'!C1:C4,\"gra*\")", "20")]
    [InlineData("=AVERAGEIF('Source Data'!C1:C4,\"Missing\",'Source Data'!A1:A4)", "#DIV/0!")]
    [InlineData("=SUMIFS('Source Data'!A1:A3,'Source Data'!C1:C4,\"gra*\")", "#VALUE!")]
    public void ConditionalAggregatesUseTypedValuesShapeAndWildcards(string formula, string expected)
    {
        var book = Workbook(formula);
        Assert.Equal(expected, new WorkbookCalculation(book).Value(book.Sheets[1].Id, Address("A1")).Display());
    }

    [Fact]
    public async Task NewLookupFunctionsUseOpenXmlFuturePrefixesAndKeepTheirLocalNames()
    {
        const string Formula = "=XLOOKUP(20,'Source Data'!A1:A4,'Source Data'!B1:B4)&XMATCH(20,'Source Data'!A1:A4,0,-1)&\"XMATCH(\"";
        var book = Workbook(Formula);
        using var stream = new MemoryStream();
        await DocumentStore.WriteCopyAsync(DocumentSession.FromDocument(book), stream, EngineFormat.Xlsx);
        stream.Position = 0;
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true))
        using (var worksheet = archive.GetEntry("xl/worksheets/sheet2.xml")!.Open())
        {
            string stored = XDocument.Load(worksheet).Descendants().Single(element => element.Name.LocalName == "f").Value;
            Assert.StartsWith("_xlfn.XLOOKUP(", stored);
            Assert.Contains("&_xlfn.XMATCH(", stored);
            Assert.EndsWith("&\"XMATCH(\"", stored);
        }
        stream.Position = 0;
        var opened = await DocumentStore.OpenAsync(stream, "lookup.xlsx");
        var actual = Assert.IsType<WorkbookDocument>(opened.Snapshot.Document);
        Assert.Equal(Formula, actual.Sheets[1].Cells[Address("A1")].Input);
        Assert.Equal("second4XMATCH(", new WorkbookCalculation(actual).Value(actual.Sheets[1].Id, Address("A1")).Text);
    }

    private static WorkbookDocument Workbook(string formula)
    {
        var source = Worksheet.Create("Source Data");
        var cells = new Dictionary<string, string>
        {
            ["A1"] = "30", ["A2"] = "10", ["A3"] = "20", ["A4"] = "20",
            ["B1"] = "third", ["B2"] = "first", ["B3"] = "second", ["B4"] = "last",
            ["C1"] = "Gala", ["C2"] = "garden", ["C3"] = "grape", ["C4"] = "grape*",
            ["E1"] = "10", ["E2"] = "20", ["E3"] = "20", ["E4"] = "30", ["E5"] = "40",
            ["F1"] = "ten", ["F2"] = "twenty", ["F3"] = "twenty duplicate", ["F4"] = "thirty",
            ["H1"] = "10", ["I1"] = "20", ["J1"] = "30", ["H2"] = "ten", ["I2"] = "twenty", ["J2"] = "thirty",
            ["L1"] = "30", ["L2"] = "20", ["L3"] = "10"
        };
        source = source with { Cells = source.Cells.AddRange(cells.Select(pair => KeyValuePair.Create(Address(pair.Key), new Cell(pair.Value)))) };
        var report = Worksheet.Create("Report");
        report = report with { Cells = report.Cells.Add(Address("A1"), new Cell(formula)) };
        return new WorkbookDocument(Guid.NewGuid(), [source, report]);
    }

    private static CellAddress Address(string address) => CellAddress.TryParse(address, out var result) ? result : throw new ArgumentException(nameof(address));
}
