using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

/// <summary>Overrides to the character style inherited from a worksheet cell.</summary>
public sealed record WorksheetCharacterStyle(string? FontFamily = null, double? PointSize = null,
    bool? Bold = null, bool? Italic = null, WorksheetUnderline? Underline = null, bool? StrikeThrough = null,
    WorksheetFontBaseline? Baseline = null, WorksheetCellColor? Color = null, WorksheetThemeFontRole? Theme = null,
    int? FontFamilyClass = null, int? CharacterSet = null)
{
    internal static WorksheetCharacterStyle Default { get; } = new();

    internal bool IsValid => (FontFamily is null || WorksheetThemeFontFamily.ValidFamily(FontFamily)) &&
        (PointSize is null or >= 1 and <= 409) && (Underline is null || Enum.IsDefined(Underline.Value)) &&
        (Baseline is null || Enum.IsDefined(Baseline.Value)) && (Theme is null || Enum.IsDefined(Theme.Value)) && Color?.IsValid != false &&
        FontFamilyClass is null or >= 0 and <= 255 && CharacterSet is null or >= 0 and <= 255;
}

public sealed record WorksheetCharacterRun(string Text, WorksheetCharacterStyle? Style = null);

/// <summary>The editable character runs of a literal worksheet text value.</summary>
public sealed record WorksheetRichText(ImmutableArray<WorksheetCharacterRun> Runs)
{
    public const int MaximumCharacters = 32_767;
    internal const int MaximumRuns = 4_096;

    [JsonIgnore]
    public string PlainText => string.Concat(Runs.Select(run => run.Text));

    public static WorksheetRichText FromPlainText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new(text.Length == 0 ? [] : [new(text)]);
    }

    /// <summary>Updates formatting on whole graphemes intersecting a UTF-16 selection.</summary>
    public WorksheetRichText Format(int start, int length, Func<WorksheetCharacterStyle, WorksheetCharacterStyle> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        string text = PlainText;
        if (start < 0 || length < 0 || start > text.Length || length > text.Length - start)
            throw new ArgumentOutOfRangeException(nameof(length));
        if (length == 0) return this;
        int[] graphemes = StringInfo.ParseCombiningCharacters(text);
        int end = Boundary(start + length, roundUp: true);
        start = Boundary(start, roundUp: false);
        return Join(Slice(0, start).Concat(Slice(start, end - start).Select(run =>
            run with { Style = change(run.Style ?? WorksheetCharacterStyle.Default) })).Concat(Slice(end, text.Length - end)));

        int Boundary(int offset, bool roundUp)
        {
            if (offset == text.Length) return offset;
            int index = Array.BinarySearch(graphemes, offset);
            if (index >= 0) return offset;
            int insertion = ~index;
            if (roundUp && insertion == graphemes.Length) return text.Length;
            return graphemes[roundUp ? insertion : insertion - 1];
        }
    }

    /// <summary>Replaces one continuous range of text and preserves the formatting around it.</summary>
    public WorksheetRichText EditText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string original = PlainText;
        if (text == original) return this;
        if (text.Length == 0) return new([]);
        int[] before = StringInfo.ParseCombiningCharacters(original), after = StringInfo.ParseCombiningCharacters(text);
        int limit = Math.Min(before.Length, after.Length);
        int first = 0, last = 0;
        while (first < limit && Equal(first, first)) first++;
        while (first + last < limit && Equal(before.Length - last - 1, after.Length - last - 1)) last++;
        int start = Offset(before, original, first);
        int oldEnd = Offset(before, original, before.Length - last);
        int newEnd = Offset(after, text, after.Length - last);
        var prefix = Slice(0, start).ToArray();
        var style = start == 0 ? Runs.FirstOrDefault()?.Style : prefix[^1].Style;
        return Join(prefix.Append(new(text[start..newEnd], style)).Concat(Slice(oldEnd, original.Length - oldEnd)));

        bool Equal(int left, int right) =>
            original.AsSpan(before[left], Offset(before, original, left + 1) - before[left])
                .SequenceEqual(text.AsSpan(after[right], Offset(after, text, right + 1) - after[right]));

        static int Offset(int[] offsets, string value, int index) => index == offsets.Length ? value.Length : offsets[index];
    }

    internal void Validate(string? expected = null)
    {
        if (Runs.IsDefault || Runs.Length > MaximumRuns)
            throw new InvalidDataException("单元格的字符片段数量超出支持范围。");
        int offset = 0;
        foreach (var run in Runs)
        {
            if (run?.Text is not { Length: > 0 } text || text.Length > MaximumCharacters - offset ||
                run.Style is { IsValid: false } || expected is not null &&
                    (text.Length > expected.Length - offset || !expected.AsSpan(offset, text.Length).SequenceEqual(text)))
                throw new InvalidDataException("单元格的富文本内容或字符样式无效。");
            offset += text.Length;
        }
        if (expected is not null && offset != expected.Length)
            throw new InvalidDataException("字符片段与单元格的文字内容不一致。");
    }

    internal static WorksheetRichText Join(IEnumerable<WorksheetCharacterRun> runs)
    {
        var result = ImmutableArray.CreateBuilder<WorksheetCharacterRun>();
        foreach (var run in runs)
        {
            if (run.Text.Length == 0) continue;
            var style = run.Style == WorksheetCharacterStyle.Default ? null : run.Style;
            if (result.Count > 0 && result[^1].Style == style)
                result[^1] = result[^1] with { Text = result[^1].Text + run.Text };
            else result.Add(run with { Style = style });
        }
        return new(result.ToImmutable());
    }

    private IEnumerable<WorksheetCharacterRun> Slice(int offset, int length)
    {
        int at = 0, end = offset + length;
        foreach (var run in Runs)
        {
            int next = at + run.Text.Length;
            int left = Math.Max(offset, at), right = Math.Min(end, next);
            if (right > left) yield return run with { Text = run.Text[(left - at)..(right - at)] };
            if (next >= end) break;
            at = next;
        }
    }
}
