using System.Collections.Immutable;

namespace Jalium.Works.Engine;

/// <summary>A field on a notes page or handout master. Coordinates and font sizes use points.</summary>
public sealed record PresentationMasterText(string Text = "", bool Visible = true)
{
    public LogicalBounds? Bounds { get; init; }
    public double PointSize { get; init; } = 11;
    public string? FontFamily { get; init; }
    public string? EastAsianFont { get; init; }
    public string? Color { get; init; }
    public ParagraphAlignment Alignment { get; init; }
    public bool Bold { get; init; }
    public bool Italic { get; init; }
    /// <summary>Resolves the date field using the time and culture of the print job.</summary>
    public bool AutomaticDate { get; init; }

    internal PresentationMasterText WithDefaultBounds(PresentationPageSize paper, bool top, bool right)
    {
        if (Bounds is not null) return this;
        double inset = Math.Min(24, Math.Min(paper.Width, paper.Height) / 18);
        double half = (paper.Width - inset * 2 - 8) / 2;
        return this with
        {
            Bounds = new(right ? paper.Width - inset - half : inset, top ? inset : paper.Height - inset - 17, half, 17),
            Alignment = right ? ParagraphAlignment.Right : Alignment
        };
    }
}

/// <summary>The reusable print design stored in a presentation's notes master or handout master.</summary>
public sealed record PresentationPrintMaster
{
    public string? Background { get; init; }
    public PresentationMasterText? Header { get; init; }
    public PresentationMasterText? Footer { get; init; }
    public PresentationMasterText? Date { get; init; }
    public PresentationMasterText? PageNumber { get; init; }
    /// <summary>The slide thumbnail frame on a notes page, in master paper coordinates.</summary>
    public LogicalBounds? SlideFrame { get; init; }
    /// <summary>The speaker-notes frame and text style on a notes page.</summary>
    public PresentationMasterText? NotesBody { get; init; }
    /// <summary>Native thumbnail frames on a handout master, in paper points and source layout order.</summary>
    public ImmutableArray<LogicalBounds> HandoutFrames { get; init; } = [];
    public ImmutableArray<SlideObject> Artwork { get; init; } = [];

    internal static bool ValidHandoutCount(int count) => count is 1 or 2 or 3 or 4 or 6 or 9;

    internal IEnumerable<LogicalBounds> OrderedHandoutFrames(bool columns) => columns
        ? HandoutFrames.OrderBy(frame => Math.Round(frame.X)).ThenBy(frame => frame.Y)
        : HandoutFrames.OrderBy(frame => Math.Round(frame.Y)).ThenBy(frame => frame.X);

    internal void Validate(PresentationDocument document)
    {
        if (!ValidBounds(SlideFrame) || !ValidColor(Background))
            throw new InvalidDataException("打印母版的底色或幻灯片框无效。");
        if (HandoutFrames.IsDefault || !HandoutFrames.IsEmpty &&
            (!ValidHandoutCount(HandoutFrames.Length) || HandoutFrames.Any(frame => frame is null || !ValidBounds(frame))))
            throw new InvalidDataException("讲义母版的缩略图位置无效。");
        foreach (var field in new[] { Header, Footer, Date, PageNumber, NotesBody })
        {
            if (field is null) continue;
            if (field.Text is null || field.Text.Length > 8192 || !ValidBounds(field.Bounds) ||
                field.PointSize is not (>= 1 and <= 400) || !Enum.IsDefined(field.Alignment) ||
                field.FontFamily?.Length > 255 || field.EastAsianFont?.Length > 255 || !ValidColor(field.Color))
                throw new InvalidDataException("打印母版的文字或文字框无效。");
        }
        SlideDesignProjection.ValidateArtwork(Artwork);
        SlideDesignProjection.ValidateArtworkResources(Artwork, document.Assets, document.VisualAssets);
    }

    internal static bool ValidBounds(LogicalBounds? bounds) => bounds is null ||
        bounds is { X: >= -14_400 and <= 14_400, Y: >= -14_400 and <= 14_400,
            Width: >= 1 and <= 14_400, Height: >= 1 and <= 14_400 };

    private static bool ValidColor(string? color) =>
        color is null || color.Length == 7 && color[0] == '#' && color.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;
}

/// <summary>Replaces the presentation-wide handout design as one undoable edit.</summary>
public sealed record SetPresentationHandoutMaster(PresentationPrintMaster? Master) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not PresentationDocument deck)
            throw new InvalidOperationException("讲义母版需要演示文稿。");
        if (deck.HandoutMaster == Master) return deck;

        Master?.Validate(deck);
        var updated = deck with { HandoutMaster = Master };
        if (deck.HandoutMaster is not { } previous || previous.Artwork.IsEmpty) return updated;

        var remaining = updated.SourceObjects(updated.Slides, updated.Design).ToArray();
        return updated with
        {
            Assets = deck.Assets.RemoveRange(SlidePictureAssets.References(previous.Artwork)
                .Except(SlidePictureAssets.References(remaining, updated.Design))),
            VisualAssets = deck.VisualAssets.RemoveRange(previous.Artwork.Select(shape => shape.Visual?.AssetId).OfType<Guid>()
                .Except(remaining.Select(shape => shape.Visual?.AssetId).OfType<Guid>()))
        };
    }
}
