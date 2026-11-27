using System.Collections.Immutable;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorkbookDataConnectionTests
{
    [Fact]
    public async Task CsvPreviewProjectsAndConvertsColumnsWhileKeepingFormulaTextInert()
    {
        await using var session = ExcelSdk.Create();
        var previous = session.GetSnapshot();
        var definition = Definition(session) with
        {
            Steps = [new(WorkbookDataStepKind.ConvertColumn, ["Qty"], WorkbookDataType.Number),
                new(WorkbookDataStepKind.SelectColumns, ["Qty", "Item", "Comment"])]
        };
        var bytes = Encoding.UTF8.GetBytes("Item,Qty,Comment,Unused\r\n001,2,\"=1+1\",x\r\n002,03,\"a,b\",y");
        var preview = await ExcelSdk.PreviewDataConnectionAsync(session, definition, bytes);
        Assert.True(preview.CanApply, string.Join(", ", preview.Issues.Select(issue => issue.Message)));
        Assert.Equal(2, preview.RowCount);
        Assert.Equal(WorkbookDataType.Mixed, preview.SourceSchema[1].Type);
        Assert.Equal(WorkbookDataType.Number, preview.Steps[0].OutputSchema[1].Type);
        Assert.Equal(new[] { "Qty", "Item", "Comment" }, preview.OutputSchema.Select(column => column.Name));
        Assert.Equal(3, preview.Sample[1][0].Number);
        Assert.Equal("002", preview.Sample[1][1].Text);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), preview.SourceSha256);
        Assert.Equal(previous, session.GetSnapshot());
        Assert.True(ExcelSdk.ApplyDataConnection(session, preview).Changed);
        var sheet = ExcelSdk.GetDocument(session).Sheets[0];
        Assert.Equal("a,b", sheet.Cells[A("E4")].Input);
        Assert.False(sheet.Cells[A("E3")].IsFormula);
        Assert.Equal("=1+1", sheet.Cells[A("E3")].Input);
        Assert.Single(ExcelSdk.GetDataConnections(session));
        Assert.True(session.Undo());
        Assert.Equal(previous.Document, session.GetSnapshot().Document);
    }

    [Theory]
    [InlineData(WorkbookDataConnector.Tsv, "Data.tsv", "Item\tNumber\tEnabled\n001\t23\tTRUE")]
    [InlineData(WorkbookDataConnector.Text, "Data.txt", "Item;Number;Enabled\n001;23;TRUE")]
    [InlineData(WorkbookDataConnector.Json, "Data.json", "[{\"Item\":\"001\",\"Number\":23,\"Enabled\":true}]")]
    [InlineData(WorkbookDataConnector.Xml, "Data.xml", "<rows><row><Item>001</Item><Number>23</Number><Enabled>true</Enabled></row></rows>")]
    public async Task RegisteredConnectorsMaterializeExplicitScalarTypes(WorkbookDataConnector kind, string name, string source)
    {
        await using var session = ExcelSdk.Create();
        var definition = Definition(session) with
        {
            Source = new(kind, name, WorksheetTextEncoding.Utf16LittleEndian, TextDelimiter: ';')
        };
        var bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(source)).ToArray();
        var result = await ExcelSdk.PreviewDataConnectionAsync(session, definition, bytes);
        Assert.True(result.CanApply);
        Assert.Equal(5, ExcelSdk.DataConnectors.Length);
        Assert.Equal(new[] { WorkbookDataType.Text, WorkbookDataType.Number, WorkbookDataType.Boolean }, result.OutputSchema.Select(column => column.Type));
        Assert.Equal(new[] { FormulaValue.String("001"), FormulaValue.Numeric(23), FormulaValue.Boolean(true) }, result.Sample.Single());
        ExcelSdk.ApplyDataConnection(session, result);
        Assert.Equal(CellValueKind.Boolean, ExcelSdk.GetDocument(session).Sheets[0].Cells[A("E3")].ValueKind);
    }

    [Fact]
    public async Task RefreshRequiresDriftConsentAndClearsOnlyThePriorOwnedTail()
    {
        await using var session = ExcelSdk.Create();
        var definition = Definition(session);
        await Apply(session, definition, "Item,Qty\n001,3\n002,4");
        var before = session.GetSnapshot();
        var newer = await Preview(session, definition, "Item,Qty\n001,none");
        var drift = Assert.Single(newer.SchemaChanges);
        Assert.Equal(new WorkbookDataSchemaChange("Qty", WorkbookDataType.Number, WorkbookDataType.Text), drift);
        Assert.True(newer.CanApply);
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.ApplyDataConnection(session, newer));
        Assert.Equal(before, session.GetSnapshot());
        ExcelSdk.ApplyDataConnection(session, newer, acceptSchemaChange: true);
        var sheet = ExcelSdk.GetDocument(session).Sheets[0];
        Assert.Equal("none", sheet.Cells[A("D3")].Input);
        Assert.False(sheet.Cells.ContainsKey(A("D4")));
        Assert.True(session.Undo());
        Assert.Equal(before.Document, session.GetSnapshot().Document);
    }

    [Fact]
    public async Task PreviewDiagnosesStepErrorsAndRefusesToOverwriteAnEditedRefreshRegion()
    {
        await using var session = ExcelSdk.Create();
        var definition = Definition(session) with
        {
            Steps =
            [
                new(WorkbookDataStepKind.ConvertColumn, ["Qty"], WorkbookDataType.Number),
                new(WorkbookDataStepKind.SelectColumns, ["Qty", "Unknown"])
            ]
        };
        var blocked = await Preview(session, definition, "Item,Qty\n001,broken");
        Assert.False(blocked.CanApply);
        Assert.Equal(2, Assert.Single(blocked.Steps[0].Issues).Row);
        Assert.Equal("Unknown", Assert.Single(blocked.Steps[1].Issues).Column);
        definition = definition with { Steps = [] };
        await Apply(session, definition, "Item,Qty\n001,3");
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "tests",
            [new SetCells(definition.WorksheetId, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A("C3"), new("manual")))]));
        var revised = await Preview(session, definition, "Item,Qty\n001,5");
        Assert.False(revised.CanApply);
        Assert.Contains("已编辑", Assert.Single(revised.Issues).Message);
        ExcelSdk.RemoveDataConnection(session, definition.Id);
        Assert.Empty(ExcelSdk.GetDataConnections(session));
        Assert.Equal("manual", ExcelSdk.GetDocument(session).Sheets[0].Cells[A("C3")].Input);
    }

    [Fact]
    public async Task RevisionConflictCancellationAndUnsupportedXmlDoNotMutateTheWorkbook()
    {
        await using var session = ExcelSdk.Create();
        var definition = Definition(session);
        var earlier = await Preview(session, definition, "Item,Qty\n001,3");
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "tests",
            [new SetCells(definition.WorksheetId, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A("A1"), new("changed")))]));
        var changed = session.GetSnapshot();
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await ExcelSdk.PreviewDataConnectionAsync(session, definition, Encoding.UTF8.GetBytes("Item\n001"), cancellationToken: new(true)));
        Assert.Throws<WorksSdkException>(() => ExcelSdk.ApplyDataConnection(session, earlier));
        var xml = definition with { Source = new(WorkbookDataConnector.Xml, "Data.xml") };
        await Assert.ThrowsAsync<XmlException>(() => Preview(session, xml,
            "<!DOCTYPE rows SYSTEM \"https://external.invalid/data.dtd\"><rows><row><Item>1</Item></row></rows>"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Preview(session,
            definition with { Source = new(WorkbookDataConnector.Json, "Data.json") }, "[{\"broken\":{\"nested\":1}}]"));
        Assert.Equal(changed, session.GetSnapshot());
    }

    [Theory]
    [InlineData(Format.Xlsx)]
    [InlineData(Format.Works)]
    public async Task ReopenedConnectionRefreshesWithoutNativeExecutableConnectionOrAbsoluteSourcePath(Format format)
    {
        await using var session = ExcelSdk.Create();
        var definition = Definition(session);
        await Apply(session, definition, "Item,Qty\n001,0.1\n002,2");
        using var data = new MemoryStream();
        await session.SaveCopyAsync(data, format);
        if (format == Format.Xlsx)
        {
            using var package = SpreadsheetDocument.Open(new MemoryStream(data.ToArray()), false);
            Assert.Empty(new OpenXmlValidator().Validate(package).Select(issue => issue.Description));
            data.Position = 0;
            using var zip = new ZipArchive(data, ZipArchiveMode.Read, leaveOpen: true);
            Assert.Null(zip.GetEntry("xl/connections.xml"));
        }
        data.Position = 0;
        await using var opened = await ExcelSdk.OpenAsync(data, new WorksOpenOptions("Report" + DocumentStore.Extension(format)));
        var restored = Assert.Single(ExcelSdk.GetDataConnections(opened));
        Assert.Equal(definition.Id, restored.Definition.Id);
        Assert.Equal("Data.csv", restored.Definition.Source.Label);
        Assert.Equal(new CellRange(A("C2"), A("D4")), restored.OutputRange);
        Assert.DoesNotContain(opened.Compatibility, item => item.Code == "XLS-DATA-CONNECTIONS");
        var refreshed = await Apply(opened, restored.Definition, "Item,Qty\n001,0.2");
        Assert.True(refreshed.CanApply);
        Assert.Equal(0.2, new WorkbookCalculation(ExcelSdk.GetDocument(opened)).Value(definition.WorksheetId, A("D3")).Number);
    }

    private static WorkbookDataConnectionDefinition Definition(WorksSession session) =>
        new(Guid.NewGuid(), "Local source", new(WorkbookDataConnector.Csv, "Data.csv"), ExcelSdk.GetDocument(session).Sheets[0].Id, A("C2"), []);
    private static CellAddress A(string input) => CellAddress.TryParse(input, out var address) ? address : throw new ArgumentException(input);
    private static Task<WorkbookDataPreview> Preview(WorksSession session, WorkbookDataConnectionDefinition definition, string input) =>
        ExcelSdk.PreviewDataConnectionAsync(session, definition, Encoding.UTF8.GetBytes(input));
    private static async Task<WorkbookDataPreview> Apply(WorksSession session, WorkbookDataConnectionDefinition definition, string input)
    {
        var plan = await Preview(session, definition, input);
        Assert.True(plan.CanApply, string.Join(", ", plan.Issues.Select(issue => issue.Message)));
        ExcelSdk.ApplyDataConnection(session, plan);
        return plan;
    }
}
