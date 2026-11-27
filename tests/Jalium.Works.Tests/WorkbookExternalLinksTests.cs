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

public sealed class WorkbookExternalLinksTests
{
    private const string Target = "https://workbook-source.invalid/inputs.xlsx";
    private static readonly DateTimeOffset Observed = new(2026, 8, 15, 10, 0, 0, TimeSpan.Zero);
    private static readonly XNamespace Spreadsheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    [Fact]
    public async Task OfflineValuesDependencyQueriesAndNativePartsSurviveBothFormats()
    {
        var (book, sheet, link) = Create();
        await using var session = ExcelSdk.FromDocument(book);
        var report = await ExcelSdk.InspectExternalLinksAsync(session);
        Assert.Single(report.Links);
        Assert.Equal(3, report.Dependencies.Length);
        Assert.Contains(report.Dependencies, row => row.LinkId == link.Id && row.FormulaCell == A("B1") &&
            row.SourceSheet == "Input Data" && row.Range == new CellRange(A("A1"), A("A2")));
        var calc = new WorkbookCalculation(book);
        Assert.Equal(12, calc.Value(sheet.Id, A("B1")).Number);
        Assert.Equal(13, calc.Value(sheet.Id, A("B2")).Number);
        Assert.Equal("baseline", calc.Value(sheet.Id, A("B3")).Text);
        Assert.Equal(4, calc.Value(sheet.Id, A("B4")).Number);
        Assert.Equal("#REF!", calc.Value(sheet.Id, A("B5")).Text);
        Assert.Equal(WorkbookExternalLinkState.Imported, Assert.Single(calc.Inspect(sheet.Id, A("B2")).ExternalSources).State);
        Assert.Equal(link.Id, Assert.Single(calc.Audit(new(sheet.Id, A("B2"))).ExternalSources).Id);
        foreach (var format in new[] { Format.Xlsx, Format.Works })
        {
            using var chosen = new MemoryStream();
            await session.SaveCopyAsync(chosen, format);
            if (format == Format.Xlsx)
            {
                using var native = SpreadsheetDocument.Open(new MemoryStream(chosen.ToArray()), false);
                Assert.Empty(new OpenXmlValidator().Validate(native).Select(issue => issue.Description));
                chosen.Position = 0;
                using var zip = new ZipArchive(chosen, ZipArchiveMode.Read, leaveOpen: true);
                using var sheetXml = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
                var worksheet = XElement.Load(sheetXml);
                Assert.Contains(worksheet.Descendants(Spreadsheet + "f"), item => item.Value == "'[1]Numbers'!A1");
                using var linkRels = zip.GetEntry("xl/externalLinks/_rels/externalLink1.xml.rels")!.Open();
                var relationship = Assert.Single(XElement.Load(linkRels).Elements());
                Assert.Equal(Target, (string?)relationship.Attribute("Target"));
                Assert.Equal("External", (string?)relationship.Attribute("TargetMode"));
            }
            chosen.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(chosen, new WorksOpenOptions("Report" + DocumentStore.Extension(format)));
            var restored = ExcelSdk.GetDocument(reopened);
            Assert.Equal(link.Id, Assert.Single(restored.ExternalLinks).Id);
            Assert.DoesNotContain(reopened.Compatibility, issue => issue.Code.StartsWith("XLS-EXTERNAL-", StringComparison.Ordinal));
            Assert.Equal(12, new WorkbookCalculation(restored).Value(sheet.Id, A("B1")).Number);
        }
    }

    [Fact]
    public async Task RefreshRecordsVersionMigratesAndRetainsPriorValuesWhenUnavailable()
    {
        var (book, sheet, link) = Create();
        await using var session = ExcelSdk.FromDocument(book);
        var original = new WorkbookCalculation(book);
        Assert.Equal(13, original.Value(sheet.Id, A("B2")).Number);
        ExcelSdk.ChangeExternalLinkTarget(session, link.Id, "file:///C:/sources/renamed.xlsx");
        var migrated = Assert.Single(ExcelSdk.GetDocument(session).ExternalLinks);
        Assert.Equal(WorkbookExternalLinkState.Stale, migrated.State);
        Assert.Equal(Target, migrated.CachedFrom);
        Assert.Equal(4, new WorkbookCalculation(ExcelSdk.GetDocument(session)).Value(sheet.Id, A("B4")).Number);
        int reads = 0;
        await ExcelSdk.RefreshExternalLinkAsync(session, link.Id, (request, _) =>
        {
            reads++;
            Assert.Equal(migrated.Target, request.Target);
            return Task.FromResult<WorkbookExternalLinkSnapshot?>(Snapshot(link, 19));
        });
        Assert.Equal(1, reads);
        var refreshed = ExcelSdk.GetDocument(session);
        var newCalculation = original.WithDocument(refreshed);
        Assert.Equal(27, newCalculation.Value(sheet.Id, A("B2")).Number);
        var evidence = Assert.Single(newCalculation.Inspect(sheet.Id, A("B2")).ExternalSources);
        Assert.Equal(WorkbookExternalLinkState.Verified, evidence.State);
        Assert.Equal("revision:2", evidence.SourceVersion);
        Assert.Equal(Observed, evidence.ObservedAt);

        ExcelSdk.ApplyExternalLinkSnapshot(session, link.Id, null);
        var failed = Assert.Single(ExcelSdk.GetDocument(session).ExternalLinks);
        Assert.Equal(WorkbookExternalLinkState.Unavailable, failed.State);
        Assert.Equal("revision:2", failed.SourceVersion);
        Assert.Equal(27, new WorkbookCalculation(ExcelSdk.GetDocument(session)).Value(sheet.Id, A("B2")).Number);
        Assert.True(session.Undo());
        Assert.Equal(WorkbookExternalLinkState.Verified, Assert.Single(ExcelSdk.GetDocument(session).ExternalLinks).State);
    }

    [Fact]
    public async Task ExplicitRefreshCannotCommitAgainstAChangedTargetOrReadOnlySession()
    {
        var (book, _, link) = Create();
        await using var session = ExcelSdk.FromDocument(book);
        var signal = new TaskCompletionSource<WorkbookExternalLinkSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = ExcelSdk.RefreshExternalLinkAsync(session, link.Id, (request, _) => signal.Task);
        ExcelSdk.ChangeExternalLinkTarget(session, link.Id, "other.xlsx");
        signal.SetResult(Snapshot(link, 99));
        await Assert.ThrowsAsync<WorksSdkException>(async () => await refresh);
        Assert.Equal(WorkbookExternalLinkState.Stale, Assert.Single(ExcelSdk.GetDocument(session).ExternalLinks).State);
        using var bytes = new MemoryStream();
        await session.SaveCopyAsync(bytes, Format.Works);
        bytes.Position = 0;
        await using var readOnly = await ExcelSdk.OpenAsync(bytes, new WorksOpenOptions("Source.jwork", ReadOnly: true));
        bool accessed = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => ExcelSdk.RefreshExternalLinkAsync(readOnly, link.Id, (_, _) =>
        {
            accessed = true;
            return Task.FromResult<WorkbookExternalLinkSnapshot?>(null);
        }));
        Assert.False(accessed);
    }

    [Fact]
    public async Task BreakFreezesLiteralWithoutSwappingOtherSlotsAndRemainsUndoable()
    {
        var (book, sheet, first) = Create();
        var second = first with { Id = Guid.NewGuid(), Target = "second.xlsx" };
        sheet = sheet with { Cells = sheet.Cells.Remove(A("B5"))
            .Add(A("C1"), new("=[2]Numbers!A1*3")).Add(A("C2"), new("=\"[2]Numbers!A1\"")) };
        book = book with { Sheets = [sheet], ExternalLinks = [first, second] };
        await using var session = ExcelSdk.FromDocument(book);
        ExcelSdk.BreakExternalLink(session, first.Id);
        var changed = ExcelSdk.GetDocument(session);
        var results = new WorkbookCalculation(changed);
        Assert.Equal(second.Id, Assert.Single(changed.ExternalLinks).Id);
        Assert.Equal(CellValueKind.Number, changed.Sheets[0].Cells[A("B1")].ValueKind);
        Assert.Equal(CellValueKind.Text, changed.Sheets[0].Cells[A("B3")].ValueKind);
        Assert.Equal(13, results.Value(sheet.Id, A("B2")).Number);
        Assert.Equal("=[1]Numbers!A1*3", changed.Sheets[0].Cells[A("C1")].Input);
        Assert.Equal(12, results.Value(sheet.Id, A("C1")).Number);
        Assert.Equal("[2]Numbers!A1", results.Value(sheet.Id, A("C2")).Text);
        Assert.True(session.Undo());
        Assert.Equal(book, ExcelSdk.GetDocument(session));
    }

    [Fact]
    public void MissingPartialCacheBlocksBreakButAllowsAnExplicitStaleDisplayResult()
    {
        var (book, sheet, first) = Create();
        sheet = sheet with { Cells = sheet.Cells.SetItem(A("B5"), new("=[1]Numbers!A99", ImportedCache: "14")
            { ImportedCacheKind = CellValueKind.Number }) };
        book = book with { Sheets = [sheet] };
        var calculation = new WorkbookCalculation(book);
        Assert.Equal("#REF!", calculation.Value(sheet.Id, A("B5")).Text);
        Assert.Equal(14, calculation.Inspect(sheet.Id, A("B5")).DisplayValue.Number);
        var session = DocumentSession.FromDocument(book);
        var revision = session.Snapshot.Revision;
        Assert.Throws<InvalidOperationException>(() => session.Execute(new BreakWorkbookExternalLink(first.Id)));
        Assert.Equal(revision, session.Snapshot.Revision);
        Assert.Equal(book, session.Snapshot.Document);
    }

    [Fact]
    public async Task SpillDestinationsAndTheirDependentCellsCarryExternalEvidence()
    {
        var (book, sheet, link) = Create();
        sheet = sheet with { Cells = sheet.Cells.Add(A("D1"), new("=TRANSPOSE('[1]Input Data'!A1:A2)"))
            .Add(A("D2"), new("=E1+5")) };
        book = book with { Sheets = [sheet] };
        var calculation = new WorkbookCalculation(book);
        Assert.Equal(7, calculation.Inspect(sheet.Id, A("E1")).Value.Number);
        Assert.Equal(link.Id, Assert.Single(calculation.Inspect(sheet.Id, A("E1")).ExternalSources).Id);
        var dependent = calculation.Inspect(sheet.Id, A("D2"));
        Assert.Equal(12, dependent.Value.Number);
        Assert.Equal(link.Id, Assert.Single(dependent.ExternalSources).Id);
        await using var session = ExcelSdk.FromDocument(book);
        Assert.Throws<WorksSdkException>(() => ExcelSdk.BreakExternalLink(session, link.Id));
        Assert.Equal(book, ExcelSdk.GetDocument(session));
    }

    private static (WorkbookDocument Book, Worksheet Sheet, WorkbookExternalLink Link) Create()
    {
        var link = new WorkbookExternalLink(Guid.NewGuid(), Target,
        [
            new("Input Data", ImmutableDictionary<CellAddress, FormulaValue>.Empty
                .Add(A("A1"), FormulaValue.Numeric(5)).Add(A("A2"), FormulaValue.Numeric(7))
                .Add(A("A3"), FormulaValue.String("baseline"))),
            new("Numbers", ImmutableDictionary<CellAddress, FormulaValue>.Empty.Add(A("A1"), FormulaValue.Numeric(4)))
        ]);
        var sheet = Worksheet.Create("Report") with { Cells = ImmutableDictionary<CellAddress, Cell>.Empty
            .Add(A("B1"), new("=SUM('[1]Input Data'!A1:A2)"))
            .Add(A("B2"), new("=B1+1"))
            .Add(A("B3"), new("='[1]Input Data'!A3"))
            .Add(A("B4"), new("='C:\\Shared sources\\[inputs.xlsx]Numbers'!A1"))
            .Add(A("B5"), new("=INDIRECT(\"[1]Numbers!A99\")")) };
        return (new(Guid.NewGuid(), [sheet]) { ExternalLinks = [link] }, sheet, link);
    }

    private static WorkbookExternalLinkSnapshot Snapshot(WorkbookExternalLink link, double value) =>
        new("revision:2", Observed, link.Sheets.SetItem(0,
            link.Sheets[0] with { Cells = link.Sheets[0].Cells.SetItem(A("A1"), FormulaValue.Numeric(value)) }));

    private static CellAddress A(string address) => CellAddress.TryParse(address, out var result) ? result : throw new ArgumentException(address);
}
