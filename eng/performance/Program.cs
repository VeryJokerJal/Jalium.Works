using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

namespace Works.Performance;

internal static class Program
{
    private const int FormulaCount = 512;
    private const int WarmupCount = 3;
    private static readonly int[] WorkbookSizes = [25_000, 250_000];
    private static readonly CellRange FormulaRange = new(new(0, 1), new(FormulaCount - 1, 1));
    private const string PageMarker = "Operational review 01";

    internal static async Task<int> Main(string[] args)
    {
        if (args is not [var output, var count, var lanes] || !int.TryParse(count, out int iterations) || iterations is < 5 or > 100 ||
            !int.TryParse(lanes, out int concurrency) || concurrency is < 1 or > 16)
        {
            Console.Error.WriteLine("Works.Performance <output-folder> <iterations 5–100> <concurrency 1–16>");
            return 2;
        }

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        var token = cancellation.Token;
        var fixtureDirectory = Directory.CreateDirectory(Path.Combine(output, "fixtures")).FullName;
        var fixtures = new List<Fixture>();
        var series = new List<Series>();
        foreach (int inputs in WorkbookSizes)
        {
            var workbook = CreateWorkbook(inputs);
            var fixture = await SaveFixtureAsync(workbook, fixtureDirectory, $"workbook-{inputs}.jwork", inputs, FormulaCount, token);
            fixtures.Add(fixture);
            await MeasureWorkbookAsync(fixture, iterations, series, token);
        }

        var page = await SaveFixtureAsync(CreateWordDocument(), fixtureDirectory, "word-page.jwork", 24, 0, token);
        fixtures.Add(page);
        await MeasureOutputAsync(page, iterations, concurrency, series, token);

        using var process = Process.GetCurrentProcess();
        process.Refresh();
        var report = new HarnessReport(typeof(WorksSession).Assembly.GetName().Version?.ToString(3) ?? "unknown",
            RuntimeInformation.FrameworkDescription, RuntimeInformation.OSDescription, RuntimeInformation.ProcessArchitecture.ToString(),
            Environment.ProcessorCount, Stopwatch.Frequency, WarmupCount, concurrency, process.PeakWorkingSet64,
            fixtures.ToArray(), series.ToArray());
        await using var target = new FileStream(Path.Combine(output, "harness.json"), FileMode.CreateNew, FileAccess.Write);
        await JsonSerializer.SerializeAsync(target, report, PerfJson.Default.HarnessReport, token);
        return 0;
    }

    private static WorkbookDocument CreateWorkbook(int inputs)
    {
        var cells = ImmutableDictionary.CreateBuilder<CellAddress, Cell>();
        for (int index = 0; index < inputs; index++)
        {
            int row = (int)((long)index * (CellAddress.RowCount - 1) / (inputs - 1));
            string number = (index == 0 ? 100 : index == inputs - 1 ? 41 : index % 10_000).ToString(CultureInfo.InvariantCulture);
            cells.Add(new(row, 0), new Cell(number));
        }
        cells.Add(new(0, 1), new("=A1*2"));
        for (int index = 1; index < FormulaCount; index++)
            cells.Add(new(index, 1), new("=$A$1048576+" + index.ToString(CultureInfo.InvariantCulture)));
        var sheet = new Worksheet(new Guid("f4673761-a9f5-4c07-bda0-020dcf8f0001"), "Input", cells.ToImmutable());
        return new WorkbookDocument(new Guid("507768c3-5d57-4e48-a3eb-757ce7340001"), [sheet]);
    }

    private static TextDocument CreateWordDocument()
    {
        var paragraphs = ImmutableArray.CreateBuilder<TextParagraph>(24);
        for (int index = 1; index <= 24; index++)
        {
            var id = new Guid(index, 0x760a, 0x391c, 0x87, 0xc2, 0x61, 0x78, 0xcd, 0xc1, 0x02, 0x80);
            string text = FormattableString.Invariant($"Operational review {index:D2} · 原生办公文档性能样本");
            paragraphs.Add(new TextParagraph(id, [new TextRun(text, new TextFormat("Segoe UI"))],
                index == 1 ? ParagraphRole.Title : ParagraphRole.Body));
        }
        return new TextDocument(new Guid("6630080f-7eae-47de-80e6-2c22095b0001"), paragraphs.MoveToImmutable(), new PageSetup());
    }

    private static async Task<Fixture> SaveFixtureAsync(OfficeDocument document, string folder, string name,
        int inputs, int formulas, CancellationToken token)
    {
        string path = Path.Combine(folder, name);
        await using (var session = WorksSdk.FromDocument(document))
        await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            await session.SaveCopyAsync(file, DocumentFormat.Works, cancellationToken: token);
        await using var content = File.OpenRead(path);
        return new Fixture(name, path, content.Length, Convert.ToHexString(await SHA256.HashDataAsync(content, token)), inputs, formulas,
            document is WorkbookDocument ? CellAddress.RowCount : 0);
    }

    private static async Task MeasureWorkbookAsync(Fixture fixture, int count, List<Series> series, CancellationToken token)
    {
        var opening = new Observation[count];
        for (int trial = -WarmupCount; trial < count; trial++)
        {
            var start = Measurement.Start();
            await using var session = await ExcelSdk.OpenAsync(fixture.Path, token);
            var measured = start.Stop();
            var sheet = ExcelSdk.GetDocument(session).Sheets[0];
            Require(sheet.Cells.Count == fixture.Inputs + FormulaCount && sheet.Cells.ContainsKey(new(CellAddress.RowCount - 1, 0)), "workbook fixture shape");
            if (trial >= 0) opening[trial] = measured;
        }
        series.Add(new Series("excel-open", fixture.Name, "warm-process", 1, opening));

        await using var working = await ExcelSdk.OpenAsync(fixture.Path, token);
        Guid sheetId = ExcelSdk.GetDocument(working).Sheets[0].Id;
        var initial = await working.CalculateAsync(sheetId, FormulaRange, cancellationToken: token);
        Require(initial.Cells.Length == FormulaCount && initial.Cells[0].Value.Number == 200 && initial.Cells[^1].Value.Number == 552, "initial calculation");
        var commands = new Observation[count];
        var calculations = new Observation[count];
        var freshGraphs = new Observation[count];
        long revision = initial.Revision;
        for (int trial = -WarmupCount; trial < count; trial++)
        {
            int input = 200 + trial;
            var values = ImmutableDictionary<CellAddress, Cell?>.Empty.Add(default, new Cell(input.ToString(CultureInfo.InvariantCulture)));
            var request = new ApplyRequest(working.DocumentId, revision, Guid.NewGuid(), "performance", [new SetCells(sheetId, values)]);
            var start = Measurement.Start();
            var applied = working.ApplyCommands(request);
            var transaction = start.Stop();
            Require(applied.Changed && applied.Revision > revision, "single-cell edit");
            revision = applied.Revision;

            start = Measurement.Start();
            var calculated = await working.CalculateAsync(sheetId, FormulaRange, revision, token);
            var incremental = start.Stop();
            Require(calculated.Cells.Length == FormulaCount && calculated.Cells[0].Value.Number == input * 2 &&
                calculated.Cells[^1].Value.Number == 552 && calculated.Revision == revision, "affected and unaffected formulas");

            var document = ExcelSdk.GetDocument(working, revision);
            start = Measurement.Start();
            var rebuilt = new WorkbookCalculation(document);
            var check = new FormulaValue[FormulaCount];
            for (int row = 0; row < check.Length; row++) check[row] = rebuilt.Value(sheetId, new(row, 1));
            var fresh = start.Stop();
            Require(calculated.Cells.Select(cell => cell.Value).SequenceEqual(check), "fresh versus incremental calculation");
            if (trial < 0) continue;
            commands[trial] = transaction;
            calculations[trial] = incremental;
            freshGraphs[trial] = fresh;
        }
        series.Add(new Series("excel-commit-one-cell", fixture.Name, "warm-process", 1, commands));
        series.Add(new Series("excel-calculate-after-edit", fixture.Name, "warm-formula-graph", 1, calculations));
        series.Add(new Series("excel-calculate-fresh-engine", fixture.Name, "fresh-formula-graph", 1, freshGraphs));
    }

    private static async Task MeasureOutputAsync(Fixture fixture, int count, int concurrency, List<Series> series, CancellationToken token)
    {
        await using var session = await WordSdk.OpenAsync(fixture.Path, token);
        var png = new Observation[count];
        var batches = new Observation[count];
        for (int trial = -WarmupCount; trial < count; trial++)
        {
            var start = Measurement.Start();
            await RenderPngAsync();
            var page = start.Stop();

            start = Measurement.Start();
            var documents = await Task.WhenAll(Enumerable.Range(0, concurrency).Select(RenderMixedAsync));
            var batch = start.Stop();
            foreach (var document in documents)
                if (document is not null)
                {
                    var hits = await DocumentOutput.FindPdfAsync(ImmutableCollectionsMarshal.AsImmutableArray(document), PageMarker, token);
                    Require(hits is [{ PageNumber: 1, Count: 1 }], "searchable parallel export");
                }
            if (trial < 0) continue;
            png[trial] = page;
            batches[trial] = batch;
        }

        series.Add(new Series("word-render-first-png", fixture.Name, "warm-process", 1, png));
        series.Add(new Series("word-mixed-output-batch", fixture.Name, "warm-process", concurrency, batches));

        async Task RenderPngAsync()
        {
            using var output = new MemoryStream();
            var rendered = await session.RenderPagePngAsync(output, new PngPageOptions(Dpi: 96), cancellationToken: token);
            Require(rendered.PageNumber == 1 && rendered.PixelWidth == 794 && rendered.PixelHeight == 1123 && output.Length > 200, "rendered first page");
        }

        async Task<byte[]?> RenderMixedAsync(int lane)
        {
            if (lane % 2 != 0) { await RenderPngAsync(); return null; }
            using var output = new MemoryStream();
            var result = await session.ExportAsync(output, PageMarker, cancellationToken: token);
            Require(result.PageCount == 1, "PDF page count");
            return output.ToArray();
        }
    }

    private static void Require(bool condition, string subject)
    {
        if (!condition) throw new InvalidDataException($"Benchmark validation failed for {subject}.");
    }

    private readonly record struct Measurement(long Ticks, long Bytes)
    {
        internal static Measurement Start() => new(Stopwatch.GetTimestamp(), GC.GetTotalAllocatedBytes());
        internal Observation Stop() => new(Stopwatch.GetElapsedTime(Ticks).TotalMilliseconds, GC.GetTotalAllocatedBytes() - Bytes);
    }
}

internal sealed record Observation(double Milliseconds, long AllocatedBytes);
internal sealed record Fixture(string Name, string Path, long Bytes, string Sha256, int Inputs, int Formulas, int LogicalRows);
internal sealed record Series(string Id, string Fixture, string Cache, int Concurrency, Observation[] Observations);
internal sealed record HarnessReport(string ProductVersion, string Runtime, string Platform, string Architecture, int LogicalCpus,
    long StopwatchFrequency, int Warmups, int Concurrency, long PeakWorkingSetBytes, Fixture[] Fixtures, Series[] Series);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(HarnessReport))]
internal partial class PerfJson : JsonSerializerContext;
