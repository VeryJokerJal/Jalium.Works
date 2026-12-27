using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

/// <summary>Shape placement and conversion for a specific body paragraph and document revision.</summary>
public sealed class WordShapePastePreview
{
    private readonly TextFigure _figure;
    private readonly string _accent;
    private readonly string _ink;

    internal WordShapePastePreview(DocumentSnapshot snapshot, TextFigure figure, string accent, string ink,
        ImmutableArray<WorksPasteNotice> notices)
    {
        Snapshot = snapshot;
        _figure = figure;
        _accent = accent;
        _ink = ink;
        Notices = notices;
    }

    internal DocumentSnapshot Snapshot { get; }
    public Guid DocumentId => Snapshot.Document.Id;
    public long Revision => Snapshot.Revision;
    public Guid AnchorParagraphId => _figure.AnchorParagraphId;
    public TextFigureNode Shape => _figure.Root;
    public ImmutableArray<WorksPasteNotice> Notices { get; }
    public bool RequiresConfirmation => !Notices.IsEmpty;

    internal SetTextFigure ToEdit(WorksPasteFormatting formatting, bool acceptChanges)
    {
        if (RequiresConfirmation && !acceptChanges)
            throw new InvalidOperationException("请确认粘贴预览中的图形转换。");
        return new(_figure with { Root = WorksClipboard.FormatPastedShape(Shape, formatting, _accent, _ink) });
    }
}

public static partial class WordSdk
{
    public static WorksShapeClipboard CopyShape(WorksSession session, Guid figureId, long? revision = null) =>
        CopyShape(GetDocument(session, revision), figureId);

    internal static WorksShapeClipboard CopyShape(TextDocument document, Guid figureId)
    {
        var figure = document.Figures.FirstOrDefault(item => item.Root.Id == figureId)
            ?? throw new ArgumentException("找不到要复制的正文图形。", nameof(figureId));
        if (figure.Root.Chart is not null) throw new InvalidOperationException("请使用复制图表命令。");
        if (figure.Root.Ink is not null) throw new InvalidOperationException("手写墨迹请通过墨迹工具选取，通用图形不保留笔迹。");
        return WorksClipboard.ShapeSnapshot(figure.Root, []);
    }

    public static WordShapePastePreview PreviewPasteShape(WorksSession session, Guid anchorParagraphId,
        WorksShapeClipboard source, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        return PreviewPasteShape(session.GetSnapshot(revision), anchorParagraphId, source);
    }

    public static EditResult PasteShape(WorksSession session, WordShapePastePreview preview,
        WorksPasteFormatting formatting, bool acceptChanges = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preview);
        return session.ApplyCommands(new(preview.DocumentId, preview.Revision, Guid.NewGuid(), "word.clipboard",
            [preview.ToEdit(formatting, acceptChanges)]));
    }

    internal static WordShapePastePreview PreviewPasteShape(DocumentSnapshot snapshot, Guid anchorParagraphId,
        WorksShapeClipboard source)
    {
        WorksClipboard.Validate(source);
        if (snapshot.Document is not TextDocument text)
            throw new ArgumentException("粘贴目标需要是 Word 文档。", nameof(snapshot));
        if (text.Paragraphs.FirstOrDefault(p => p.Id == anchorParagraphId) is not { } paragraph || !TextFigures.CanAnchor(paragraph))
            throw new ArgumentException("请选择可以锚定图形的正文段落。", nameof(anchorParagraphId));

        const double inset = 8;
        var section = text.GetSectionLayouts()[TextSections.BodySection(text, anchorParagraphId)];
        var paper = section.ResolvePage();
        double columnWidth = section.Columns.GetColumns(paper).Min(column => column.Width);
        var fitted = WorksClipboard.FitShape(source.Root, columnWidth - inset * 2, paper.Height - paper.Top - paper.Bottom - inset * 2);
        var shape = WorksClipboard.NewShapeIdentities(fitted);
        var visual = TextFigureGeometry.Bounds(shape);
        uint order = Math.Min(uint.MaxValue - 1, text.Figures.Select(item => item.Anchor.ZOrder).DefaultIfEmpty(0u).Max()) + 1;
        var anchor = new TextPictureAnchor(TextPictureHorizontalReference.Column, TextPictureVerticalReference.Paragraph,
            (columnWidth - visual.Width) / 2 - visual.X, inset - visual.Y, Wrap: TextPictureWrap.TopAndBottom,
            AllowOverlap: false, ZOrder: order);
        var figure = new TextFigure(anchorParagraphId, anchor, shape);
        var notices = fitted == source.Root ? source.Notices :
            source.Notices.Add(new("SHAPE-FIT", "图形已按正文栏宽与可用页高等比缩放。"));
        TextEditingProtectionPolicy.CheckCommand(text, new SetTextFigure(figure));
        TextFigures.Validate(text with { Figures = text.Figures.Add(figure) });
        var theme = text.Styles?.Theme ?? TextTheme.CreateDefault();
        return new(snapshot, figure, theme.ResolveColor(new("accent1")) ?? "#36635C",
            theme.ResolveColor(new("text1")) ?? "#1D2C25", notices);
    }
}
