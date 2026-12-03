using System.Collections.Immutable;
using static Jalium.Works.Engine.Biff;

namespace Jalium.Works.Engine;

internal static partial class BinaryWorkbook
{
    internal static (OfficeDocument, DocumentFormat, ImmutableArray<CompatibilityNotice>, bool) Read(
        CompoundFileReader storage, string identity, CancellationToken token)
    {
        var stream = storage.Stream("Workbook", DocumentStore.MaximumFileBytes) ??
            storage.Stream("Book", DocumentStore.MaximumFileBytes) ?? throw Invalid("工作簿流");
        var reader = new Reader(stream, identity, token);
        var workbook = reader.Read();
        if (storage.Contains("_VBA_PROJECT_CUR") || storage.Contains("VBA") || storage.Contains("ObjectPool"))
            reader.Loss("XLS-BIFF-EMBEDDED", "工作簿", "旧式宏与嵌入对象随原文件保留。");
        if (storage.Contains("\u0005SummaryInformation") || storage.Contains("\u0005DocumentSummaryInformation"))
            reader.Loss("XLS-BIFF-PROPERTIES", "文件属性", "旧版文件属性随原文件保留。");
        DocumentValidation.Validate(workbook);
        return (workbook, reader.Template ? DocumentFormat.Xlt : DocumentFormat.Xls, reader.Notices, true);
    }

    private sealed partial class Reader(ReadOnlyMemory<byte> stream, string identity, CancellationToken token)
    {
        private readonly ReadOnlyMemory<byte> _stream = stream;
        private readonly CancellationToken _token = token;
        private readonly List<SheetEntry> _sheetEntries = [];
        private readonly ImmutableArray<CompatibilityNotice>.Builder _notices = ImmutableArray.CreateBuilder<CompatibilityNotice>();
        private readonly HashSet<string> _reported = new(StringComparer.Ordinal);
        private string[] _strings = [];
        private WorkbookDateSystem _dateSystem;
        private int _activeTab, _totalCells, _windowCount;
        private bool _hasSharedStrings, _lockedStructure, _lockedWindows;
        private ushort _bookPassword;
        internal bool Template { get; private set; }
        internal ImmutableArray<CompatibilityNotice> Notices => _notices.ToImmutable();

        internal void Loss(string code, string location, string message)
        {
            if (_reported.Add(code)) _notices.Add(new(code, location, CompatibilityImpact.PotentialLoss, message));
        }

        private Guid Id(string kind, int index) => StableIds.From(identity, $"xls:{kind}:{index}");

        internal WorkbookDocument Read()
        {
            ReadGlobals();
            ReadStyles();
            var names = ReadDefinedNames();
            var sheets = ImmutableArray.CreateBuilder<Worksheet>();
            var storedTabs = ImmutableArray.CreateBuilder<Guid>();
            Guid? active = null;
            foreach (var (entry, index) in _sheetEntries.Select((entry, index) => (entry, index)))
            {
                if (entry.Type != 0)
                {
                    Loss("XLS-BIFF-SHEET", entry.Name, "旧版图表、对话框或宏工作表随原文件保留。");
                    continue;
                }
                if (ReadWorksheet(entry, index + 1) is not { } sheet) continue;
                sheets.Add(sheet);
                if (sheet.IsVisible && index == _activeTab) active = sheet.Id;
                if (sheet.IsVisible && entry.Selected) storedTabs.Add(sheet.Id);
            }
            if (sheets.Count == 0) throw new NotSupportedException("此 XLS 没有受支持的普通工作表。");
            if (!sheets.Any(sheet => sheet.IsVisible))
            {
                sheets[0] = sheets[0] with { Visibility = WorksheetVisibility.Visible };
                Loss("XLS-BIFF-VISIBILITY", "工作表", "可导入工作表均隐藏，第一张已显示。");
            }
            var activeId = active ?? sheets.First(sheet => sheet.IsVisible).Id;
            if (!storedTabs.Contains(activeId)) storedTabs.Insert(0, activeId);
            var imported = sheets.ToImmutable();
            var includedIds = imported.Select(sheet => sheet.Id).ToHashSet();
            return new WorkbookDocument(Id("book", 0), imported)
            {
                DateSystem = _dateSystem, LegacyImplicitIntersection = true, GridFont = _gridFont, CellPalette = _cellPalette,
                DefinedNames = [.. names.Where(name => name.WorksheetId is null || includedIds.Contains(name.WorksheetId.Value))],
                TabSelection = new WorksheetTabSelection(activeId, storedTabs.ToImmutable()),
                PrimaryWindowId = Id("window", 0),
                Protection = _lockedStructure || _lockedWindows ? new(ProtectionKey(_bookPassword), _lockedStructure, _lockedWindows) : null
            };
        }

        private void ReadGlobals()
        {
            var beginning = Record(_stream, 0);
            if (beginning.Type != Bof || beginning.U16(0) != 0x0600 || beginning.U16(2) != 5)
                throw new NotSupportedException("支持 Excel 97–2003 的 BIFF8 工作簿。");

            int cursor = beginning.Next;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var offsets = new HashSet<int>();
            for (;;)
            {
                _token.ThrowIfCancellationRequested();
                var record = Record(_stream, cursor);
                cursor = record.Next;
                if (record.Type == Eof) break;
                switch (record.Type)
                {
                    case 0x002f: throw new NotSupportedException("加密的 XLS 文件需要先在源编辑器中解密。");
                    case 0x0060: Template = true; break;
                    case 0x0022: _dateSystem = record.U16(0) == 1 ? WorkbookDateSystem.Excel1904 : WorkbookDateSystem.Excel1900; break;
                    case 0x003d:
                        if (_windowCount++ == 0) _activeTab = record.U16(10);
                        else Loss("XLS-BIFF-WINDOWS", "工作簿", "当前工作簿视图已导入，其他旧式窗口视图随原文件保留。");
                        break;
                    case 0x0012: _lockedStructure = record.U16(0) != 0; break;
                    case 0x0013: _bookPassword = record.U16(0); break;
                    case 0x0019: _lockedWindows = record.U16(0) != 0; break;
                    case 0x0085:
                        string name = ShortString(record.Data.Span, 6);
                        uint offset = record.U32(0);
                        if (_sheetEntries.Count >= WorksheetManagement.MaximumSheets || !WorksheetManagement.ValidName(name) ||
                            !names.Add(name) || offset >= _stream.Length || !offsets.Add((int)offset))
                            throw Invalid("工作表目录");
                        var visible = (record.Byte(4) & 3) switch
                        {
                            1 => WorksheetVisibility.Hidden, 2 => WorksheetVisibility.VeryHidden, _ => WorksheetVisibility.Visible
                        };
                        _sheetEntries.Add(new(Id("sheet", _sheetEntries.Count), name, (int)offset, record.Byte(5), visible));
                        break;
                    case 0x00fc:
                        if (_hasSharedStrings) throw Invalid("共享字符串目录");
                        _hasSharedStrings = true;
                        ReadSharedStrings(record, ref cursor);
                        break;
                    case 0x0031: AddFont(record); break;
                    case 0x041e: AddNumberFormat(record); break;
                    case 0x00e0: AddFormat(record); break;
                    case 0x0092: ReadPalette(record); break;
                    case 0x087d: ReadExtendedFormat(record); break;
                    case 0x0896: ReadTheme(record, ref cursor); break;
                    case 0x0018: AddName(record); break;
                    case 0x01ae: AddSupBook(record); break;
                    case 0x0017: AddSheetReferences(record, ref cursor); break;
                    case 0x0086: case 0x005b:
                        Loss("XLS-BIFF-FILE-PROTECTION", "工作簿", "旧式写保护保留在原文件中。");
                        break;
                    case 0x00d3:
                        Loss("XLS-BIFF-EMBEDDED", "工作簿", "旧式宏、缓存或嵌入对象随原文件保留。");
                        break;
                }
            }
            if (_sheetEntries.Count == 0 || _sheetEntries.Any(sheet => sheet.Offset < cursor)) throw Invalid("工作表目录");
        }

        private void ReadSharedStrings(BiffRecord record, ref int cursor)
        {
            uint total = record.U32(0), unique = record.U32(4);
            if (unique > DocumentValidation.MaximumCells || unique > total) throw Invalid("共享字符串数量");
            var strings = new BiffStringReader(Continued(record, ref cursor), 8);
            _strings = new string[(int)unique];
            long characters = 0;
            for (int i = 0; i < _strings.Length; i++)
            {
                if ((i & 255) == 0) _token.ThrowIfCancellationRequested();
                string text = strings.RichString(out bool formatting);
                if ((characters += text.Length) > DocumentStore.MaximumFileBytes / 2) throw Invalid("共享字符串总量");
                if (formatting) Loss("XLS-BIFF-RICH-TEXT", "共享字符串", "单元格内部富文本保留文字内容，字符级格式随源文件保留。");
                _strings[i] = text;
            }
        }

        private List<ReadOnlyMemory<byte>> Continued(BiffRecord first, ref int cursor, int? boundary = null)
        {
            var payloads = new List<ReadOnlyMemory<byte>> { first.Data };
            var bytes = boundary is { } end ? _stream[..end] : _stream;
            while (cursor <= bytes.Length - 4 && U16(bytes.Span, cursor) == Continue)
            {
                var record = Record(bytes, cursor);
                payloads.Add(record.Data);
                cursor = record.Next;
                if ((payloads.Count & 255) == 0) _token.ThrowIfCancellationRequested();
            }
            return payloads;
        }

        private sealed record SheetEntry(Guid Id, string Name, int Offset, byte Type, WorksheetVisibility Visibility)
        {
            internal bool Selected { get; set; }
        }
    }
}
