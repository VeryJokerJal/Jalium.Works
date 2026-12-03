using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using static Jalium.Works.Engine.Biff;

namespace Jalium.Works.Engine;

internal static partial class BinaryWorkbook
{
    private sealed partial class Reader
    {
        private readonly List<BiffRecord> _fonts = [], _formats = [];
        private readonly Dictionary<int, string> _numberFormats = [];
        private readonly Dictionary<(int Index, int Part), WorksheetCellColor> _extendedColors = [];
        private readonly Dictionary<int, int> _extendedIndents = [];
        private string[]? _palette;
        private ImmutableArray<string> _themeColors = [];
        private CellStyle[] _cellStyles = [];
        private WorkbookGridFont? _gridFont;
        private WorkbookCellPalette? _cellPalette;

        private void AddFont(BiffRecord record)
        {
            if (_fonts.Count >= 1024 || record.Data.Length < 16) throw Invalid("字体目录");
            _fonts.Add(record);
        }

        private void AddFormat(BiffRecord record)
        {
            if (_formats.Count >= 4050 || record.Data.Length != 20) throw Invalid("单元格样式目录");
            _formats.Add(record);
        }

        private void AddNumberFormat(BiffRecord record)
        {
            if (_numberFormats.Count >= 4096) throw Invalid("数字格式目录");
            int id = record.U16(0), length = record.U16(2);
            string code = Unicode(record.Data.Span, 5, length, (record.Byte(4) & 1) != 0);
            if (WorksheetNumberFormatting.IsStoredCode(code)) _numberFormats[id] = code;
            else Loss("XLS-BIFF-NUMBER-FORMAT", "数字格式", "无法映射的数字格式使用通用显示。");
        }

        private void ReadPalette(BiffRecord record)
        {
            int count = record.U16(0);
            if (count > 56 || record.Data.Length != 2 + count * 4) throw Invalid("调色板");
            _palette = WorkbookCellPalette.DefaultIndexed.Select(color => "#" + color).ToArray();
            var data = record.Data.Span;
            for (int index = 0; index < count; index++)
            {
                var color = data.Slice(2 + index * 4, 3);
                _palette[index + 8] = "#" + Convert.ToHexString(color);
            }
        }

        private string? Color(int index)
        {
            if (index < 0 || index >= WorkbookCellPalette.DefaultIndexed.Length) return null;
            return _palette?[index] ?? "#" + WorkbookCellPalette.DefaultIndexed[index];
        }

        private WorksheetCellColor? ReferenceColor(int index) =>
            Color(index) is { } rgb ? new(WorksheetColorSource.Rgb, rgb) : null;

        private void ReadExtendedFormat(BiffRecord record)
        {
            var data = record.Data.Span;
            int style = record.U16(14), count = record.U16(18), offset = 20;
            if (style >= _formats.Count) throw Invalid("扩展样式索引");
            for (int index = 0; index < count; index++)
            {
                int type = U16(data, offset), length = U16(data, offset + 2);
                var part = Slice(data, offset + 4, length - 4);
                switch (type)
                {
                    case 4: case 5: case >= 7 and <= 11: case 13:
                        if (ReadColor(part) is { } color) _extendedColors[(style, type)] = color;
                        break;
                    case 6:
                        Loss("XLS-BIFF-CELL-STYLE", "单元格格式", "渐变填充使用旧版底色，完整效果随原文件保留。");
                        break;
                    case 15:
                        _extendedIndents[style] = U16(part, 0);
                        break;
                }
                offset += length;
            }
        }

        private static WorksheetCellColor? ReadColor(ReadOnlySpan<byte> part)
        {
            double tint = Math.Clamp(unchecked((short)U16(part, 2)) / 32767d, -1, 1);
            uint value = U32(part, 4);
            return U16(part, 0) switch
            {
                0 => new(WorksheetColorSource.Automatic, Tint: tint),
                1 when value <= 65 => new(WorksheetColorSource.Indexed, Index: (int)value, Tint: tint),
                2 => new(WorksheetColorSource.Rgb, "#" + Convert.ToHexString(Slice(part, 4, 3)), Tint: tint),
                3 when value < 12 => new(WorksheetColorSource.Theme, Index: (int)(value < 4 ? value ^ 1U : value), Tint: tint),
                _ => null
            };
        }

        private void ReadTheme(BiffRecord record, ref int cursor)
        {
            const int budget = 2 * 1024 * 1024;
            int version = (int)record.U32(12);
            using var bytes = new MemoryStream();
            bytes.Write(record.Data.Span[16..]);
            while (cursor <= _stream.Length - 4 && U16(_stream.Span, cursor) == 0x087f)
            {
                _token.ThrowIfCancellationRequested();
                var continuation = Record(_stream, cursor);
                cursor = continuation.Next;
                if (bytes.Length <= budget) bytes.Write(Slice(continuation.Data.Span, 12, continuation.Data.Length - 12));
            }
            if (version != 0 && bytes.Length == 0) return;
            if (bytes.Length is > 0 and <= budget)
            {
                bytes.Position = 0;
                try
                {
                    using var archive = new ZipArchive(bytes, ZipArchiveMode.Read);
                    var entry = archive.Entries.FirstOrDefault(item => item.FullName.EndsWith("/theme1.xml", StringComparison.OrdinalIgnoreCase));
                    if (entry is { Length: > 0 and <= budget })
                    {
                        using var source = entry.Open();
                        using var xml = XmlReader.Create(source, new XmlReaderSettings
                        {
                            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = budget
                        });
                        _themeColors = OpenXmlFormat.WorkbookThemeColors(XElement.Load(xml));
                        if (!_themeColors.IsEmpty) return;
                    }
                }
                catch (Exception error) when (error is InvalidDataException or XmlException) { }
            }
            Loss("XLS-BIFF-THEME", "工作簿主题", "旧式主题颜色使用默认调色板，完整主题随原文件保留。");
        }

        private void ReadStyles()
        {
            if (_fonts.Count != 0)
            {
                var first = ReadFont(0);
                if (first.Family is not null && first.PointSize.HasValue) _gridFont = new(first.Family, first.PointSize.Value);
            }
            if (_palette is not null || !_themeColors.IsEmpty) _cellPalette = new(_themeColors, _palette?.ToImmutableArray() ?? []);
            _cellStyles = _formats.Select(ReadCellStyle).ToArray();
        }

        private CellStyle? Style(int index)
        {
            if (_cellStyles.Length == 0 && index == 0) return null;
            if ((uint)index >= _cellStyles.Length) throw Invalid("单元格样式引用");
            return _cellStyles[index];
        }

        private CellStyle ReadCellStyle(BiffRecord format, int styleIndex)
        {
            int flags = format.U16(4), parentIndex = flags >> 4;
            if ((flags & 4) != 0 || parentIndex >= _formats.Count || (_formats[parentIndex].U16(4) & 4) == 0)
                parentIndex = styleIndex;
            int overrides = format.Byte(9);
            int Owner(int mask) => (overrides & mask) != 0 ? styleIndex : parentIndex;
            BiffRecord Part(int mask) => _formats[Owner(mask)];
            WorksheetCellColor? Extended(int mask, int type, WorksheetCellColor? fallback) =>
                _extendedColors.GetValueOrDefault((styleIndex, type)) ?? _extendedColors.GetValueOrDefault((Owner(mask), type)) ?? fallback;
            var palette = _cellPalette ?? WorkbookCellPalette.Default;
            var font = ReadFont(Part(8).U16(0));
            var textColor = Extended(8, 13, null);
            string? foreground = textColor is null ? font.Color : textColor.Source == WorksheetColorSource.Automatic ? null : palette.Resolve(textColor);
            var alignment = Part(16);
            var align = alignment.Byte(6);
            int rotation = alignment.Byte(7);
            var indent = alignment.Byte(8);
            var protection = Part(128).U16(4);
            var shading = Part(64);
            int fillPattern = (int)(shading.U32(14) >> 26);
            int fillColors = shading.U16(18);
            if (fillPattern > (int)WorksheetFillPattern.Gray0625)
                Loss("XLS-BIFF-CELL-STYLE", "单元格格式", "部分旧式填充效果随源文件保留。");
            var pattern = fillPattern is > 0 and <= (int)WorksheetFillPattern.Gray0625
                ? new WorksheetPatternFill((WorksheetFillPattern)fillPattern,
                    Extended(64, 4, ReferenceColor(fillColors & 127)), Extended(64, 5, ReferenceColor((fillColors >> 7) & 127))) : null;
            var style = new CellStyle(font.Bold, foreground,
                pattern is { Pattern: WorksheetFillPattern.Solid, Foreground: { } fill } ? palette.Resolve(fill, "#FFFFFF") : null, Italic: font.Italic)
            {
                FontFamily = font.Family, PointSize = font.PointSize, FontDetails = font.Details,
                HorizontalAlignment = (CellHorizontalAlignment)(align & 7),
                VerticalAlignment = ((align >> 4) & 7) switch
                {
                    0 => CellVerticalAlignment.Top, 1 => CellVerticalAlignment.Center, 3 => CellVerticalAlignment.Justify,
                    4 => CellVerticalAlignment.Distributed, _ => CellVerticalAlignment.Bottom
                },
                WrapText = (align & 8) != 0, ShrinkToFit = (indent & 16) != 0,
                Indent = Math.Min(15, _extendedIndents.GetValueOrDefault(styleIndex, indent & 15)),
                TextRotation = rotation switch { <= 90 or 255 => rotation, <= 180 => 90 - rotation, _ => 0 },
                Locked = (protection & 1) == 0 ? false : null,
                HiddenFormula = (protection & 2) != 0,
                Borders = ReadBorders(Part(32), (type, index) => Extended(32, type, ReferenceColor(index))),
                PatternFill = pattern is { Pattern: WorksheetFillPattern.Solid } ? null : pattern
            };
            int number = Part(4).U16(2);
            if (_numberFormats.TryGetValue(number, out var code)) return WorksheetNumberFormatting.ApplyCode(style, code);
            if (number is > 0 and < 164)
                return style with { BuiltInNumberFormatId = number,
                    NumberFormat = WorksheetNumberFormatting.Category(WorksheetNumberFormatting.BuiltInCode(number)) };
            return style;
        }

        private static WorksheetCellBorders? ReadBorders(BiffRecord format, Func<int, int, WorksheetCellColor?> colorFor)
        {
            uint outlines = format.U32(10), extra = format.U32(14);
            int diagonalFlags = (int)(outlines >> 30);
            var diagonal = diagonalFlags != 0 ? Border((extra >> 21) & 15, (extra >> 14) & 127, 11) : null;
            var result = new WorksheetCellBorders(
                Border(outlines & 15, (outlines >> 16) & 127, 9), Border((outlines >> 8) & 15, extra & 127, 7),
                Border((outlines >> 4) & 15, (outlines >> 23) & 127, 10), Border((outlines >> 12) & 15, (extra >> 7) & 127, 8),
                diagonal, diagonal is not null && (diagonalFlags & 2) != 0, diagonal is not null && (diagonalFlags & 1) != 0);
            return result.IsEmpty ? null : result;

            WorksheetCellBorder? Border(uint line, uint color, int type) => line is >= 1 and <= 13
                ? new((WorksheetBorderLine)(line - 1), colorFor(type, (int)color)) : null;
        }

        private LegacyFont ReadFont(int index)
        {
            int slot = index >= 5 ? index - 1 : index;
            if (index == 4 || (uint)slot >= _fonts.Count) return default;
            var font = _fonts[slot];
            var flags = font.U16(2);
            string family = ShortString(font.Data.Span, 14);
            double height = font.U16(0) / 20d;
            var underline = font.Byte(10) switch
            {
                1 => WorksheetUnderline.Single, 2 => WorksheetUnderline.Double, 0x21 => WorksheetUnderline.SingleAccounting,
                0x22 => WorksheetUnderline.DoubleAccounting, _ => WorksheetUnderline.None
            };
            var baseline = font.U16(8) switch
            {
                1 => WorksheetFontBaseline.Superscript, 2 => WorksheetFontBaseline.Subscript, _ => WorksheetFontBaseline.Baseline
            };
            var details = new WorksheetFontDetails(underline, (flags & 8) != 0, baseline);
            return new(TextStyleResolver.ValidName(family) ? family : null, height is >= 1 and <= 409 ? height : null,
                font.U16(6) >= 700, (flags & 2) != 0, Color(font.U16(4)), details.IsDefault ? null : details);
        }

        private readonly record struct LegacyFont(string? Family, double? PointSize, bool Bold,
            bool Italic, string? Color, WorksheetFontDetails? Details);
    }
}
