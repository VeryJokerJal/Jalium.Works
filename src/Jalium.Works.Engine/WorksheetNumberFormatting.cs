using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Xml;

namespace Jalium.Works.Engine;

/// <summary>Formatted cell text with an optional section color and width-dependent repeat character.</summary>
public readonly record struct WorksheetNumberPresentation(string Text, string? Color = null)
{
    internal int RepeatAt { get; init; }
    internal string? RepeatCharacter { get; init; }

    /// <summary>Expands an accounting fill token to the available content width.</summary>
    public string Fit(double width, Func<string, double> measure)
    {
        if (RepeatCharacter is not { } repeat || width <= 0) return Text;
        double glyphWidth = measure(repeat);
        double extra = width - measure(Text);
        if (glyphWidth <= 0 || !double.IsFinite(extra) || extra < glyphWidth) return Text;
        int count = (int)Math.Min(256, Math.Floor(extra / glyphWidth));
        return Text.Insert(RepeatAt, string.Concat(Enumerable.Repeat(repeat, count)));
    }

    public bool HasFill => RepeatCharacter is not null;
}

/// <summary>Interprets SpreadsheetML number-format codes without changing the underlying cell value.</summary>
public static partial class WorksheetNumberFormatting
{
    public const int MaximumCodeLength = 1024;
    private const int CachedCodeLimit = 512;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly ConcurrentDictionary<string, Format> Cache = new(StringComparer.Ordinal);

    public static bool SupportsCode(string code) => IsStoredCode(code) && Compile(code).Supported;

    public static string GetCode(CellStyle? style)
        => StoredCode(style) ?? PresetCode(style?.NumberFormat ?? CellNumberFormat.General);

    private static string? StoredCode(CellStyle? style)
        => style?.NumberFormatCode ?? (style?.BuiltInNumberFormatId is { } id ? BuiltInCode(id) : null);

    internal static bool IsStoredCode(string? code)
    {
        if (code is null || code.Length is 0 or > MaximumCodeLength || code.Any(char.IsControl)) return false;
        try { XmlConvert.VerifyXmlChars(code); return true; }
        catch (XmlException) { return false; }
    }

    internal static bool IsValid(CellStyle style) => style.BuiltInNumberFormatId is { } id
        ? style.NumberFormatCode is null && id is > 0 and < 164
        : style.NumberFormatCode is null || IsStoredCode(style.NumberFormatCode);

    internal static CellNumberFormat Category(string? code)
    {
        if (code is null) return CellNumberFormat.General;
        var format = Compile(code);
        foreach (var section in format.Sections.Take(format.NumericSections))
            if (section.Kind == SectionKind.Calendar)
                return section.UsesDate ? section.UsesTime ? CellNumberFormat.DateTime : CellNumberFormat.Date : CellNumberFormat.Time;
        return CellNumberFormat.General;
    }

    internal static CellStyle ApplyCode(CellStyle style, string? code) => style with
    {
        NumberFormat = Category(code), NumberFormatCode = code, BuiltInNumberFormatId = null
    };

    internal static bool UsesCalendarDate(FormulaValue value, CellStyle? style)
    {
        if (style is null || value.Kind != FormulaValueKind.Number || !double.IsFinite(value.Number)) return false;
        if (StoredCode(style) is not { } code)
            return style.NumberFormat is CellNumberFormat.Date or CellNumberFormat.DateTime;
        var format = Compile(code);
        if (!format.Supported || format.NumericSections == 0) return false;
        int index = NumericSectionIndex(format, value.Number);
        return index >= 0 && format.Sections[index] is { Kind: SectionKind.Calendar, UsesDate: true };
    }

    internal static bool TryPresent(FormulaValue value, CellStyle? style, CultureInfo culture, WorkbookDateSystem dateSystem,
        out WorksheetNumberPresentation result)
    {
        result = default;
        string? code = StoredCode(style);
        if (code is null || value.Kind is not (FormulaValueKind.Number or FormulaValueKind.Text)) return false;
        return TryPresentCode(value, code, culture, dateSystem, out result);
    }

    internal static bool TryPresentCode(FormulaValue value, string code, CultureInfo culture, WorkbookDateSystem dateSystem,
        out WorksheetNumberPresentation result)
    {
        result = default;
        var format = Compile(code);
        if (!format.Supported) return false;
        if (value.Kind == FormulaValueKind.Text)
        {
            if (format.NumericSections == format.Sections.Length) return false;
            var text = format.Sections[^1];
            result = PresentLiteral(text, value.Text ?? "", culture);
            return true;
        }
        if (value.Kind != FormulaValueKind.Number || !double.IsFinite(value.Number) || format.NumericSections == 0) return false;

        double number = value.Number;
        int index = NumericSectionIndex(format, number);
        if (index < 0)
        {
            if (format.NumericSections == 1) return false;
            result = new("########");
            return true;
        }
        var selected = format.Sections[index];
        bool signed = number < 0 && index == 0 && selected.Condition is not { ImpliesNegative: true };
        result = selected.Kind switch
        {
            SectionKind.Calendar => PresentCalendar(selected, number, dateSystem, culture),
            SectionKind.Decimal => PresentDecimal(selected, Math.Abs(number), signed, culture),
            SectionKind.Scientific => PresentScientific(selected, Math.Abs(number), signed, culture),
            SectionKind.Fraction => PresentFraction(selected, Math.Abs(number), signed, culture),
            SectionKind.General => PresentLiteral(selected, (signed ? number : Math.Abs(number)).ToString("G15", culture), culture),
            _ => PresentLiteral(selected, "", culture)
        };
        return true;
    }

    private static int NumericSectionIndex(Format format, double number) => format.HasConditions
        ? Array.FindIndex(format.Sections, 0, format.NumericSections, section => section.Condition?.Matches(number) != false)
        : number < 0 && format.NumericSections >= 2 ? 1 : number == 0 && format.NumericSections >= 3 ? 2 : 0;

    private static Format Compile(string code)
    {
        if (code.Length is 0 or > MaximumCodeLength) return Format.Unsupported;
        if (Cache.TryGetValue(code, out var known)) return known;
        return Cache.Count < CachedCodeLimit ? Cache.GetOrAdd(code, Parse) : Parse(code);
    }

    internal static string PresetCode(CellNumberFormat format) => format switch
    {
        CellNumberFormat.Decimal => "#,##0.00", CellNumberFormat.Percent => "0.00%", CellNumberFormat.Currency => "\"$\"#,##0.00",
        CellNumberFormat.Date => "yyyy-mm-dd", CellNumberFormat.Time => "hh:mm:ss", CellNumberFormat.DateTime => "yyyy-mm-dd hh:mm:ss",
        _ => "General"
    };

    // SpreadsheetML's implicit format codes. Reserved locale-specific IDs are retained during round-trip.
    internal static string? BuiltInCode(int id) => id switch
    {
        1 => "0", 2 => "0.00", 3 => "#,##0", 4 => "#,##0.00",
        5 => "\"$\"#,##0_);(\"$\"#,##0)", 6 => "\"$\"#,##0_);[Red](\"$\"#,##0)",
        7 => "\"$\"#,##0.00_);(\"$\"#,##0.00)", 8 => "\"$\"#,##0.00_);[Red](\"$\"#,##0.00)",
        9 => "0%", 10 => "0.00%", 11 => "0.00E+00", 12 => "# ?/?", 13 => "# ??/??",
        14 => "m/d/yyyy", 15 => "d-mmm-yy", 16 => "d-mmm", 17 => "mmm-yy",
        18 => "h:mm AM/PM", 19 => "h:mm:ss AM/PM", 20 => "h:mm", 21 => "h:mm:ss", 22 => "m/d/yyyy h:mm",
        37 => "#,##0_);(#,##0)", 38 => "#,##0_);[Red](#,##0)", 39 => "#,##0.00_);(#,##0.00)", 40 => "#,##0.00_);[Red](#,##0.00)",
        41 => "_(* #,##0_);_(* (#,##0);_(* \"-\"_);_(@_)", 42 => "_(\"$\"* #,##0_);_(\"$\"* (#,##0);_(\"$\"* \"-\"_);_(@_)",
        43 => "_(* #,##0.00_);_(* (#,##0.00);_(* \"-\"??_);_(@_)", 44 => "_(\"$\"* #,##0.00_);_(\"$\"* (#,##0.00);_(\"$\"* \"-\"??_);_(@_)",
        45 => "mm:ss", 46 => "[h]:mm:ss", 47 => "mm:ss.0", 48 => "##0.0E+0", 49 => "@",
        _ => null
    };

    private static WorksheetNumberPresentation PresentLiteral(Section section, string insertion, CultureInfo culture)
    {
        var output = new FormattedText();
        foreach (var token in section.Tokens)
            if (token.Kind is TokenKind.Text or TokenKind.General) output.Text.Append(insertion);
            else AppendLiteral(output, token, culture);
        return output.Finish(section.Color);
    }

    private static void AppendLiteral(FormattedText output, Token token, CultureInfo culture)
    {
        if (token.Kind == TokenKind.Fill)
        {
            output.RepeatAt = output.Text.Length;
            output.Repeat = token.Text;
        }
        else if (token.Kind == TokenKind.Pad) output.Text.Append(' ');
        else output.Text.Append(token.Kind == TokenKind.Percent ? culture.NumberFormat.PercentSymbol : token.Text);
    }

    private sealed class FormattedText
    {
        internal StringBuilder Text { get; } = new();
        internal int RepeatAt { get; set; }
        internal string? Repeat { get; set; }
        internal WorksheetNumberPresentation Finish(string? color) => new(Text.ToString(), color)
            { RepeatAt = RepeatAt, RepeatCharacter = Repeat };
    }
}
