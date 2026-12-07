using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum SlideBulletKind { None, Character, ArabicPeriod, Picture }

/// <summary>A PNG or JPEG marker stored in the presentation's picture catalog.</summary>
public sealed record SlidePictureBullet(Guid AssetId, double AspectRatio)
{
    internal const double CapHeightRatio = .6875;

    public static SlidePictureBullet FromAsset(RasterAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        return new(asset.Id, (double)asset.PixelWidth / asset.PixelHeight);
    }

    internal bool IsValid => AssetId != Guid.Empty &&
        AspectRatio is >= 1d / RasterAsset.MaximumPixelCount and <= RasterAsset.MaximumPixelCount;

    internal static double Height(SlideRichParagraph paragraph, double defaultSize)
    {
        var run = paragraph.Runs.FirstOrDefault(run => run.Text.Length > 0);
        double textSize = (run is null ? paragraph.EmptyLineStyle : run.Style)?.PointSize ?? defaultSize;
        var size = paragraph.BulletAppearance?.Size;
        return (size?.Points ?? textSize * (size?.Ratio ?? 1)) * CapHeightRatio;
    }
}

public sealed record SlideRunTheme(SlidePaint? Color = null, string? LatinFont = null, string? EastAsianFont = null);

/// <summary>Character formatting. Unset values inherit the text box's default style.</summary>
public sealed record SlideRunStyle(double? PointSize = null, string? Color = null, bool? Bold = null,
    bool Italic = false, bool Underline = false, string? LatinFont = null, string? EastAsianFont = null)
{
    internal static readonly SlideRunStyle Default = new();
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideRunTheme? Theme { get; init; }

    internal bool IsValid => (PointSize is null || PointSize is >= 1 and <= 400) &&
        (Color is null || Color.Length == 7 && Color[0] == '#' && Color.Skip(1).All(char.IsAsciiHexDigit)) &&
        Font(LatinFont) && Font(EastAsianFont) &&
        (Theme is null || SlideDesignProjection.ValidPaint(Theme.Color) &&
            (Theme.LatinFont is null or "+mj-lt" or "+mn-lt") && (Theme.EastAsianFont is null or "+mj-ea" or "+mn-ea"));

    private static bool Font(string? name) => name is null || name is { Length: > 0 and <= 127 } && !name.Any(char.IsControl);
}

public sealed record SlideTextRun(string Text, SlideRunStyle? Style = null, MathExpression? Equation = null, bool DisplayEquation = false)
{
    /// <summary>Local character declarations in a placeholder. An empty declaration follows paragraph defaults.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideCharacterFormatting? LocalFormatting { get; init; }

    public static SlideTextRun FromEquation(MathExpression expression, SlideRunStyle? style = null, bool display = false)
    {
        ArgumentNullException.ThrowIfNull(expression);
        TextEquations.Validate(expression);
        return new(TextEquation.Anchor.ToString(), style, expression, display);
    }
}

/// <summary>Paragraph geometry uses points. Indent is measured from the left margin of the paragraph.</summary>
public sealed record SlideRichParagraph(ImmutableArray<SlideTextRun> Runs, ParagraphAlignment? Alignment = null,
    double LeftIndent = 0, double RightIndent = 0, double FirstLineIndent = 0, double SpaceBefore = 0, double SpaceAfter = 0,
    double? LineSpacingPoints = null, double? LineSpacingRatio = null, SlideBulletKind Bullet = SlideBulletKind.None,
    string BulletCharacter = "•", int? StartAt = null)
{
    [JsonIgnore]
    public string PlainText => string.Concat(Runs.Select(run => run.Text));

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlidePlaceholderParagraph? Placeholder { get; init; }

    /// <summary>List level for a paragraph outside a placeholder, from zero through eight.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int ListLevel { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public SlideNumberingScheme Numbering { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlideBulletAppearance? BulletAppearance { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SlidePictureBullet? PictureBullet { get; init; }

    [JsonIgnore]
    internal string? ResolvedBulletColor { get; init; }

    [JsonIgnore]
    internal string? ResolvedBulletFont { get; init; }

    [JsonIgnore]
    internal SlideRunStyle? EmptyLineStyle { get; init; }

    internal int EffectiveListLevel => Placeholder?.Level ?? ListLevel;

    internal SlideParagraphBullet BulletDeclaration() => new(Bullet, BulletCharacter, StartAt)
    {
        Numbering = Numbering, PictureBullet = PictureBullet
    };

    public static SlideRichParagraph FromPlainText(string text) => new([new SlideTextRun(text)]);

    /// <summary>Inserts or replaces an equation in a paragraph using offsets in its UTF-16 text projection.</summary>
    public SlideRichParagraph WithEquation(int start, int length, MathExpression expression)
    {
        string text = PlainText;
        if (start < 0 || length < 0 || start > text.Length || length > text.Length - start)
            throw new ArgumentOutOfRangeException(nameof(length));
        int end = start + length;
        var starts = StringInfo.ParseCombiningCharacters(text);
        if (start != text.Length && Array.BinarySearch(starts, start) < 0 ||
            end != text.Length && Array.BinarySearch(starts, end) < 0)
            throw new ArgumentException("公式范围必须位于完整字符之间。", nameof(start));
        var first = Slice(0, start).ToArray();
        var existing = Slice(start, Math.Max(1, length)).FirstOrDefault();
        var anchor = existing ?? first.LastOrDefault();
        bool display = length == 1 && existing?.DisplayEquation == true;
        var equation = SlideTextRun.FromEquation(expression, anchor?.Style, display) with { LocalFormatting = anchor?.LocalFormatting };
        return this with { Runs = Join(first.Append(equation).Concat(Slice(end, text.Length - end))) };
    }

    /// <summary>Changes character formatting within one paragraph and splits only the affected runs.</summary>
    public SlideRichParagraph Format(int start, int length, Func<SlideRunStyle, SlideRunStyle> change) =>
        Format(start, length, change, inherited: null);

    internal SlideRichParagraph Format(int start, int length, Func<SlideRunStyle, SlideRunStyle> change, SlideRunStyle? inherited)
    {
        ArgumentNullException.ThrowIfNull(change);
        return FormatRuns(start, length, Change);

        SlideTextRun Change(SlideTextRun run)
        {
            var basis = run.Style ?? inherited ?? SlideRunStyle.Default;
            var next = change(basis);
            var local = run.LocalFormatting ?? (Placeholder is not null && run.Style is null ? SlideCharacterFormatting.Empty : null);
            return run with { Style = next, LocalFormatting = local?.Track(basis, next) };
        }
    }

    /// <summary>Reinherits the character style for the selected range of a placeholder.</summary>
    public SlideRichParagraph InheritCharacters(int start, int length)
    {
        if (Placeholder is null) throw new InvalidOperationException("所选段落未绑定到占位符。");
        return FormatRuns(start, length, run => run with { Style = null, LocalFormatting = SlideCharacterFormatting.Empty });
    }

    private SlideRichParagraph FormatRuns(int start, int length, Func<SlideTextRun, SlideTextRun> change)
    {
        var text = PlainText;
        if (start < 0 || length < 0 || start > text.Length || length > text.Length - start)
            throw new ArgumentOutOfRangeException(nameof(length));
        if (length == 0) return this;
        var graphemes = StringInfo.ParseCombiningCharacters(text);
        int end = Boundary(start + length, roundUp: true);
        start = Boundary(start, roundUp: false);
        return this with { Runs = Join(Slice(0, start).Concat(Slice(start, end - start).Select(change)).Concat(Slice(end, text.Length - end))) };

        int Boundary(int value, bool roundUp)
        {
            if (value == text.Length) return value;
            int index = Array.BinarySearch(graphemes, value);
            if (index >= 0) return value;
            int insertion = ~index;
            return insertion == graphemes.Length && roundUp ? text.Length : graphemes[roundUp ? insertion : insertion - 1];
        }
    }

    /// <summary>Replaces one continuous edited range while retaining formatting around it.</summary>
    public SlideRichParagraph EditText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        text = text.ReplaceLineEndings("\n");
        var before = PlainText;
        if (before == text) return this;
        int[] oldStarts = StringInfo.ParseCombiningCharacters(before), newStarts = StringInfo.ParseCombiningCharacters(text);
        int head = 0, tail = 0;
        int limit = Math.Min(oldStarts.Length, newStarts.Length);
        while (head < limit && Equal(head, head)) head++;
        while (head + tail < limit && Equal(oldStarts.Length - tail - 1, newStarts.Length - tail - 1)) tail++;
        int headLength = Offset(oldStarts, before, head), oldEnd = Offset(oldStarts, before, oldStarts.Length - tail);
        int newEnd = Offset(newStarts, text, newStarts.Length - tail);
        var first = Slice(0, headLength).ToArray();
        var rest = Slice(oldEnd, before.Length - oldEnd);
        var anchorRun = headLength == 0 ? Runs.FirstOrDefault() : first.LastOrDefault();
        var style = anchorRun?.Style;
        var localFormatting = before.Length == 0 && Placeholder?.EndCharacters is { } end ? end :
            anchorRun?.LocalFormatting ?? (anchorRun?.Style is null && Placeholder is not null ? SlideCharacterFormatting.Empty : null);
        string changed = text[headLength..newEnd];
        return this with { Runs = Join(first.Concat(EditedRuns()).Concat(rest)) };

        IEnumerable<SlideTextRun> EditedRuns()
        {
            int anchors = changed.Count(character => character == TextEquation.Anchor);
            if (anchors > 0)
            {
                var original = Slice(headLength, oldEnd - headLength).SelectMany(run =>
                    run.Text.Where(character => character == TextEquation.Anchor).Select(_ => run)).ToArray();
                if (original.Length == anchors)
                {
                    int start = 0;
                    foreach (var saved in original)
                    {
                        int anchor = changed.IndexOf(TextEquation.Anchor, start);
                        yield return NewText(changed[start..anchor]);
                        yield return saved.Equation is null ? saved with { Text = TextEquation.Anchor.ToString() } : saved;
                        start = anchor + 1;
                    }
                    yield return NewText(changed[start..]);
                    yield break;
                }
            }
            yield return NewText(changed);
        }

        SlideTextRun NewText(string value) => new(value, style) { LocalFormatting = localFormatting };
        bool Equal(int old, int current) => before.AsSpan(oldStarts[old], Offset(oldStarts, before, old + 1) - oldStarts[old])
            .SequenceEqual(text.AsSpan(newStarts[current], Offset(newStarts, text, current + 1) - newStarts[current]));
        static int Offset(int[] starts, string value, int index) => index == starts.Length ? value.Length : starts[index];
    }

    private IEnumerable<SlideTextRun> Slice(int start, int length)
    {
        int offset = 0, end = start + length;
        foreach (var run in Runs)
        {
            int next = offset + run.Text.Length;
            int left = Math.Max(start, offset), right = Math.Min(end, next);
            if (right > left) yield return run with { Text = run.Text[(left - offset)..(right - offset)] };
            if (next >= end) break;
            offset = next;
        }
    }

    private static ImmutableArray<SlideTextRun> Join(IEnumerable<SlideTextRun> runs)
    {
        var joined = ImmutableArray.CreateBuilder<SlideTextRun>();
        foreach (var run in runs)
        {
            if (run.Text.Length == 0) continue;
            if (joined.Count > 0 && joined[^1].Style == run.Style && joined[^1].LocalFormatting == run.LocalFormatting &&
                joined[^1].Equation is null && run.Equation is null)
                joined[^1] = joined[^1] with { Text = joined[^1].Text + run.Text };
            else joined.Add(run);
        }
        return joined.Count == 0 ? [new SlideTextRun("")] : joined.ToImmutable();
    }
}

/// <summary>An editable DrawingML text body, including empty paragraphs and soft breaks within runs.</summary>
public sealed record SlideRichText(ImmutableArray<SlideRichParagraph> Paragraphs)
{
    public const int MaximumParagraphs = 256, MaximumRuns = 4_096, MaximumCharacters = 65_535;

    [JsonIgnore]
    public string PlainText => string.Join('\n', Paragraphs.Select(paragraph => paragraph.PlainText));

    [JsonIgnore]
    public string AccessibleText => string.Join('\n', Paragraphs.Select(paragraph => string.Concat(paragraph.Runs.Select(run =>
        run.Equation is { } expression ? LinearMath.Format(expression) : run.Text))));

    internal int EquationCount => Paragraphs.Sum(paragraph => paragraph.Runs.Count(run => run.Equation is not null));

    public static SlideRichText FromPlainText(string text) => new(text.ReplaceLineEndings("\n").Split('\n')
        .Select(SlideRichParagraph.FromPlainText).ToImmutableArray());

    internal void Validate()
    {
        if (Paragraphs.IsDefaultOrEmpty || Paragraphs.Length > MaximumParagraphs)
            throw new InvalidDataException("文本框超出可编辑段落数量。");
        int runs = 0, characters = Paragraphs.Length - 1;
        foreach (var paragraph in Paragraphs)
        {
            if (paragraph is null || paragraph.Runs.IsDefault || (runs += paragraph.Runs.Length) > MaximumRuns)
                throw new InvalidDataException("段落结构或文字格式数量无效。");
            ValidateFormatting(paragraph);
            if (paragraph.Placeholder is { } placeholder)
            {
                if (placeholder.Level is < 0 or > 8) throw new InvalidDataException("占位符段落级别无效。");
                placeholder.Local?.Validate();
                placeholder.EndCharacters?.Validate();
            }
            foreach (var run in paragraph.Runs)
                if (run?.Text is not { } value || value.Length > MaximumCharacters - characters ||
                    value.Any(character => character is < ' ' and not ('\t' or '\n')) || run.Style is { IsValid: false })
                    throw new InvalidDataException("文字或字符样式无效。");
                else
                {
                    if (run.LocalFormatting is not null && paragraph.Placeholder is null)
                        throw new InvalidDataException("局部字符声明需要绑定到占位符段落。");
                    run.LocalFormatting?.Validate();
                    characters += value.Length;
                    if (run.Equation is not { } equation)
                    {
                        if (run.DisplayEquation) throw new InvalidDataException("显示公式必须包含数学结构。");
                        continue;
                    }
                    if (value.Length != 1 || value[0] != TextEquation.Anchor)
                        throw new InvalidDataException("行内公式需要独立的字符锚点。");
                    TextEquations.Validate(equation);
                }
        }
    }

    internal static void ValidateFormatting(SlideRichParagraph paragraph)
    {
        if ((paragraph.Alignment is { } alignment && !Enum.IsDefined(alignment)) ||
            !In(paragraph.LeftIndent, 0, 4_032) || !In(paragraph.RightIndent, 0, 4_032) ||
            !In(paragraph.FirstLineIndent, -4_032, 4_032) || !In(paragraph.SpaceBefore, 0, 1_584) || !In(paragraph.SpaceAfter, 0, 1_584) ||
            (paragraph.LineSpacingPoints is { } points && !In(points, 0, 1_584)) ||
            (paragraph.LineSpacingRatio is { } ratio && (!In(ratio, 0, 132) || paragraph.LineSpacingPoints is not null)) ||
            !Enum.IsDefined(paragraph.Bullet) || !Enum.IsDefined(paragraph.Numbering) || paragraph.ListLevel is < 0 or > 8 ||
            string.IsNullOrEmpty(paragraph.BulletCharacter) ||
            paragraph.BulletCharacter.Length > 16 || paragraph.BulletCharacter.Any(char.IsControl) ||
            (paragraph.Bullet == SlideBulletKind.Picture ? paragraph.PictureBullet is not { IsValid: true } : paragraph.PictureBullet is not null) ||
            paragraph.StartAt is { } start && (start is < 1 or > 32_767 || paragraph.Bullet != SlideBulletKind.ArabicPeriod))
            throw new InvalidDataException("段落的格式、项目符号或缩进无效。");
        paragraph.BulletAppearance?.Validate();
    }

    private static bool In(double value, double min, double max) => double.IsFinite(value) && value >= min && value <= max;
}
