using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

/// <summary>A review of a chart paste bound to a body paragraph and document revision.</summary>
public sealed class WordChartPastePreview
{
    internal WordChartPastePreview(DocumentSnapshot snapshot, TextFigure figure, ImmutableArray<WorksPasteNotice> notices)
    {
        Snapshot = snapshot;
        _figure = figure;
        Notices = notices;
    }

    private readonly TextFigure _figure;
    internal DocumentSnapshot Snapshot { get; }
    public Guid DocumentId => Snapshot.Document.Id;
    public long Revision => Snapshot.Revision;
    public Guid AnchorParagraphId => _figure.AnchorParagraphId;
    public Guid FigureId => _figure.Root.Id;
    public LogicalBounds Bounds => _figure.Root.Frame;
    public SlideChart Chart => _figure.Root.Chart!;
    public ImmutableArray<WorksPasteNotice> Notices { get; }
    public bool RequiresConfirmation => !Notices.IsEmpty;

    internal SetTextFigure ToEdit(WorksPasteFormatting formatting, bool acceptChanges)
    {
        if (RequiresConfirmation && !acceptChanges)
            throw new InvalidOperationException("请确认粘贴预览中的图表转换。");
        return new(_figure with { Root = _figure.Root with { Chart = WorksClipboard.FormatPastedChart(Chart, formatting) } });
    }
}

public static partial class WordSdk
{
    /// <summary>Copies the data displayed by a chart at the requested revision.</summary>
    public static WorksChartClipboard CopyChart(WorksSession session, Guid figureId, long? revision = null) =>
        CopyChart(GetDocument(session, revision), figureId);

    internal static WorksChartClipboard CopyChart(TextDocument document, Guid figureId)
    {
        var figure = document.Figures.FirstOrDefault(item => item.Root.Id == figureId);
        if (figure?.Root.Chart is not { } chart) throw new ArgumentException("找不到要复制的正文图表。", nameof(figureId));
        return WorksClipboard.CopyChartSnapshot(chart, figure.Root.Frame, figure.Root.AlternateText ?? "");
    }

    /// <summary>Reviews placement and conversion before adding an editable chart to a body paragraph.</summary>
    public static WordChartPastePreview PreviewPasteChart(WorksSession session, Guid anchorParagraphId,
        WorksChartClipboard source, long? revision = null) => PreviewPasteChart(session.GetSnapshot(revision), anchorParagraphId, source);

    /// <summary>Inserts the reviewed chart in a single undoable revision.</summary>
    public static EditResult PasteChart(WorksSession session, WordChartPastePreview preview,
        WorksPasteFormatting formatting, bool acceptChanges = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preview);
        return session.ApplyCommands(new(preview.DocumentId, preview.Revision, Guid.NewGuid(), "word.clipboard",
            [preview.ToEdit(formatting, acceptChanges)]));
    }

    internal static WordChartPastePreview PreviewPasteChart(DocumentSnapshot snapshot, Guid anchorParagraphId, WorksChartClipboard source)
    {
        WorksClipboard.Validate(source);
        if (snapshot.Document is not TextDocument text)
            throw new ArgumentException("粘贴目标需要是 Word 文档。", nameof(snapshot));
        if (text.Paragraphs.FirstOrDefault(item => item.Id == anchorParagraphId) is not { } paragraph || !TextFigures.CanAnchor(paragraph))
            throw new ArgumentException("请选择可以锚定图表的正文段落。", nameof(anchorParagraphId));

        const double verticalOffset = 8;
        const double minimumSize = 48;
        var layout = text.GetSectionLayouts()[TextSections.BodySection(text, anchorParagraphId)];
        var paper = layout.ResolvePage();
        double availableWidth = layout.Columns.GetColumns(paper).Min(column => column.Width);
        double availableHeight = paper.Height - paper.Top - paper.Bottom - verticalOffset;
        if (availableWidth < minimumSize || availableHeight < minimumSize)
            throw new InvalidOperationException("当前节的正文区域过小，无法放置图表。");

        double scale = Math.Min(1, Math.Min(availableWidth / source.Width, availableHeight / source.Height));
        double width = Math.Clamp(source.Width * scale, minimumSize, availableWidth);
        double height = Math.Clamp(source.Height * scale, minimumSize, availableHeight);
        var notices = source.Notices;
        if (width != source.Width || height != source.Height)
            notices = notices.Add(new("CHART-FIT", "图表尺寸按所在栏宽和可用页高调整。"));

        var chart = source.Chart;
        if (chart.WorkbookLink is not null)
        {
            var detached = WorksClipboard.CopyChartSnapshot(chart, new(0, 0, width, height), source.AlternateText);
            chart = detached.Chart;
            notices = notices.AddRange(detached.Notices);
        }

        var figure = new TextFigure(anchorParagraphId,
            new(Y: verticalOffset, HorizontalAlignment: TextPictureAlignment.Center, Wrap: TextPictureWrap.TopAndBottom, AllowOverlap: false),
            new TextFigureNode(Guid.NewGuid(), TextFigureKind.Chart, new(0, 0, width, height),
                string.IsNullOrWhiteSpace(chart.Title) ? "图表" : chart.Title)
            { Chart = chart, AlternateText = source.AlternateText.Length == 0 ? null : source.AlternateText });
        TextEditingProtectionPolicy.CheckCommand(text, new SetTextFigure(figure));
        TextFigures.Validate(text with { Figures = text.Figures.Add(figure) });
        return new(snapshot, figure, notices);
    }
}
