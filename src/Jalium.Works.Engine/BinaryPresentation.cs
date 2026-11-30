using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Jalium.Works.Engine;

internal static partial class BinaryPresentation
{
    private const ushort DocumentContainer = 1000, DocumentAtom = 1001, SlideContainer = 1006, SlideAtom = 1007,
        NotesContainer = 1008, SlidePersistAtom = 1011, MainMasterContainer = 1016, SlideShowInfo = 1017,
        DrawingGroup = 1035, Drawing = 1036, ColorScheme = 2032, TextHeader = 3999, CString = 4026,
        ExternalObjects = 1033, HyperlinkContainer = 4055, HyperlinkAtom = 4051, SlideList = 4080,
        UserEdit = 4085, CurrentUser = 4086, ExternalStorage = 4113, PersistDirectory = 6002;
    private const int MaxPersistedObjects = 65_536;
    private static readonly uint[] DefaultScheme = [0xffffff, 0x000000, 0x808080, 0x000000, 0xdddddd, 0x71844a, 0xa15b27, 0x7d6096];

    internal static (OfficeDocument, DocumentFormat, ImmutableArray<CompatibilityNotice>, bool) Read(byte[] bytes, CancellationToken token)
    {
        var storage = new CompoundFileReader(bytes, token);
        if (storage.Contains("EncryptedPackage") || storage.Contains("EncryptionInfo"))
            throw new NotSupportedException("加密的 Office 容器需要先解密。");
        if (!storage.Contains("PowerPoint Document"))
            throw new NotSupportedException("此 Office 二进制容器不是受支持的 PowerPoint 演示文稿。");
        var presentation = storage.Stream("PowerPoint Document", DocumentStore.MaximumFileBytes) ?? throw PptRecord.Invalid("演示文稿流");
        var user = storage.Stream("Current User", 65_536) ?? throw PptRecord.Invalid("最新保存记录");
        var active = PptRecord.Read(user, 0);
        if (active.Type != CurrentUser || active.Data.Length < 20) throw PptRecord.Invalid("最新保存记录");
        if (active.UInt32(4) == 0xf3d1c4df) throw new NotSupportedException("加密的旧版 PPT 需要先解密。");
        if (active.UInt32(4) != 0xe391c05f || active.UInt16(14) != 0x03f4)
            throw new NotSupportedException("仅支持 PowerPoint 97–2003 系列的二进制演示文稿。");
        var reader = new Reader(storage, presentation, active.UInt32(8), DocumentStore.Digest(bytes), token);
        var result = reader.Read();
        DocumentValidation.Validate(result);
        return (result, DocumentFormat.Ppt, reader.Notices, true);
    }

    private sealed partial class Reader
    {
        private readonly CompoundFileReader _storage;
        private readonly byte[] _stream;
        private readonly string _identity;
        private readonly CancellationToken _token;
        private readonly Dictionary<uint, int> _directory = [];
        private readonly Dictionary<uint, Guid> _slideIds = [];
        private readonly Dictionary<uint, SlideSource> _notes = [];
        private readonly Dictionary<uint, MasterSource> _masters = [];
        private readonly Dictionary<uint, (string Address, string Location)> _links = [];
        private readonly ImmutableArray<CompatibilityNotice>.Builder _notices = ImmutableArray.CreateBuilder<CompatibilityNotice>();
        private readonly HashSet<(string Code, string Location)> _noticeKeys = [];
        private readonly PptRecord _document;
        private readonly ImmutableDictionary<Guid, RasterAsset>.Builder _assets = ImmutableDictionary.CreateBuilder<Guid, RasterAsset>();
        private readonly Dictionary<uint, RasterAsset?> _images = [];
        private PptRecord[] _blipStore = [];
        private byte[]? _pictures;
        private long _imageBytes;
        private LogicalBounds _slideFrame = new(0, 0, 960, 540);

        internal Reader(CompoundFileReader storage, byte[] stream, uint currentEdit, string identity, CancellationToken token)
        {
            (_storage, _stream, _identity, _token) = (storage, stream, identity, token);
            _document = Resolve(ReadDirectory(currentEdit), DocumentContainer);
        }

        internal ImmutableArray<CompatibilityNotice> Notices => _notices.ToImmutable();

        internal PresentationDocument Read()
        {
            var format = _document.Child(DocumentAtom);
            var size = new PresentationPageSize(format.Int32(0) / 8d, format.Int32(4) / 8d);
            if (!size.IsValid) throw PptRecord.Invalid("幻灯片尺寸");
            _slideFrame = new(0, 0, size.Width, size.Height);
            ReadImageStore();
            ReadFontCatalog();
            ReadMediaCatalog();
            ReadLinks();
            foreach (var source in ReadList(2, 2_000))
                if (!_notes.TryAdd(source.Id, source)) throw PptRecord.Invalid("备注标识");
            var pages = ReadList(0, 2_000);
            if (pages.IsEmpty) throw PptRecord.Invalid("幻灯片列表");
            foreach (var page in pages)
                if (!_slideIds.TryAdd(page.Id, Identity("slide", page.Id))) throw PptRecord.Invalid("幻灯片标识");
            ReadMasters(ReadList(1, 128));
            var slides = ImmutableArray.CreateBuilder<Slide>(pages.Length);
            foreach (var item in pages)
            {
                _token.ThrowIfCancellationRequested();
                string location = $"幻灯片 {slides.Count + 1}";
                var page = Resolve(item.PersistId, SlideContainer);
                var atom = page.Child(SlideAtom);
                uint masterId = atom.UInt32(12), notesId = atom.UInt32(16);
                ushort flags = atom.UInt16(20);
                var master = _masters.GetValueOrDefault(masterId);
                if (masterId != 0 && master is null)
                    Loss("PPT-BINARY-MASTER", location, "原文件中的母版关系缺失，另存将保留当前画布上的对象。");
                var palette = (flags & 2) != 0 && master is not null ? master.Palette : Scheme(page, master?.Palette);
                var drawing = new DrawingContext(location, palette, ReadOutline(item.Text), master);
                var items = ReadDrawing(page, drawing, $"slide:{item.Id}");
                if (items.IsEmpty && !drawing.Outline.IsEmpty)
                    items = RecoverOutline(drawing, item.Id);
                var background = (flags & 4) != 0 && master is not null ? null : ReadBackground(page, drawing);
                string notes = ReadSpeakerNotes(notesId, item.Id, location);
                var show = page.Child(SlideShowInfo);
                if (HasUnsupportedAnimation(page))
                    Loss("PPT-BINARY-ANIMATION", location, "此页的对象动画或触发序列仅随原始 PPT 保留。");
                slides.Add(new Slide(_slideIds[item.Id], background ?? master?.Background ?? Color(palette[0]), items, notes,
                    show.Type != 0 && (show.UInt16(10) & 4) != 0)
                {
                    Design = master is null ? null : new SlideDesignBinding(master.LayoutId, background is null ? null : new SlidePaint(background),
                        ShowMasterArtwork: (flags & 1) != 0),
                    Transition = ReadTransition(show, location)
                });
            }

            var all = slides.MoveToImmutable();
            var design = BuildDesign();
            if (design is not null) all = new SlideDesignProjection(design).Resolve(all, size.Width);
            var project = ReadVba();
            if (_storage.Contains("\u0005DigitalSignature") || _storage.Contains("_xmlsignatures"))
                Loss("PPT-BINARY-SIGNATURE", "文档签名", "转换副本会移除源文件的签名。");
            return new PresentationDocument(StableIds.From("legacy-ppt", _identity), all, size.Width, size.Height)
            {
                Design = design, Assets = _assets.ToImmutable(), MediaAssets = _media.ToImmutable(), VbaProject = project
            };
        }

        private uint ReadDirectory(uint first)
        {
            uint doc = 0;
            uint offset = first;
            for (int edits = 0; offset != 0; edits++)
            {
                _token.ThrowIfCancellationRequested();
                if (edits == 1_024) throw PptRecord.Invalid("保存记录链超出预算");
                var edit = At(offset);
                if (edit.Type != UserEdit || edit.Data.Length is not (28 or 32)) throw PptRecord.Invalid("保存记录");
                if (edit.Data.Length == 32 && edit.UInt32(28) != 0)
                    throw new NotSupportedException("加密的旧版 PPT 需要先解密。");
                if (edits == 0) doc = edit.UInt32(16);
                uint previous = edit.UInt32(8), persist = edit.UInt32(12);
                if (previous >= offset || persist <= previous && previous != 0 || persist >= offset)
                    throw PptRecord.Invalid("保存记录顺序");
                var directory = At(persist);
                if (directory.Type != PersistDirectory || directory.Data.Length % 4 != 0)
                    throw PptRecord.Invalid("活动对象目录");
                var listed = new HashSet<uint>();
                for (int index = 0; index < directory.Data.Length;)
                {
                    _token.ThrowIfCancellationRequested();
                    uint header = directory.UInt32(index);
                    index += 4;
                    uint id = header & 0x000f_ffff, count = header >> 20;
                    if (id == 0 || count == 0 || id + count > 0x000f_ffff || count > (directory.Data.Length - index) / 4 ||
                        listed.Count + count > MaxPersistedObjects)
                        throw PptRecord.Invalid("活动对象范围");
                    for (uint entry = 0; entry < count; entry++)
                    {
                        uint position = directory.UInt32(index);
                        index += 4;
                        if (position >= persist || position > _stream.Length - PptRecord.HeaderSize || !listed.Add(id + entry))
                            throw PptRecord.Invalid("活动对象位置");
                        // The newest save's definitions take precedence over older revisions.
                        _directory.TryAdd(id + entry, (int)position);
                    }
                }
                if (_directory.Count > MaxPersistedObjects) throw PptRecord.Invalid("活动对象数量");
                offset = previous;
            }
            return doc;
        }

        private ImmutableArray<SlideSource> ReadList(ushort instance, int maximum)
        {
            var list = _document.Children.FirstOrDefault(item => item.Type == SlideList && item.Instance == instance);
            var items = ImmutableArray.CreateBuilder<SlideSource>();
            var text = ImmutableArray.CreateBuilder<PptRecord>();
            PptRecord last = default;
            foreach (var entry in list.Children)
            {
                _token.ThrowIfCancellationRequested();
                if (entry.Type != SlidePersistAtom)
                {
                    if (text.Count >= 10_000) throw PptRecord.Invalid("列表文字数量");
                    text.Add(entry);
                    continue;
                }
                Add();
                last = entry;
                text.Clear();
            }
            Add();
            return items.ToImmutable();

            void Add()
            {
                if (last.Type == 0) return;
                if (items.Count == maximum || last.UInt32(0) == 0 || last.UInt32(12) == 0)
                    throw PptRecord.Invalid("演示列表标识或数量");
                items.Add(new(last.UInt32(12), last.UInt32(0), text.ToImmutable()));
            }
        }

        private PptRecord At(uint offset)
        {
            if (offset > int.MaxValue) throw PptRecord.Invalid("记录位置");
            return PptRecord.Read(_stream, (int)offset);
        }

        private PptRecord Resolve(uint id, ushort type, ushort alternate = 0)
        {
            if (!_directory.TryGetValue(id, out int offset)) throw PptRecord.Invalid("活动对象引用");
            var record = PptRecord.Read(_stream, offset);
            if (record.Type != type && (alternate == 0 || record.Type != alternate)) throw PptRecord.Invalid("活动对象类型");
            return record;
        }

        private void ReadLinks()
        {
            foreach (var link in _document.Child(ExternalObjects).Children.Where(record => record.Type == HyperlinkContainer))
            {
                var identifier = link.Child(HyperlinkAtom);
                if (identifier.Type == 0) continue;
                var strings = link.Children.Where(word => word.Type == CString).ToArray();
                string address = Unicode(strings.FirstOrDefault(word => word.Instance == 1).Data);
                string location = Unicode(strings.FirstOrDefault(word => word.Instance == 2).Data);
                if (_links.Count == 16_384 || !_links.TryAdd(identifier.UInt32(0), (address, location)))
                    Loss("PPT-BINARY-LINK", "超链接", "部分重复或超出容量的跳转目标仅随原件保留。");
            }
            if (_document.Child(ExternalObjects).Children.Any(item => item.Type is not (1034 or HyperlinkContainer or EmbeddedWave)))
                Loss("PPT-BINARY-EMBEDDED", "嵌入内容", "外部对象、链接媒体或嵌入文档将使用可用的静态预览。");
        }

        private PresentationVbaProject? ReadVba()
        {
            const ushort List = 2000, VbaContainer = 1023, VbaAtom = 1024;
            var reference = _document.Child(List).Child(VbaContainer).Child(VbaAtom);
            if (reference.Type == 0 || reference.UInt32(0) == 0) return null;
            try
            {
                var storage = Resolve(reference.UInt32(0), ExternalStorage);
                byte[] data;
                if (storage.Instance == 0 && storage.Data.Length <= PresentationVbaProject.MaximumBytes)
                    data = storage.Data.ToArray();
                else if (storage.Instance == 1 && storage.UInt32(0) is > 0 and <= PresentationVbaProject.MaximumBytes and var size)
                {
                    using var packed = new MemoryStream(storage.Data.Slice(4).ToArray(), writable: false);
                    using var reader = new ZLibStream(packed, CompressionMode.Decompress);
                    data = GC.AllocateUninitializedArray<byte>((int)size);
                    reader.ReadExactly(data);
                    if (reader.ReadByte() != -1) throw PptRecord.Invalid("VBA 项目容量");
                }
                else throw PptRecord.Invalid("VBA 项目容器");
                if (!new CompoundFileReader(data, _token).Contains("VBA")) throw PptRecord.Invalid("VBA 项目内容");
                return new(System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray(data));
            }
            catch (Exception error) when (error is IOException or InvalidDataException)
            {
                Loss("PPT-BINARY-VBA", "VBA 项目", "旧版 PPT 的 VBA 存储无法转换，仅随原件保留。");
                return null;
            }
        }

        private void Loss(string code, string location, string message)
        {
            if (_noticeKeys.Add((code, location))) _notices.Add(new(code, location, CompatibilityImpact.PotentialLoss, message));
        }

        private Guid Identity(string kind, uint id) => StableIds.From(_identity, kind + ":" + id.ToString(CultureInfo.InvariantCulture));
    }

    private static uint[] Scheme(PptRecord slide, uint[]? inherited = null)
    {
        var scheme = slide.Children.LastOrDefault(record => record.Type == ColorScheme && record.Instance == 1);
        return scheme.Type == 0 ? inherited ?? DefaultScheme : Enumerable.Range(0, 8).Select(i => scheme.UInt32(i * 4)).ToArray();
    }

    private static string Unicode(ReadOnlyMemory<byte> data)
    {
        if (data.Length % 2 != 0 || data.Length > 256 * 1024) throw PptRecord.Invalid("Unicode 文字长度");
        return Encoding.Unicode.GetString(data.Span).TrimEnd('\0');
    }

    private static string Color(uint raw) => $"#{raw & 255:X2}{(raw >> 8) & 255:X2}{(raw >> 16) & 255:X2}";
    private sealed record SlideSource(uint Id, uint PersistId, ImmutableArray<PptRecord> Text);
}
