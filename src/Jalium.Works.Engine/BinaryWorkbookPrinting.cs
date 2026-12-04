using System.Collections.Immutable;
using System.Text;
using System.Xml;
using static Jalium.Works.Engine.Biff;

namespace Jalium.Works.Engine;

internal static partial class BinaryWorkbook
{
    private sealed partial class Reader
    {
        private readonly List<LegacyPrintName> _printNames = [];

        private sealed record LegacyPrintName(int Scope, bool Area, ReadOnlyMemory<byte> Tokens);

        private List<CellRange>? PrintRanges(ReadOnlySpan<byte> tokens, SheetEntry sheet)
        {
            var ranges = new List<CellRange>(2);
            int cursor = 0, depth = 0;
            while (cursor < tokens.Length)
            {
                int code = tokens[cursor++];
                if (code >= 0x20) code = (code & 31) | 0x20;
                switch (code)
                {
                    case 0x29: cursor += 2; break;
                    case 0x19 when Byte(tokens, cursor) is 0x40 or 0x41: cursor += 3; break;
                    case 0x15: break;
                    case 0x10:
                        if (depth < 2) return null;
                        depth--;
                        break;
                    case 0x3a: case 0x3b:
                        var target = SheetReference(U16(tokens, cursor));
                        if (!string.Equals(target, sheet.Name, StringComparison.OrdinalIgnoreCase)) return null;
                        cursor += 2;
                        int top = U16(tokens, cursor), bottom = code == 0x3b ? U16(tokens, cursor + 2) : top;
                        int left = U16(tokens, cursor + (code == 0x3b ? 4 : 2));
                        int right = code == 0x3b ? U16(tokens, cursor + 6) : left;
                        if ((left | right) >= ColumnLimit || bottom < top || right < left) return null;
                        ranges.Add(new(new(top, left), new(bottom, right)));
                        depth++;
                        cursor += code == 0x3b ? 8 : 4;
                        break;
                    default: return null;
                }
            }
            return cursor == tokens.Length && depth == 1 ? ranges : null;
        }

        private sealed partial class SheetBuilder
        {
            private WorksheetPrintSettings _printing = new();
            private WorksheetPageBands _bands = new();
            private bool _hasPrintSetup;
            private int? _nativePaperCode;
            private WorksheetPaperDimensions? _devicePaper;

            private void ReadPrinting(BiffRecord record)
            {
                var margins = _printing.Margins;
                switch (record.Type)
                {
                    case 0x0014: _bands = _bands with { Header = ReadBand(record.Data.Span, 0) }; break;
                    case 0x0015: _bands = _bands with { Footer = ReadBand(record.Data.Span, 0) }; break;
                    case 0x001a: _printing = _printing with { ManualColumnBreaks = ReadBreaks(record, rows: false) }; break;
                    case 0x001b: _printing = _printing with { ManualRowBreaks = ReadBreaks(record, rows: true) }; break;
                    case 0x0026: _printing = _printing with { Margins = margins with { Left = Margin(record, 0, margins.Left) } }; break;
                    case 0x0027: _printing = _printing with { Margins = margins with { Right = Margin(record, 0, margins.Right) } }; break;
                    case 0x0028: _printing = _printing with { Margins = margins with { Top = Margin(record, 0, margins.Top) } }; break;
                    case 0x0029: _printing = _printing with { Margins = margins with { Bottom = Margin(record, 0, margins.Bottom) } }; break;
                    case 0x002a: _printing = _printing with { PrintHeadings = record.U16(0) != 0 }; break;
                    case 0x002b: _printing = _printing with { PrintGridLines = record.U16(0) != 0 }; break;
                    case 0x004d:
                        if (record.Data.Length >= 2) _devicePaper = WorksheetPrinterSettings.ReadCustomPaper(record.Data.Span[2..]);
                        break;
                    case 0x0081: _printing = _printing with { FitToPages = (record.U16(0) & 0x0100) != 0 }; break;
                    case 0x0083: _printing = _printing with { CenterHorizontally = record.U16(0) != 0 }; break;
                    case 0x0084: _printing = _printing with { CenterVertically = record.U16(0) != 0 }; break;
                    case 0x00a1: ReadPageSetup(record); break;
                    case 0x089c: ReadBandVariants(record); break;
                }
            }

            private ImmutableArray<int> ReadBreaks(BiffRecord record, bool rows)
            {
                int length = record.Data.Length;
                int count = length >= 2 ? record.U16(0) : 0;
                bool invalid = length != 2 + count * 6 || count > WorksheetPrintSettings.MaximumManualBreaks;
                int limit = rows ? RowLimit : ColumnLimit;
                int crossLimit = rows ? ColumnLimit : RowLimit;
                var result = new SortedSet<int>(rows ? _printing.ManualRowBreaks : _printing.ManualColumnBreaks);
                for (int i = 0; i < count && 8 + i * 6 <= length && result.Count < WorksheetPrintSettings.MaximumManualBreaks; i++)
                {
                    int offset = 2 + i * 6;
                    int index = record.U16(offset), first = record.U16(offset + 2), last = record.U16(offset + 4);
                    if (index > 0 && index < limit && first <= last && last < crossLimit) result.Add(index);
                    else invalid = true;
                }
                if (invalid) Loss("XLS-BIFF-PAGE-BREAKS", "部分旧格式分页记录超出工作表范围，随源文件保留。");
                return [.. result];
            }

            private void ReadPageSetup(BiffRecord record)
            {
                _hasPrintSetup = true;
                int flags = record.U16(10), size = record.U16(0);
                bool defaultPrinter = (flags & 4) != 0;
                _nativePaperCode = defaultPrinter ? null : size;
                int first = unchecked((short)record.U16(4));
                _printing = _printing with
                {
                    Paper = defaultPrinter ? WorksheetPaperSize.A4 : size switch
                    {
                        1 => WorksheetPaperSize.Letter, 5 => WorksheetPaperSize.Legal, 8 => WorksheetPaperSize.A3,
                        11 => WorksheetPaperSize.A5, _ => WorksheetPaperSize.A4
                    },
                    Orientation = !defaultPrinter && (flags & 66) == 0 ? WorksheetPageOrientation.Landscape : WorksheetPageOrientation.Portrait,
                    PageOrder = (flags & 1) != 0 ? WorksheetPageOrder.OverThenDown : WorksheetPageOrder.DownThenOver,
                    Monochrome = (flags & 8) != 0, Draft = (flags & 16) != 0,
                    FirstPageNumber = (flags & 128) != 0 && first > 0 ? first : null,
                    ScalePercent = defaultPrinter ? 100 : Math.Clamp((int)record.U16(2), 10, 400),
                    FitWidth = Math.Min(999, (int)record.U16(6)), FitHeight = Math.Min(999, (int)record.U16(8)),
                    Margins = _printing.Margins with { Header = Margin(record, 16, .3), Footer = Margin(record, 24, .3) }
                };
                if (_printing is { FitToPages: true, FitWidth: 0, FitHeight: 0 }) _printing = _printing with { FitToPages = false };
                if ((flags & 0x0e20) != 0 || !defaultPrinter && record.U16(32) > 1)
                    Loss("XLS-BIFF-PRINT-OPTIONS", "打印批注、错误显示方式或打印份数随原文件保留。");
            }

            private static double Margin(BiffRecord record, int offset, double fallback)
            {
                double value = Double(record.Data.Span, offset);
                return value is >= 0 and < 49 ? value : fallback;
            }

            private WorksheetPageBand? ReadBand(ReadOnlySpan<byte> data, int offset)
            {
                if (offset == data.Length) return null;
                int count = U16(data, offset);
                if (count == 0) return null;
                bool wide = (Byte(data, offset + 2) & 1) != 0;
                string code = Unicode(data, offset + 3, count, wide);
                var band = WorksheetPageBandCodes.Split(code);
                if (band.ToExcel().Length <= WorksheetPageBandCodes.MaximumCodeLength)
                {
                    try
                    {
                        XmlConvert.VerifyXmlChars(code);
                        return band;
                    }
                    catch (XmlException) { }
                }
                Loss("XLS-BIFF-PRINT-BAND", "部分页眉页脚代码超出支持范围，随原文件保留。");
                return null;
            }

            private void ReadBandVariants(BiffRecord record)
            {
                var bytes = record.Data.Span;
                if (Slice(bytes, 12, 16).IndexOfAnyExcept((byte)0) >= 0) return;
                int flags = record.U16(28), offset = 38;
                _bands = _bands with
                {
                    DifferentOddEven = (flags & 1) != 0, DifferentFirst = (flags & 2) != 0,
                    ScaleWithDocument = (flags & 4) != 0, AlignWithMargins = (flags & 8) != 0,
                    EvenHeader = NextBand(record, 30, ref offset), EvenFooter = NextBand(record, 32, ref offset),
                    FirstHeader = NextBand(record, 34, ref offset), FirstFooter = NextBand(record, 36, ref offset)
                };
            }

            private WorksheetPageBand? NextBand(BiffRecord record, int countOffset, ref int offset)
            {
                int count = record.U16(countOffset);
                if (count == 0) return null;
                if (record.U16(offset) != count) throw Invalid("页眉页脚变体的长度");
                bool wide = (record.Byte(offset + 2) & 1) != 0;
                var band = ReadBand(record.Data.Span, offset);
                offset += 3 + count * (wide ? 2 : 1);
                return band;
            }

            private WorksheetPrintSettings? BuildPrinting(Reader reader, SheetEntry entry, int scope)
            {
                if (_nativePaperCode is { } paper && paper is not (1 or 5 or 8 or 9 or 11))
                {
                    if (WorksheetPrinterSettings.IsCustomPaperCode(paper) && _devicePaper is { } custom)
                        _printing = _printing with { CustomPaper = custom };
                    else Loss("XLS-BIFF-PRINT-PAPER", "旧式打印机的纸型尺寸无法读取。显示使用 A4，原始纸型随源文件保留。");
                }
                foreach (var item in reader._printNames.Where(name => name.Scope == scope))
                {
                    if (reader.PrintRanges(item.Tokens.Span, entry) is not { } ranges || !item.Area && ranges.Count > 2)
                    {
                        Loss("XLS-BIFF-PRINT-NAME", "无法定位的打印区域或重复标题随原文件保留。");
                        continue;
                    }
                    if (item.Area) _printing = _printing with { PrintAreas = [.. ranges] };
                    else foreach (var range in ranges)
                    {
                        if (range.Left == 0 && range.Right == ColumnLimit - 1)
                            _printing = _printing with { RepeatRows = new(range.Top, range.Bottom) };
                        else if (range.Top == 0 && range.Bottom == RowLimit - 1)
                            _printing = _printing with { RepeatColumns = new(range.Left, range.Right) };
                        else Loss("XLS-BIFF-PRINT-NAME", "非整行列的打印标题随原文件保留。");
                    }
                }
                if (_bands != new WorksheetPageBands()) _printing = _printing with { PageBands = _bands };
                if (!_hasPrintSetup && _printing == new WorksheetPrintSettings()) return null;
                var (pageWidth, pageHeight) = _printing.PaperPoints();
                var margins = _printing.Margins;
                if ((margins.Left + margins.Right) * 72 >= pageWidth || (margins.Top + margins.Bottom) * 72 >= pageHeight)
                {
                    Loss("XLS-BIFF-PRINT-MARGINS", "旧页边距超出纸张尺寸，使用默认页边距。");
                    _printing = _printing with { Margins = _printing.DefaultMarginsForPaper() };
                }
                return _printing;
            }
        }
    }

    private sealed partial class Writer
    {
        private static void WritePrintNames(BiffRecordWriter output, int sheet, WorksheetPrintSettings printing)
        {
            if (!printing.PrintAreas.IsEmpty)
                WriteName(output, "\u0006", sheet, 0x0020, PrintFormula(sheet, printing.PrintAreas));
            var titles = new List<CellRange>(2);
            if (printing.RepeatRows is { } rows) titles.Add(new(new(rows.First, 0), new(rows.Last, ColumnLimit - 1)));
            if (printing.RepeatColumns is { } columns) titles.Add(new(new(0, columns.First), new(RowLimit - 1, columns.Last)));
            if (titles.Count > 0) WriteName(output, "\u0007", sheet, 0x0020, PrintFormula(sheet, titles));
        }

        private static byte[] PrintFormula(int sheet, IReadOnlyList<CellRange> areas)
        {
            using var tokens = new MemoryStream();
            using var writer = new BinaryWriter(tokens, Encoding.Unicode, leaveOpen: true);
            if (areas.Count > 1)
            {
                writer.Write((byte)0x29);
                // One 11-byte range token per area, with a one-byte union for each additional area.
                writer.Write(checked((ushort)(12 * areas.Count - 1)));
            }
            for (int index = 0; index < areas.Count; index++)
            {
                var range = areas[index];
                writer.Write((byte)0x3b);
                writer.Write((ushort)sheet);
                writer.Write((ushort)range.Top);
                writer.Write((ushort)range.Bottom);
                writer.Write((ushort)range.Left);
                writer.Write((ushort)range.Right);
                if (index != 0) writer.Write((byte)0x10);
            }
            return tokens.ToArray();
        }

        private static void WriteBand(BiffRecordWriter output, ushort kind, WorksheetPageBand? band)
        {
            string text = band?.ToExcel() ?? "";
            output.Record(kind, writer => WriteBandString(writer, text));
        }

        private static void WriteBandString(BinaryWriter writer, string text)
        {
            if (text.Length == 0) return;
            writer.Write((ushort)text.Length);
            bool wide = BiffRecordWriter.IsWide(text);
            writer.Write(wide ? (byte)1 : (byte)0);
            BiffRecordWriter.Characters(writer, text, wide);
        }

        private static void WriteBandVariants(BiffRecordWriter output, WorksheetPageBands? bands)
        {
            if (bands is null || !bands.DifferentOddEven && !bands.DifferentFirst && bands.ScaleWithDocument && bands.AlignWithMargins) return;
            string[] variants =
            [
                bands.DifferentOddEven ? bands.EvenHeader?.ToExcel() ?? "" : "",
                bands.DifferentOddEven ? bands.EvenFooter?.ToExcel() ?? "" : "",
                bands.DifferentFirst ? bands.FirstHeader?.ToExcel() ?? "" : "",
                bands.DifferentFirst ? bands.FirstFooter?.ToExcel() ?? "" : ""
            ];
            output.Record(0x089c, writer =>
            {
                writer.Write((ushort)0x089c);
                writer.Write(new byte[26]);
                writer.Write((ushort)((bands.DifferentOddEven ? 1 : 0) | (bands.DifferentFirst ? 2 : 0) |
                    (bands.ScaleWithDocument ? 4 : 0) | (bands.AlignWithMargins ? 8 : 0)));
                foreach (string text in variants) writer.Write((ushort)text.Length);
                foreach (string text in variants) WriteBandString(writer, text);
            });
        }
    }
}
