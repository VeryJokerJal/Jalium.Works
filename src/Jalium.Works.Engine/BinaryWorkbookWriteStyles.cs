using System.Globalization;

namespace Jalium.Works.Engine;

internal sealed class BinaryWorkbookWriteStyles
{
    private const int DefaultCellStyle = 15, MaximumCustomFormats = 218, FirstCustomFormat = 164;
    private readonly WorkbookDocument _book;
    private readonly WorkbookCellPalette _palette;
    private readonly Dictionary<string, WorksheetNamedStyle> _named;
    private readonly Dictionary<string, int> _colors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _numbers = new(StringComparer.Ordinal);
    private readonly Dictionary<NativeFont, int> _fontIndices = [];
    private readonly List<NativeFont> _fonts = [];
    private readonly Dictionary<CellStyle, int> _indices = [];
    private readonly List<NativeStyle> _styles = [];
    private readonly NativeFont _normal;

    internal string? OverLimit { get; private set; }

    internal BinaryWorkbookWriteStyles(WorkbookDocument book)
    {
        _book = book;
        _palette = book.CellPalette ?? WorkbookCellPalette.Default;
        _named = book.NamedCellStyles.ToDictionary(style => style.Name, WorksheetNamedStyles.NameComparer);
        _normal = Font(new CellStyle());
        _fontIndices[_normal] = 0;
        for (int index = 0; index < 4; index++) _fonts.Add(_normal);
    }

    internal int Index(CellStyle? style)
    {
        if (style is null) return DefaultCellStyle;
        if (_indices.TryGetValue(style, out int stored)) return stored;
        if (_styles.Count >= 4000 - (DefaultCellStyle + 1))
        {
            OverLimit ??= "单元格格式超过 Excel 97–2003 的 4,000 种格式容量。";
            return DefaultCellStyle;
        }
        var effective = style.NamedStyle is { } linked ? WorksheetNamedStyles.Resolve(style, _named.GetValueOrDefault(linked.Name))! : style;
        var native = Format(effective);
        int index = DefaultCellStyle + 1 + _styles.Count;
        if (native == NativeStyle.Default) return _indices[style] = DefaultCellStyle;
        _styles.Add(native);
        return _indices[style] = index;
    }

    internal int Color(string? color, int automatic)
    {
        if (WorksheetCellColor.Normalize(color) is not { } rgb) return automatic;
        if (_colors.TryGetValue(rgb, out int index)) return index;
        if (_colors.Count >= 56)
        {
            OverLimit ??= "工作簿使用的格式颜色超过旧版 56 色调色板容量。";
            return automatic;
        }
        _colors.Add(rgb, _colors.Count + 8);
        return _colors[rgb];
    }

    private int Color(WorksheetCellColor? color, int automatic) =>
        color is null or { Source: WorksheetColorSource.Automatic, Tint: 0 }
            ? automatic : Color(_palette.Resolve(color, automatic == 65 ? "#FFFFFF" : "#000000"), automatic);

    private NativeFont Font(CellStyle style)
    {
        var details = style.FontDetails ?? new();
        var grid = _book.GridFont;
        var fontTheme = _book.FontTheme ?? WorkbookFontTheme.Default;
        string family = fontTheme.Resolve(details.Theme, details.ThemeScript) ?? style.FontFamily ??
            (grid is null ? null : fontTheme.Resolve(grid.Theme, grid.ThemeScript) ?? grid.Family) ?? "Arial";
        int color = details.Color is not null ? Color(details.Color, 64) : Color(style.Color, 64);
        if (family.Length > 31)
        {
            OverLimit ??= "部分字体名称超过旧版 Excel 的 31 字符容量。";
            family = "Arial";
        }
        return new(family, (ushort)Math.Clamp(Math.Round((style.PointSize ?? grid?.Points ?? 11) * 20), 20, 8180),
            style.Bold, style.Italic, details.StrikeThrough, details.Underline, details.Baseline, color);
    }

    private int FontIndex(CellStyle style)
    {
        var font = Font(style);
        if (_fontIndices.TryGetValue(font, out int index)) return index;
        if (_fonts.Count >= 510)
        {
            OverLimit ??= "工作簿使用的不同字体格式超过 Excel 97–2003 容量。";
            return 0;
        }
        index = _fonts.Count + 1; // Font index 4 is reserved.
        _fonts.Add(font);
        _fontIndices.Add(font, index);
        return index;
    }

    private int Number(CellStyle style)
    {
        if (style.BuiltInNumberFormatId is { } id) return id;
        string code = WorksheetNumberFormatting.GetCode(style);
        if (code.Equals("General", StringComparison.OrdinalIgnoreCase)) return 0;
        foreach (int index in BuiltInFormats)
            if (WorksheetNumberFormatting.BuiltInCode(index) == code) return index;
        if (_numbers.TryGetValue(code, out int value)) return value;
        if (_numbers.Count >= MaximumCustomFormats || code.Length > 255)
        {
            OverLimit ??= "自定义数字格式的数量或字符长度超过 Excel 97–2003 容量。";
            return 0;
        }
        value = FirstCustomFormat + _numbers.Count;
        _numbers.Add(code, value);
        return value;
    }

    private NativeStyle Format(CellStyle style)
    {
        int font = FontIndex(style), number = Number(style);
        var border = style.Borders;
        uint outlines = Line(border?.Left) | (Line(border?.Right) << 4) | (Line(border?.Top) << 8) | (Line(border?.Bottom) << 12) |
            (BorderColor(border?.Left) << 16) | (BorderColor(border?.Right) << 23);
        if (border?.DiagonalDown == true) outlines |= 1U << 30;
        if (border?.DiagonalUp == true) outlines |= 1U << 31;
        var pattern = style.PatternFill;
        uint fillPattern = (uint)(pattern?.Pattern ?? (style.Fill is null ? WorksheetFillPattern.None : WorksheetFillPattern.Solid));
        uint extra = BorderColor(border?.Top) | (BorderColor(border?.Bottom) << 7) |
            (BorderColor(border?.Diagonal) << 14) | (Line(border?.Diagonal) << 21) | (fillPattern << 26);
        int fill = (pattern is null ? Color(style.Fill, 64) : Color(pattern.Foreground, 64)) |
            (Color(pattern?.Background, 65) << 7);
        int align = (int)style.HorizontalAlignment | (style.WrapText ? 8 : 0) |
            ((style.VerticalAlignment switch
            {
                CellVerticalAlignment.Top => 0, CellVerticalAlignment.Center => 1,
                CellVerticalAlignment.Justify => 3, CellVerticalAlignment.Distributed => 4, _ => 2
            }) << 4);
        int rotate = style.TextRotation < 0 ? 90 - style.TextRotation : style.TextRotation;
        int indent = style.Indent | (style.ShrinkToFit ? 16 : 0);
        int protection = (style.Locked == false ? 0 : 1) | (style.HiddenFormula ? 2 : 0);
        return new(font, number, protection, align, rotate, indent, outlines, extra, fill);
    }

    private uint BorderColor(WorksheetCellBorder? border) => border is null ? 0U : (uint)Color(border.Color, 64);
    private static uint Line(WorksheetCellBorder? border) => border is null ? 0U : (uint)border.Line + 1;

    internal void Write(BiffRecordWriter output)
    {
        foreach (var font in _fonts)
        {
            output.Record(0x0031, writer =>
            {
                writer.Write(font.Height);
                writer.Write((ushort)((font.Italic ? 2 : 0) | (font.Strike ? 8 : 0)));
                writer.Write((ushort)font.Color);
                writer.Write((ushort)(font.Bold ? 700 : 400));
                writer.Write((ushort)font.Baseline);
                writer.Write(font.Underline switch
                {
                    WorksheetUnderline.SingleAccounting => (byte)0x21, WorksheetUnderline.DoubleAccounting => (byte)0x22,
                    _ => (byte)font.Underline
                });
                writer.Write((byte)0); // Unknown font family classification; the name is authoritative.
                writer.Write((byte)1); // DEFAULT_CHARSET
                writer.Write((byte)0);
                BiffRecordWriter.ShortString(writer, font.Family);
            });
        }
        foreach (var (code, index) in _numbers)
        {
            output.Record(0x041e, writer =>
            {
                writer.Write((ushort)index);
                writer.Write((ushort)code.Length);
                bool wide = BiffRecordWriter.IsWide(code);
                writer.Write(wide ? (byte)1 : (byte)0);
                BiffRecordWriter.Characters(writer, code, wide);
            });
        }
        for (int index = 0; index < DefaultCellStyle; index++) WriteXf(output, NativeStyle.Default, named: true);
        WriteXf(output, NativeStyle.Default, named: false);
        foreach (var item in _styles) WriteXf(output, item, named: false);
        WriteStyle(output, 0, 0, 0xff);
        for (int level = 0; level < 7; level++)
        {
            WriteStyle(output, 1 + level, 1, level);
            WriteStyle(output, 8 + level, 2, level);
        }
        if (_colors.Count != 0)
        {
            output.Record(0x0092, writer =>
            {
                writer.Write((ushort)56);
                var assigned = _colors.OrderBy(pair => pair.Value).Select(pair => pair.Key).ToArray();
                for (int index = 0; index < 56; index++)
                {
                    string color = index < assigned.Length ? assigned[index][1..] : WorkbookCellPalette.DefaultIndexed[index + 8];
                    uint rgb = uint.Parse(color, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    writer.Write((byte)(rgb >> 16));
                    writer.Write((byte)(rgb >> 8));
                    writer.Write((byte)rgb);
                    writer.Write((byte)0);
                }
            });
        }
    }

    private static void WriteStyle(BiffRecordWriter output, int index, int builtIn, int level) =>
        output.Record(0x0293, writer =>
        {
            writer.Write((ushort)(0x8000 | index));
            writer.Write((byte)builtIn);
            writer.Write((byte)level);
        });

    private static void WriteXf(BiffRecordWriter output, NativeStyle item, bool named) => output.Record(0x00e0, writer =>
    {
        writer.Write((ushort)item.Font);
        writer.Write((ushort)item.Number);
        writer.Write((ushort)(item.Protection | (named ? 0xfff4 : 0)));
        writer.Write((byte)item.Align);
        writer.Write((byte)item.Rotate);
        writer.Write((byte)item.Indent);
        writer.Write(named ? (byte)0 : (byte)0xfc);
        writer.Write(item.Borders);
        writer.Write(item.Extra);
        writer.Write((ushort)item.Fill);
    });

    private static readonly int[] BuiltInFormats = [.. Enumerable.Range(1, 22), .. Enumerable.Range(37, 13)];
    private readonly record struct NativeFont(string Family, ushort Height, bool Bold, bool Italic, bool Strike,
        WorksheetUnderline Underline, WorksheetFontBaseline Baseline, int Color);
    private readonly record struct NativeStyle(int Font, int Number, int Protection, int Align, int Rotate, int Indent,
        uint Borders, uint Extra, int Fill)
    {
        internal static NativeStyle Default => new(0, 0, 1, 0x20, 0, 0, 0, 0, 64 | (65 << 7));
    }
}
