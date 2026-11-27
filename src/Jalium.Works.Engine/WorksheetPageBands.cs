using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using System.Xml;

namespace Jalium.Works.Engine;

/// <summary>Raster artwork addressed by a picture field in a worksheet page band. Dimensions are in points.</summary>
public sealed record WorksheetPageBandImage(RasterAsset Asset, double Width, double Height, ImageCrop? Crop = null);

/// <summary>The three independently formatted positions in a worksheet header or footer.</summary>
public sealed record WorksheetPageBand(string Left = "", string Center = "", string Right = "")
{
    public WorksheetPageBandImage? LeftImage { get; init; }
    public WorksheetPageBandImage? CenterImage { get; init; }
    public WorksheetPageBandImage? RightImage { get; init; }

    internal string ToExcel() => Section("&L", Left) + Section("&C", Center) + Section("&R", Right);

    private static string Section(string code, string text) => text.Length == 0 ? "" : code + text;
}

/// <summary>Worksheet headers and footers with optional first-page and even-page variants.</summary>
public sealed record WorksheetPageBands
{
    public WorksheetPageBand? Header { get; init; }
    public WorksheetPageBand? Footer { get; init; }
    public WorksheetPageBand? EvenHeader { get; init; }
    public WorksheetPageBand? EvenFooter { get; init; }
    public WorksheetPageBand? FirstHeader { get; init; }
    public WorksheetPageBand? FirstFooter { get; init; }
    public bool DifferentFirst { get; init; }
    public bool DifferentOddEven { get; init; }
    public bool ScaleWithDocument { get; init; } = true;
    public bool AlignWithMargins { get; init; } = true;

    [JsonIgnore]
    public bool RequiresPageTotal => All().Any(band => band is not null &&
        (WorksheetPageBandCodes.NeedsTotalPages(band.Left) || WorksheetPageBandCodes.NeedsTotalPages(band.Center) ||
         WorksheetPageBandCodes.NeedsTotalPages(band.Right)));

    public WorksheetPageBand? ForPage(bool header, int sheetPage, int displayedNumber)
    {
        var normal = header ? Header : Footer;
        if (DifferentFirst && sheetPage == 1) return (header ? FirstHeader : FirstFooter) ?? normal;
        return DifferentOddEven && displayedNumber % 2 == 0 ? (header ? EvenHeader : EvenFooter) ?? normal : normal;
    }

    internal IEnumerable<WorksheetPageBand?> All()
    {
        yield return Header;
        yield return Footer;
        yield return EvenHeader;
        yield return EvenFooter;
        yield return FirstHeader;
        yield return FirstFooter;
    }

    internal void Validate()
    {
        long imageBytes = 0;
        foreach (var band in All())
        {
            if (band is null) continue;
            ValidateSection(band.Left, band.LeftImage);
            ValidateSection(band.Center, band.CenterImage);
            ValidateSection(band.Right, band.RightImage);
            if (band.ToExcel().Length > WorksheetPageBandCodes.MaximumCodeLength)
                throw new ArgumentException("每个页眉或页脚的三区及字段代码合计不能超过 255 字符。");
        }
        if (imageBytes > RasterAsset.MaximumTotalBytes)
            throw new InvalidDataException("页眉页脚图片超出总容量预算。");

        void ValidateSection(string code, WorksheetPageBandImage? image)
        {
            if (code is null || code.Length > WorksheetPageBandCodes.MaximumCodeLength || WorksheetPageBandCodes.HasSectionSwitch(code))
                throw new ArgumentException("页眉页脚分区文字无效。请在所需位置输入内容，无需附加分区代码。");
            XmlConvert.VerifyXmlChars(code);
            if (image is null) return;
            if (image.Asset is null || image.Width is < 1 or > 1440 || !double.IsFinite(image.Width) ||
                image.Height is < 1 or > 1440 || !double.IsFinite(image.Height) || image.Crop is { IsValid: false } ||
                !WorksheetPageBandCodes.HasPicture(code))
                throw new ArgumentException("图片尺寸、裁剪或页眉页脚图片字段无效。");
            image.Asset.Validate();
            imageBytes += image.Asset.Bytes.Length;
        }
    }
}

public sealed record WorksheetPageFields(int PageNumber, int TotalPages, string SheetName, string FileName,
    string FilePath, DateTimeOffset Time, CultureInfo Culture);

public readonly record struct WorksheetPageBandRun(string Text, TextFormat Format, bool Picture = false);

/// <summary>Parses and resolves native Excel page-band field and formatting codes.</summary>
public static class WorksheetPageBandCodes
{
    public const int MaximumCodeLength = 255;

    /// <summary>Separates one native header or footer string into its three positions.</summary>
    public static WorksheetPageBand Split(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var positions = new[] { new StringBuilder(), new StringBuilder(), new StringBuilder() };
        int section = 1;
        foreach (var token in Tokens(source))
        {
            if (token.Code is 'L' or 'C' or 'R')
                section = token.Code == 'L' ? 0 : token.Code == 'C' ? 1 : 2;
            else positions[section].Append(source, token.Start, token.Length);
        }
        return new(positions[0].ToString(), positions[1].ToString(), positions[2].ToString());
    }

    internal static bool HasSectionSwitch(string code) => Tokens(code).Any(token => token.Code is 'L' or 'C' or 'R');
    public static bool HasPicture(string code) => Tokens(code).Any(token => token.Code == 'G');
    public static string WithoutPictures(string code)
        => string.Concat(Tokens(code).Where(token => token.Code != 'G').Select(token => code.Substring(token.Start, token.Length)));
    public static bool NeedsTotalPages(string code) => Tokens(code).Any(token => token.Code == 'N');
    internal static bool HasUnsupportedFormatting(string code)
        => Tokens(code).Any(token => token.Code == '?' || token.Code == '"' && !SupportedFont(token.Value));

    public static ImmutableArray<WorksheetPageBandRun> Resolve(string source, WorksheetPageFields fields)
    {
        var builder = ImmutableArray.CreateBuilder<WorksheetPageBandRun>();
        var format = new TextFormat();
        foreach (var token in Tokens(source))
        {
            string? text = null;
            switch (token.Code)
            {
                case '\0': text = token.Value; break;
                case '&': text = "&"; break;
                case 'P': text = ((long)fields.PageNumber + token.Offset).ToString(fields.Culture); break;
                case 'N': text = fields.TotalPages.ToString(fields.Culture); break;
                case 'A': text = fields.SheetName; break;
                case 'F': text = fields.FileName; break;
                case 'Z': text = fields.FilePath; break;
                case 'D': text = fields.Time.ToString("d", fields.Culture); break;
                // Some globalization runtimes insert a narrow no-break space in the same short-time format.
                case 'T': text = fields.Time.ToString("t", fields.Culture).Replace('\u202f', ' '); break;
                case 'G': builder.Add(new("", format, Picture: true)); break;
                case 'B': format = format with { Bold = !format.Bold }; break;
                case 'I': format = format with { Italic = !format.Italic }; break;
                case 'U': format = format with { Underline = !format.Underline }; break;
                case 'K': format = format with { Color = "#" + token.Value }; break;
                case '#':
                    if (double.TryParse(token.Value, NumberStyles.None, CultureInfo.InvariantCulture, out double size) && size is >= 1 and <= 409)
                        format = format with { PointSize = size };
                    break;
                case '"':
                    var face = token.Value.Split(',', 2, StringSplitOptions.TrimEntries);
                    if (face[0] is not ("" or "-" or "+")) format = format with { Font = face[0] };
                    if (face.Length == 2 && SupportedFont(token.Value))
                        format = format with { Bold = face[1].Contains("Bold", StringComparison.OrdinalIgnoreCase),
                            Italic = face[1].Contains("Italic", StringComparison.OrdinalIgnoreCase) };
                    break;
            }
            if (!string.IsNullOrEmpty(text)) builder.Add(new(text, format));
        }
        return builder.ToImmutable();
    }

    private static bool SupportedFont(string value)
    {
        var parts = value.Split(',', 2, StringSplitOptions.TrimEntries);
        return parts[0] != "+" && (parts.Length == 1 || parts[1].ToUpperInvariant() is "REGULAR" or "BOLD" or "ITALIC" or "BOLD ITALIC");
    }

    private readonly record struct Token(char Code, int Start, int Length, string Value = "", int Offset = 0);

    private static IEnumerable<Token> Tokens(string value)
    {
        for (int index = 0; index < value.Length;)
        {
            int start = index++;
            if (value[start] != '&' || index == value.Length)
            {
                while (index < value.Length && value[index] != '&') index++;
                yield return new('\0', start, index - start, value[start..index]);
                continue;
            }
            char code = char.ToUpperInvariant(value[index++]);
            int payload = index;
            string argument = "";
            int offset = 0;
            if (char.IsAsciiDigit(code))
            {
                while (index < value.Length && char.IsAsciiDigit(value[index])) index++;
                argument = value[(payload - 1)..index];
                code = '#';
            }
            else if (code == '"')
            {
                int close = value.IndexOf('"', payload);
                if (close < 0) { code = '?'; index = value.Length; }
                else { argument = value[payload..close]; index = close + 1; }
            }
            else if (code == 'K')
            {
                if (payload + 6 <= value.Length && value.AsSpan(payload, 6).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0)
                {
                    index += 6;
                    argument = value[payload..index];
                }
                else
                {
                    // Office also stores theme colors as a slot, sign, and tint. Retain the native code.
                    while (index < value.Length && (char.IsAsciiDigit(value[index]) || value[index] is '+' or '-' or '.') &&
                        index - payload < 7) index++;
                    code = '?';
                }
            }
            else if (code == 'P' && index + 1 < value.Length && value[index] is '+' or '-' && char.IsAsciiDigit(value[index + 1]))
            {
                index++;
                while (index < value.Length && char.IsAsciiDigit(value[index])) index++;
                _ = int.TryParse(value.AsSpan(payload, index - payload), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out offset);
            }
            else if (code is not ('&' or 'L' or 'C' or 'R' or 'P' or 'N' or 'A' or 'F' or 'Z' or 'D' or 'T' or 'G' or 'B' or 'I' or 'U'))
            {
                // Recognize Office's alternate spelling for a picture code.
                if (code == '[' && value.AsSpan(index).StartsWith("Picture]", StringComparison.OrdinalIgnoreCase))
                { code = 'G'; index += "Picture]".Length; }
                else code = '?';
            }
            yield return new(code, start, index - start, argument, offset);
        }
    }
}
