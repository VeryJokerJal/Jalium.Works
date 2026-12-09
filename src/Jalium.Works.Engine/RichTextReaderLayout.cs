using System.Collections.Immutable;
using System.Text;

namespace Jalium.Works.Engine;

internal static partial class RichTextFormat
{
    private sealed partial class Reader
    {
        private RunningBandContent? _runningBand;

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
                var content = new RunningBandContent();
                try
                {
                    _runningBand = content;
                    var state = Visit(group, new(CharacterState.Empty, new(), Math.Clamp(root.Value("uc") ?? 1, 0, 64)), start: 1);
                    if (content.HasParts || content.Paragraphs.Count == 0) CompleteParagraph(state, force: true);
                    return RunningPageText.FromNativeParagraphs(content.Paragraphs.ToImmutable());
                }
                finally
                {
                    _runningBand = null;
                    _fallback = 0;
                }
            }
        }

        private void ReadBandField(Group group, State state, int descriptorDepth, RunningBandContent band)
        {
            var result = group.Find("fldrslt");
            if (band.CachedResult)
            {
                if (result is not null) Visit(result, state, descriptorDepth);
                return;
            }
            string code = group.Find("fldinst") is { } instruction ? Plain(instruction, state.Character) : "";
            if (group.Has("fldlock") || RunningPageText.NativeNumberField(code) is not { } kind)
            {
                Loss("RTF-BAND-FIELD", "页眉页脚", "锁定或特殊的域保留源文件的显示结果。");
                if (result is not null)
                {
                    band.CachedResult = true;
                    try { Visit(result, state, descriptorDepth); }
                    finally { band.CachedResult = false; }
                }
                return;
            }

            var format = state.Character.Format;
            if (result is not null)
            {
                var cache = new RunningBandContent(cachedResult: true);
                try
                {
                    _runningBand = cache;
                    Visit(result, state, descriptorDepth);
                    format = cache.FirstFormat ?? format;
                }
                finally
                {
                    _runningBand = band;
                }
            }
            band.AddField(kind, format);
        }

        private void BandObjectLoss() =>
            Loss("RTF-BAND", "页眉页脚", "页眉页脚中的复杂对象、链接和分页规则需要原件保留。");

        private sealed class RunningBandContent(bool cachedResult = false)
        {
            private static readonly TextFormat DefaultFormat = new();
            private readonly ImmutableArray<RunningTextPart>.Builder _parts = ImmutableArray.CreateBuilder<RunningTextPart>();
            private readonly StringBuilder _text = new();
            private TextFormat? _format;
            private int _length;
            internal bool CachedResult { get; set; } = cachedResult;
            internal ImmutableArray<RunningTextParagraph>.Builder Paragraphs { get; } = ImmutableArray.CreateBuilder<RunningTextParagraph>();
            internal bool HasParts => _text.Length > 0 || _parts.Count > 0;
            internal TextFormat? FirstFormat { get; private set; }

            internal void Add(string text, TextFormat format)
            {
                Reserve(text.Length + text.Count(c => c is '{' or '}'));
                FirstFormat ??= format;
                if (_format != format) FlushText();
                _format = format;
                _text.Append(text);
            }

            internal void PageNumber(TextFormat format)
            {
                if (CachedResult) Add("1", format);
                else AddField(RunningField.PageNumber, format);
            }

            internal void AddField(RunningField kind, TextFormat format)
            {
                Reserve(kind == RunningField.PageNumber ? 6 : 10);
                FlushText();
                _parts.Add(new(kind) { Format = format == DefaultFormat ? null : format });
            }

            internal void Complete(ParagraphState state, string? style)
            {
                Reserve(0);
                FlushText();
                Paragraphs.Add(new(_parts.ToImmutable(), state.Alignment, style, state.Layout));
                _parts.Clear();
            }

            private void Reserve(int count)
            {
                _length += count;
                if (_length + Paragraphs.Count > RunningPageText.MaximumLength) throw Invalid("页眉页脚长度");
            }

            private void FlushText()
            {
                if (_text.Length == 0) return;
                _parts.Add(new(RunningField.Text, _text.ToString()) { Format = _format == DefaultFormat ? null : _format });
                _text.Clear();
            }
        }
    }
}
