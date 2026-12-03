using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using static System.Buffers.Binary.BinaryPrimitives;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class BinaryWorkbookTests
{
    [Fact]
    public async Task RecalculatesSharedFormulasAndKeepsUnknownFormulaCachesAndOriginalBytes()
    {
        using var workbook = new BiffRecordWriter();
        workbook.Begin(5);
        int sheetOffset = workbook.Position + 4;
        workbook.Record(0x0085, record =>
        {
            record.Write(0);
            record.Write((ushort)0);
            BiffRecordWriter.ShortString(record, "旧预算");
        });
        workbook.Record(0x000a);
        workbook.PatchPosition(sheetOffset, workbook.Position);
        workbook.Begin(0x0010);
        Numeric(0, 41);
        Numeric(1, 8);
        Formula(0, 6);
        workbook.Record(0x04bc, new byte[] { 0, 0, 1, 0, 1, 1, 0, 2, 9, 0,
            0x4c, 0, 0, 0xff, 0xc0, 0x1e, 1, 0, 3 });
        Formula(1, 6);
        workbook.Record(0x0006, record =>
        {
            record.Write((ushort)2);
            record.Write((ushort)1);
            record.Write((ushort)0);
            record.Write(0xffff000000000000UL);
            record.Write((ushort)0);
            record.Write(0);
            record.Write((ushort)3);
            record.Write((byte)0x41);
            record.Write((ushort)0x7fff);
        });
        workbook.Record(0x0207, new byte[] { 2, 0, 1, 0xe7, 0x65, 0x3c, 0x50 });
        workbook.Record(0x000a);
        byte[] original = MiniCompoundFixture.Create("Workbook", workbook.Bytes.ToArray(), "Extra", [1], 512);

        string source = Path.Combine(Path.GetTempPath(), $"Works-{Guid.NewGuid():N}.xls");
        try
        {
            await File.WriteAllBytesAsync(source, original);
            await using var session = await ExcelSdk.OpenAsync(source);
            Assert.Equal(WorksFormat.Xls, session.SourceFormat);
            var model = ExcelSdk.GetDocument(session);
            var sheet = Assert.Single(model.Sheets);
            var calculation = new WorkbookCalculation(model);
            Assert.Equal("=A1+1", sheet.Cells[new(0, 1)].Input);
            Assert.Equal("=A2+1", sheet.Cells[new(1, 1)].Input);
            Assert.Equal(42, calculation.Value(sheet.Id, new(0, 1)).Number);
            Assert.Equal(9, calculation.Value(sheet.Id, new(1, 1)).Number);
            Assert.Equal(new Cell("旧值", CellValueKind.Text), sheet.Cells[new(2, 1)]);
            Assert.Contains(session.Compatibility, note => note.Code == "XLS-BIFF-FORMULA");

            using var copy = new MemoryStream();
            await session.SaveCopyAsync(copy, WorksFormat.Xls);
            Assert.Equal(original, copy.ToArray());
            session.ApplyCommands(new(session.DocumentId, 0, Guid.NewGuid(), "biff8",
                [new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(1, 0), new("12")))]));
            Assert.True(session.PreviewSave(source).RequiresNewDestination);
            Assert.False(session.PreviewSave(WorksFormat.Xls).RequiresNewDestination);
            var saveError = await Assert.ThrowsAsync<WorksSdkException>(() => session.SaveAsync(source, new(AllowLoss: true)));
            Assert.Contains(saveError.Notices, note => note.Code == "XLS-BIFF-FORMULA");
            Assert.Equal(original, await File.ReadAllBytesAsync(source));

            using var migrated = new MemoryStream();
            await session.SaveCopyAsync(migrated, WorksFormat.Xlsx, allowLoss: true);
            migrated.Position = 0;
            await using var edited = await ExcelSdk.OpenAsync(migrated, new("budget.xlsx"));
            model = ExcelSdk.GetDocument(edited);
            Assert.Equal(13, new WorkbookCalculation(model).Value(model.Sheets[0].Id, new(1, 1)).Number);
        }
        finally { File.Delete(source); }

        void Numeric(ushort row, double value) => workbook.Record(0x0203, record =>
        {
            record.Write(row);
            record.Write((ushort)0);
            record.Write((ushort)0);
            record.Write(value);
        });

        void Formula(ushort row, double cache) => workbook.Record(0x0006, record =>
        {
            record.Write(row);
            record.Write((ushort)1);
            record.Write((ushort)0);
            record.Write(cache);
            record.Write((ushort)8);
            record.Write(0);
            record.Write((ushort)5);
            record.Write(new byte[] { 1, 0, 0, 1, 0 });
        });
    }

    [Theory]
    [InlineData(WorksFormat.Xls, "report.xls")]
    [InlineData(WorksFormat.Xlt, "report.xlt")]
    public async Task WritesEditableBiff8WithTypedCellsFixedArraysViewsAndPrinting(WorksFormat format, string name)
    {
        string unicode = string.Concat(Enumerable.Repeat("预算😀 ", 4000));
        var arrayRange = new CellRange(new(2, 1), new(3, 2));
        var style = new CellStyle(true, "#235770", "#F8F1E2", Italic: true)
        {
            WrapText = true, PointSize = 14, FontFamily = "Arial", BuiltInNumberFormatId = 14
        };
        var area = new CellRange(new(0, 0), new(4, 4));
        var print = new WorksheetPrintSettings
        {
            PrintArea = area, RepeatRows = new(0, 0), RepeatColumns = new(0, 1),
            Orientation = WorksheetPageOrientation.Landscape, FitToPages = true, FitWidth = 1, FitHeight = 2,
            CenterHorizontally = true, PageBands = new()
            {
                Header = new(Center: "预算 &P"),
                FirstHeader = new(Left: "封面"),
                DifferentFirst = true
            }
        };
        var rates = Worksheet.Create("Rates") with
        {
            Visibility = WorksheetVisibility.VeryHidden,
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(new(0, 0), new("1.25", CellValueKind.Number))
        };
        var data = Worksheet.Create("年度预算") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(new(0, 0), new("45000", CellValueKind.Number, style))
                .Add(new(0, 1), new("2"))
                .Add(new(1, 0), new("3"))
                .Add(new(1, 1), new("4"))
                .Add(new(0, 2), new("=B1*FxRate"))
                .Add(new(0, 3), new("=IF(C1>2,\"通过\",\"复核\")"))
                .Add(arrayRange.Start, new("=TRANSPOSE(A1:B2)"))
                .Add(new(4, 0), new("00123", CellValueKind.Text))
                .Add(new(5, 0), new(unicode, CellValueKind.Text))
                .Add(new(65_535, 255), new("TRUE", CellValueKind.Boolean)),
            ArrayFormulas = [new(Guid.NewGuid(), arrayRange)],
            FrozenPane = new(1, 1), Viewport = new(115, new(1, 1), new(1, 1), [new(new(1, 1), new(1, 1))]),
            ColumnWidths = ImmutableDictionary<int, double>.Empty.Add(0, 18.5),
            RowHeights = ImmutableDictionary<int, double>.Empty.Add(0, 24),
            ManuallyHiddenRows = [9], ManuallyHiddenColumns = [12],
            Merges = [new(Guid.NewGuid(), new(new(5, 0), new(5, 1)))],
            PrintSettings = print
        };
        var model = new WorkbookDocument(Guid.NewGuid(), [data, rates])
        {
            DateSystem = WorkbookDateSystem.Excel1904, LegacyImplicitIntersection = true,
            DefinedNames = [new(Guid.NewGuid(), "FxRate", null, "='Rates'!$A$1")]
        };
        await using var session = ExcelSdk.FromDocument(model);
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, format);
        output.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(output, new(name));
        Assert.Equal(format, reopened.SourceFormat);
        model = ExcelSdk.GetDocument(reopened);
        Assert.Equal(WorkbookDateSystem.Excel1904, model.DateSystem);
        Assert.Equal(WorksheetVisibility.VeryHidden, model.Sheets[1].Visibility);
        var sheet = model.Sheets[0];
        Assert.Equal(unicode, sheet.Cells[new(5, 0)].Input);
        Assert.Equal(("00123", CellValueKind.Text), (sheet.Cells[new(4, 0)].Input, sheet.Cells[new(4, 0)].ValueKind));
        Assert.Equal(CellValueKind.Boolean, sheet.Cells[new(65_535, 255)].ValueKind);
        Assert.Equal(style.Color, sheet.Cells[new(0, 0)].Style?.Color);
        Assert.Equal(style.Fill, sheet.Cells[new(0, 0)].Style?.Fill);
        Assert.Equal(style.BuiltInNumberFormatId, sheet.Cells[new(0, 0)].Style?.BuiltInNumberFormatId);
        Assert.Equal(arrayRange, Assert.Single(sheet.ArrayFormulas).Range);
        Assert.Equal(18.5, sheet.ColumnWidths[0]);
        Assert.Equal(24, sheet.RowHeights[0]);
        Assert.Contains(9, sheet.ManuallyHiddenRows);
        Assert.Contains(12, sheet.ManuallyHiddenColumns);
        Assert.Equal(data.FrozenPane, sheet.FrozenPane);
        Assert.Equal(115, sheet.Viewport?.ZoomPercent);
        Assert.Single(sheet.Merges);
        Assert.Equal(print, sheet.PrintSettings);
        var calculation = new WorkbookCalculation(model);
        Assert.Equal(2.5, calculation.Value(sheet.Id, new(0, 2)).Number);
        Assert.Equal("通过", calculation.Value(sheet.Id, new(0, 3)).Text);
        Assert.Equal(4, calculation.Value(sheet.Id, new(3, 2)).Number);
        if (format == WorksFormat.Xlt)
        {
            await using var template = ExcelSdk.CreateFromTemplate(reopened);
            Assert.Null(template.SourceFormat);
            Assert.NotEqual(reopened.DocumentId, template.DocumentId);
        }
    }

    [Theory]
    [InlineData(65_536, 0, "1", "XLS-BIFF-EXPORT-CAPACITY")]
    [InlineData(0, 256, "1", "XLS-BIFF-EXPORT-CAPACITY")]
    [InlineData(0, 0, "=SEQUENCE(3)", "XLS-BIFF-EXPORT-FORMULA")]
    public async Task BlocksUnrepresentableCapacityAndFormulasBeforeWriting(int row, int column, string input, string code)
    {
        var sheet = Worksheet.Create("Sheet1") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(new(row, column), new(input))
        };
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [sheet]));
        var preview = session.PreviewSave(WorksFormat.Xls);
        Assert.True(preview.RequiresNewDestination);
        Assert.Contains(preview.Notices, note => note.Code == code);
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<WorksSdkException>(() => session.SaveCopyAsync(output, WorksFormat.Xls, allowLoss: true));
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public void ChainsAdditionalFatSectorsForLargeWorkbookStreams()
    {
        const int size = 8 * 1024 * 1024;
        byte[] contents = new byte[size];
        new Random(97).NextBytes(contents);
        byte[] compound = CompoundFileWriter.Write("Workbook", contents, default);
        Assert.True(ReadUInt32LittleEndian(compound.AsSpan(72)) > 0);
        var reader = new CompoundFileReader(compound, default);
        Assert.True(contents.AsSpan().SequenceEqual(reader.Stream("Workbook", size)));
    }
}
