using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Xml;

namespace Jalium.Works.Engine;

/// <summary>One value series for the ordered categories, with null values represented as gaps.</summary>
public sealed record SlideChartSeries(string Name, ImmutableArray<double?> Values, string? Color = null);

/// <summary>A presentation chart backed by editable data, with point dimensions maintained by its slide object.</summary>
public sealed record SlideChart(WorksheetChartKind Kind, string Title, ImmutableArray<string> Categories,
    ImmutableArray<SlideChartSeries> Series, bool ShowLegend = true, bool ShowDataLabels = false,
    string CategoryAxisTitle = "", string ValueAxisTitle = "")
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public WorksheetChartGrouping Grouping { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SlideChartWorkbookLink? WorkbookLink { get; init; }

    public const int MaximumCategories = 1024;
    public const int MaximumSeries = 12;
    internal const int MaximumDocumentCells = 250_000;

    private static readonly string[] Palette = ["#267C68", "#5266B9", "#BA6A38", "#885B9E", "#328295", "#916D36"];
    private static readonly ConditionalWeakTable<SlideChart, WorksheetChartProjection> DrawingProjections = new();
    public bool HasAxes() => Kind is not (WorksheetChartKind.Pie or WorksheetChartKind.Doughnut);

    public bool HasSameData(SlideChart? other) => other is not null && Kind == other.Kind && Grouping == other.Grouping && Title == other.Title &&
        ShowLegend == other.ShowLegend && ShowDataLabels == other.ShowDataLabels && CategoryAxisTitle == other.CategoryAxisTitle &&
        ValueAxisTitle == other.ValueAxisTitle && Categories.SequenceEqual(other.Categories) && Series.Length == other.Series.Length &&
        (WorkbookLink?.Matches(other.WorkbookLink) ?? other.WorkbookLink is null) &&
        Series.Zip(other.Series).All(pair => pair.First.Name == pair.Second.Name &&
            string.Equals(pair.First.Color, pair.Second.Color, StringComparison.OrdinalIgnoreCase) &&
            pair.First.Values.SequenceEqual(pair.Second.Values));

    public void Validate()
    {
        if (!Enum.IsDefined(Kind) || Kind.UsesNumericX() || Kind is WorksheetChartKind.Radar or WorksheetChartKind.Combo ||
            !Enum.IsDefined(Grouping) || Grouping != WorksheetChartGrouping.Standard && !Kind.SupportsStacking() ||
            !ValidText(Title, 255) || !ValidText(CategoryAxisTitle, 255) || !ValidText(ValueAxisTitle, 255) ||
            Categories.IsDefaultOrEmpty || Categories.Length > MaximumCategories || Categories.Any(label => !ValidText(label, 255)) ||
            Series.IsDefaultOrEmpty || Series.Length > MaximumSeries ||
            !HasAxes() && (Series.Length != 1 || CategoryAxisTitle.Length != 0 || ValueAxisTitle.Length != 0) ||
            Series.Any(series => series is null || !ValidText(series.Name, 255) || string.IsNullOrWhiteSpace(series.Name) ||
                series.Color is { } color && (!HasAxes() || !IsHexColor(color)) || series.Values.IsDefault ||
                series.Values.Length != Categories.Length || series.Values.Any(value => value is { } point && !double.IsFinite(point))))
            throw new InvalidDataException("图表类型、数据、标签或系列颜色无效。");
        WorkbookLink?.Validate(Series.Length);
    }

    internal static bool IsHexColor(string color) => color.Length == 7 && color[0] == '#' && color[1..].All(Uri.IsHexDigit);
    internal static string DefaultColor(int index) => Palette[index % Palette.Length];

    private static bool ValidText(string text, int length)
    {
        if (text is null || text.Length > length || text.IndexOfAny(['\r', '\n', '\t']) >= 0) return false;
        try { XmlConvert.VerifyXmlChars(text); return true; }
        catch (XmlException) { return false; }
    }

    /// <summary>Draws the chart using the same geometry used by the editor, slideshow, and fixed output.</summary>
    public void Draw(IWorksheetChartDrawing drawing, double width, double height, CultureInfo? culture = null) =>
        DrawBuild(drawing, width, height, null, culture);

    internal void DrawBuild(IWorksheetChartDrawing drawing, double width, double height,
        Func<SlideAnimationPart, IDisposable?>? beginPart, CultureInfo? culture = null) =>
        WorksheetChartGeometry.Draw(drawing, this, DrawingProjections.GetValue(this,
            static chart => chart.Project(Guid.Empty, workbookReferences: false)), width, height, culture, beginPart);

    internal WorksheetChartProjection Project(Guid id, bool workbookReferences)
    {
        var link = workbookReferences ? WorkbookLink : null;
        bool embed = workbookReferences && link is null;
        var category = new WorksheetChartSource(embed ? Range(0, 1, Categories.Length) : null,
            WorksheetChartDataKind.Labels) { Cache = Categories.Select(FormulaValue.String).ToImmutableArray() };
        var series = Series.Select((item, index) =>
        {
            var binding = link?.Series[index];
            var labels = binding is null ? category : category with { Formula = binding.Categories };
            var values = new WorksheetChartSource(embed ? Range(index + 1, 1, Categories.Length) : binding?.Values)
                { Cache = item.Values.Select(value => value is { } number ? FormulaValue.Numeric(number) : FormulaValue.Blank).ToImmutableArray() };
            string? nameFormula = embed ? Range(index + 1, 0, 0) : binding?.Name;
            var name = nameFormula is null
                ? null
                : new WorksheetChartSource(nameFormula, WorksheetChartDataKind.Labels) { Cache = [FormulaValue.String(item.Name)] };
            return new WorksheetChartSeries(StableIds.From(id.ToString("N"), $"series:{index}"), item.Name, values, labels, name);
        }).ToImmutableArray();
        var definition = new WorksheetChart(id, Title, Kind, new(default), series, ShowLegend) { Grouping = Grouping };
        return new WorksheetChartProjection(definition, series.Select(item => new WorksheetChartSeriesProjection(
            item.Name, Vector(item.Values), Vector(category))).ToImmutableArray(), WorkbookDateSystem.Excel1900);

        static WorksheetChartVector Vector(WorksheetChartSource source) =>
            new(source.Cache.Select(value => new WorksheetChartPoint(value, false)).ToImmutableArray(), source.FormatCode);

        static string Range(int column, int start, int end)
        {
            char letter = (char)('A' + column);
            string first = $"${letter}${start + 1}";
            return $"=ChartData!{first}" + (end == start ? "" : $":${letter}${end + 1}");
        }
    }
}

/// <summary>Updates chart data and design atomically while preserving the slide object and its bounds.</summary>
public sealed record SetSlideChart(Guid SlideId, Guid ObjectId, SlideChart Chart) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SlideId, ObjectId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not PresentationDocument deck)
            throw new InvalidOperationException("当前文档不是演示文稿。");
        int slideIndex = DocumentValidation.IndexOf(deck.Slides, slide => slide.Id == SlideId);
        var slide = deck.Slides[slideIndex];
        if (SlideObjectTree.Find(slide.Objects, ObjectId) is not { Source.Chart: { } existing } || Chart is null)
            throw new InvalidDataException("找不到幻灯片图表。");
        Chart.Validate();
        if (Chart.HasSameData(existing)) return deck;
        var objects = SlideObjectTree.Map(slide.Objects, item => item.Id == ObjectId ? item with { Chart = Chart } : item);
        var updated = slide with { Objects = objects };
        return new SetSlides(deck.Slides.SetItem(slideIndex, updated)).Apply(deck);
    }
}
