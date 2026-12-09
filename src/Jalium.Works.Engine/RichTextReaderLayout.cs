using System.Collections.Immutable;
using System.Text;

namespace Jalium.Works.Engine;

internal static partial class RichTextFormat
{
    private sealed partial class Reader
    {
        private RunningBandContent? _runningBand;

        private RunningPageText ReadBand(Group group, int unicodeFallback)
        {
            var content = new RunningBandContent();
            try
            {
                _runningBand = content;
                var state = Visit(group, new(CharacterState.Empty, new(), unicodeFallback), start: 1);
                if (content.HasParts || content.Paragraphs.Count == 0) CompleteParagraph(state, force: true);
                var result = RunningPageText.FromNativeParagraphs(content.Paragraphs.ToImmutable());
                if ((_characterCount += result.Template.Length) > MaximumText) throw Invalid("页眉页脚总长度");
                return result;
            }
            finally
            {
                _runningBand = null;
                _fallback = 0;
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
