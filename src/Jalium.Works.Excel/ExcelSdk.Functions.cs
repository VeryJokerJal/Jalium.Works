using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    /// <summary>Versioned, invariant signatures with Works calculation and service capabilities.</summary>
    public static ImmutableArray<WorkbookFunctionDefinition> GetFunctionCatalog() => WorkbookFunctionCatalog.Functions;

    /// <summary>Inspect one immutable revision without calculating, refreshing data or accessing external services.</summary>
    public static WorkbookFunctionReport InspectFunctionCompatibility(WorksSession session,
        ExcelFunctionVersion target = ExcelFunctionVersion.Microsoft365, long? revision = null,
        CancellationToken cancellationToken = default) =>
        WorkbookFunctionCompatibility.Inspect(GetDocument(session, revision), target, cancellationToken);
}
