using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

internal static partial class WorkbookConnectorReader
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static unsafe WorkbookDataTable ReadSqlite(WorkbookSqliteDataInput source, CancellationToken token)
    {
        string sql = ReadQuery(source.Query);
        var path = Path.GetFullPath(source.Path);
        if (!File.Exists(path)) throw new InvalidDataException("找不到 SQLite 数据库文件。");
        nint library = LoadSqliteLibrary();
        try
        {
            var api = new SqliteApi(library);
            nint database = 0, statement = 0;
            var cancellation = GCHandle.Alloc(token);
            try
            {
                var filename = StrictUtf8.GetBytes(path + '\0');
                fixed (byte* file = filename)
                    CheckSqlite(api.Open(file, &database, 0x00040001, null), token); // READONLY | PRIVATECACHE
                CheckSqlite(api.BusyTimeout(database, 2000), token);
                CheckSqlite(api.Authorizer(database, &AuthorizeSqlite, 0), token);
                api.Progress(database, 1000, &CancelSqlite, GCHandle.ToIntPtr(cancellation));
                var encoded = StrictUtf8.GetBytes(sql + '\0');
                fixed (byte* query = encoded)
                    CheckSqlite(api.Prepare(database, query, encoded.Length, &statement, null), token);
                if (statement == 0 || api.IsReadOnly(statement) == 0) throw InvalidQuery();

                int width = CheckColumnCount(api.ColumnCount(statement));
                var names = ImmutableArray.CreateBuilder<string>(width);
                var types = ImmutableArray.CreateBuilder<WorkbookDataType>(width);
                for (int field = 0; field < width; field++)
                {
                    names.Add(Marshal.PtrToStringUTF8(api.ColumnName(statement, field)) ?? "");
                    types.Add(SqliteTypeHint(Marshal.PtrToStringUTF8(api.ColumnDeclaration(statement, field))));
                }
                var hints = types.MoveToImmutable();
                var builder = new WorkbookConnectorTableBuilder(names.MoveToImmutable(), hints);
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    int result = api.Step(statement);
                    if (result == 101) break; // SQLITE_DONE
                    if (result != 100) CheckSqlite(result, token); // SQLITE_ROW
                    var values = ImmutableArray.CreateBuilder<FormulaValue>(width);
                    for (int field = 0; field < width; field++) values.Add(ReadValue(statement, field));
                    builder.Add(values.MoveToImmutable(), token);
                }
                token.ThrowIfCancellationRequested();
                return builder.Build();

                FormulaValue ReadValue(nint cursor, int field)
                {
                    switch (api.ColumnType(cursor, field))
                    {
                        case 1: // SQLITE_INTEGER
                            long value = api.Integer(cursor, field);
                            return hints[field] == WorkbookDataType.Boolean && value is 0 or 1
                                ? FormulaValue.Boolean(value == 1) : WorkbookConnectorTableBuilder.Exact(value);
                        case 2: return WorkbookConnectorTableBuilder.Scalar(api.Double(cursor, field));
                        case 3:
                            byte* bytes = api.Text(cursor, field);
                            int length = api.Bytes(cursor, field);
                            if (length > 32_767 * 4) throw new InvalidDataException("SQLite 文本超出单元格长度上限。");
                            return FormulaValue.String(StrictUtf8.GetString(new ReadOnlySpan<byte>(bytes, length)));
                        case 5: return FormulaValue.Blank;
                        default: throw new InvalidDataException("SQLite 查询包含二进制字段。请在查询中先转换字段。");
                    }
                }
            }
            finally
            {
                if (statement != 0) _ = api.FinalizeStatement(statement);
                if (database != 0) _ = api.Close(database);
                cancellation.Free();
            }
        }
        finally { NativeLibrary.Free(library); }
    }

    private static nint LoadSqliteLibrary()
    {
        string library = OperatingSystem.IsWindows() ? "winsqlite3.dll" :
            OperatingSystem.IsMacOS() ? "/usr/lib/libsqlite3.dylib" : "libsqlite3.so.0";
        if (NativeLibrary.TryLoad(library, typeof(WorkbookConnectorReader).Assembly,
            OperatingSystem.IsWindows() ? DllImportSearchPath.System32 : null, out var handle))
            return handle;
        throw new InvalidDataException("找不到系统 SQLite 运行库。");
    }

    private static void CheckSqlite(int result, CancellationToken token)
    {
        if (result == 0) return;
        token.ThrowIfCancellationRequested();
        throw new InvalidDataException(result switch
        {
            5 or 6 => "SQLite 数据库正忙，请稍后重试。",
            8 or 23 => "SQLite 数据源只接受读取查询。",
            14 or 26 => "无法打开有效的 SQLite 数据库。",
            _ => "SQLite 查询失败，请检查表、列和查询语句。"
        });
    }

    private static WorkbookDataType SqliteTypeHint(string? declaration)
    {
        if (string.IsNullOrEmpty(declaration)) return WorkbookDataType.Blank;
        var value = declaration.ToUpperInvariant();
        if (value.Contains("BOOL", StringComparison.Ordinal)) return WorkbookDataType.Boolean;
        if (value.Contains("INT", StringComparison.Ordinal) || value.Contains("REAL", StringComparison.Ordinal) ||
            value.Contains("DOUB", StringComparison.Ordinal) || value.Contains("FLOA", StringComparison.Ordinal) ||
            value.Contains("DEC", StringComparison.Ordinal) || value.Contains("NUM", StringComparison.Ordinal))
            return WorkbookDataType.Number;
        return value.Contains("BLOB", StringComparison.Ordinal) ? WorkbookDataType.Blank : WorkbookDataType.Text;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int CancelSqlite(nint context) =>
        ((CancellationToken)GCHandle.FromIntPtr(context).Target!).IsCancellationRequested ? 1 : 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int AuthorizeSqlite(nint context, int operation, nint first, nint second, nint database, nint origin)
    {
        // SQLITE_READ, SQLITE_SELECT, SQLITE_FUNCTION and SQLITE_RECURSIVE.
        if (operation is 20 or 21 or 33) return 0;
        if (operation == 31 &&
            !string.Equals(Marshal.PtrToStringUTF8(second), "load_extension", StringComparison.OrdinalIgnoreCase)) return 0;
        return 1;
    }

    private readonly unsafe struct SqliteApi(nint library)
    {
        internal readonly delegate* unmanaged[Cdecl]<byte*, nint*, int, byte*, int> Open =
            (delegate* unmanaged[Cdecl]<byte*, nint*, int, byte*, int>)NativeLibrary.GetExport(library, "sqlite3_open_v2");
        internal readonly delegate* unmanaged[Cdecl]<nint, int, int> BusyTimeout =
            (delegate* unmanaged[Cdecl]<nint, int, int>)NativeLibrary.GetExport(library, "sqlite3_busy_timeout");
        internal readonly delegate* unmanaged[Cdecl]<nint, delegate* unmanaged[Cdecl]<nint, int, nint, nint, nint, nint, int>, nint, int> Authorizer =
            (delegate* unmanaged[Cdecl]<nint, delegate* unmanaged[Cdecl]<nint, int, nint, nint, nint, nint, int>, nint, int>)NativeLibrary.GetExport(library, "sqlite3_set_authorizer");
        internal readonly delegate* unmanaged[Cdecl]<nint, int, delegate* unmanaged[Cdecl]<nint, int>, nint, void> Progress =
            (delegate* unmanaged[Cdecl]<nint, int, delegate* unmanaged[Cdecl]<nint, int>, nint, void>)NativeLibrary.GetExport(library, "sqlite3_progress_handler");
        internal readonly delegate* unmanaged[Cdecl]<nint, byte*, int, nint*, byte**, int> Prepare =
            (delegate* unmanaged[Cdecl]<nint, byte*, int, nint*, byte**, int>)NativeLibrary.GetExport(library, "sqlite3_prepare_v2");
        internal readonly delegate* unmanaged[Cdecl]<nint, int> IsReadOnly =
            (delegate* unmanaged[Cdecl]<nint, int>)NativeLibrary.GetExport(library, "sqlite3_stmt_readonly");
        internal readonly delegate* unmanaged[Cdecl]<nint, int> Step =
            (delegate* unmanaged[Cdecl]<nint, int>)NativeLibrary.GetExport(library, "sqlite3_step");
        internal readonly delegate* unmanaged[Cdecl]<nint, int> ColumnCount =
            (delegate* unmanaged[Cdecl]<nint, int>)NativeLibrary.GetExport(library, "sqlite3_column_count");
        internal readonly delegate* unmanaged[Cdecl]<nint, int, nint> ColumnName =
            (delegate* unmanaged[Cdecl]<nint, int, nint>)NativeLibrary.GetExport(library, "sqlite3_column_name");
        internal readonly delegate* unmanaged[Cdecl]<nint, int, nint> ColumnDeclaration =
            (delegate* unmanaged[Cdecl]<nint, int, nint>)NativeLibrary.GetExport(library, "sqlite3_column_decltype");
        internal readonly delegate* unmanaged[Cdecl]<nint, int, int> ColumnType =
            (delegate* unmanaged[Cdecl]<nint, int, int>)NativeLibrary.GetExport(library, "sqlite3_column_type");
        internal readonly delegate* unmanaged[Cdecl]<nint, int, long> Integer =
            (delegate* unmanaged[Cdecl]<nint, int, long>)NativeLibrary.GetExport(library, "sqlite3_column_int64");
        internal readonly delegate* unmanaged[Cdecl]<nint, int, double> Double =
            (delegate* unmanaged[Cdecl]<nint, int, double>)NativeLibrary.GetExport(library, "sqlite3_column_double");
        internal readonly delegate* unmanaged[Cdecl]<nint, int, byte*> Text =
            (delegate* unmanaged[Cdecl]<nint, int, byte*>)NativeLibrary.GetExport(library, "sqlite3_column_text");
        internal readonly delegate* unmanaged[Cdecl]<nint, int, int> Bytes =
            (delegate* unmanaged[Cdecl]<nint, int, int>)NativeLibrary.GetExport(library, "sqlite3_column_bytes");
        internal readonly delegate* unmanaged[Cdecl]<nint, int> FinalizeStatement =
            (delegate* unmanaged[Cdecl]<nint, int>)NativeLibrary.GetExport(library, "sqlite3_finalize");
        internal readonly delegate* unmanaged[Cdecl]<nint, int> Close =
            (delegate* unmanaged[Cdecl]<nint, int>)NativeLibrary.GetExport(library, "sqlite3_close");
    }
}
