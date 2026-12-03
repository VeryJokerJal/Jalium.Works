namespace Jalium.Works.Engine;

internal static partial class RichTextFormat
{
    private sealed partial class Reader
    {
        private (PageSetup, PageHeaderFooter?, TextPageBinding, int?) ReadLayout()
        {
            double width = Property("pgwsxn", "paperw", Letter.Width);
            double height = Property("pghsxn", "paperh", Letter.Height);
            double left = Property("marglsxn", "margl", Letter.Left);
            double right = Property("margrsxn", "margr", Letter.Right);
            double top = Property("margtsxn", "margt", Letter.Top);
            double bottom = Property("margbsxn", "margb", Letter.Bottom);
            var binding = root.Has("margmirror") ? TextPageBinding.Mirrored :
                root.Has("gutterprl") ? TextPageBinding.Top : TextPageBinding.Standard;
            var page = new PageSetup(width, height, left, top, right, bottom)
            {
                Gutter = Property("guttersxn", "gutter", 0), GutterOnRight = root.Has("rtlgutter")
            };
            try { DocumentValidation.TextPage(page, binding); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException)
            {
                page = Letter;
                binding = TextPageBinding.Standard;
                Loss("RTF-PAGE", "页面设置", "超出支持范围的页幅和页边距需要原件保留。");
            }
            if (root.Value("cols") is > 1 || root.Value("linemod") is > 0)
                Loss("RTF-PAGE", "页面设置", "分栏和行号需要原件保留。");
            bool first = root.Has("titlepg");
            bool even = root.Has("facingp");
            var header = Band("header") ?? Band("headerr") ?? (even ? null : Band("headerl"));
            var footer = Band("footer") ?? Band("footerr") ?? (even ? null : Band("footerl"));
            var firstHeader = first ? Band("headerf") : null;
            var firstFooter = first ? Band("footerf") : null;
            var evenHeader = even ? Band("headerl") : null;
            var evenFooter = even ? Band("footerl") : null;
            double head = Math.Clamp(Property("headery", "headery", 24), 0, 1584);
            double foot = Math.Clamp(Property("footery", "footery", 24), 0, 1584);
            PageHeaderFooter? bands = header is null && footer is null && firstHeader is null && firstFooter is null &&
                evenHeader is null && evenFooter is null && !first && !even ? null :
                new(header, footer, firstHeader, firstFooter, evenHeader, evenFooter, first, even, head, foot);
            int? firstPage = (root.Value("pgnstarts") ?? root.Value("pgnstart")) is >= 1 and <= 100_000 and var number ? number : null;
            return (page, bands, binding, firstPage);

            double Property(string section, string general, double fallback) =>
                (root.Value(section) ?? root.Value(general)) is { } value ? Points(value) : fallback;

            RunningPageText? Band(string destination)
            {
                if (root.Find(destination) is not { } group) return null;
                string text = Plain(group, CharacterState.Empty, pageFields: true, limit: RunningPageText.MaximumLength).TrimEnd('\n');
                if (text.Length == 0) return null;
                return new RunningPageText(text, group.Entries.Select(item => Alignment(item.Word)).LastOrDefault(item => item is not null)
                    ?? ParagraphAlignment.Left);
            }
        }
    }
}
