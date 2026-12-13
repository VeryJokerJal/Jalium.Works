using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

internal static partial class WorkbookConnectorReader
{
    internal static Task<WorkbookDataPreview> PreviewAsync(DocumentSession session, DocumentSnapshot snapshot,
        WorkbookDataConnectionDefinition definition, WorkbookDataInput input, CancellationToken cancellationToken,
        bool reportTransientFailure = false)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();
        // Resolve relative paths before any asynchronous policy prompt. The actual reader receives
        // the same absolute path even if the host changes its working directory in the meantime.
        input = input switch
        {
            WorkbookFileDataInput file => new WorkbookFileDataInput(Path.GetFullPath(file.Path), file.Worksheet, file.Range),
            WorkbookFolderDataInput folder => new WorkbookFolderDataInput(Path.GetFullPath(folder.Path)),
            WorkbookSqliteDataInput database => new WorkbookSqliteDataInput(Path.GetFullPath(database.Path), database.Query),
            _ => input
        };
        var target = input switch
        {
            WorkbookFileDataInput file => SourceTarget.FromFile(file.Path),
            WorkbookFolderDataInput folder => SourceTarget.FromFile(folder.Path, folder: true),
            WorkbookWebDataInput web => SourceTarget.FromLocation(web.Address?.OriginalString),
            WorkbookSqliteDataInput database => SourceTarget.FromFile(database.Path),
            WorkbookDriverDataInput or WorkbookDatabaseDataInput => SourceTarget.Database,
            _ => throw new ArgumentException("无法识别的来源绑定。", nameof(input))
        };
        return WorksSourceAccess.ReadAsync(session, snapshot, definition.Id, WorksSourceKind.DataConnection, target,
            token => ReadBoundAsync(snapshot, definition, input, token, reportTransientFailure), cancellationToken);
    }

    private static Task<WorkbookDataPreview> ReadBoundAsync(DocumentSnapshot snapshot, WorkbookDataConnectionDefinition definition,
        WorkbookDataInput input, CancellationToken cancellationToken, bool reportTransientFailure = false) => Task.Run(async () =>
    {
        var workbook = WorkbookDataConnections.WritableWorkbook(snapshot.Document);
        WorkbookDataConnections.ValidateDefinition(definition, workbook);
        var connector = definition.Source.Connector;
        if (input is WorkbookFileDataInput file && WorkbookDataConnections.IsTextualConnector(connector))
        {
            var bytes = await ReadFileAsync(file.Path, WorkbookDataConnections.MaximumBytes, cancellationToken).ConfigureAwait(false);
            return WorkbookDataConnections.Preview(snapshot, definition, bytes, DateTimeOffset.UtcNow, cancellationToken);
        }

        WorkbookDataTable table = (connector, input) switch
        {
            (WorkbookDataConnector.Workbook, WorkbookFileDataInput source) => await ReadWorkbookAsync(source, definition.Source.FirstRowIsHeader,
                cancellationToken).ConfigureAwait(false),
            (WorkbookDataConnector.Folder, WorkbookFolderDataInput folder) => await ReadFolderAsync(folder, definition.Source,
                cancellationToken).ConfigureAwait(false),
            (WorkbookDataConnector.Http or WorkbookDataConnector.OData, WorkbookWebDataInput web) => await ReadWebAsync(web, definition,
                workbook, cancellationToken, reportTransientFailure).ConfigureAwait(false),
            (WorkbookDataConnector.Database, WorkbookDatabaseDataInput database) => await ReadDatabaseAsync(database, cancellationToken,
                reportTransientFailure).ConfigureAwait(false),
            (WorkbookDataConnector.Sqlite, WorkbookSqliteDataInput sqlite) => ReadSqlite(sqlite, cancellationToken),
            (WorkbookDataConnector.Odbc, WorkbookDriverDataInput driver) => ReadOdbc(driver, cancellationToken),
            (WorkbookDataConnector.OleDb, WorkbookDriverDataInput driver) => ReadOleDb(driver, cancellationToken),
            _ => throw new InvalidOperationException("运行时源配置与已登记的连接器不匹配。")
        };
        return WorkbookDataConnections.PreviewTable(snapshot, definition, table, DateTimeOffset.UtcNow, cancellationToken);
    }, cancellationToken);

    internal static WorkbookDataConnector? ConnectorForFile(string path)
    {
        string extension = Path.GetExtension(path);
        if (extension.Equals(".sqlite", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".sqlite3", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".db", StringComparison.OrdinalIgnoreCase)) return WorkbookDataConnector.Sqlite;
        if (extension.ToLowerInvariant() is ".xlsx" or ".xlsm" or ".xlsb" or ".xls" or ".ods" or ".jwork")
            return WorkbookDataConnector.Workbook;
        return WorkbookDataConnections.Registered.FirstOrDefault(item => WorkbookDataConnections.IsTextualConnector(item.Connector) &&
            item.Extension.Equals(extension, StringComparison.OrdinalIgnoreCase))?.Connector;
    }

    private static async Task<byte[]> ReadFileAsync(string path, int remainingBytes, CancellationToken token)
    {
        await using var stream = new FileStream(Path.GetFullPath(path), FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 81920, useAsync: true);
        long length = stream.Length;
        if (length <= 0 || length > remainingBytes) throw new InvalidDataException("来源为空或超出 4 MiB 预算。");
        var bytes = new byte[(int)length];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        if (stream.ReadByte() != -1) throw new InvalidDataException("读取过程中来源文件发生变化。");
        return bytes;
    }

    private static async Task<WorkbookDataTable> ReadWorkbookAsync(WorkbookFileDataInput source, bool header, CancellationToken token)
    {
        await using var session = await ExcelSdk.OpenAsync(Path.GetFullPath(source.Path), token).ConfigureAwait(false);
        var book = ExcelSdk.GetDocument(session);
        var worksheet = string.IsNullOrWhiteSpace(source.Worksheet)
            ? book.Sheets.FirstOrDefault(sheet => !sheet.IsChartSheet && sheet.IsVisible)
            : book.Sheets.FirstOrDefault(sheet => !sheet.IsChartSheet &&
                string.Equals(sheet.Name, source.Worksheet.Trim(), StringComparison.OrdinalIgnoreCase));
        if (worksheet is null) throw new InvalidDataException("来源工作簿没有匹配的数据工作表。");
        var range = source.Range ?? UsedRange(worksheet, token);
        if (!range.Start.IsValid || !range.End.IsValid)
            throw new InvalidDataException("来源工作簿区域无效。");
        int width = range.Right - range.Left + 1;
        int height = range.Bottom - range.Top + 1;
        if (width > WorkbookDataConnections.MaximumColumns || (long)(height + (header ? 0 : 1)) * width > WorkbookDataConnections.MaximumCells)
            throw new InvalidDataException("来源工作表区域超出查询预算。请选择更精确的区域。");

        var calculator = new WorkbookCalculation(book);
        var names = Enumerable.Range(range.Left, width).Select(column => header
            ? Read(range.Top, column).Display(culture: CultureInfo.InvariantCulture).Trim()
            : $"Column{column - range.Left + 1}").ToImmutableArray();
        var table = new WorkbookConnectorTableBuilder(names);
        for (int row = range.Top + (header ? 1 : 0); row <= range.Bottom; row++)
        {
            token.ThrowIfCancellationRequested();
            var values = ImmutableArray.CreateBuilder<FormulaValue>(width);
            for (int column = range.Left; column <= range.Right; column++) values.Add(Read(row, column));
            table.Add(values.MoveToImmutable(), token);
        }
        return table.Build();

        FormulaValue Read(int row, int column)
        {
            token.ThrowIfCancellationRequested();
            var address = new CellAddress(row, column);
            var value = calculator.Value(worksheet.Id, address);
            if (value.Kind == FormulaValueKind.Error) throw new InvalidDataException($"来源工作表 {address} 含公式错误。");
            return value;
        }
    }

    private static CellRange UsedRange(Worksheet worksheet, CancellationToken token)
    {
        int top = int.MaxValue, left = int.MaxValue, bottom = -1, right = -1;
        foreach (var (address, cell) in worksheet.Cells)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(cell.Input)) continue;
            top = Math.Min(top, address.Row);
            left = Math.Min(left, address.Column);
            bottom = Math.Max(bottom, address.Row);
            right = Math.Max(right, address.Column);
        }
        if (bottom < 0) throw new InvalidDataException("来源工作表没有数据。");
        return new(new(top, left), new(bottom, right));
    }

    private static async Task<WorkbookDataTable> ReadFolderAsync(WorkbookFolderDataInput folder, WorkbookDataSource source,
        CancellationToken token)
    {
        var format = source.Representation ?? WorkbookDataConnector.Csv;
        if (!WorkbookDataConnections.IsTextualConnector(format)) throw new InvalidDataException("文件夹需选择文本、CSV、TSV、JSON 或 XML 格式。");
        string extension = WorkbookDataConnections.Registered.First(item => item.Connector == format).Extension;
        var paths = new List<string>();
        foreach (string path in Directory.EnumerateFiles(Path.GetFullPath(folder.Path), "*", new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false
        }))
        {
            token.ThrowIfCancellationRequested();
            if (!string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase)) continue;
            if (paths.Count >= WorkbookDataConnections.MaximumCells) throw new InvalidDataException("文件夹文件数超出查询预算。");
            paths.Add(path);
        }
        if (paths.Count == 0) throw new InvalidDataException("目录顶层没有匹配格式的文件。");
        paths.Sort(StringComparer.Ordinal);
        var combined = new WorkbookConnectorTableMerge(withFileColumn: true);
        int remaining = WorkbookDataConnections.MaximumBytes;
        foreach (string path in paths)
        {
            var bytes = await ReadFileAsync(path, remaining, token).ConfigureAwait(false);
            remaining -= bytes.Length;
            var data = WorkbookDataConnections.ReadTable(bytes, source with { Connector = format, Representation = null }, token);
            combined.Add(data, Path.GetFileName(path));
        }
        return combined.Build(token);
    }
}
