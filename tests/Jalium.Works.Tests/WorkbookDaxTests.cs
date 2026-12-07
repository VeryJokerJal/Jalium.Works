using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WorkbookDaxTests
{
    // A linked-table Excel Data Model used the same rows and relationship keys.
    // ADO evaluated each measure and ADDCOLUMNS evaluated the same expression with a row context.
    [Theory]
    [InlineData(Format.Xlsx)]
    [InlineData(Format.Works)]
    public async Task ExcelScalarExpressionAndCalculatedColumnUseDifferentContexts(Format format)
    {
        var fixture = Fixture();
        const string expression = "CALCULATE(SUM(Sales[Amount]))";
        var amount = fixture.Measure("Base Amount", "SUM(Sales[Amount])");
        var premium = fixture.Measure("With surcharge", "[Base Amount] * 2");
        var total = fixture.Measure("Calculation", expression);
        var rowAmount = Calculation("Row amount", expression);
        var sameMeasure = Calculation("By measure", "[Base Amount]");
        var adjusted = Calculation("By dependent measure", "[With surcharge]");
        var withoutTransition = Calculation("Unscoped", "SUM(Sales[Amount])");
        var products = fixture.Products with
        {
            Columns = fixture.Products.Columns.AddRange(new[] { rowAmount, sameMeasure, adjusted, withoutTransition })
        };
        var model = fixture.Model with
        {
            Tables = fixture.Model.Tables.Replace(fixture.Products, products),
            Measures = [amount, premium, total]
        };
        await using var session = ExcelSdk.Create();
        ExcelSdk.SetDataModel(session, model);
        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, format);
        stream.Position = 0;
        await using var restored = await ExcelSdk.OpenAsync(stream, new WorksOpenOptions("Dax" + DocumentStore.Extension(format)));
        var persisted = ExcelSdk.GetDataModel(restored);
        var columns = persisted.Table("Products").Columns;
        Assert.Equal(expression, columns[3].Expression);
        Assert.Equal(expression, persisted.Measures.Single(measure => measure.Id == total.Id).Expression);
        Assert.Equal(new long?[] { 117, 43, 100, null }, Numbers(columns[3]));
        Assert.Equal(new long?[] { 117, 43, 100, null }, Numbers(columns[4]));
        Assert.Equal(new long?[] { 234, 86, 200, null }, Numbers(columns[5]));
        Assert.Equal(new long?[] { 310, 310, 310, 310 }, Numbers(columns[6]));

        var query = new WorkbookModelQuery(fixture.Sales.Id, [products.Field("Id")], [total.Id]);
        var result = ExcelSdk.QueryDataModel(restored, query);
        Assert.Equal(310, result.Totals[0].GetInteger());
        Assert.Equal(117, result.Rows.Single(row => row.Key[0] == Integer(1)).Values[0].GetInteger());
        Assert.Equal(50, result.Rows.Single(row => row.Key[0].IsBlank).Values[0].GetInteger());
        Assert.Empty(Assert.Single(ExcelSdk.GetDocument(restored).Sheets).Cells);
    }

    [Theory]
    [InlineData("CALCULATE([Base Amount], Products[Color] = \"Red\")", 217)]
    [InlineData("CALCULATE(CALCULATE([Base Amount], Products[Color] = \"Red\"), Products[Color] = \"Blue\")", 217)]
    [InlineData("CALCULATE(CALCULATE([Base Amount], KEEPFILTERS(Products[Color] = \"Red\")), Products[Color] = \"Blue\")", null)]
    [InlineData("CALCULATE(CALCULATE([Base Amount], ALL(Products)), Products[Color] = \"Blue\")", 310)]
    [InlineData("CALCULATE([Base Amount], FILTER(ALL(Sales[Amount]), Sales[Amount] > 39))", 220)]
    [InlineData("CALCULATE([Base Amount], Products[Color] = \"Red\", Products[Color] = \"Blue\")", null)]
    [InlineData("CALCULATE(CALCULATE([Base Amount], ALLEXCEPT(Products, Products[GroupName])), Products[GroupName] = \"Hardware\", Products[Color] = \"Red\")", 160)]
    [InlineData("CALCULATE([Base Amount], Products[Color] = \"Red\", FILTER(VALUES(Products[Id]), ISFILTERED(Products[Color])))", null)]
    [InlineData("CALCULATE(CALCULATE([Base Amount], Sales[Amount] = MAX(Sales[Amount])), Products[Id] = 2)", 30)]
    [InlineData("CALCULATE(COUNTROWS(Products), FILTER(Sales, Sales[Amount] > 55))", 2)]
    [InlineData("CALCULATE(COUNTROWS(ALL(Products[Color])), Products[GroupName] = \"Hardware\")", 3)]
    [InlineData("COUNTROWS(VALUES(Products[Id]))", 5)]
    [InlineData("COUNTROWS(DISTINCT(Products[Id]))", 4)]
    [InlineData("SUMX(FILTER(Sales, RELATED(Products[GroupName]) = \"Hardware\"), Sales[Amount])", 160)]
    [InlineData("COUNTROWS(CALCULATETABLE(VALUES(Products[Id]), CROSSFILTER(Sales[ProductId], Products[Id], BOTH), Sales[Amount] > 55))", 2)]
    [InlineData("CALCULATE([Base Amount], CROSSFILTER(Products[Id], Sales[ProductId], NONE), Products[Id] = 2)", 310)]
    public void FilterArgumentsAndRelationshipDirection(string expression, int? expected)
    {
        var model = Fixture();
        var result = Measure(model, expression);
        Assert.Equal(expected, result.IsBlank ? null : (int?)result.GetInteger());
    }

    [Fact]
    public void TupleFiltersKeepTheirPairsAndProjectDuringRemoval()
    {
        var model = Fixture();
        const string filter = "FILTER(ALL(Products[GroupName],Products[Color]), " +
            "(Products[GroupName] = \"Hardware\" && Products[Color] = \"Red\") || " +
            "(Products[GroupName] = \"Services\" && Products[Color] = \"Blue\"))";
        Assert.Equal(117, Measure(model, $"CALCULATE([Base Amount], {filter})").GetInteger());
        Assert.Equal(260, Measure(model,
            $"CALCULATE(CALCULATE([Base Amount], REMOVEFILTERS(Products[Color])), {filter})").GetInteger());
        Assert.Equal(100, Measure(model,
            $"CALCULATE(CALCULATE([Base Amount], Products[GroupName] = \"Services\", Products[Color] = \"Red\"), {filter})").GetInteger());
    }

    [Theory]
    [InlineData("CALCULATE(CALCULATE([Base Amount], DATESYTD(Days[Day])), Days[Year] = 2024, Days[Month] = 2)", 103)]
    [InlineData("CALCULATE(CALCULATE([Base Amount], SAMEPERIODLASTYEAR(Days[Day])), Days[Year] = 2025, Days[Month] = 2)", 90)]
    [InlineData("CALCULATE([Base Amount], DATESBETWEEN(Days[Day], DATE(2024,2,27), DATE(2024,2,29)))", 90)]
    [InlineData("CALCULATE([Base Amount], DATESBETWEEN(Days[Day], BLANK(), \"2024-01-05\"))", 40)]
    [InlineData("CALCULATE([Base Amount], DATESINPERIOD(Days[Day], DATE(2024,2,29), -1, YEAR))", 120)]
    [InlineData("CALCULATE(TOTALYTD([Base Amount], Days[Day], \"6/30\"), Days[Year] = 2024, Days[Month] = 2)", 120)]
    [InlineData("CALCULATE(TOTALQTD([Base Amount], Days[Day]), Days[Year] = 2024, Days[Month] = 2)", 103)]
    [InlineData("CALCULATE(TOTALMTD([Base Amount], Days[Day]), Days[Year] = 2024, Days[Month] = 2)", 90)]
    [InlineData("CALCULATE(COUNTROWS(DATEADD(Days[Day], -1, YEAR)), Days[Day] >= DATE(2025,2,27), Days[Day] <= DATE(2025,2,28))", 3)]
    public void ClassicDateColumnIntelligence(string expression, int expected) =>
        Assert.Equal(expected, Measure(Fixture(), expression).GetInteger());

    [Fact]
    public void AlternateDateKeyIsLocalToCalculation()
    {
        var fixture = Fixture();
        var amount = fixture.Measure("Base Amount", "SUM(Sales[Amount])");
        var ship = fixture.Measure("Shipped", "CALCULATE([Base Amount], USERELATIONSHIP(Sales[ShipDay], Days[Day]))");
        var reverse = fixture.Measure("Active products",
            "CALCULATE(COUNTROWS(Products), CROSSFILTER(Sales[ProductId], Products[Id], BOTH), Sales[Amount] = 20, REMOVEFILTERS(Days))");
        var model = WorkbookModels.Prepare(fixture.Model with { Measures = [ship, amount, reverse] });
        var result = WorkbookModels.Query(model, new(fixture.Sales.Id, [], [ship.Id, amount.Id, reverse.Id],
            [new(fixture.Days.Field("Day"), [Date(2024, 3, 2)])]));
        Assert.Equal(90, result.Totals[0].GetInteger());
        Assert.True(result.Totals[1].IsBlank);
        Assert.Equal(1, result.Totals[2].GetInteger());
        Assert.False(model.Relationships.Single(rel => rel.Name == "Ship").Active);
    }

    [Fact]
    public void ContextTransitionCanReadCalculatedRelationshipKeys()
    {
        var fixture = Fixture();
        var productKey = Calculation("Join key", "[Id] * 10") with { IsKey = true };
        var foreignKey = Calculation("Join key", "[ProductId] * 10");
        var relatedSales = Calculation("Related sales", "CALCULATE(SUM(Sales[Amount]))");
        var products = fixture.Products with { Columns = fixture.Products.Columns.Add(relatedSales).Add(productKey) };
        var sales = fixture.Sales with { Columns = fixture.Sales.Columns.Add(foreignKey) };
        var relationship = fixture.Model.Relationships[0] with
        {
            From = new(products.Id, productKey.Id),
            To = new(sales.Id, foreignKey.Id)
        };
        var prepared = WorkbookModels.Prepare(fixture.Model with
        {
            Tables = [products, sales, fixture.Days],
            Relationships = fixture.Model.Relationships.SetItem(0, relationship)
        });
        Assert.Equal(new long?[] { 117, 43, 100, null }, Numbers(prepared.Table("Products").Columns[^2]));
    }

    [Fact]
    public void ContextTransitionFiltersByValuesIncludingDuplicateRows()
    {
        var ledger = new WorkbookModelTable(Guid.NewGuid(), "Ledger",
            [Integers("Batch", 1, 1, 2), Integers("Amount", 5, 5, 7)]);
        var total = new WorkbookModelMeasure(Guid.NewGuid(), ledger.Id, "Total", "SUM(Ledger[Amount])");
        var iterated = new WorkbookModelMeasure(Guid.NewGuid(), ledger.Id, "Iterated", "SUMX(Ledger, [Total])");
        var prepared = WorkbookModels.Prepare(new([ledger], [], [total, iterated], []));
        var result = WorkbookModels.Query(prepared, new(ledger.Id, [], [iterated.Id]));
        Assert.Equal(27, Assert.Single(result.Totals).GetInteger());
    }

    [Fact]
    public async Task MeasureAndCalculatedColumnCycleFailsBeforeReplacingModel()
    {
        var fixture = Fixture();
        var column = Calculation("Computed", "[Back]");
        var products = fixture.Products with { Columns = fixture.Products.Columns.Add(column) };
        var loop = new WorkbookModelMeasure(Guid.NewGuid(), fixture.Products.Id, "Back", "SUM(Products[Computed])");
        var wrong = fixture.Model with { Tables = fixture.Model.Tables.Replace(fixture.Products, products), Measures = [loop] };
        await using var session = ExcelSdk.Create();
        ExcelSdk.SetDataModel(session, fixture.Model);
        var snapshot = session.GetSnapshot();
        var error = Assert.Throws<WorksSdkException>(() => ExcelSdk.SetDataModel(session, wrong));
        var failure = Assert.IsType<WorkbookModelException>(error.InnerException);
        Assert.Equal(WorkbookModelIssueCode.CircularCalculation, failure.Issue.Code);
        Assert.Equal(snapshot, session.GetSnapshot());
    }

    [Theory]
    [InlineData("SUM(Sales[Amount], Sales[Id])")]
    [InlineData("CALCULATE([Base Amount], Products[Id] = Sales[ProductId])")]
    [InlineData("CALCULATE([Base Amount], Products[Id] = [Base Amount])")]
    [InlineData("CALCULATE([Base Amount], Sales[Id] = CALCULATE(MAX(Sales[Id])))")]
    [InlineData("CALCULATE([Base Amount], USERELATIONSHIP(Sales[Amount], Products[Id]))")]
    [InlineData("CALCULATETABLE(Products, Products[Id] = 2)")]
    public void InvalidExpressionsReportTheirMeasure(string expression)
    {
        var fixture = Fixture();
        var amount = fixture.Measure("Base Amount", "SUM(Sales[Amount])");
        var invalid = fixture.Measure("Invalid", expression);
        var failure = Assert.Throws<WorkbookModelException>(() =>
            WorkbookModels.Prepare(fixture.Model with { Measures = [amount, invalid] }));
        Assert.Equal(WorkbookModelIssueCode.InvalidExpression, failure.Issue.Code);
        Assert.Equal(invalid.Id, failure.Issue.ObjectId);
    }

    [Fact]
    public void NoncontiguousDateShiftReportsTheOffendingMeasure()
    {
        var fixture = Fixture();
        var measure = fixture.Measure("Shift", "COUNTROWS(DATEADD(Days[Day], -1, YEAR))");
        var model = WorkbookModels.Prepare(fixture.Model with { Measures = [measure] });
        var failure = Assert.Throws<WorkbookModelException>(() => WorkbookModels.Query(model,
            new(fixture.Sales.Id, [], [measure.Id], [new(fixture.Days.Field("Day"), [Date(2024,2,27),Date(2024,2,29)])])));
        Assert.Equal(measure.Id, failure.Issue.ObjectId);
        Assert.Contains("连续", failure.Issue.Message);
    }

    private static WorkbookModelValue Measure(DaxFixture fixture, string expression)
    {
        var amount = fixture.Measure("Base Amount", "SUM(Sales[Amount])");
        var measure = fixture.Measure("Result", expression);
        var prepared = WorkbookModels.Prepare(fixture.Model with { Measures = [amount, measure] });
        return WorkbookModels.Query(prepared, new(fixture.Sales.Id, [], [measure.Id])).Totals[0];
    }

    private static WorkbookModelColumn Calculation(string name, string expression) =>
        WorkbookModelColumn.Create(name, WorkbookModelType.WholeNumber, []) with { Expression = expression };

    private static IEnumerable<long?> Numbers(WorkbookModelColumn column) => Enumerable.Range(0, column.Count)
        .Select(index => column.GetValue(index) is { IsBlank: false } value ? value.GetInteger() : (long?)null);

    private static WorkbookModelValue Integer(int value) => WorkbookModelValue.FromInteger(value);

    private static WorkbookModelValue Date(int year, int month, int day) => WorkbookModelValue.FromDateTime(new(year, month, day));

    private static WorkbookModelColumn Integers(string name, params int[] values) =>
        WorkbookModelColumn.Create(name, WorkbookModelType.WholeNumber, values.Select(Integer));

    private static WorkbookModelColumn Text(string name, params string[] values) =>
        WorkbookModelColumn.Create(name, WorkbookModelType.Text, values.Select(WorkbookModelValue.FromText));

    private static WorkbookModelColumn Dates(string name, params WorkbookModelValue[] values) =>
        WorkbookModelColumn.Create(name, WorkbookModelType.DateTime, values);

    private static DaxFixture Fixture()
    {
        var products = new WorkbookModelTable(Guid.NewGuid(), "Products",
            [Integers("Id", 1, 2, 3, 4) with { IsKey = true }, Text("GroupName", "Hardware", "Hardware", "Services", "Services"),
                Text("Color", "Red", "Blue", "Red", "Blue")]);
        var sales = new WorkbookModelTable(Guid.NewGuid(), "Sales",
            [Integers("Id", 1, 2, 3, 4, 5, 6, 7, 8, 9) with { IsKey = true }, Integers("ProductId", 1, 1, 2, 3, 9, 3, 1, 2, 1),
                Dates("OrderDay", Date(2023,2,27), Date(2024,2,27), Date(2024,2,28), Date(2024,2,29), Date(2024,3,1),
                    Date(2025,2,27), Date(2025,2,28), Date(2024,1,5), Date(2023,12,31)),
                Dates("ShipDay", Date(2023,3,1), Date(2024,3,2), Date(2024,3,2), Date(2024,3,2), Date(2024,3,3),
                    Date(2025,3,3), Date(2025,3,3), Date(2024,1,9), Date(2024,1,1)),
                Integers("Amount", 10, 20, 30, 40, 50, 60, 70, 13, 17)]);
        var calendar = Enumerable.Range(0, 1096).Select(index => new DateTime(2023, 1, 1).AddDays(index)).ToArray();
        var days = new WorkbookModelTable(Guid.NewGuid(), "Days",
            [Dates("Day", calendar.Select(WorkbookModelValue.FromDateTime).ToArray()) with { IsKey = true },
                Integers("Year", calendar.Select(day => day.Year).ToArray()), Integers("Month", calendar.Select(day => day.Month).ToArray())]);
        var model = new WorkbookDataModel([sales, products, days],
            [new(Guid.NewGuid(), "Product", products.Field("Id"), sales.Field("ProductId"),
                WorkbookModelCardinality.OneToMany, WorkbookModelFilterDirection.FromTo),
             new(Guid.NewGuid(), "Order", days.Field("Day"), sales.Field("OrderDay"),
                WorkbookModelCardinality.OneToMany, WorkbookModelFilterDirection.FromTo),
             new(Guid.NewGuid(), "Ship", days.Field("Day"), sales.Field("ShipDay"),
                WorkbookModelCardinality.OneToMany, WorkbookModelFilterDirection.FromTo, Active: false)], [], []);
        return new(model, sales, products, days);
    }

    private sealed record DaxFixture(WorkbookDataModel Model, WorkbookModelTable Sales, WorkbookModelTable Products, WorkbookModelTable Days)
    {
        internal WorkbookModelMeasure Measure(string name, string expression) => new(Guid.NewGuid(), Sales.Id, name, expression);
    }
}
