using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

/// <summary>Review of an editable chart paste bound to the destination presentation's revision.</summary>
public sealed class SlideChartPastePreview
{
    internal SlideChartPastePreview(DocumentSnapshot snapshot, Slide slide, WorksChartClipboard source, LogicalBounds bounds)
    {
        Snapshot = snapshot;
        _slide = slide;
        _source = source;
        Bounds = bounds;
    }

    private readonly Slide _slide;
    private readonly WorksChartClipboard _source;
    internal DocumentSnapshot Snapshot { get; }
    public Guid DocumentId => Snapshot.Document.Id;
    public Guid SlideId => _slide.Id;
    public Guid ObjectId { get; } = Guid.NewGuid();
    public long Revision => Snapshot.Revision;
    public LogicalBounds Bounds { get; }
    public SlideChart Chart => _source.Chart;
    public ImmutableArray<WorksPasteNotice> Notices => _source.Notices;
    public bool RequiresConfirmation => !Notices.IsEmpty;

    internal SetSlides ToEdit(WorksPasteFormatting formatting, bool acceptChanges)
    {
        var chart = WorksClipboard.FormatPastedChart(Chart, formatting);
        if (RequiresConfirmation && !acceptChanges)
            throw new InvalidOperationException("请确认粘贴预览中的图表转换。");
        var item = new SlideObject(ObjectId, SlideObjectKind.Chart, Bounds, AlternateText: _source.AlternateText) { Chart = chart };
        var deck = (PresentationDocument)Snapshot.Document;
        return new(deck.Slides.Replace(_slide, _slide with { Objects = _slide.Objects.Add(item) }));
    }
}

public static partial class PowerPointSdk
{
    /// <summary>Copies a chart's editable data at the requested revision.</summary>
    public static WorksChartClipboard CopyChart(WorksSession session, Guid slideId, Guid chartId, long? revision = null) =>
        CopyChart(GetDocument(session, revision), slideId, chartId);

    internal static WorksChartClipboard CopyChart(PresentationDocument document, Guid slideId, Guid chartId)
    {
        var (_, slide) = SlideObjectTree.RequireSlide(document, slideId);
        var item = SlideObjectTree.Find(slide.Objects, chartId)?.Projected;
        if (item?.Chart is not { } chart) throw new ArgumentException("找不到要复制的演示图表。", nameof(chartId));
        var copy = WorksClipboard.CopyChartSnapshot(chart, item.Bounds, item.AlternateText);
        return item.Rotation % 360 == 0 && !item.FlipHorizontal && !item.FlipVertical ? copy : copy with
        {
            Notices = copy.Notices.Add(new("CHART-PLACEMENT", "图表按正向粘贴，使用目标页的对象定位。"))
        };
    }

    public static SlideChartPastePreview PreviewPasteChart(WorksSession session, Guid slideId, WorksChartClipboard source,
        long? revision = null) => PreviewPasteChart(session.GetSnapshot(revision), slideId, source);

    /// <summary>Inserts the reviewed chart and its editable data in one undoable revision.</summary>
    public static EditResult PasteChart(WorksSession session, SlideChartPastePreview preview,
        WorksPasteFormatting formatting, bool acceptChanges = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preview);
        return session.ApplyCommands(new(preview.DocumentId, preview.Revision, Guid.NewGuid(), "powerpoint.clipboard",
            [preview.ToEdit(formatting, acceptChanges)]));
    }

    internal static SlideChartPastePreview PreviewPasteChart(DocumentSnapshot snapshot, Guid slideId, WorksChartClipboard source)
    {
        WorksClipboard.Validate(source);
        if (snapshot.Document is not PresentationDocument deck)
            throw new ArgumentException("粘贴目标需要是演示文稿。", nameof(snapshot));
        var slide = deck.Slides.FirstOrDefault(item => item.Id == slideId)
            ?? throw new ArgumentException("找不到指定的幻灯片。", nameof(slideId));
        int chartCells = deck.Slides.SelectMany(item => item.Objects).Select(item => item.Chart).OfType<SlideChart>()
            .Sum(chart => chart.Categories.Length * chart.Series.Length);
        if (slide.Objects.Length >= 5_000 || chartCells + source.Chart.Categories.Length * source.Chart.Series.Length > SlideChart.MaximumDocumentCells)
            throw new InvalidDataException("粘贴后的图表或对象超出演示文稿预算。");

        double scale = Math.Min(deck.Width * .7 / source.Width, deck.Height * .6 / source.Height);
        double width = Math.Max(double.Epsilon, source.Width * scale), height = Math.Max(double.Epsilon, source.Height * scale);
        var bounds = new LogicalBounds((deck.Width - width) / 2, (deck.Height - height) / 2, width, height);
        return new(snapshot, slide, source, bounds);
    }
}
