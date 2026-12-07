using System.Collections.Immutable;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorkbookQueryTransformTests
{
    [Fact]
    public async Task AppendAlignsColumnsAndReportsItsSourceVersion()
    {
        await using var session = ExcelSdk.Create();
        await Load(session, Definition(session, "Later orders", "J1"), "Qty,Item,Area\n5,002,West");
        var cache = Assert.Single(ExcelSdk.GetDataConnections(session));
        var definition = Definition(session, "All orders", "A1",
            new WorkbookDataStep(WorkbookDataStepKind.Append, []) { AppendConnectionId = cache.Definition.Id });
        var before = session.GetSnapshot();
        var result = await Preview(session, definition, "Item,Qty\n001,3");
        var appended = Assert.Single(result.Steps);
        Assert.Equal(new[] { "Item", "Qty" }, appended.InputSchema.Select(column => column.Name));
        Assert.Equal(new[] { "Item", "Qty", "Area" }, appended.OutputSchema.Select(column => column.Name));
        Assert.Equal(2, appended.RowCount);
        Assert.Equal(new[] { Text("001"), Number(3), FormulaValue.Blank }, appended.Sample[0]);
        Assert.Equal(new[] { Text("002"), Number(5), Text("West") }, appended.Sample[1]);
        Assert.Equal(new WorkbookDataReferenceVersion(cache.Definition.Id, cache.OutputSha256, cache.ObservedAt),
            Assert.Single(result.References));
        Assert.Equal(before, session.GetSnapshot());
        ExcelSdk.ApplyDataConnection(session, result);
        Assert.True(session.Undo());
        Assert.Equal(before.Document, session.GetSnapshot().Document);
    }

    [Theory]
    [InlineData(WorkbookDataJoinKind.Inner, 4)]
    [InlineData(WorkbookDataJoinKind.LeftOuter, 6)]
    [InlineData(WorkbookDataJoinKind.RightOuter, 5)]
    [InlineData(WorkbookDataJoinKind.FullOuter, 7)]
    [InlineData(WorkbookDataJoinKind.LeftAnti, 2)]
    [InlineData(WorkbookDataJoinKind.RightAnti, 1)]
    [InlineData(WorkbookDataJoinKind.LeftSemi, 2)]
    [InlineData(WorkbookDataJoinKind.RightSemi, 2)]
    public async Task JoinKindsHandleManyToManyMatching(WorkbookDataJoinKind kind, int count)
    {
        await using var session = ExcelSdk.Create();
        var right = Definition(session, "Lookup", "J1");
        await Load(session, right, "Id,Value\n2,E\n2,W\n4,S");
        var joined = await Preview(session, Definition(session, "Joined", "A1",
            new WorkbookDataStep(WorkbookDataStepKind.Merge, ["Id"]) { Merge = new(right.Id, ["Id"], kind) }),
            "Id,Value\n1,A\n2,B\n2,C\n3,D");

        Assert.True(joined.CanApply);
        Assert.Equal(count, joined.RowCount);
        if (kind == WorkbookDataJoinKind.FullOuter)
        {
            Assert.Equal(new[] { "Id", "Value", "Right.Value" }, joined.OutputSchema.Select(column => column.Name));
            Assert.Equal(new[] { Number(1), Text("A"), FormulaValue.Blank }, joined.Sample[0]);
            Assert.Equal(new[] { Number(2), Text("B"), Text("E") }, joined.Sample[1]);
            Assert.Equal(new[] { Number(2), Text("B"), Text("W") }, joined.Sample[2]);
            Assert.Equal(new[] { Number(4), FormulaValue.Blank, Text("S") }, joined.Sample[6]);
        }
        if (kind == WorkbookDataJoinKind.RightAnti)
            Assert.Equal(new[] { Number(4), Text("S") }, Assert.Single(joined.Sample));
    }

    [Fact]
    public async Task JoinUsesOrderedTypedKeysAndAllowsExplicitExpansion()
    {
        await using var session = ExcelSdk.Create();
        var right = Definition(session, "Terms", "J1") with { Source = new(WorkbookDataConnector.Json, "Terms") };
        await Load(session, right, """
            [{"Person":1,"Area":"East","Cost":7,"Internal":"hidden"},
             {"Person":"1","Area":"East","Cost":9},
             {"Person":1,"Area":"east","Cost":11},
             {"Person":null,"Area":"East","Cost":13}]
            """);
        var left = Definition(session, "Offers", "A1", new WorkbookDataStep(WorkbookDataStepKind.Merge, ["Buyer", "Zone"])
        {
            Merge = new(right.Id, ["Person", "Area"]) { ExpandColumns = ["Cost"], Prefix = "Terms." }
        }) with { Source = new(WorkbookDataConnector.Json, "Offers") };
        var result = await Preview(session, left, """
            [{"Buyer":1,"Zone":"East"},{"Buyer":"1","Zone":"East"},{"Buyer":null,"Zone":"East"}]
            """);
        Assert.True(result.CanApply);
        Assert.Equal(new[] { "Buyer", "Zone", "Terms.Cost" }, result.OutputSchema.Select(column => column.Name));
        Assert.Equal(new[] { Number(7), Number(9), Number(13) }, result.Sample.Select(row => row[2]));
    }

    [Fact]
    public async Task GroupAndCustomColumnPreserveTypesAndStepSamples()
    {
        await using var session = ExcelSdk.Create();
        var definition = Definition(session, "Orders", "A1",
            new(WorkbookDataStepKind.AddColumn, ["Gross"])
            {
                Expression = "if [Qty] = null then null else [Qty] * [Price]"
            },
            new(WorkbookDataStepKind.Group, ["Area"])
            {
                Aggregates = [new("Rows", WorkbookDataAggregateKind.CountRows),
                    new("Known", WorkbookDataAggregateKind.CountValues, "Gross"),
                    new("Gross", WorkbookDataAggregateKind.Sum, "Gross"),
                    new("Mean", WorkbookDataAggregateKind.Average, "Gross"),
                    new("Low", WorkbookDataAggregateKind.Minimum, "Gross"),
                    new("High", WorkbookDataAggregateKind.Maximum, "Gross")]
            });
        var result = await Preview(session, definition, "Area,Qty,Price\nWest,2,7\nWest,3,10\nWest,,11\nEast,1,6");
        Assert.True(result.CanApply);
        Assert.Equal(4, result.Steps[0].RowCount);
        Assert.Equal(Number(14), result.Steps[0].Sample[0][3]);
        Assert.Equal(FormulaValue.Blank, result.Steps[0].Sample[2][3]);
        Assert.Equal(2, result.Steps[1].RowCount);
        Assert.Equal(new[] { Text("West"), Number(3), Number(2), Number(44), Number(22), Number(14), Number(30) },
            result.Sample[0]);
        AssertSamples(result.Sample, result.Steps[1].Sample);
    }

    [Fact]
    public async Task PivotRequiresAnAggregationForDuplicateKeysAndUnpivotsNonNullCells()
    {
        await using var session = ExcelSdk.Create();
        var strict = new WorkbookDataStep(WorkbookDataStepKind.Pivot, ["Quarter"])
        {
            Pivot = new("Amount") { Values = ["Q1", "Q2", "Q3"] }
        };
        const string source = "Area,Quarter,Amount\nEast,Q1,3\nEast,Q1,4\nEast,Q3,6\nWest,Q2,8";
        var definition = Definition(session, "Quarterly", "A1", strict);
        var bad = await Preview(session, definition, source);
        Assert.False(bad.CanApply);
        Assert.Equal(3, Assert.Single(bad.Steps[0].Issues).Row);
        var summed = strict with { Pivot = strict.Pivot! with { Aggregate = WorkbookDataAggregateKind.Sum } };
        var good = await Preview(session, definition with
        {
            Steps = [summed, new(WorkbookDataStepKind.Unpivot, ["Area"]) { Unpivot = new("Quarter", "Amount", OtherColumns: true) }]
        }, source);
        Assert.True(good.CanApply);
        Assert.Equal(new[] { Text("East"), Number(7), FormulaValue.Blank, Number(6) }, good.Steps[0].Sample[0]);
        Assert.Equal(new[] { Text("East"), Text("Q1"), Number(7) }, good.Sample[0]);
        Assert.Equal(new[] { Text("East"), Text("Q3"), Number(6) }, good.Sample[1]);
        Assert.Equal(new[] { Text("West"), Text("Q2"), Number(8) }, good.Sample[2]);
        Assert.Equal(3, good.RowCount);
    }

    [Fact]
    public async Task ScalarExpressionsShortCircuitAndDiagnoseRowAndUpstreamErrors()
    {
        await using var session = ExcelSdk.Create();
        var expression = new WorkbookDataStep(WorkbookDataStepKind.AddColumn, ["Label"])
        {
            Expression = """if ([Qty] ?? 0) = 0 then "Empty" else Text.Upper([Item]) & "-" & Text.From(12 / [Qty])"""
        };
        var source = "Item,Qty\nabc,3\ndef,0\nghi,\njkl,n/a";
        var definition = Definition(session, "Labels", "A1", expression);
        var partial = await Preview(session, definition, source);
        Assert.False(partial.CanApply);
        var step = Assert.Single(partial.Steps);
        Assert.Equal(5, Assert.Single(step.Issues).Row);
        Assert.Equal(Text("ABC-4"), step.Sample[0][2]);
        Assert.Equal(Text("Empty"), step.Sample[1][2]);
        Assert.Equal(Text("Empty"), step.Sample[2][2]);

        var broken = await Preview(session, definition with { Steps = [new(WorkbookDataStepKind.SelectColumns, ["Item"]), expression] }, source);
        Assert.False(broken.CanApply);
        Assert.Contains("Qty", Assert.Single(broken.Steps[1].Issues).Message);
        var repaired = await Preview(session, definition with { Steps = [new(WorkbookDataStepKind.SelectColumns, ["Item", "Qty"]), expression] },
            "Item,Qty\nabc,3\ndef,0");
        Assert.True(repaired.CanApply);
        Assert.True(ExcelSdk.ApplyDataConnection(session, repaired).Changed);
    }

    [Fact]
    public async Task ReferencesRejectManualEditsRemovalAndCycles()
    {
        await using var session = ExcelSdk.Create();
        var left = Definition(session, "Left", "A1");
        await Load(session, left, "Item,Qty\n001,2");
        var right = Definition(session, "Right", "J1", new WorkbookDataStep(WorkbookDataStepKind.Append, []) { AppendConnectionId = left.Id });
        await Load(session, right, "Item,Qty\n002,4");
        var cycle = await Preview(session, left with
        {
            Steps = [new(WorkbookDataStepKind.Append, []) { AppendConnectionId = right.Id }]
        }, "Item,Qty\n001,3");
        Assert.False(cycle.CanApply);
        Assert.Contains("循环", Assert.Single(cycle.Steps[0].Issues).Message);

        var third = Definition(session, "Combined", "S1", new WorkbookDataStep(WorkbookDataStepKind.Append, []) { AppendConnectionId = left.Id });
        await Load(session, third, "Item,Qty\n003,8");
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "tests",
            [new SetCells(left.WorksheetId, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A("B2"), new("10", CellValueKind.Number)))]));
        var before = session.GetSnapshot();
        var invalid = await Preview(session, third, "Item,Qty\n003,9");
        Assert.False(invalid.CanApply);
        Assert.Contains("已编辑", Assert.Single(invalid.Steps[0].Issues).Message);
        Assert.Equal(before, session.GetSnapshot());

        ExcelSdk.RemoveDataConnection(session, left.Id);
        var removed = await Preview(session, third, "Item,Qty\n003,9");
        Assert.False(removed.CanApply);
        Assert.Contains("已移除", Assert.Single(removed.Steps[0].Issues).Message);
        Assert.Equal("8", ExcelSdk.GetDocument(session).Sheets[0].Cells[A("T2")].Input);
    }

    [Theory]
    [InlineData(WorksFormat.Xlsx)]
    [InlineData(WorksFormat.Works)]
    public async Task QueryRecipeAndLineageSurviveReopenAndOutputDriftNeedsConsent(WorksFormat format)
    {
        await using var session = ExcelSdk.Create();
        var input = Definition(session, "April", "J1");
        await Load(session, input, "Qty,Price\n2,3");
        var output = Definition(session, "All months", "A1",
            new(WorkbookDataStepKind.Append, []) { AppendConnectionId = input.Id },
            new(WorkbookDataStepKind.AddColumn, ["Gross"]) { Expression = "[Qty] * [Price]" });
        var original = await Load(session, output, "Qty,Price\n5,7");

        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, format);
        stream.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(stream, new WorksOpenOptions("Orders" + DocumentStore.Extension(format)));
        var restored = ExcelSdk.GetDataConnections(reopened).Single(item => item.Definition.Id == output.Id);
        Assert.Equal(Assert.Single(original.References), Assert.Single(restored.References));
        Assert.Equal("[Qty] * [Price]", restored.Definition.Steps[1].Expression);
        var unchanged = await Preview(reopened, restored.Definition, "Qty,Price\n5,7");
        AssertSamples(original.Sample, unchanged.Sample);
        Assert.False(unchanged.RequiresSchemaConsent);

        await Load(reopened, input, "Qty,Price,Area\n2,3,West", acceptSchema: true);
        var changed = await Preview(reopened, restored.Definition, "Qty,Price\n5,7");
        Assert.Equal("Area", Assert.Single(changed.OutputSchemaChanges).Column);
        Assert.Empty(changed.SchemaChanges);
        Assert.True(changed.RequiresSchemaConsent);
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.ApplyDataConnection(reopened, changed));
        var oldReference = Assert.Single(restored.References);
        Assert.NotEqual(oldReference.OutputSha256, Assert.Single(changed.References).OutputSha256);
        Assert.True(ExcelSdk.ApplyDataConnection(reopened, changed, acceptSchemaChange: true).Changed);
    }

    [Fact]
    public async Task JoinExpansionStopsAtOutputBudget()
    {
        await using var session = ExcelSdk.Create();
        var right = Definition(session, "Repeated IDs", "J1");
        string csv = "Id,Value\n" + string.Join("\n", Enumerable.Repeat("1,X", 154));
        await Load(session, right, csv);
        var before = session.GetSnapshot();
        var result = await Preview(session, Definition(session, "Growth", "A1",
            new WorkbookDataStep(WorkbookDataStepKind.Merge, ["Id"]) { Merge = new(right.Id, ["Id"], WorkbookDataJoinKind.Inner) }), csv);
        Assert.False(result.CanApply);
        Assert.Contains("预算", Assert.Single(result.Steps[0].Issues).Message);
        Assert.Equal(before, session.GetSnapshot());
    }

    private static WorkbookDataConnectionDefinition Definition(WorksSession session, string name, string anchor,
        params WorkbookDataStep[] steps) => new(Guid.NewGuid(), name, new(WorkbookDataConnector.Csv, name),
            ExcelSdk.GetDocument(session).Sheets[0].Id, A(anchor), [.. steps]);
    private static CellAddress A(string address) => CellAddress.TryParse(address, out var parsed) ? parsed : throw new ArgumentException(address);
    private static FormulaValue Text(string value) => FormulaValue.String(value);
    private static FormulaValue Number(double value) => FormulaValue.Numeric(value);

    private static void AssertSamples(ImmutableArray<ImmutableArray<FormulaValue>> expected,
        ImmutableArray<ImmutableArray<FormulaValue>> actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (int row = 0; row < expected.Length; row++)
            Assert.Equal<FormulaValue>(expected[row], actual[row]);
    }

    private static Task<WorkbookDataPreview> Preview(WorksSession session, WorkbookDataConnectionDefinition definition, string source) =>
        ExcelSdk.PreviewDataConnectionAsync(session, definition, Encoding.UTF8.GetBytes(source));

    private static async Task<WorkbookDataPreview> Load(WorksSession session, WorkbookDataConnectionDefinition definition, string source,
        bool acceptSchema = false)
    {
        var preview = await Preview(session, definition, source);
        Assert.True(preview.CanApply, string.Join(", ", preview.Issues.Concat(preview.Steps.SelectMany(step => step.Issues)).Select(issue => issue.Message)));
        ExcelSdk.ApplyDataConnection(session, preview, acceptSchemaChange: acceptSchema);
        return preview;
    }
}
