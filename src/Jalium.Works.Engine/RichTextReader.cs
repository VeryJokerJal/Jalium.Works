using System.Buffers;
using System.Collections.Immutable;
using System.Text;

namespace Jalium.Works.Engine;

internal static partial class RichTextFormat
{
    private sealed partial class Reader(Group root, string seed, CancellationToken token)
    {
        private readonly Identities _identities = new(seed);
        private readonly ImmutableArray<CompatibilityNotice>.Builder _notices = ImmutableArray.CreateBuilder<CompatibilityNotice>();
        private readonly HashSet<(string, string)> _reported = [];
        private readonly ImmutableArray<TextParagraph>.Builder _body = ImmutableArray.CreateBuilder<TextParagraph>();
        private readonly ImmutableArray<TextTable>.Builder _tables = ImmutableArray.CreateBuilder<TextTable>();
        private readonly ImmutableDictionary<Guid, RasterAsset>.Builder _assets = ImmutableDictionary.CreateBuilder<Guid, RasterAsset>();
        private readonly ArrayBufferWriter<byte> _bytes = new();
        private readonly Dictionary<int, Encoding> _codePages = [];
        private readonly Dictionary<int, FontFace> _fonts = [];
        private readonly List<string?> _colors = [];
        private readonly Dictionary<int, TextParagraphStyle> _paragraphStyles = [];
        private readonly Dictionary<int, TextCharacterStyle> _characterStyles = [];
        private int _documentCodePage, _defaultFont, _fallback, _paragraphIndex, _linkIndex, _pictureIndex;
        private long _characterCount, _assetBytes;
        private State _last;
        private ParagraphContent _current = new();
        private TextStyleSheet? _styleSheet;
        private TextStyleResolver? _styleResolver;
        private bool _shapePicture;

        internal ImmutableArray<CompatibilityNotice> Notices => _notices.ToImmutable();

        internal TextDocument Read()
        {
            if (root.Find(IdentityDestination) is { } metadata)
                foreach (var item in metadata.Entries.Where(item => item.Kind == TokenKind.Text)) _identities.Import(item.Bytes.Span);
            InitializeDecoding();
            ReadColors(root.Find("colortbl"));
            _styleSheet = ReadStyles(root.Find("stylesheet"));
            _styleResolver = _styleSheet is null ? null : new(_styleSheet);
            ReadLists(root.Find("listtable"), root.Find("listoverridetable"));
            ReadPageDefaults();
            ReadSourceProperties();
            var initial = new State(CharacterState.Empty, new());
            _last = initial;
            Visit(root, initial);
            if (_current.HasContent) CompleteParagraph(_last, force: false);
            CloseTables(0);
            FinishSection();
            SealBookmarks();
            var first = _firstSection!;
            return new TextDocument(_identities.Get("document"), _body.Count != 0 ? _body.ToImmutable() : [EmptyParagraph()], first.Page)
            {
                Styles = _styleSheet, PageBinding = _pageBinding, FirstPageNumber = first.PageNumberStart, HeaderFooter = first.HeaderFooter,
                SectionBreaks = _sectionBreaks.ToImmutable(), Columns = first.Columns == new TextColumnLayout() ? null : first.Columns,
                LineNumbering = first.LineNumbering,
                DefaultTabWidth = root.Value("deftab") is { } tab && TextParagraphLayout.ValidDefaultTab(Points(tab)) ? Points(tab) : null,
                Tables = _tables.ToImmutable(), Assets = _assets.ToImmutable(), ListStyles = ListStyles(), Lists = Lists()
            };
        }

        private State Visit(Group group, State state, int descriptorDepth = 1, int start = 0)
        {
            for (int index = start; index < group.Entries.Count; index++)
            {
                if ((index & 255) == 0) token.ThrowIfCancellationRequested();
                var item = group.Entries[index];
                switch (item.Kind)
                {
                    case TokenKind.Text:
                        Buffer(item.Bytes.Span);
                        break;
                    case TokenKind.Hex:
                        if (_fallback > 0) _fallback--;
                        else
                        {
                            _bytes.GetSpan(1)[0] = (byte)item.Number!.Value;
                            _bytes.Advance(1);
                            if (_bytes.WrittenCount > MaximumText) throw Invalid("正文字符");
                        }
                        break;
                    case TokenKind.Symbol:
                        FlushBytes(state);
                        if (_fallback > 0) _fallback--;
                        else if (Symbol(item.Number) is { } symbol) Append(symbol, state);
                        break;
                    case TokenKind.Word:
                        FlushBytes(state);
                        ReadWord(item, ref state, descriptorDepth);
                        break;
                    case TokenKind.Group:
                        FlushBytes(state);
                        _fallback = 0;
                        ReadGroup(item.Child!, state, descriptorDepth);
                        _fallback = 0;
                        break;
                    case TokenKind.Binary:
                        if (_fallback > 0) _fallback--;
                        else if (_runningBand is not null) BandObjectLoss();
                        else Loss("RTF-OBJECT", "正文", "无法映射的二进制对象需要原件保留。");
                        break;
                }
            }
            FlushBytes(state);
            return state;
        }

        private void ReadWord(Token item, ref State state, int descriptorDepth)
        {
            string word = item.Word!;
            if (word == "u")
            {
                if (item.Number is not (>= short.MinValue and <= ushort.MaxValue)) throw Invalid("Unicode 字符");
                Append(((char)(ushort)item.Number.Value).ToString(), state);
                _fallback = state.UnicodeFallback;
                return;
            }
            if (_fallback > 0)
            {
                _fallback--;
                return;
            }
            if (word == "uc")
            {
                if (item.Number is not (>= 0 and <= 64)) throw Invalid("Unicode 回退宽度");
                state = state with { UnicodeFallback = item.Number.Value };
            }
            else if (word == "par") CompleteParagraph(state, force: true);
            else if (_runningBand is { } band && word is ("chpgn" or "sect" or "page" or "column" or
                "trowd" or "cell" or "row" or "nestcell" or "nestrow" or "intbl" or "itap" or "ls" or "ilvl"))
            {
                if (word == "chpgn") band.PageNumber(state.Character.Format);
                else BandObjectLoss();
            }
            else if (word == "sect")
            {
                state = BreakSection(state);
            }
            else if (_runningBand is null && descriptorDepth == 1 && SectionControl(item)) { }
            else if (Character(word) is { } literal) Append(literal, state);
            else if (_runningBand is null && TableControl(item, state, descriptorDepth)) { }
            else if (CharacterControl(item, ref state)) { }
            else if (ParagraphControl(item, ref state)) { }
            else if (word is "strike" or "striked" or "super" or "sub" or "caps" or "scaps" or "uldb" or "ulwave" or "highlight" or "expndtw")
            {
                if (Enabled(item)) Loss("RTF-CHARACTER", _runningBand is null ? "正文" : "页眉页脚", "部分字符装饰需要原件保留。");
            }
            else if (word is "deleted" or "revised")
                Loss("RTF-REVISIONS", "审阅", "修订状态与作者需要原件保留。");
            else if (word is "readprot" or "sectprotect" or "formprot" or "revprot" or "annotprot")
                Loss("RTF-PROTECTION", "文档保护", "源文档的编辑限制需要原件保留。");
        }

        private void ReadGroup(Group group, State state, int descriptorDepth)
        {
            if (_sourceProperties.Contains(group)) return;
            string? destination = group.Destination;
            if (_runningBand is not null && destination is
                ("listtext" or "pntext" or "pict" or "shppict" or "nonshppict" or "nesttableprops" or "bkmkstart" or "bkmkend" or
                "object" or "shp" or "do" or "dptxbxtext" or "background" or "datafield" or "datastore" or "xmlopen" or
                "annotation" or "footnote" or "atnauthor" or "atnid" or "atnref" or
                "ftnsep" or "ftnsepc" or "aftnsep" or "aftnsepc" or "m" or "mmath" or "phantom" or "formfield"))
            {
                BandObjectLoss();
                return;
            }
            switch (destination)
            {
                case "header" or "headerr" or "headerl" or "headerf" or "footer" or "footerr" or "footerl" or "footerf":
                    if (_runningBand is null) _sectionBands[destination] = ReadBand(group, state.UnicodeFallback);
                    return;
                case "fonttbl" or "colortbl" or "stylesheet" or "listtable" or "listoverridetable" or IdentityDestination or
                    "info" or "generator" or "rsidtbl" or "defchp" or "defpap" or "themedata" or "colorschememapping" or
                    "latentstyles" or "mmathPr" or "nonesttables" or "filetbl" or "pn":
                    return;
                case "listtext" or "pntext":
                    _current.FallbackMarker = Plain(group, state.Character, limit: 512).TrimEnd();
                    return;
                case "field":
                    if (_runningBand is { } band) ReadBandField(group, state, descriptorDepth, band);
                    else ReadField(group, state, descriptorDepth);
                    return;
                case "pict":
                    _shapePicture = AppendPicture(group, state);
                    return;
                case "shppict":
                    _shapePicture = group.Find("pict") is { } primary && AppendPicture(primary, state);
                    return;
                case "nonshppict":
                    if (!_shapePicture && group.Find("pict") is { } fallback) AppendPicture(fallback, state);
                    _shapePicture = false;
                    return;
                case "upr":
                    if ((group.Find("ud") ?? group.Groups.FirstOrDefault()) is { } text)
                        Visit(text, state, descriptorDepth, text.IsIgnorable ? 2 : 0);
                    return;
                case "nesttableprops":
                    Visit(group, state, Math.Max(2, state.Paragraph.Depth), start: group.IsIgnorable ? 2 : 1);
                    return;
                case "bkmkstart" or "bkmkend":
                    ReadBookmark(group, state, destination == "bkmkstart");
                    return;
                case "object" or "shp" or "do" or "dptxbxtext" or "background" or "datafield" or "datastore" or "xmlopen":
                    Loss("RTF-OBJECT", "正文", "嵌入对象、复杂图形与扩展数据需要原件保留。");
                    return;
                case "annotation" or "footnote" or "atnauthor" or "atnid" or "atnref":
                    Loss("RTF-ANNOTATION", "审阅与脚注", "附注和脚注需要原件保留。");
                    return;
                case "ftnsep" or "ftnsepc" or "aftnsep" or "aftnsepc":
                    if (!string.IsNullOrWhiteSpace(Plain(group, state.Character)))
                        Loss("RTF-NOTE-SEPARATOR", "脚注尾注", "自定义注释分隔内容需要原件保留。");
                    return;
                case "m" or "mmath" or "phantom" or "formfield":
                    Loss("RTF-FIELD", "正文", "公式对象或表单需要原件保留。");
                    return;
            }
            if (group.IsIgnorable)
            {
                if (destination is not ("listpicture" or "listname" or "docvar" or "pgptbl" or "xmlnstbl" or
                    "datastore" or "bkmkpub" or "pnseclvl" or "picprop" or "blipuid" or "ud"))
                    Loss("RTF-EXTENSION", destination ?? "扩展内容", "此扩展内容需要源 RTF 文件保留。");
                return;
            }
            Visit(group, state, descriptorDepth);
        }

        private void Buffer(ReadOnlySpan<byte> data)
        {
            if (_fallback != 0)
            {
                int skipped = Math.Min(_fallback, data.Length);
                _fallback -= skipped;
                data = data[skipped..];
            }
            if (_bytes.WrittenCount + data.Length > MaximumText) throw Invalid("正文字符");
            data.CopyTo(_bytes.GetSpan(data.Length));
            _bytes.Advance(data.Length);
        }

        private void FlushBytes(State state)
        {
            if (_bytes.WrittenCount == 0) return;
            string text = Decode(_bytes.WrittenSpan, state.Character);
            _bytes.Clear();
            Append(text, state);
        }

        private void Append(string text, State state)
        {
            if (text.Length == 0) return;
            if (_runningBand is { } band)
            {
                band.Add(text, state.Character.Format);
                return;
            }
            if (state.Character.Hidden)
            {
                Loss("RTF-HIDDEN", "正文", "隐藏文字需要原件保留。");
                return;
            }
            MoveToParagraph(state);
            if ((_characterCount += text.Length) > MaximumText) throw Invalid("正文字符");
            _shapePicture = false;
            _current.Add(text, state.Character.Format);
        }

        private void MoveToParagraph(State state)
        {
            if (_current.HasContent && _last.Paragraph.Depth != state.Paragraph.Depth)
                CompleteParagraph(_last, force: false);
            EnsureTableDepth(state.Paragraph.Depth);
            _last = state;
        }

        private void CompleteParagraph(State state, bool force)
        {
            if (_runningBand is { } band)
            {
                var properties = state.Paragraph;
                if (properties.Pagination?.PageBreakBefore == true) BandObjectLoss();
                var style = properties.Style is { } id ? _paragraphStyles.GetValueOrDefault(id)?.Id : null;
                band.Complete(properties, style);
                return;
            }
            if (!force && !_current.HasContent) return;
            EnsureTableDepth(state.Paragraph.Depth);
            var paragraph = BuildParagraph(state.Paragraph);
            if (state.Paragraph.Depth == 0) _body.Add(paragraph);
            else AddTableParagraph(paragraph);
            _current = new();
            _last = state;
        }

        private TextParagraph BuildParagraph(ParagraphState state)
        {
            var id = ParagraphId();
            _current.Id = id;
            if (_current.HasBookmark) _bookmarkParagraphIds.Add(id);
            var named = state.Style is { } number ? _paragraphStyles.GetValueOrDefault(number) : null;
            string? style = named?.Id;
            int? outline = state.Outline ?? (style is null ? null : _styleResolver?.Resolve(style).OutlineLevel);
            var role = outline is >= 1 ? outline == 1 ? ParagraphRole.Heading : ParagraphRole.Subheading :
                named?.Name.ToUpperInvariant() switch
                {
                    "TITLE" or "文档标题" or "标题" => ParagraphRole.Title,
                    "CAPTION" or "题注" => ParagraphRole.Caption,
                    _ => ParagraphRole.Body
                };
            var list = AssignList(state);
            if (list is null && _current.FallbackMarker is { Length: > 0 } marker)
            {
                Loss("RTF-LIST", "编号", "无法映射的列表保留原有显示标记。");
                _current.InsertMarker(marker + "\t");
            }
            return new TextParagraph(id, _current.Runs(), role, state.Alignment ?? ParagraphAlignment.Left)
            {
                StyleId = style, ExplicitAlignment = state.Alignment == ParagraphAlignment.Left, OutlineLevel = state.Outline,
                Numbering = list, Layout = state.Layout, Pagination = state.Pagination, Links = _current.Links.ToImmutable(),
                Fields = _current.Fields.ToImmutable(), SuppressLineNumbering = state.SuppressLineNumbering
            };
        }

        private Guid ParagraphId()
        {
            if (++_paragraphIndex > MaximumParagraphs) throw Invalid("段落数量");
            return _identities.Get("paragraph:" + _paragraphIndex);
        }

        private TextParagraph EmptyParagraph() => new(ParagraphId(), [new TextRun("")]);

        private string Decode(ReadOnlySpan<byte> bytes, CharacterState character)
        {
            int? code = character.CodePage;
            if (code is null && _fonts.GetValueOrDefault(character.Font ?? _defaultFont) is { } face)
            {
                if (face.Symbol)
                {
                    var text = new StringBuilder(bytes.Length);
                    foreach (byte value in bytes) text.Append(value < 32 ? (char)value : (char)(0xf000 + value));
                    return text.ToString();
                }
                code = face.CodePage;
            }
            int selected = code ?? _documentCodePage;
            if (!_codePages.TryGetValue(selected, out var encoding))
            {
                encoding = selected == 65001 ? Encoding.UTF8 : CodePagesEncodingProvider.Instance.GetEncoding(selected);
                if (encoding is null)
                {
                    Loss("RTF-CODEPAGE", "字符集", "无法识别的代码页按 Windows 西文解码。");
                    encoding = CodePagesEncodingProvider.Instance.GetEncoding(1252) ?? Encoding.Latin1;
                }
                _codePages[selected] = encoding;
            }
            return encoding.GetString(bytes);
        }

        private void Loss(string code, string location, string message)
        {
            if (_notices.Count < 128 && _reported.Add((code, location)))
                _notices.Add(new(code, location, CompatibilityImpact.PotentialLoss, message));
        }

        private sealed class ParagraphContent
        {
            private readonly ImmutableArray<TextRun>.Builder _runs = ImmutableArray.CreateBuilder<TextRun>();
            private readonly StringBuilder _text = new();
            private TextFormat? _format;
            internal readonly ImmutableArray<ParagraphLink>.Builder Links = ImmutableArray.CreateBuilder<ParagraphLink>();
            internal readonly ImmutableArray<TextField>.Builder Fields = ImmutableArray.CreateBuilder<TextField>();
            internal Guid Id { get; set; }
            internal int Length { get; private set; }
            internal int MarkerLength { get; private set; }
            internal bool HasBookmark { get; set; }
            internal bool HasContent => _text.Length > 0 || _runs.Count > 0 || Fields.Count > 0 || HasBookmark ||
                FallbackMarker is { Length: > 0 };
            internal string? FallbackMarker { get; set; }

            internal void Add(string value, TextFormat format)
            {
                if (_format != format)
                {
                    Flush();
                    _format = format;
                }
                _text.Append(value);
                Length += value.Length;
            }

            internal void Add(TextPicture picture)
            {
                Flush();
                _runs.Add(TextRun.FromPicture(picture));
            }

            internal void InsertMarker(string marker)
            {
                Flush();
                _runs.Insert(0, new(marker));
                MarkerLength = marker.Length;
                for (int i = 0; i < Links.Count; i++) Links[i] = Links[i] with { Start = Links[i].Start + marker.Length };
                for (int i = 0; i < Fields.Count; i++) Fields[i] = Fields[i] with { Start = Fields[i].Start + marker.Length };
            }

            internal ImmutableArray<TextRun> Runs()
            {
                Flush();
                return _runs.Count == 0 ? [new TextRun("")] : _runs.ToImmutable();
            }

            private void Flush()
            {
                if (_text.Length == 0) return;
                if (_runs.Count >= 100_000) throw Invalid("字符格式数量");
                _runs.Add(new(_text.ToString(), _format!));
                _text.Clear();
            }
        }

        private sealed record FontFace(string Family, int? CodePage, bool Symbol);
    }
}
