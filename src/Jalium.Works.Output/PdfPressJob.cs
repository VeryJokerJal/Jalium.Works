using System.Collections.Immutable;
using System.Numerics;
using System.Text;
using static Jalium.Works.Output.NativePdfSyntax;

namespace Jalium.Works.Output;

/// <summary>Per-export state. Only vector paints participate in ink matching, never individual image pixels.</summary>
internal sealed class PdfPressJob
{
    private readonly Dictionary<uint, int> _indices = [];
    private readonly int[] _uses;
    private readonly List<PdfPressPage> _pages = [];
    private readonly Dictionary<int, double> _lowDpi = [];
    private double? _lowest;
    private int _images, _gradients, _unmapped;
    private bool _transparency;

    internal PdfPressOptions Options { get; }

    internal PdfPressJob(PdfPressOptions options)
    {
        Options = options;
        if (options.Inks.IsDefault || options.Inks.Length > 256 || !Enum.IsDefined(options.SpotPolicy) ||
            options.MinimumImageDpi is < 1 or > 4800 || options.Grayscale && !options.Inks.IsEmpty)
            throw new ArgumentException("请检查印前选项。灰度输出不能同时指定墨色，墨色表最多可含 256 项。");
        var b = options.Bleed;
        if (!Valid(b.Top) || !Valid(b.Bottom) || !Valid(b.Left) || !Valid(b.Right))
            throw new ArgumentException("出血尺寸必须为非负数，且每边不能超过 720 磅。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "All", "None", "Cyan", "Magenta", "Yellow", "Black" };
        _uses = new int[options.Inks.Length];
        for (int i = 0; i < _uses.Length; i++)
        {
            var mapping = options.Inks[i];
            if (mapping is null || mapping.Source.Alpha != 255 || !_indices.TryAdd(mapping.Source.Argb, i) ||
                (mapping.Process is null) == (mapping.SpotName is null))
                throw new ArgumentException("每个不透明的源色只能指定一种 CMYK 配方或一个专色。");
            mapping.Process?.Validate();
            if (mapping.SpotName is not { } name) continue;
            if (string.IsNullOrWhiteSpace(name) || name.Length > 80 || name.Trim() != name || name.Any(char.IsControl) ||
                new UTF8Encoding(false, true).GetByteCount(name) > 80 || !names.Add(name))
                throw new ArgumentException("专色名称须唯一，不能使用保留名称、控制字符或首尾空格，最长 80 个 UTF-8 字节。");
            if (options.SpotPolicy == PdfSpotPolicy.Reject)
                throw new NotSupportedException("当前输出设备不支持专色。请使用原始 sRGB 替代色或更换输出设备。");
        }

        static bool Valid(double value) => value is >= 0 and <= 720;
    }

    internal void AddPage(double width, double height)
    {
        var b = Options.Bleed;
        double w = width - b.Left - b.Right, h = height - b.Top - b.Bottom;
        if (w < 1 || h < 1)
            throw new ArgumentException($"第 {_pages.Count + 1} 页的成品尺寸不足 1 磅。请减小出血。");
        _pages.Add(new(_pages.Count + 1, width, height, w, h));
    }

    internal string Boxes(double width, double height)
    {
        var b = Options.Bleed;
        return $" /BleedBox [0 0 {Number(width)} {Number(height)}]" +
            $" /TrimBox [{Number(b.Left)} {Number(b.Bottom)} {Number(width - b.Right)} {Number(height - b.Top)}]";
    }

    internal void ObserveImage(int page, NativePdfImage image, FixedPageRect rect, Matrix3x2 transform)
    {
        _images++;
        // The largest singular value gives the longest page distance covered by one pixel,
        // including rotated, scaled and sheared images.
        double x = rect.Width / image.Width, y = rect.Height / image.Height;
        double a = x * transform.M11, b = x * transform.M12, c = y * transform.M21, d = y * transform.M22;
        double first = a * a + b * b, last = c * c + d * d, dot = a * c + b * d;
        double scale = Math.Sqrt((first + last + Math.Sqrt((first - last) * (first - last) + 4 * dot * dot)) / 2);
        if (scale <= 0) return;
        double dpi = 72 / scale;
        _lowest = Math.Min(_lowest ?? dpi, dpi);
        if (dpi + .001 < Options.MinimumImageDpi) _lowDpi[page] = Math.Min(_lowDpi.GetValueOrDefault(page, dpi), dpi);
    }

    internal void ObserveOpacity(byte alpha) => _transparency |= alpha != 255;
    internal void ObserveGradient() => _gradients++;

    internal bool WriteInk(StringBuilder content, NativePdfColor paint, bool stroke)
    {
        if (!_indices.TryGetValue(FixedPageColor.Rgb(paint.Red, paint.Green, paint.Blue), out int index))
        {
            _unmapped++;
            return false;
        }
        _uses[index]++;
        var recipe = Options.Inks[index];
        if (recipe.Process is { } ink)
        {
            content.Append(Number(ink.Cyan)).Append(' ').Append(Number(ink.Magenta)).Append(' ')
                .Append(Number(ink.Yellow)).Append(' ').Append(Number(ink.Black)).Append(stroke ? " K\n" : " k\n");
            return true;
        }
        if (Options.SpotPolicy == PdfSpotPolicy.ConvertToSrgb) return false;
        content.Append("/JWSpot").Append(index + 1).Append(stroke ? " CS\n1 SCN\n" : " cs\n1 scn\n");
        return true;
    }

    internal void WriteSpaces(NativePdfObjects pdf, StringBuilder resources)
    {
        int profile = pdf.Reserve();
        NativePdfArchive.WriteSrgbProfile(pdf, profile);
        resources.Append("/ColorSpace << /DefaultRGB [/ICCBased ").Append(profile).Append(" 0 R] ");
        for (int index = 0; index < _uses.Length; index++)
        {
            if (_uses[index] == 0 || Options.SpotPolicy != PdfSpotPolicy.KeepSeparation ||
                Options.Inks[index].SpotName is not { } name) continue;
            var rgb = Options.Inks[index].Source;
            // Escape the actual UTF-8 bytes of the PDF name, including delimiters and non-ASCII characters.
            string code = EncodeName(Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(name)));
            resources.Append("/JWSpot").Append(index + 1).Append(" [/Separation /").Append(code)
                .Append(" /DeviceRGB << /FunctionType 2 /Domain [0 1] /C0 [1 1 1] /C1 [")
                .Append(Number(rgb.Red / 255d)).Append(' ').Append(Number(rgb.Green / 255d)).Append(' ')
                .Append(Number(rgb.Blue / 255d)).Append("] /N 1 >>] ");
        }
        resources.Append(">> ");
    }

    internal PdfPressReport Report(FixedPageFontCollector fonts)
    {
        var notices = ImmutableArray.CreateBuilder<PdfPressNotice>();
        var inks = ImmutableArray.CreateBuilder<PdfInkResult>();
        for (int index = 0; index < _uses.Length; index++)
        {
            var mapping = Options.Inks[index];
            var disposition = _uses[index] == 0 ? PdfInkDisposition.Unused :
                mapping.Process is not null ? PdfInkDisposition.ProcessCmyk :
                Options.SpotPolicy == PdfSpotPolicy.KeepSeparation ? PdfInkDisposition.Separation : PdfInkDisposition.ConvertedToSrgb;
            inks.Add(new(mapping, disposition, _uses[index], mapping.Process?.ApproximateSrgb() ?? mapping.Source));
            if (disposition == PdfInkDisposition.Unused)
                notices.Add(new("INK-UNUSED", $"未找到匹配 {mapping.Source.Hex} 的纯色绘制操作，未创建对应印版。"));
            if (disposition == PdfInkDisposition.ConvertedToSrgb)
                notices.Add(new("SPOT-SRGB", $"专色「{mapping.SpotName}」的 {_uses[index]} 次绘制已转为 {mapping.Source.Hex}，不输出独立印版。"));
        }
        if (inks.Any(ink => ink.Disposition == PdfInkDisposition.ProcessCmyk))
            notices.Add(new("PROCESS-DEVICE", "CMYK 使用指定的设备墨量。预览按简单减色计算，印刷结果须由印厂校样。"));
        if (_transparency && inks.Any(i => i.Disposition is PdfInkDisposition.Separation or PdfInkDisposition.ProcessCmyk))
            notices.Add(new("INK-TRANSPARENCY", "页面包含透明叠加。请检查印刷设备的混色和分色预览。"));
        if (!Options.Inks.IsEmpty && (_images > 0 || _gradients > 0))
            notices.Add(new("RGB-CONTINUOUS", "图片与渐变保留 sRGB，墨色配方只应用于匹配的纯色绘制操作。"));
        foreach (var (page, dpi) in _lowDpi.OrderBy(p => p.Key))
            notices.Add(new("IMAGE-DPI", $"第 {page} 页图片最低有效分辨率为 {dpi:0.#} dpi，低于 {Options.MinimumImageDpi} dpi。", page));
        var used = fonts.Snapshot();
        if (!fonts.IsComplete) notices.Add(new("FONT-INCOMPLETE", "字体清单超出记录上限，请检查替换字体和缺字。"));
        foreach (var font in used.Where(f => f.HasDiagnostic))
        {
            string name = font.RequestedFamily ?? font.ResolvedFamily;
            notices.Add(font.Issues.HasFlag(FixedPageFontIssue.MissingGlyph)
                ? new("FONT-GLYPH", $"「{name}」有缺字，请检查文字。")
                : new("FONT-SUBSTITUTION", $"「{name}」使用了字体或字形替代，实际字体为「{font.ResolvedFamily}」。"));
        }
        return new("1.7", "sRGB IEC61966-2.1", Options, [.. _pages], inks.ToImmutable(), _unmapped,
            _images, _lowest, _gradients, _transparency, used, fonts.IsComplete, notices.ToImmutable());
    }
}
