using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public enum SlideGuideOrientation { Vertical, Horizontal }

/// <summary>A reference line whose position in points is measured from the left or top of a slide.</summary>
public sealed record SlideGuide(Guid Id, SlideGuideOrientation Orientation, double Position);

/// <summary>Presentation-wide editing aids. Grid intervals and guide positions use slide points.</summary>
public sealed record SlideViewSettings(double GridWidth = 4, double GridHeight = 4, bool ShowGrid = false, bool ShowRulers = false,
    bool ShowGuides = true, bool SnapToGrid = true, bool SnapToGuides = true, bool SnapToObjects = false)
{
    public const int MaximumGuides = 128;
    public static SlideViewSettings Default { get; } = new();
    public ImmutableArray<SlideGuide> Guides { get; init; } = [];

    internal void Validate()
    {
        if (!ValidInterval(GridWidth) || !ValidInterval(GridHeight) || Guides.IsDefault || Guides.Length > MaximumGuides)
            throw new InvalidDataException("网格间距必须在 1 至 1,440 磅之间，参考线最多 128 条。");
        var ids = new HashSet<Guid>();
        var lines = new HashSet<(SlideGuideOrientation Axis, int Position)>();
        foreach (var guide in Guides)
        {
            if (guide is null || guide.Id == Guid.Empty || !ids.Add(guide.Id) || !Enum.IsDefined(guide.Orientation) ||
                !double.IsFinite(guide.Position) || guide.Position is < -14_400 or > 14_400 ||
                !lines.Add((guide.Orientation, NativeCoordinate(guide.Position))))
                throw new InvalidDataException("参考线的位置、方向或标识无效，或与已有参考线重叠。");
        }
    }

    internal static bool ValidInterval(double value) => double.IsFinite(value) && value is >= 1 and <= 1_440;

    internal static int NativeCoordinate(double value) => (int)Math.Round(value * 8, MidpointRounding.AwayFromZero);

    internal bool Equivalent(SlideViewSettings other) => this with { Guides = [] } == other with { Guides = [] } &&
        Guides.SequenceEqual(other.Guides);
}

/// <summary>Sets the deck's ruler, guide, grid and snapping preferences as one undoable edit.</summary>
public sealed record SetPresentationView(SlideViewSettings Settings) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not PresentationDocument deck)
            throw new InvalidOperationException("仅演示文稿支持布局辅助设置。");
        if (Settings is null) throw new InvalidDataException("缺少演示文稿布局设置。");
        Settings.Validate();
        return (deck.ViewSettings ?? SlideViewSettings.Default).Equivalent(Settings) ? deck : deck with { ViewSettings = Settings };
    }
}
