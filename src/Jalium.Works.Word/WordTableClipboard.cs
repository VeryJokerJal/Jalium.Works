using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public static partial class WordSdk
{
    /// <summary>Copies an editable table and its embedded pictures from the requested document revision.</summary>
    public static WorksTableClipboard CopyTable(WorksSession session, Guid tableId, long? revision = null) =>
        CopyTable(GetDocument(session, revision), tableId);

    internal static WorksTableClipboard CopyTable(TextDocument document, Guid tableId)
    {
        var table = document.Tables.FirstOrDefault(item => item.Id == tableId) ??
            throw new ArgumentException("找不到要复制的 Word 表格。", nameof(tableId));
        return WorksClipboard.ProjectTable(table, document.Assets, document.Styles, new TextTableHierarchy(document.Tables), document.TableStyles);
    }
}
