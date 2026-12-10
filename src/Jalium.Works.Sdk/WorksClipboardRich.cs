using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

public abstract record WorksRichBlock;
public sealed record WorksRichParagraph(TextParagraph Paragraph) : WorksRichBlock;

/// <summary>Cell identifiers in RowSpans denote the owners of vertical merges.</summary>
public sealed record WorksRichTable(TextTable Table, ImmutableDictionary<Guid, int> RowSpans) : WorksRichBlock;

/// <summary>Editable clipboard content expressed in document primitives, with imported resources and review notices.</summary>
public sealed class WorksRichClipboard
{
    internal WorksRichClipboard(ImmutableArray<WorksRichBlock> blocks, ImmutableDictionary<Guid, RasterAsset> assets,
        ImmutableArray<WorksPasteNotice> notices)
    {
        Blocks = blocks;
        Assets = assets;
        Notices = notices;
    }

    public ImmutableArray<WorksRichBlock> Blocks { get; }
    public ImmutableDictionary<Guid, RasterAsset> Assets { get; }
    public ImmutableArray<WorksPasteNotice> Notices { get; }
}

public static partial class WorksClipboard
{
    /// <summary>Reads an HTML fragment or Windows CF_HTML as editable text, tables and embedded PNG/JPEG resources.</summary>
    public static WorksRichClipboard ReadHtml(string html)
    {
        var root = TextHtmlMarkup.Read(html, out bool localStyles, out bool unsupported);
        var fragment = new TextHtmlProjection(localStyles, unsupported).Project(root);
        ImmutableArray<WorksRichBlock> blocks = [.. fragment.Blocks.Select<HtmlTextBlock, WorksRichBlock>(block => block switch
        {
            HtmlTextParagraph paragraph => new WorksRichParagraph(paragraph.Paragraph),
            HtmlTextTable table => new WorksRichTable(table.Table, table.RowSpans),
            _ => throw new InvalidDataException("HTML 剪贴板包含无法识别的内容块。")
        })];
        return new(blocks, fragment.Assets, [.. fragment.Notices.Select(notice => new WorksPasteNotice(notice.Code, notice.Message))]);
    }
}
