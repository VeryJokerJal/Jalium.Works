using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

internal static partial class WorkbookConnectorReader
{
    private static unsafe WorkbookDataTable ReadOleDb(WorkbookDriverDataInput source, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows() || IntPtr.Size != 8)
            throw new InvalidDataException("OLE DB 需要 Windows 64 位和已安装的 64 位提供程序。");

        string sql = ReadQuery(source.Query);
        string connectionString = ReadDriverString(source.ConnectionString);
        int initialized = CoInitializeEx(0, 0); // COINIT_MULTITHREADED
        const int changedApartment = unchecked((int)0x80010106);
        if (initialized != changedApartment) CheckOleDb(initialized, "初始化");
        try
        {
            using var connection = AdoDispatch.Create("ADODB.Connection");
            connection.SetNumber("ConnectionTimeout", DatabaseTimeout);
            connection.SetNumber("CommandTimeout", DatabaseTimeout);
            connection.SetNumber("Mode", 1); // adModeRead
            using var parameters = AdoVariant.Text(connectionString);
            using var connectionResult = connection.Method("Open", [parameters]);
            token.ThrowIfCancellationRequested();

            using var recordset = AdoDispatch.Create("ADODB.Recordset");
            using var query = AdoVariant.Text(sql);
            // adOpenForwardOnly, adLockReadOnly, adCmdText.
            using var recordsetResult = recordset.Method("Open",
                [query, AdoVariant.Dispatch(connection.Handle), AdoVariant.Number(0), AdoVariant.Number(1), AdoVariant.Number(1)]);
            return ReadOleDbRows(recordset, token);
        }
        catch (InvalidDataException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        finally
        {
            if (initialized >= 0) CoUninitialize();
        }
    }

    private static WorkbookDataTable ReadOleDbRows(AdoDispatch recordset, CancellationToken token)
    {
        using var collection = recordset.Child("Fields");
        using var count = collection.Get("Count");
        int width = CheckColumnCount(count.AsInt32());
        var fields = new AdoDispatch?[width];
        try
        {
            var names = ImmutableArray.CreateBuilder<string>(width);
            var hints = ImmutableArray.CreateBuilder<WorkbookDataType>(width);
            for (int i = 0; i < width; i++)
            {
                token.ThrowIfCancellationRequested();
                var field = fields[i] = collection.Child("Item", [AdoVariant.Number(i)]);
                using var name = field.Get("Name");
                using var type = field.Get("Type");
                names.Add(name.AsString());
                hints.Add(type.AsInt32() switch
                {
                    11 => WorkbookDataType.Boolean,
                    2 or 3 or 4 or 5 or 6 or 14 or (>= 16 and <= 23) or 131 or 139 => WorkbookDataType.Number,
                    0 or 12 => WorkbookDataType.Blank,
                    128 or 204 or 205 => throw new InvalidDataException("OLE DB 查询包含二进制字段。请在查询中先转换字段。"),
                    _ => WorkbookDataType.Text
                });
            }

            var builder = new WorkbookConnectorTableBuilder(names.MoveToImmutable(), hints.MoveToImmutable());
            while (true)
            {
                token.ThrowIfCancellationRequested();
                using var eof = recordset.Get("EOF");
                if (eof.AsBoolean()) break;
                var values = ImmutableArray.CreateBuilder<FormulaValue>(width);
                foreach (var field in fields)
                {
                    token.ThrowIfCancellationRequested();
                    using var value = field!.Get("Value");
                    values.Add(value.AsScalar());
                }
                builder.Add(values.MoveToImmutable(), token);
                using var result = recordset.Method("MoveNext", []);
            }
            token.ThrowIfCancellationRequested();
            return builder.Build();
        }
        finally
        {
            foreach (var field in fields) field?.Dispose();
        }
    }

    private static void CheckOleDb(int result, string operation)
    {
        if (result < 0)
            throw new InvalidDataException($"OLE DB {operation}失败（0x{result:X8}）。请检查提供程序、权限和查询语句。");
    }

    private sealed unsafe class AdoDispatch(nint handle) : IDisposable
    {
        private static readonly Guid DispatchIid = new("00020400-0000-0000-C000-000000000046");
        private readonly Dictionary<string, int> _members = new(StringComparer.Ordinal);
        internal nint Handle { get; private set; } = handle;
        private nint* VTable => *(nint**)Handle;

        internal static AdoDispatch Create(string name)
        {
            CheckOleDb(CLSIDFromProgID(name, out var clsid), "初始化");
            var iid = DispatchIid;
            CheckOleDb(CoCreateInstance(&clsid, 0, 1, &iid, out nint handle), "初始化"); // CLSCTX_INPROC_SERVER
            if (handle == 0) throw new InvalidDataException("OLE DB 提供程序无法初始化。");
            return new(handle);
        }

        internal AdoVariant Method(string member, ReadOnlySpan<AdoVariant> arguments) => Call(member, 1, arguments);
        internal AdoVariant Get(string member) => Call(member, 2, []);
        internal void SetNumber(string member, int value)
        {
            using var ignored = Call(member, 4, [AdoVariant.Number(value)]);
        }

        internal AdoDispatch Child(string member, ReadOnlySpan<AdoVariant> arguments = default)
        {
            using var value = Call(member, 2, arguments);
            if (value.Type != 9 || value.Pointer == 0) throw new InvalidDataException("OLE DB 返回了无效的对象。");
            var child = new AdoDispatch(value.Pointer);
            _ = ((delegate* unmanaged[Stdcall]<nint, uint>)child.VTable[1])(value.Pointer);
            return child;
        }

        private AdoVariant Call(string member, ushort flags, ReadOnlySpan<AdoVariant> arguments)
        {
            var iid = Guid.Empty;
            if (!_members.TryGetValue(member, out int id))
            {
                fixed (char* name = member)
                {
                    char* lookupName = name;
                    var lookup = (delegate* unmanaged[Stdcall]<nint, Guid*, char**, uint, uint, int*, int>)VTable[5];
                    CheckOleDb(lookup(Handle, &iid, &lookupName, 1, 0x0400, &id), "读取接口");
                }
                _members.Add(member, id);
            }

            AdoVariant* reversed = stackalloc AdoVariant[arguments.Length];
            for (int i = 0; i < arguments.Length; i++) reversed[i] = arguments[arguments.Length - 1 - i];
            int propertyPut = -3;
            var dispatch = new DispatchParameters
            {
                Arguments = reversed,
                Count = (uint)arguments.Length,
                NamedArguments = flags == 4 ? &propertyPut : null,
                NamedCount = flags == 4 ? 1u : 0u
            };
            AdoVariant result = default;
            var invoke = (delegate* unmanaged[Stdcall]<nint, int, Guid*, uint, ushort, DispatchParameters*, AdoVariant*, nint, nint, int>)VTable[6];
            int status = invoke(Handle, id, &iid, 0x0400, flags, &dispatch, &result, 0, 0);
            if (status < 0)
            {
                result.Dispose();
                CheckOleDb(status, member is "Open" or "MoveNext" ? "读取数据" : "读取字段");
            }
            return result;
        }

        public void Dispose()
        {
            if (Handle == 0) return;
            _ = ((delegate* unmanaged[Stdcall]<nint, uint>)VTable[2])(Handle);
            Handle = 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct DispatchParameters
    {
        internal AdoVariant* Arguments;
        internal int* NamedArguments;
        internal uint Count, NamedCount;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private unsafe struct AdoVariant : IDisposable
    {
        [FieldOffset(0)] internal ushort Type;
        [FieldOffset(2)] private byte _scale;
        [FieldOffset(3)] private byte _sign;
        [FieldOffset(4)] private int _decimalHigh;
        [FieldOffset(8)] internal nint Pointer;
        [FieldOffset(8)] private long _signed;
        [FieldOffset(8)] private ulong _unsigned;
        [FieldOffset(8)] private int _int32;
        [FieldOffset(8)] private short _int16;
        [FieldOffset(8)] private float _single;
        [FieldOffset(8)] private double _double;

        internal static AdoVariant Number(int value) => new() { Type = 3, _int32 = value };
        internal static AdoVariant Dispatch(nint pointer) => new() { Type = 9, Pointer = pointer };
        internal static AdoVariant Text(string value) => new() { Type = 8, Pointer = Marshal.StringToBSTR(value) };

        internal int AsInt32() => Type switch
        {
            2 => _int16,
            3 or 22 => _int32,
            _ => throw new InvalidDataException("OLE DB 元数据类型无效。")
        };

        internal bool AsBoolean() => Type == 11 ? _int16 != 0 : throw new InvalidDataException("OLE DB 游标状态无效。");

        internal string AsString()
        {
            if (Type != 8) throw new InvalidDataException("OLE DB 文本字段类型无效。");
            if (Pointer == 0) return "";
            uint length = SysStringLen(Pointer);
            if (length > 32_767) throw new InvalidDataException("OLE DB 文本超出单元格长度上限。");
            return new string((char*)Pointer, 0, (int)length);
        }

        internal FormulaValue AsScalar() => Type switch
        {
            0 or 1 => FormulaValue.Blank,
            2 => WorkbookConnectorTableBuilder.Exact(_int16),
            3 or 22 => WorkbookConnectorTableBuilder.Exact(_int32),
            4 => WorkbookConnectorTableBuilder.Scalar(_single),
            5 => WorkbookConnectorTableBuilder.Scalar(_double),
            6 => WorkbookConnectorTableBuilder.Exact(_signed / 10_000m),
            7 => WorkbookConnectorTableBuilder.Scalar(DateTime.FromOADate(_double)),
            8 => FormulaValue.String(AsString()),
            11 => FormulaValue.Boolean(AsBoolean()),
            14 => WorkbookConnectorTableBuilder.Exact(new decimal(unchecked((int)_unsigned),
                unchecked((int)(_unsigned >> 32)), _decimalHigh, _sign != 0, _scale)),
            16 => WorkbookConnectorTableBuilder.Exact(unchecked((sbyte)_signed)),
            17 => WorkbookConnectorTableBuilder.Exact(unchecked((byte)_unsigned)),
            18 => WorkbookConnectorTableBuilder.Exact(unchecked((ushort)_unsigned)),
            19 or 23 => WorkbookConnectorTableBuilder.Exact(unchecked((uint)_unsigned)),
            20 => WorkbookConnectorTableBuilder.Exact(_signed),
            21 => WorkbookConnectorTableBuilder.Exact(_unsigned),
            _ => throw new InvalidDataException("OLE DB 查询包含不支持的非标量字段。请在查询中先转换字段。")
        };

        public void Dispose()
        {
            var value = this;
            _ = VariantClear(&value);
        }
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint flags);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CLSIDFromProgID(string name, out Guid clsid);

    [LibraryImport("ole32.dll")]
    private static unsafe partial int CoCreateInstance(Guid* clsid, nint outer, uint context, Guid* iid, out nint result);

    [LibraryImport("oleaut32.dll")]
    private static unsafe partial int VariantClear(AdoVariant* value);

    [LibraryImport("oleaut32.dll")]
    private static partial uint SysStringLen(nint text);
}
