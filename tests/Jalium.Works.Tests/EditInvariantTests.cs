using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class EditInvariantTests
{
    [Theory]
    [InlineData(2121)]
    [InlineData(53)]
    [InlineData(8043)]
    public async Task AxisEditsMatchAnIndependentGridAcrossUndoRedoAndReopen(int seed)
    {
        const int rowCount = 9, columnCount = 7;
        var random = new Random(seed);
        var oracle = Enumerable.Range(0, rowCount).Select(_ =>
            Enumerable.Range(0, columnCount).Select(_ => random.Next(3) == 0 ? (int?)null : random.Next(-60, 120)).ToList()).ToList();
        var data = Worksheet.Create("Source") with
        {
            Cells = Flatten(oracle).ToImmutableDictionary(item => item.Address,
                item => new Cell(item.Value.ToString(CultureInfo.InvariantCulture), CellValueKind.Number))
        };
        var totalCell = new CellAddress(0, 0);
        var report = Worksheet.Create("Report") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(totalCell, new Cell("=SUM(Source!A1:G9)"))
        };
        var original = new WorkbookDocument(Guid.NewGuid(), [data, report]);
        await using var session = ExcelSdk.FromDocument(original);
        var coveredRows = Enumerable.Repeat(true, rowCount).ToList();
        var coveredColumns = Enumerable.Repeat(true, columnCount).ToList();
        var history = new List<(string Operation, (CellAddress Address, int Value)[] Cells, bool ReferenceRemoved)>
            { ("initial", Flatten(oracle), false) };
        for (int step = 0; step < 16; step++)
        {
            bool rows = random.Next(2) == 0;
            int length = rows ? oracle.Count : oracle[0].Count;
            bool insert = length < 4 || random.Next(2) == 0;
            int count = random.Next(1, Math.Min(3, length - 2) + 1);
            int index = insert ? random.Next(length) : random.Next(length - count + 1);
            var axis = rows ? WorksheetAxis.Row : WorksheetAxis.Column;
            DocumentEdit edit = insert ? new InsertWorksheetAxis(data.Id, axis, index, count)
                : new DeleteWorksheetAxis(data.Id, axis, index, count);
            var request = new ApplyRequest(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "invariant", [edit]);
            var applied = session.ApplyCommands(request);
            Assert.Equal(applied.Revision, session.ApplyCommands(request).Revision);

            if (rows)
            {
                if (insert)
                    oracle.InsertRange(index, Enumerable.Range(0, count).Select(_ =>
                        Enumerable.Repeat<int?>(null, oracle[0].Count).ToList()));
                else
                    oracle.RemoveRange(index, count);
            }
            else
            {
                foreach (var row in oracle)
                {
                    if (insert) row.InsertRange(index, Enumerable.Repeat<int?>(null, count));
                    else row.RemoveRange(index, count);
                }
            }
            var coveredAxis = rows ? coveredRows : coveredColumns;
            // A newly inserted span belongs to the formula only when it splits the existing reference.
            if (insert)
                coveredAxis.InsertRange(index, Enumerable.Repeat(index > 0 && coveredAxis[index - 1] && coveredAxis[index], count));
            else
                coveredAxis.RemoveRange(index, count);

            var expected = Flatten(oracle);
            bool removed = !coveredRows.Contains(true) || !coveredColumns.Contains(true);
            string operation = $"{step}: {edit.GetType().Name} {axis} at {index} for {count}";
            AssertGrid(ExcelSdk.GetDocument(session), expected, removed, operation);
            if (applied.Changed)
                history.Add((operation, expected, removed));
        }

        var beforeFailure = session.GetSnapshot();
        var invalidBatch = new ApplyRequest(session.DocumentId, beforeFailure.Revision, Guid.NewGuid(), "invariant",
            [new InsertWorksheetAxis(data.Id, WorksheetAxis.Row, 0, 1),
             new DeleteWorksheetAxis(data.Id, WorksheetAxis.Column, CellAddress.ColumnCount, 1)]);
        Assert.Throws<WorksSdkException>(() => session.ApplyCommands(invalidBatch));
        Assert.Equal(beforeFailure, session.GetSnapshot());

        for (int index = history.Count - 2; index >= 0; index--)
        {
            Assert.True(session.Undo());
            AssertGrid(ExcelSdk.GetDocument(session), history[index].Cells, history[index].ReferenceRemoved, $"undo to {history[index].Operation}");
        }
        for (int index = 1; index < history.Count; index++)
        {
            Assert.True(session.Redo());
            AssertGrid(ExcelSdk.GetDocument(session), history[index].Cells, history[index].ReferenceRemoved, $"redo {history[index].Operation}");
        }
        foreach (var format in new[] { WorksFormat.Works, WorksFormat.Xlsx })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            stream.Position = 0;
            await using var reopened = await ExcelSdk.OpenAsync(stream, new WorksOpenOptions("generated" + DocumentStore.Extension(format)));
            AssertGrid(ExcelSdk.GetDocument(reopened), history[^1].Cells, history[^1].ReferenceRemoved, $"reopen {format}");
        }

        void AssertGrid(WorkbookDocument document, (CellAddress Address, int Value)[] expected, bool referenceRemoved, string operation)
        {
            Assert.Equal(data.Id, document.Sheets[0].Id);
            var actual = document.Sheets[0].Cells.OrderBy(item => item.Key.Row).ThenBy(item => item.Key.Column)
                .Select(item => (item.Key, int.Parse(item.Value.Input, CultureInfo.InvariantCulture))).ToArray();
            Assert.True(expected.SequenceEqual(actual), $"Seed {seed}, {operation}: sparse grid differs.");
            var sum = new WorkbookCalculation(document).Value(report.Id, totalCell);
            var expectedSum = referenceRemoved ? FormulaValue.Error("#REF!") : FormulaValue.Numeric(expected.Sum(item => item.Value));
            Assert.True(sum == expectedSum,
                $"Seed {seed}, {operation}: {document.Sheets[1].Cells[totalCell].Input} returned {sum} for {expected.Length} cells.");
        }
    }

    private static (CellAddress Address, int Value)[] Flatten(List<List<int?>> rows) =>
        rows.SelectMany((row, y) => row.Select((value, x) => (Address: new CellAddress(y, x), Value: value)))
            .Where(item => item.Value.HasValue).Select(item => (item.Address, item.Value!.Value)).ToArray();
}
