using System.Data.Common;
using System.Net.Http.Headers;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

/// <summary>An explicit runtime source binding. Connection manifests carry the source type and label.</summary>
public abstract class WorkbookDataInput
{
    private protected WorkbookDataInput() { }
}

public sealed class WorkbookFileDataInput(string path, string? worksheet = null, CellRange? range = null) : WorkbookDataInput
{
    internal string Path { get; } = path;
    internal string? Worksheet { get; } = worksheet;
    internal CellRange? Range { get; } = range;
}

public sealed class WorkbookFolderDataInput(string path) : WorkbookDataInput
{
    internal string Path { get; } = path;
}

public sealed class WorkbookWebDataInput(Uri address, AuthenticationHeaderValue? authorization = null) : WorkbookDataInput
{
    internal Uri Address { get; } = address;
    internal AuthenticationHeaderValue? Authorization { get; } = authorization;
}

public sealed class WorkbookSqliteDataInput(string path, string query) : WorkbookDataInput
{
    internal string Path { get; } = path;
    internal string Query { get; } = query;
}

/// <summary>Supplies a customer-installed driver or provider. The connection string is scoped to the operation.</summary>
public sealed class WorkbookDriverDataInput(string connectionString, string query) : WorkbookDataInput
{
    internal string ConnectionString { get; } = connectionString;
    internal string Query { get; } = query;
}

/// <summary>Uses a host-created ADO.NET connection. The caller retains ownership of the connection.</summary>
public sealed class WorkbookDatabaseDataInput(DbConnection connection, string query) : WorkbookDataInput
{
    internal DbConnection Connection { get; } = connection;
    internal string Query { get; } = query;
}
