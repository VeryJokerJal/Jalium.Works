using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentText
{
    private const string SectionMetadataName = "Jalium.Works.SectionStarts";
    private const int LocalPage = 1 << 6, LocalColumns = 1 << 7, LocalBands = 1 << 8;
    private const int PageBreakBefore = 1 << 9, NoPageBreakBefore = 1 << 10;
    private const int LocalFirstPage = 1 << 11, TerminalCarrier = 1 << 12;
    private const int SectionFlagLimit = 1 << 13;

    private static readonly (bool Header, TextPageVariant Variant)[] BandSlots =
    [
        (true, TextPageVariant.Regular), (false, TextPageVariant.Regular),
        (true, TextPageVariant.First), (false, TextPageVariant.First),
        (true, TextPageVariant.Even), (false, TextPageVariant.Even)
    ];

    private sealed record SectionMark(string BlockStyle, string Master, string NativeBreak, TextSectionStart Start, int Flags);

    private static bool SameColumns(TextColumnLayout left, TextColumnLayout right) =>
        left.Count == right.Count && left.Separator == right.Separator && Math.Abs(left.Gap - right.Gap) < .001 &&
        (left.CustomColumns.IsDefaultOrEmpty && right.CustomColumns.IsDefaultOrEmpty ||
         !left.CustomColumns.IsDefault && !right.CustomColumns.IsDefault && left.CustomColumns.Length == right.CustomColumns.Length &&
         left.CustomColumns.Zip(right.CustomColumns).All(pair => Math.Abs(pair.First.Width - pair.Second.Width) < .001 &&
             Math.Abs(pair.First.GapAfter - pair.Second.GapAfter) < .001));

    private static bool SameBand(RunningPageText? left, RunningPageText? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null || left.Template != right.Template || left.Alignment != right.Alignment) return false;
        var a = left.ParagraphsForEditing();
        var b = right.ParagraphsForEditing();
        return a.Length == b.Length && a.Zip(b).All(pair => pair.First.Alignment == pair.Second.Alignment &&
            pair.First.StyleId == pair.Second.StyleId && SameParagraphLayout(pair.First.Layout, pair.Second.Layout) &&
            pair.First.Parts.SequenceEqual(pair.Second.Parts));

        static bool SameParagraphLayout(TextParagraphLayout? a, TextParagraphLayout? b) => a == b ||
            a is not null && b is not null && a with { Tabs = [] } == b with { Tabs = [] } && a.Tabs.SequenceEqual(b.Tabs);
    }

    private static bool SameBands(PageHeaderFooter? left, PageHeaderFooter? right) =>
        left == right || left is not null && right is not null && left.HeaderDistance == right.HeaderDistance &&
        left.FooterDistance == right.FooterDistance && left.DifferentFirstPage == right.DifferentFirstPage &&
        left.DifferentEvenPages == right.DifferentEvenPages &&
        BandSlots.All(slot => SameBand(left.GetBand(slot.Header, slot.Variant), right.GetBand(slot.Header, slot.Variant)));

    private static bool NeedsPageStyle(TextSectionLayout preceding, TextSectionLayout next) =>
        next.Start is TextSectionStart.NextPage or TextSectionStart.OddPage or TextSectionStart.EvenPage ||
        next.PageNumberStart is not null || preceding.Page != next.Page || !SameBands(preceding.HeaderFooter, next.HeaderFooter) ||
        next.Start == TextSectionStart.NextColumn && !SameColumns(preceding.Columns, next.Columns);

    private static int SectionFlags(TextSectionBreak raw)
    {
        int flags = (raw.Page is null ? 0 : LocalPage) | (raw.Columns is null ? 0 : LocalColumns);
        if (raw.HeaderFooter is not { } bands) return flags;
        flags |= LocalBands;
        if (bands.DifferentFirstPage) flags |= LocalFirstPage;
        for (int index = 0; index < BandSlots.Length; index++)
        {
            var slot = BandSlots[index];
            if (bands.GetBand(slot.Header, slot.Variant) is not null) flags |= 1 << index;
        }
        return flags;
    }

    private static bool InternalMetadata(string? name) => name is DocumentIdName or SectionMetadataName or NoteRestartsName;

    private static Dictionary<string, SectionMark> ReadSectionMarks(XElement? metadata)
    {
        var result = new Dictionary<string, SectionMark>(StringComparer.Ordinal);
        string? value = metadata?.Element(Office + "meta")?.Elements(Meta + "user-defined")
            .FirstOrDefault(node => Attr(node, Meta + "name") == SectionMetadataName)?.Value;
        if (value is null || value.Length > 2_000_000 || !value.StartsWith("1\n", StringComparison.Ordinal)) return result;
        foreach (string line in value[2..].Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split('\t');
            if (fields.Length != 6 || !fields[0].StartsWith(IdentityPrefix, StringComparison.Ordinal) ||
                !Guid.TryParseExact(fields[0].AsSpan(IdentityPrefix.Length), "N", out _) ||
                fields[1].Length > 256 || fields[2].Length > 256 || fields[3] is not ("" or "page" or "column") ||
                !int.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out int start) ||
                start < 0 || start > (int)TextSectionStart.NextColumn ||
                !int.TryParse(fields[5], NumberStyles.None, CultureInfo.InvariantCulture, out int flags) ||
                flags >= SectionFlagLimit || result.Count > TextSections.MaximumBreaks) continue;
            result.TryAdd(fields[0], new(fields[1], fields[2], fields[3], (TextSectionStart)start, flags));
        }
        return result;
    }
}
