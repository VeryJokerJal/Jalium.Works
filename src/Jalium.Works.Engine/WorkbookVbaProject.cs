using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

/// <summary>A sheet's VBA document module name and sheet type at import.</summary>
public sealed record WorkbookVbaSheet(WorksheetKind Kind, string? CodeName);

/// <summary>The opaque VBA project and stable document module bindings of an Excel workbook.</summary>
public sealed record WorkbookVbaProject([property: JsonConverter(typeof(OfficeVbaBytesConverter))] ImmutableArray<byte> Bytes,
    string? WorkbookCodeName, ImmutableDictionary<Guid, WorkbookVbaSheet> SheetBindings)
{
    internal bool HasValidBindings()
    {
        if (SheetBindings is null || SheetBindings.Count is 0 or > WorksheetManagement.MaximumSheets) return false;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return Accept(WorkbookCodeName) && SheetBindings.All(pair => pair.Key != Guid.Empty && pair.Value is { } sheet &&
            Enum.IsDefined(sheet.Kind) && Accept(sheet.CodeName));

        bool Accept(string? name) => name is null || name.Length is > 0 and <= 255 && !name.Any(char.IsControl) && names.Add(name);
    }

    internal bool CanWrite(ImmutableArray<Worksheet> sheets)
    {
        var existing = sheets.ToDictionary(sheet => sheet.Id, sheet => sheet.Kind);
        return SheetBindings.All(binding => existing.TryGetValue(binding.Key, out var kind) && kind == binding.Value.Kind);
    }

    internal void Validate()
    {
        if (!OfficeVbaPayload.IsProjectPart(Bytes.AsSpan()) || !HasValidBindings())
            throw new InvalidDataException("工作簿的 VBA 项目或文档模块绑定无效。");
    }
}
