using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

internal static partial class WorkbookConnectorReader
{
    private const short OdbcEnvironment = 1;
    private const short OdbcConnection = 2;
    private const short OdbcStatement = 3;
    private const short OdbcNoData = 100;
    private const short OdbcWideText = -8;

    private static unsafe WorkbookDataTable ReadOdbc(WorkbookDriverDataInput source, CancellationToken token)
    {
        string sql = ReadQuery(source.Query);
        string connectionString = ReadDriverString(source.ConnectionString);
        if (OdbcSaveFileDirective().IsMatch(connectionString))
            throw new InvalidDataException("ODBC 连接字符串不能将凭据保存到文件。");

        string name = OperatingSystem.IsWindows() ? "odbc32.dll" :
            OperatingSystem.IsMacOS() ? "libodbc.2.dylib" : "libodbc.so.2";
        if (!NativeLibrary.TryLoad(name, typeof(WorkbookConnectorReader).Assembly,
            OperatingSystem.IsWindows() ? DllImportSearchPath.System32 : null, out var library))
            throw new InvalidDataException("请安装 ODBC 驱动程序管理器和相应的数据源驱动。");

        try
        {
            var api = new OdbcApi(library);
            nint environment = 0, connection = 0, statement = 0;
            bool connected = false;
            try
            {
                CheckOdbc(api.Alloc(OdbcEnvironment, 0, &environment), "初始化", token);
                CheckOdbc(api.EnvAttribute(environment, 200, 3, 0), "初始化", token); // ODBC 3
                CheckOdbc(api.Alloc(OdbcConnection, environment, &connection), "初始化", token);
                _ = api.ConnectAttribute(connection, 101, 1, 0); // SQL_MODE_READ_ONLY
                _ = api.ConnectAttribute(connection, 103, DatabaseTimeout, 0); // SQL_ATTR_LOGIN_TIMEOUT
                _ = api.ConnectAttribute(connection, 113, DatabaseTimeout, 0); // SQL_ATTR_CONNECTION_TIMEOUT
                using (RegisterOdbcCancellation(api, OdbcConnection, connection, token))
                {
                    token.ThrowIfCancellationRequested();
                    fixed (char* input = connectionString)
                    {
                        short result = api.Connect(connection, 0, input, -3, null, 0, null, 0); // SQL_DRIVER_NOPROMPT
                        connected = result is 0 or 1;
                        CheckOdbc(result, "连接", token);
                    }
                }
                CheckOdbc(api.Alloc(OdbcStatement, connection, &statement), "初始化", token);
                _ = api.StatementAttribute(statement, 0, DatabaseTimeout, 0); // SQL_ATTR_QUERY_TIMEOUT
                using var cancel = RegisterOdbcCancellation(api, OdbcStatement, statement, token);
                token.ThrowIfCancellationRequested();
                fixed (char* query = sql)
                    CheckOdbc(api.Execute(statement, query, sql.Length), "执行查询", token);
                return ReadOdbcRows(api, statement, token);
            }
            finally
            {
                if (statement != 0) _ = api.Free(OdbcStatement, statement);
                if (connected) _ = api.Disconnect(connection);
                if (connection != 0) _ = api.Free(OdbcConnection, connection);
                if (environment != 0) _ = api.Free(OdbcEnvironment, environment);
            }
        }
        catch (EntryPointNotFoundException)
        {
            throw new InvalidDataException("ODBC 驱动程序管理器缺少所需的 Unicode 查询接口。");
        }
        finally { NativeLibrary.Free(library); }
    }

    private static unsafe WorkbookDataTable ReadOdbcRows(OdbcApi api, nint statement, CancellationToken token)
    {
        short columns = 0;
        CheckOdbc(api.ColumnCount(statement, &columns), "读取列", token);
        int width = CheckColumnCount(columns);
        var names = ImmutableArray.CreateBuilder<string>(width);
        var hints = ImmutableArray.CreateBuilder<WorkbookDataType>(width);
        var types = new short[width];
        char* name = stackalloc char[256];
        for (int i = 0; i < width; i++)
        {
            short length = 0, type = 0;
            CheckOdbc(api.Describe(statement, (ushort)(i + 1), name, 256, &length, &type, null, null, null),
                "读取列", token);
            if (length is <= 0 or >= 256) throw new InvalidDataException("ODBC 查询需要 255 字符以内的非空列名。");
            if (type is -2 or -3 or -4) throw new InvalidDataException("ODBC 查询包含二进制字段。请在查询中先转换字段。");
            names.Add(new string(name, 0, length));
            hints.Add(OdbcTypeHint(type));
            types[i] = type;
        }

        var builder = new WorkbookConnectorTableBuilder(names.MoveToImmutable(), hints.MoveToImmutable());
        var buffer = new char[32_768];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            short result = api.Fetch(statement);
            if (result == OdbcNoData) break;
            CheckOdbc(result, "读取记录", token);
            var values = ImmutableArray.CreateBuilder<FormulaValue>(width);
            fixed (char* text = buffer)
                for (int i = 0; i < width; i++)
                {
                    nint length = 0;
                    short field = api.Data(statement, (ushort)(i + 1), OdbcWideText, text, buffer.Length * sizeof(char), &length);
                    CheckOdbc(field, "读取字段", token);
                    if (length == -1)
                    {
                        values.Add(FormulaValue.Blank);
                        continue;
                    }
                    int characters = length == -4 && field == 0 ? buffer.AsSpan().IndexOf('\0') :
                        length >= 0 && length < buffer.Length * sizeof(char) && length % sizeof(char) == 0
                            ? (int)(length / sizeof(char)) : -1;
                    if (characters < 0) throw new InvalidDataException("ODBC 字段超出单元格长度上限。");
                    values.Add(DriverScalar(new string(text, 0, characters), types[i]));
                }
            builder.Add(values.MoveToImmutable(), token);
        }
        token.ThrowIfCancellationRequested();
        return builder.Build();
    }

    private static WorkbookDataType OdbcTypeHint(short type) => type switch
    {
        -7 => WorkbookDataType.Boolean,
        -6 or -5 or 2 or 3 or 4 or 5 or 6 or 7 or 8 => WorkbookDataType.Number,
        0 => WorkbookDataType.Blank,
        _ => WorkbookDataType.Text
    };

    private static FormulaValue DriverScalar(string text, short sqlType)
    {
        var type = OdbcTypeHint(sqlType);
        if (type == WorkbookDataType.Boolean)
        {
            if (bool.TryParse(text, out bool flag)) return FormulaValue.Boolean(flag);
            if (text is "0" or "1" or "-1") return FormulaValue.Boolean(text != "0");
        }
        if (type == WorkbookDataType.Number)
        {
            if (sqlType is 6 or 7 or 8 &&
                double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number))
                return FormulaValue.Numeric(number);
            if (text.Count(char.IsAsciiDigit) <= 29 && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var precise))
                return WorkbookConnectorTableBuilder.Exact(precise);
        }
        return FormulaValue.String(text);
    }

    private static string ReadDriverString(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 32_767 && !value.Contains('\0') ? value :
            throw new InvalidDataException("请输入有效的数据库连接字符串。");

    private static unsafe CancellationTokenRegistration RegisterOdbcCancellation(OdbcApi api, short kind, nint handle, CancellationToken token) =>
        token.UnsafeRegister(static state =>
        {
            var (functions, type, target) = ((OdbcApi, short, nint))state!;
            if (functions.CancelHandle != null) _ = functions.CancelHandle(type, target);
            else if (type == OdbcStatement) _ = functions.CancelStatement(target);
        }, (api, kind, handle));

    private static void CheckOdbc(short result, string operation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (result is not (0 or 1)) throw new InvalidDataException($"ODBC {operation}失败。请检查驱动、权限和查询语句。");
    }

    [GeneratedRegex(@"(?:^|;)\s*SAVEFILE\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OdbcSaveFileDirective();

    private readonly unsafe struct OdbcApi(nint library)
    {
        internal readonly delegate* unmanaged<short, nint, nint*, short> Alloc =
            (delegate* unmanaged<short, nint, nint*, short>)NativeLibrary.GetExport(library, "SQLAllocHandle");
        internal readonly delegate* unmanaged<nint, int, nint, int, short> EnvAttribute =
            (delegate* unmanaged<nint, int, nint, int, short>)NativeLibrary.GetExport(library, "SQLSetEnvAttr");
        internal readonly delegate* unmanaged<nint, int, nint, int, short> ConnectAttribute =
            (delegate* unmanaged<nint, int, nint, int, short>)NativeLibrary.GetExport(library, "SQLSetConnectAttrW");
        internal readonly delegate* unmanaged<nint, int, nint, int, short> StatementAttribute =
            (delegate* unmanaged<nint, int, nint, int, short>)NativeLibrary.GetExport(library, "SQLSetStmtAttrW");
        internal readonly delegate* unmanaged<nint, nint, char*, short, char*, short, short*, ushort, short> Connect =
            (delegate* unmanaged<nint, nint, char*, short, char*, short, short*, ushort, short>)NativeLibrary.GetExport(library, "SQLDriverConnectW");
        internal readonly delegate* unmanaged<nint, char*, int, short> Execute =
            (delegate* unmanaged<nint, char*, int, short>)NativeLibrary.GetExport(library, "SQLExecDirectW");
        internal readonly delegate* unmanaged<nint, short*, short> ColumnCount =
            (delegate* unmanaged<nint, short*, short>)NativeLibrary.GetExport(library, "SQLNumResultCols");
        internal readonly delegate* unmanaged<nint, ushort, char*, short, short*, short*, nuint*, short*, short*, short> Describe =
            (delegate* unmanaged<nint, ushort, char*, short, short*, short*, nuint*, short*, short*, short>)NativeLibrary.GetExport(library, "SQLDescribeColW");
        internal readonly delegate* unmanaged<nint, short> Fetch =
            (delegate* unmanaged<nint, short>)NativeLibrary.GetExport(library, "SQLFetch");
        internal readonly delegate* unmanaged<nint, ushort, short, void*, nint, nint*, short> Data =
            (delegate* unmanaged<nint, ushort, short, void*, nint, nint*, short>)NativeLibrary.GetExport(library, "SQLGetData");
        internal readonly delegate* unmanaged<short, nint, short> CancelHandle =
            (delegate* unmanaged<short, nint, short>)(NativeLibrary.TryGetExport(library, "SQLCancelHandle", out var cancel) ? cancel : 0);
        internal readonly delegate* unmanaged<nint, short> CancelStatement =
            (delegate* unmanaged<nint, short>)NativeLibrary.GetExport(library, "SQLCancel");
        internal readonly delegate* unmanaged<nint, short> Disconnect =
            (delegate* unmanaged<nint, short>)NativeLibrary.GetExport(library, "SQLDisconnect");
        internal readonly delegate* unmanaged<short, nint, short> Free =
            (delegate* unmanaged<short, nint, short>)NativeLibrary.GetExport(library, "SQLFreeHandle");
    }
}
