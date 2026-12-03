using System.Collections.Immutable;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Jalium.Works.Engine;

internal static partial class BinaryWord
{
    private const int MaximumCharacters = 24_000_000, MaximumPieces = 200_000;
    private static readonly PageSetup Letter = new(612, 792, 90, 72, 90, 72);
    private static readonly Encoding WindowsLatin = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;

    internal static (OfficeDocument Document, DocumentFormat Format, ImmutableArray<CompatibilityNotice> Notices, bool Foreign)
        Read(CompoundFileReader storage, string identity, CancellationToken token)
    {
        var reader = new Reader(storage, identity, token);
        var document = reader.Read();
        DocumentValidation.Validate(document);
        return (document, reader.IsTemplate ? DocumentFormat.Dot : DocumentFormat.Doc, reader.Notices, true);
    }

    private sealed partial class Reader
    {
        private readonly CompoundFileReader _storage;
        private readonly string _identity;
        private readonly CancellationToken _token;
        private readonly ReadOnlyMemory<byte> _word, _table, _data;
        private readonly FileInformationBlock _fib;
        private readonly ImmutableArray<CompatibilityNotice>.Builder _notices = ImmutableArray.CreateBuilder<CompatibilityNotice>();
        private readonly HashSet<string> _noticeCodes = new(StringComparer.Ordinal);
        private readonly ImmutableArray<TextParagraph>.Builder _paragraphs = ImmutableArray.CreateBuilder<TextParagraph>();
        private readonly ImmutableArray<TextTable>.Builder _tables = ImmutableArray.CreateBuilder<TextTable>();
        private readonly ImmutableDictionary<Guid, RasterAsset>.Builder _assets = ImmutableDictionary.CreateBuilder<Guid, RasterAsset>();
        private Piece[] _pieces = [];
        private char[] _text = [];
        private FilePropertyRun[] _paragraphFormatting = [], _characterFormatting = [];
        private int _propertyCount;

        internal Reader(CompoundFileReader storage, string identity, CancellationToken token)
        {
            (_storage, _identity, _token) = (storage, identity, token);
            _word = storage.Stream("WordDocument", DocumentStore.MaximumFileBytes) ?? throw Invalid("WordDocument 流");
            _fib = ReadFib(_word.Span);
            _table = storage.Stream(_fib.TableStream, DocumentStore.MaximumFileBytes) ?? throw Invalid(_fib.TableStream + " 流");
            _data = storage.Stream("Data", DocumentStore.MaximumFileBytes) ?? [];
        }

        internal ImmutableArray<CompatibilityNotice> Notices => _notices.ToImmutable();
        internal bool IsTemplate => _fib.Template;

        internal TextDocument Read()
        {
            ReadPieces();
            _paragraphFormatting = ReadFormatting(FibEntry.ParagraphFormatting, paragraph: true);
            _characterFormatting = ReadFormatting(FibEntry.CharacterFormatting, paragraph: false);
            ReadStyles();
            ReadLists();
            ReadBookmarkSources();
            ReadSections();
            ReadBody();
            DetectUnmappedParts();
            var section = _sections[0];
            var document = new TextDocument(Id("document", 0), _paragraphs.ToImmutable(), section.Page)
            {
                Styles = _styles, HeaderFooter = section.Bands, PageBinding = _binding, FirstPageNumber = section.FirstPage,
                Columns = section.Columns, LineNumbering = section.LineNumbers, SectionBreaks = BuildSectionBreaks(), DefaultTabWidth = _defaultTabWidth,
                Tables = _tables.ToImmutable(), Assets = _assets.ToImmutable(), ListStyles = _listStyles.ToImmutable(), Lists = _lists.ToImmutable()
            };
            return AddBookmarks(document);
        }

        private void DetectUnmappedParts()
        {
            if (_fib.Footnotes > 0 || _fib.Endnotes > 0)
                Loss("DOC-NOTES", "脚注尾注", "脚注和尾注要随源文件保留。");
            if (_fib.Comments > 0 || _trackRevisions)
                Loss("DOC-REVIEW", "审阅", "审阅记录和作者信息要随源文件保留。");
            if (_fib.Textboxes > 0 || _fib.HeaderTextboxes > 0)
                Loss("DOC-TEXTBOX", "文本框", "浮动文本框要随源文件保留。");
            if (_storage.Contains("Macros") || _storage.Contains("VBA") || _storage.Contains("ObjectPool"))
                Loss("DOC-EMBEDDED", "嵌入内容", "旧式脚本、VBA 及嵌入对象随 DOC 原件保留。");
            if (_fib.HasAutoText)
                Loss("DOC-AUTOTEXT", "模板", "旧版自动图文集随模板原件保留。");
            if (_fib.WriteReserved)
                Loss("DOC-PROTECTION", "文档保护", "旧版编辑限制随 DOC 原件保留。");
            if (_storage.Contains("\u0005SummaryInformation") || _storage.Contains("\u0005DocumentSummaryInformation"))
                Loss("DOC-PROPERTIES", "文档属性", "旧版文档属性随 DOC 原件保留。");
        }

        private Guid Id(string part, int number) => StableIds.From(_identity, $"doc:{part}:{number}");

        private void Loss(string code, string location, string message)
        {
            if (_noticeCodes.Add(code)) _notices.Add(new(code, location, CompatibilityImpact.PotentialLoss, message));
        }

        private ReadOnlyMemory<byte> Contents(FibEntry entry)
        {
            var (offset, length) = Directory(entry);
            return length == 0 ? default : Slice(_table, offset, length, entry.ToString());
        }

        private (int Offset, int Length) Directory(FibEntry entry)
        {
            int index = (int)entry;
            if (index >= _fib.DirectoryCount) return default;
            int at = _fib.DirectoryOffset + index * 8;
            return (I32(_word.Span, at), BoundedLength(U32(_word.Span, at + 4), DocumentStore.MaximumFileBytes, "表目录"));
        }

        private void ReadPieces()
        {
            var clx = Contents(FibEntry.Pieces);
            if (clx.IsEmpty) throw Invalid("分段目录");
            var modifiers = new List<ImmutableArray<Property>>();
            int cursor = 0;
            while (cursor < clx.Length && clx.Span[cursor] == 1)
            {
                _token.ThrowIfCancellationRequested();
                if (modifiers.Count >= MaximumPieces) throw Invalid("分段属性数量");
                int length = U16(clx.Span, cursor + 1);
                modifiers.Add(ReadProperties(Slice(clx, cursor + 3, length, "分段属性")));
                cursor += 3 + length;
            }
            if (cursor >= clx.Length || clx.Span[cursor] != 2) throw Invalid("分段长表");
            int size = BoundedLength(U32(clx.Span, cursor + 1), clx.Length, "分段长表");
            var plc = Slice(clx, cursor + 5, size, "分段长表").Span;
            if (plc.Length < 4 || (plc.Length - 4) % 12 != 0) throw Invalid("分段记录");
            int count = (plc.Length - 4) / 12;
            if (count is 0 or > MaximumPieces || I32(plc, 0) != 0) throw Invalid("文本分段起点");
            int last = I32(plc, count * 4);
            if (last < _fib.CharacterCount || last > MaximumCharacters)
                throw Invalid("正文字符数");
            _text = new char[last];
            _pieces = new Piece[count];
            for (int index = 0; index < count; index++)
            {
                _token.ThrowIfCancellationRequested();
                int start = I32(plc, index * 4);
                int end = I32(plc, (index + 1) * 4);
                if (end <= start || end > last) throw Invalid("分段字符范围");
                int descriptor = (count + 1) * 4 + index * 8;
                uint flag = U32(plc, descriptor + 2);
                if ((flag & 0x8000_0000) != 0) throw Invalid("分段文件位置");
                bool compressed = (flag & 0x4000_0000) != 0;
                int stride = compressed ? 1 : 2;
                int offset = (int)(flag & 0x3fff_ffff) / (compressed ? 2 : 1);
                if (offset < _fib.HeaderLength) throw Invalid("分段文件位置");
                var bytes = Slice(_word, offset, (end - start) * stride, "分段文字").Span;
                var text = _text.AsSpan(start, end - start);
                if (compressed) WindowsLatin.GetChars(bytes, text);
                else
                    for (int i = 0; i < text.Length; i++) text[i] = (char)U16(bytes, i * 2);
                var properties = PieceProperties(U16(plc, descriptor + 6), modifiers);
                _pieces[index] = new(start, end, offset, stride, properties);
            }
            for (int at = 0; at < _text.Length; at++)
            {
                if (!char.IsSurrogate(_text[at])) continue;
                if (at < _text.Length - 1 && char.IsSurrogatePair(_text[at], _text[at + 1]))
                {
                    at++;
                    continue;
                }
                _text[at] = '\uFFFD';
                Loss("DOC-UNICODE", "正文", "不完整的 Unicode 字符用替代字符显示。");
            }
        }

        private Piece PieceAt(int cp)
        {
            int low = 0, high = _pieces.Length - 1;
            while (low <= high)
            {
                int middle = low + (high - low) / 2;
                var piece = _pieces[middle];
                if (cp < piece.Start) high = middle - 1;
                else if (cp >= piece.End) low = middle + 1;
                else return piece;
            }
            throw Invalid("文本字符位置");
        }

        private ImmutableArray<Property> PieceProperties(ushort value, List<ImmutableArray<Property>> edits)
        {
            if (value == 0) return [];
            if ((value & 1) == 1)
            {
                int index = value >> 1;
                if (index >= edits.Count) throw Invalid("分段属性引用");
                return edits[index];
            }
            ushort kind = ((value >> 1) & 0x7f) switch
            {
                0x05 => 0x2461, 0x07 => 0x2405, 0x08 => 0x2406, 0x09 => 0x2407,
                0x0c => 0x260a, 0x0e => 0x240c, 0x18 => 0x2416, 0x19 => 0x2417, 0x33 => 0x2431,
                0x41 => 0x0800, 0x42 => 0x0801, 0x55 => 0x0835, 0x56 => 0x0836,
                0x47 => 0x0806, 0x57 => 0x0837, 0x5c => 0x083c, 0x5e => 0x2a3e,
                0x62 => 0x2a42, 0x75 => 0x0855, 0x76 => 0x0856, 0x78 => 0x2640, _ => 0
            };
            if (kind != 0) return [new(kind, new byte[] { (byte)(value >> 8) })];
            Loss("DOC-PIECE-FORMAT", "正文", "部分旧式快速保存属性随 DOC 原件保留。");
            return [];
        }
    }

    private static FileInformationBlock ReadFib(ReadOnlySpan<byte> word)
    {
        if (word.Length < 32 || U16(word, 0) != 0xa5ec || U16(word, 2) is not (0x00c1 or 0x00d9 or 0x0101 or 0x010c or 0x0112))
            throw new NotSupportedException("支持读取 Word 97–2003 系列的二进制 DOC 文件。");
        ushort flags = U16(word, 10);
        if ((flags & 0x0100) != 0)
            throw new NotSupportedException("加密或带打开密码的 DOC 需要先在源编辑器中解密。");
        if ((flags & 2) != 0) throw new NotSupportedException("DOC 构建基块文件需要通过原有模板迁移。");
        int longsAt = 34 + U16(word, 32) * 2;
        int longCount = U16(word, longsAt);
        if (longCount < 11) throw Invalid("全局字符数");
        int directoryCountAt = longsAt + 2 + longCount * 4;
        int count = U16(word, directoryCountAt);
        int directory = directoryCountAt + 2;
        if (count < 34 || directory > word.Length - count * 8) throw Invalid("文件信息块目录");
        int extensionAt = directory + count * 8;
        int newerCount = U16(word, extensionAt);
        int headerLength = extensionAt + 2 + newerCount * 2;
        if (headerLength > word.Length) throw Invalid("扩展文件信息块");
        if (newerCount > 0 && U16(word, extensionAt + 2) is not (0x00d9 or 0x0101 or 0x010c or 0x0112))
            throw new NotSupportedException("此 DOC 使用超出 Word 97–2003 导入范围的文件信息块。");
        var lengths = new int[11];
        for (int index = 3; index <= 10; index++)
            if (index != 6)
                lengths[index] = BoundedLength(U32(word, longsAt + 2 + index * 4), MaximumCharacters, "子文档容量");
        return new((flags & 0x0200) != 0 ? "1Table" : "0Table", directory, count, headerLength, lengths[3], lengths[4], lengths[5],
            lengths[7], lengths[8], lengths[9], lengths[10], (flags & 1) != 0, U16(word, 8) != 0, (flags & 0x0800) != 0);
    }

    private readonly record struct Piece(int Start, int End, int Offset, int Stride, ImmutableArray<Property> Properties)
    {
        internal int Position(int cp) => Offset + (cp - Start) * Stride;
    }

    private readonly record struct FileInformationBlock(string TableStream, int DirectoryOffset, int DirectoryCount,
        int HeaderLength, int Body, int Footnotes, int Headers, int Comments, int Endnotes,
        int Textboxes, int HeaderTextboxes, bool Template, bool HasAutoText, bool WriteReserved)
    {
        internal int CharacterCount => Body + Footnotes + Headers + Comments + Endnotes + Textboxes + HeaderTextboxes;
    }

    private enum FibEntry
    {
        Styles = 1, Sections = 6, Headers = 11, CharacterFormatting = 12, ParagraphFormatting = 13, Fonts = 15,
        BookmarkNames = 21, BookmarkStarts = 22, BookmarkEnds = 23, Properties = 31, Pieces = 33,
        ListStyles = 73, ListOverrides = 74
    }

    private static ReadOnlyMemory<byte> Slice(ReadOnlyMemory<byte> source, int offset, int length, string part)
    {
        if (offset < 0 || length < 0 || offset > source.Length - length) throw Invalid(part);
        return source.Slice(offset, length);
    }

    private static ushort U16(ReadOnlySpan<byte> bytes, int offset)
    {
        if (offset < 0 || offset > bytes.Length - 2) throw Invalid("短整数");
        return ReadUInt16LittleEndian(bytes[offset..]);
    }

    private static short I16(ReadOnlySpan<byte> bytes, int offset) => unchecked((short)U16(bytes, offset));

    private static uint U32(ReadOnlySpan<byte> bytes, int offset)
    {
        if (offset < 0 || offset > bytes.Length - 4) throw Invalid("长整数");
        return ReadUInt32LittleEndian(bytes[offset..]);
    }

    private static int I32(ReadOnlySpan<byte> bytes, int offset) => unchecked((int)U32(bytes, offset));

    private static int BoundedLength(uint value, int limit, string part) =>
        value <= limit ? (int)value : throw Invalid(part);

    private static InvalidDataException Invalid(string part) => new($"DOC 的{part}无效或超出容量。");
}
