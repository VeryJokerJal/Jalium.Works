using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed partial class WorkbookBoundDataConnectionTests
{
    [Fact]
    public void CatalogRegistersAllBuiltInInputs()
    {
        Assert.Equal(Enum.GetValues<WorkbookDataConnector>(), ExcelSdk.DataConnectors.Select(item => item.Connector));
        Assert.Equal(WorkbookDataInputKind.Web,
            Assert.Single(ExcelSdk.DataConnectors, item => item.Connector == WorkbookDataConnector.OData).InputKind);
        Assert.Equal(WorkbookDataInputKind.DriverConnection,
            Assert.Single(ExcelSdk.DataConnectors, item => item.Connector == WorkbookDataConnector.OleDb).InputKind);
    }

    [Fact]
    public async Task FolderJoinsByColumnNameAndAddsOnlyFileNames()
    {
        using var files = new Fixtures();
        File.WriteAllText(files.Path("b.csv"), "Qty,Item\n5,002");
        File.WriteAllText(files.Path("a.CSV"), "Item,Qty\n001,3");
        File.WriteAllText(files.Path("other.tsv"), "Ignore\tQty\nX\t99");
        Directory.CreateDirectory(files.Path("child"));
        File.WriteAllText(files.Path("child/not-included.csv"), "Item,Qty\n003,7");

        await using var session = ExcelSdk.Create();
        var definition = Definition(session, WorkbookDataConnector.Folder) with
        {
            Source = new(WorkbookDataConnector.Folder, "Monthly orders") { Representation = WorkbookDataConnector.Csv }
        };
        var plan = await ExcelSdk.PreviewBoundDataConnectionAsync(session, definition, new WorkbookFolderDataInput(files.Root));
        Assert.True(plan.CanApply);
        Assert.Equal(new[] { "Item", "Qty", "来源文件" }, plan.OutputSchema.Select(column => column.Name));
        Assert.Equal(new[] { FormulaValue.String("001"), FormulaValue.Numeric(3), FormulaValue.String("a.CSV") }, plan.Sample[0]);
        Assert.Equal(new[] { FormulaValue.String("002"), FormulaValue.Numeric(5), FormulaValue.String("b.csv") }, plan.Sample[1]);
        ExcelSdk.ApplyDataConnection(session, plan);
        using var saved = new MemoryStream();
        await session.SaveCopyAsync(saved, Format.Xlsx);
        AssertPackageOmits(saved, files.Root, "not-included.csv");
        saved.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(saved, new WorksOpenOptions("Monthly.xlsx"));
        var restored = Assert.Single(ExcelSdk.GetDataConnections(reopened));
        Assert.Equal(WorkbookDataConnector.Csv, restored.Definition.Source.Representation);
    }

    [Fact]
    public async Task WorkbookConnectorReadsSelectedRangeAsCalculatedValues()
    {
        using var files = new Fixtures();
        await using var source = ExcelSdk.Create();
        var sourceSheet = ExcelSdk.GetDocument(source).Sheets[0];
        var values = ImmutableDictionary<CellAddress, Cell?>.Empty
            .Add(A("A1"), new("out-of-range"))
            .Add(A("C2"), new("Item")).Add(A("D2"), new("Amount"))
            .Add(A("C3"), new("001", CellValueKind.Text)).Add(A("D3"), new("=3*4"));
        source.ApplyCommands(new(source.DocumentId, 0, Guid.NewGuid(), "tests", [new SetCells(sourceSheet.Id, values)]));
        string path = files.Path("parameters.xlsx");
        await using (var file = File.Create(path)) await source.SaveCopyAsync(file, Format.Xlsx);

        await using var destination = ExcelSdk.Create();
        var plan = await ExcelSdk.PreviewBoundDataConnectionAsync(destination, Definition(destination, WorkbookDataConnector.Workbook),
            new WorkbookFileDataInput(path, sourceSheet.Name, new(A("C2"), A("D3"))));
        Assert.True(plan.CanApply);
        Assert.Equal(new[] { "Item", "Amount" }, plan.SourceSchema.Select(item => item.Name));
        Assert.Equal(new[] { FormulaValue.String("001"), FormulaValue.Numeric(12) }, Assert.Single(plan.Sample));
        ExcelSdk.ApplyDataConnection(destination, plan);
        Assert.False(ExcelSdk.GetDocument(destination).Sheets[0].Cells[A("D3")].IsFormula);
    }

    [Fact]
    public async Task HttpReadsConfiguredTextRepresentationAndEncoding()
    {
        var payload = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("客户;分值\n杭州;23")).ToArray();
        await using var server = new Feed((_, _) => Task.FromResult(new Reply(payload)));
        await using var session = ExcelSdk.Create();
        var definition = Definition(session, WorkbookDataConnector.Http) with
        {
            Source = new(WorkbookDataConnector.Http, "客户数据", WorksheetTextEncoding.Utf16LittleEndian, ';')
            { Representation = WorkbookDataConnector.Text }
        };
        var plan = await ExcelSdk.PreviewBoundDataConnectionAsync(session, definition, new WorkbookWebDataInput(server.Address("text")));
        Assert.True(plan.CanApply);
        Assert.Equal(new[] { "客户", "分值" }, plan.SourceSchema.Select(item => item.Name));
        Assert.Equal(new[] { FormulaValue.String("杭州"), FormulaValue.Numeric(23) }, Assert.Single(plan.Sample));
    }

    [Theory]
    [InlineData(Format.Xlsx)]
    [InlineData(Format.Works)]
    public async Task ODataFollowsOpaqueSameOriginPagesAndPersistsOnlyPortableMetadata(Format format)
    {
        const string next = "?cursor=A%2BB%2F%3D";
        const string marker = "runtime-only-token";
        await using var server = new Feed((request, _) => Task.FromResult(request.Target switch
        {
            "/Orders?sourceKey=runtime-address-token" => Reply.Json("""{"value":[{"Item":"001","Qty":3}],"@odata.nextLink":"?cursor=A%2BB%2F%3D"}"""),
            "/Orders" + next => Reply.Json("""{"value":[],"@nextLink":"/third"}"""),
            "/third" => Reply.Json("""{"value":[{"Item":"002","Qty":5}]}"""),
            _ => new Reply([], 404)
        }));
        await using var session = ExcelSdk.Create();
        var input = new WorkbookWebDataInput(server.Address("Orders?sourceKey=runtime-address-token"), new("Bearer", marker));
        var plan = await ExcelSdk.PreviewBoundDataConnectionAsync(session, Definition(session, WorkbookDataConnector.OData), input);
        Assert.True(plan.CanApply);
        Assert.Equal(2, plan.RowCount);
        Assert.Equal(5, plan.Sample[1][1].Number);
        Assert.Equal(new[] { "/Orders?sourceKey=runtime-address-token", "/Orders" + next, "/third" }, server.Requests.Select(item => item.Target));
        Assert.All(server.Requests, item => Assert.Equal("Bearer " + marker, item.Authorization));

        ExcelSdk.ApplyDataConnection(session, plan);
        using var saved = new MemoryStream();
        await session.SaveCopyAsync(saved, format);
        AssertPackageOmits(saved, marker, "runtime-address-token", server.Address("Orders").Authority);
        saved.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(saved, new WorksOpenOptions("Orders" + DocumentStore.Extension(format)));
        var restored = Assert.Single(ExcelSdk.GetDataConnections(reopened));
        Assert.Equal(WorkbookDataConnector.OData, restored.Definition.Source.Connector);
        Assert.Equal(plan.SourceSha256, restored.SourceSha256);
        var rebound = await ExcelSdk.PreviewBoundDataConnectionAsync(reopened, restored.Definition, input);
        Assert.Equal(plan.SourceSha256, rebound.SourceSha256);
        Assert.Empty(rebound.SchemaChanges);
    }

    [Fact]
    public async Task ODataRejectsCrossOriginContinuationAndLoopsWithoutChangingLoadedData()
    {
        await using var other = new Feed((_, _) => Task.FromResult(Reply.Json("""{"value":[{"Qty":99}]}""")));
        await using var feed = new Feed((request, _) => Task.FromResult(request.Target switch
        {
            "/good" => Reply.Json("""{"value":[{"Qty":3}]}"""),
            "/loop" => Reply.Json("""{"value":[],"@odata.nextLink":"/loop"}"""),
            _ => Reply.Json($$"""{"value":[{"Qty":9}],"@odata.nextLink":"{{other.Address("never")}}"}""")
        }));
        await using var session = ExcelSdk.Create();
        var definition = Definition(session, WorkbookDataConnector.OData);
        var valid = await ExcelSdk.PreviewBoundDataConnectionAsync(session, definition, new WorkbookWebDataInput(feed.Address("good")));
        ExcelSdk.ApplyDataConnection(session, valid);
        var before = session.GetSnapshot();

        foreach (string path in new[] { "cross-origin", "loop" })
            await Assert.ThrowsAsync<InvalidDataException>(() => ExcelSdk.PreviewBoundDataConnectionAsync(session, definition,
                new WorkbookWebDataInput(feed.Address(path), new AuthenticationHeaderValue("Basic", "aGVsbG8="))));
        Assert.Empty(other.Requests);
        Assert.Equal(before, session.GetSnapshot());
    }

    [Fact]
    public async Task CancelledWebRefreshAndSchemaDriftPreserveThePreviousRegionUntilCommit()
    {
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var feed = new Feed(async (request, token) =>
        {
            if (request.Target == "/hold")
            {
                waiting.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            return Reply.Json(request.Target == "/first" ? """{"value":[{"Qty":3}]}""" : """{"value":[{"Qty":"未知"}]}""");
        });
        await using var session = ExcelSdk.Create();
        var definition = Definition(session, WorkbookDataConnector.OData);
        var valid = await ExcelSdk.PreviewBoundDataConnectionAsync(session, definition, new WorkbookWebDataInput(feed.Address("first")));
        ExcelSdk.ApplyDataConnection(session, valid);
        var before = session.GetSnapshot();

        using var cancel = new CancellationTokenSource();
        var inFlight = ExcelSdk.PreviewBoundDataConnectionAsync(session, definition, new WorkbookWebDataInput(feed.Address("hold")),
            cancellationToken: cancel.Token);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(6));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inFlight);
        Assert.Equal(before, session.GetSnapshot());

        var drift = await ExcelSdk.PreviewBoundDataConnectionAsync(session, definition, new WorkbookWebDataInput(feed.Address("drift")));
        Assert.Equal(new WorkbookDataSchemaChange("Qty", WorkbookDataType.Number, WorkbookDataType.Text), Assert.Single(drift.SchemaChanges));
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.ApplyDataConnection(session, drift));
        Assert.Equal(before, session.GetSnapshot());
        Assert.True(ExcelSdk.ApplyDataConnection(session, drift, acceptSchemaChange: true).Changed);
    }

    [Fact]
    public async Task SqliteReadsScalarTypesAndInterruptsALongQuery()
    {
        using var files = new Fixtures();
        string filename = files.Path("inventory.sqlite");
        if (!CreateSqlite(filename)) return;
        await using var session = ExcelSdk.Create();
        var definition = Definition(session, WorkbookDataConnector.Sqlite);
        var source = new WorkbookSqliteDataInput(filename, "WITH source AS (SELECT * FROM inventory) SELECT * FROM source;");
        var plan = await ExcelSdk.PreviewBoundDataConnectionAsync(session, definition, source);
        Assert.True(plan.CanApply);
        Assert.Equal(new[]
        {
            FormulaValue.String("白纸"), FormulaValue.Numeric(7), FormulaValue.Boolean(true),
            FormulaValue.String("9223372036854775807"), FormulaValue.Blank
        }, Assert.Single(plan.Sample));
        ExcelSdk.ApplyDataConnection(session, plan);

        var before = session.GetSnapshot();
        await Assert.ThrowsAsync<InvalidDataException>(() => ExcelSdk.PreviewBoundDataConnectionAsync(session, definition,
            new WorkbookSqliteDataInput(filename, "SELECT Item FROM inventory; DELETE FROM inventory")));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ExcelSdk.PreviewBoundDataConnectionAsync(session, definition,
            new WorkbookSqliteDataInput(filename, """
                WITH RECURSIVE series(n) AS (VALUES(0) UNION ALL SELECT n+1 FROM series WHERE n<500000000)
                SELECT SUM(n) AS Total FROM series
                """), cancellationToken: cancel.Token).WaitAsync(TimeSpan.FromSeconds(7)));
        Assert.Equal(before, session.GetSnapshot());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DatabaseConnectorHonorsOwnershipAndSuppliesATypedResult(bool alreadyOpen)
    {
        using var table = new DataTable();
        table.Columns.Add("Item", typeof(string));
        table.Columns.Add("Qty", typeof(int));
        table.Columns.Add("Enabled", typeof(bool));
        table.Rows.Add("0009", 42, true);
        table.Rows.Add("0020", DBNull.Value, false);
        await using var connection = new TableConnection(table, alreadyOpen);
        await using var session = ExcelSdk.Create();
        const string statement = "SELECT Item, Qty, Enabled FROM inventory";
        var result = await ExcelSdk.PreviewBoundDataConnectionAsync(session, Definition(session, WorkbookDataConnector.Database),
            new WorkbookDatabaseDataInput(connection, statement));
        Assert.True(result.CanApply);
        Assert.Equal(statement, connection.Query);
        Assert.Equal(alreadyOpen ? ConnectionState.Open : ConnectionState.Closed, connection.State);
        Assert.Equal(alreadyOpen ? 0 : 1, connection.Opened);
        Assert.Equal(alreadyOpen ? 0 : 1, connection.Closed);
        Assert.Equal(new[] { WorkbookDataType.Text, WorkbookDataType.Number, WorkbookDataType.Boolean },
            result.SourceSchema.Select(column => column.Type));
        Assert.Equal("0009", result.Sample[0][0].Text);
        Assert.Equal(FormulaValue.Blank, result.Sample[1][1]);
        Assert.True(ExcelSdk.ApplyDataConnection(session, result).Changed);
    }

    private static bool CreateSqlite(string path)
    {
        string library = OperatingSystem.IsWindows() ? "winsqlite3.dll" :
            OperatingSystem.IsMacOS() ? "/usr/lib/libsqlite3.dylib" : "libsqlite3.so.0";
        if (!NativeLibrary.TryLoad(library, out nint handle)) return false;
        try
        {
            var open = Marshal.GetDelegateForFunctionPointer<SqliteOpen>(NativeLibrary.GetExport(handle, "sqlite3_open"));
            var close = Marshal.GetDelegateForFunctionPointer<SqliteClose>(NativeLibrary.GetExport(handle, "sqlite3_close"));
            var exec = Marshal.GetDelegateForFunctionPointer<SqliteExec>(NativeLibrary.GetExport(handle, "sqlite3_exec"));
            int opened = open(path, out nint database);
            try
            {
                Assert.Equal(0, opened);
                Assert.Equal(0, exec(database, """
                    CREATE TABLE inventory(Item TEXT, Qty INTEGER, Enabled BOOL, Identifier INTEGER, Notes TEXT);
                    INSERT INTO inventory VALUES('白纸',7,1,9223372036854775807,NULL);
                    """, 0, 0, 0));
            }
            finally { if (database != 0) Assert.Equal(0, close(database)); }
            return true;
        }
        finally { NativeLibrary.Free(handle); }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SqliteOpen([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out nint database);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SqliteClose(nint database);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SqliteExec(nint database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql,
        nint callback, nint context, nint error);

    private static void AssertPackageOmits(MemoryStream saved, params string[] denied)
    {
        var bytes = saved.ToArray();
        if (bytes.AsSpan().StartsWith("PK"u8))
        {
            using var zip = new ZipArchive(new MemoryStream(bytes));
            Assert.Null(zip.GetEntry("xl/connections.xml"));
            foreach (var entry in zip.Entries)
            {
                using var reader = new StreamReader(entry.Open());
                string text = reader.ReadToEnd();
                foreach (string secret in denied) Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
            }
        }
        else
        {
            string text = Encoding.UTF8.GetString(bytes);
            foreach (string secret in denied) Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        }
    }

    private static WorkbookDataConnectionDefinition Definition(WorksSession session, WorkbookDataConnector kind) =>
        new(Guid.NewGuid(), "Orders", new(kind, "Orders source"), ExcelSdk.GetDocument(session).Sheets[0].Id, A("C2"), []);

    private static CellAddress A(string input) => CellAddress.TryParse(input, out var value) ? value : throw new ArgumentException(input);

    private sealed class Fixtures : IDisposable
    {
        internal string Root { get; } = Directory.CreateTempSubdirectory("works-data-connectors-").FullName;
        internal string Path(string name) => System.IO.Path.Combine(Root, name);
        public void Dispose() => Directory.Delete(Root, true);
    }

    private sealed class TableConnection(DataTable table, bool alreadyOpen) : DbConnection
    {
        private ConnectionState _state = alreadyOpen ? ConnectionState.Open : ConnectionState.Closed;
        internal int Opened { get; private set; }
        internal int Closed { get; private set; }
        internal string? Query { get; private set; }
        [AllowNull] public override string ConnectionString { get; set; } = "";
        public override string Database => "inventory";
        public override string DataSource => "fixture";
        public override string ServerVersion => "1";
        public override ConnectionState State => _state;
        public override void Open() { Opened++; _state = ConnectionState.Open; }
        public override void Close() { Closed++; _state = ConnectionState.Closed; }
        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => new ReaderCommand(this);

        private DbDataReader Read(string sql)
        {
            Query = sql;
            return table.CreateDataReader();
        }

        private sealed class ReaderCommand(TableConnection connection) : DbCommand
        {
            [AllowNull] public override string CommandText { get; set; } = "";
            public override int CommandTimeout { get; set; }
            public override CommandType CommandType { get; set; }
            public override bool DesignTimeVisible { get; set; }
            public override UpdateRowSource UpdatedRowSource { get; set; }
            protected override DbConnection? DbConnection { get => connection; set => throw new NotSupportedException(); }
            protected override DbParameterCollection DbParameterCollection => throw new NotSupportedException();
            protected override DbTransaction? DbTransaction { get; set; }
            public override void Cancel() { }
            public override int ExecuteNonQuery() => throw new NotSupportedException();
            public override object? ExecuteScalar() => throw new NotSupportedException();
            public override void Prepare() => throw new NotSupportedException();
            protected override DbParameter CreateDbParameter() => throw new NotSupportedException();

            protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
            {
                Assert.True(behavior.HasFlag(CommandBehavior.SingleResult));
                return connection.Read(CommandText);
            }
        }
    }

    private sealed record Request(string Target, string? Authorization);
    private sealed record Reply(byte[] Content, int Status = 200, Uri? Redirect = null)
    {
        internal static Reply Json(string json) => new(Encoding.UTF8.GetBytes(json));
    }

    private sealed class Feed : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _server;
        private readonly ConcurrentQueue<Request> _requests = new();

        internal Feed(Func<Request, CancellationToken, Task<Reply>> response)
        {
            _listener.Start();
            _server = Serve(response);
        }

        internal Request[] Requests => _requests.ToArray();
        internal Uri Address(string target) => new($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/{target}");

        private async Task Serve(Func<Request, CancellationToken, Task<Reply>> respond)
        {
            var active = new List<Task>();
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    active.Add(ReplyAsync(client, respond));
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            finally
            {
                try { await Task.WhenAll(active); }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            }
        }

        private async Task ReplyAsync(TcpClient client, Func<Request, CancellationToken, Task<Reply>> respond)
        {
            using (client)
            {
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var start = (await reader.ReadLineAsync(_stop.Token))?.Split(' ', 3);
                if (start is not { Length: 3 }) return;
                string? authorization = null;
                while (await reader.ReadLineAsync(_stop.Token) is { Length: > 0 } line)
                    if (line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase)) authorization = line[14..].Trim();
                var request = new Request(start[1], authorization);
                _requests.Enqueue(request);
                var reply = await respond(request, _stop.Token);
                string redirect = reply.Redirect is null ? "" : $"Location: {reply.Redirect.AbsoluteUri}\r\n";
                var header = Encoding.ASCII.GetBytes($"HTTP/1.1 {reply.Status} Status\r\n{redirect}Content-Length: {reply.Content.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(header, _stop.Token);
                await stream.WriteAsync(reply.Content, _stop.Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            try { await _server; }
            finally { _listener.Stop(); _stop.Dispose(); }
        }
    }
}
