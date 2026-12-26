using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text;
using System.Xml;

namespace Jalium.Works.Sdk;

public sealed record TimedTextCue(TimeSpan Start, TimeSpan End, string Text, string Speaker = "");

/// <summary>An immutable set of speech intervals, with an exclusive end. Overlapping speakers are allowed.</summary>
public sealed class TimedTextTrack
{
    public const int MaximumCues = 4096;
    public const int MaximumBytes = 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly ImmutableArray<TimeSpan> _until;
    public ImmutableArray<TimedTextCue> Cues { get; }
    public TimeSpan Duration => _until[^1];

    public TimedTextTrack(IEnumerable<TimedTextCue> cues)
    {
        ArgumentNullException.ThrowIfNull(cues);
        var values = ImmutableArray.CreateBuilder<TimedTextCue>();
        var ends = ImmutableArray.CreateBuilder<TimeSpan>();
        int size = 0;
        TimeSpan previous = TimeSpan.Zero, last = TimeSpan.Zero;
        foreach (var cue in cues)
        {
            if (values.Count == MaximumCues) throw new InvalidDataException("字幕条目超过 4096 条。");
            if (cue is null || cue.Start < previous || cue.End <= cue.Start || cue.End > TimeSpan.FromHours(100) - TimeSpan.FromMilliseconds(1))
                throw new InvalidDataException($"第 {values.Count + 1} 段时间无效，请按起点排序，并确保终点晚于起点。");
            if (string.IsNullOrWhiteSpace(cue.Text) || cue.Text.Length > 16_000 || cue.Speaker is null ||
                cue.Speaker.Length > 128 || cue.Speaker.Any(char.IsControl))
                throw new InvalidDataException($"请检查第 {values.Count + 1} 段的正文与讲者。");
            if ((size += cue.Text.Length + cue.Speaker.Length) > 500_000)
                throw new InvalidDataException("字幕总文字超过 500,000 个字符。");
            try { XmlConvert.VerifyXmlChars(cue.Text); XmlConvert.VerifyXmlChars(cue.Speaker); }
            catch (XmlException error) { throw new InvalidDataException("字幕中有不可用的字符。", error); }
            previous = cue.Start;
            if (cue.End > last) last = cue.End;
            values.Add(cue);
            ends.Add(last);
        }
        if (values.Count == 0) throw new InvalidDataException("没有可以使用的语音片段。");
        Cues = values.ToImmutable();
        _until = ends.ToImmutable();
    }

    /// <summary>Look up all speakers audible at this instant, even when the timeline seeks backwards.</summary>
    public ImmutableArray<TimedTextCue> At(TimeSpan position)
    {
        if (position < TimeSpan.Zero || position >= Duration) return [];
        int left = 0, right = _until.Length;
        while (left < right)
        {
            int middle = left + (right - left) / 2;
            if (_until[middle] <= position) left = middle + 1; else right = middle;
        }
        var hits = ImmutableArray.CreateBuilder<TimedTextCue>();
        for (int i = left; i < Cues.Length && Cues[i].Start <= position; i++)
            if (Cues[i].End > position) hits.Add(Cues[i]);
        return hits.ToImmutable();
    }

    public static TimedTextTrack Read(ReadOnlySpan<byte> data)
    {
        if (data.Length is 0 or > MaximumBytes) throw new InvalidDataException("请选择不超过 1 MiB 的非空字幕文件。");
        try { return Parse(Utf8.GetString(data)); }
        catch (DecoderFallbackException e) { throw new InvalidDataException("请使用 UTF-8 编码的字幕文件。", e); }
    }

    /// <summary>Read plain SRT or WebVTT. Positioning and visual markup are not retained.</summary>
    public static TimedTextTrack Parse(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Length > MaximumBytes) throw new InvalidDataException("字幕文字过长。");
        using var reader = new StringReader(source.TrimStart('\uFEFF'));
        string? first = reader.ReadLine();
        bool vtt = first == "WEBVTT" || first?.StartsWith("WEBVTT ", StringComparison.Ordinal) == true ||
            first?.StartsWith("WEBVTT\t", StringComparison.Ordinal) == true;
        if (vtt)
        {
            while (!string.IsNullOrWhiteSpace(first)) first = reader.ReadLine();
        }
        var cues = new List<TimedTextCue>();
        var content = new StringBuilder();
        while (first is not null)
        {
            if (string.IsNullOrWhiteSpace(first)) { first = reader.ReadLine(); continue; }
            if (vtt && (first is "NOTE" or "STYLE" or "REGION" ||
                first.StartsWith("NOTE ", StringComparison.Ordinal) || first.StartsWith("NOTE\t", StringComparison.Ordinal)))
            {
                while (!string.IsNullOrWhiteSpace(first)) first = reader.ReadLine();
                continue;
            }
            string timing = first;
            if (!timing.Contains("-->", StringComparison.Ordinal))
            {
                if (!vtt && !int.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                    throw new InvalidDataException("请选择 SRT 或 WebVTT 字幕文件。");
                timing = reader.ReadLine() ?? "";
            }
            int arrow = timing.IndexOf("-->", StringComparison.Ordinal);
            if (arrow < 1) throw new InvalidDataException($"第 {cues.Count + 1} 段缺少起止时间。");
            var start = ReadTime(timing[..arrow].Trim(), vtt);
            string endText = timing[(arrow + 3)..].Trim();
            int space = endText.AsSpan().IndexOfAny(' ', '\t');
            var end = ReadTime(space < 0 ? endText : endText[..space], vtt);

            content.Clear();
            string speaker = "";
            while ((first = reader.ReadLine()) is not null && !string.IsNullOrWhiteSpace(first))
            {
                if (content.Length != 0) content.Append('\n');
                string line = first;
                if (vtt && line.StartsWith("<v ", StringComparison.Ordinal) && line.IndexOf('>') is > 3 and var close)
                {
                    var voice = WebUtility.HtmlDecode(line[3..close].Trim());
                    if (content.Length == 0) { speaker = voice; line = line[(close + 1)..]; }
                    else line = voice + " " + line[(close + 1)..];
                }
                content.Append(PlainText(line));
                if (content.Length > 16_000) throw new InvalidDataException("每条字幕最多 16,000 个字符。");
            }
            cues.Add(new(start, end, content.ToString(), speaker));
            if (cues.Count > MaximumCues) throw new InvalidDataException("字幕条目超过 4096 条。");
        }
        return new(cues);
    }

    private static string PlainText(string input)
    {
        if (!input.Contains('<')) return WebUtility.HtmlDecode(input);
        var text = new StringBuilder();
        for (int p = 0; p < input.Length; p++)
        {
            if (input[p] == '<' && input.AsSpan(p, Math.Min(256, input.Length - p)).IndexOf('>') is > 0 and var size)
            {
                var tag = input.Substring(p + 1, size - 1);
                if (tag is "i" or "/i" or "b" or "/b" or "u" or "/u" or "/v" or "c" or "/c" or "ruby" or
                    "/ruby" or "rt" or "/rt" or "/font" or "/lang" || tag.StartsWith("c.", StringComparison.Ordinal) ||
                    tag.StartsWith("lang ", StringComparison.Ordinal) || tag.StartsWith("font ", StringComparison.Ordinal))
                { p += size; continue; }
            }
            text.Append(input[p]);
        }
        return WebUtility.HtmlDecode(text.ToString());
    }

    private static TimeSpan ReadTime(string value, bool webVtt)
    {
        if (value.Length is not (9 or 12)) throw Invalid();
        var parts = value.Split(':');
        if (parts.Length is < 2 or > 3 || !webVtt && parts.Length != 3) throw Invalid();
        var last = parts[^1];
        if (last.Length != 6 || last[2] != (webVtt ? '.' : ',')) throw Invalid();
        int hour = parts.Length == 2 ? 0 : Digits(parts[0], 2);
        int minute = Digits(parts[^2], 2), second = Digits(last[..2], 2), ms = Digits(last[3..], 3);
        if (minute >= 60 || second >= 60) throw Invalid();
        return new(0, hour, minute, second, ms);

        int Digits(string text, int count) => text.Length == count &&
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : throw Invalid();
        InvalidDataException Invalid() => new("字幕时间格式无效，请核对时、分、秒与毫秒。");
    }

    /// <summary>Write a portable UTF-8 WebVTT transcript with explicit speaker labels.</summary>
    public byte[] ToWebVtt()
    {
        var output = new StringBuilder("WEBVTT\n\n");
        foreach (var cue in Cues)
        {
            var start = cue.Start.Ticks / TimeSpan.TicksPerMillisecond;
            var end = (cue.End.Ticks + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond;
            output.Append(Stamp(start)).Append(" --> ").Append(Stamp(end)).Append('\n');
            var speaker = cue.Speaker.Trim();
            if (speaker.Length > 0) output.Append("<v ").Append(WebUtility.HtmlEncode(speaker)).Append('>');
            string text = WebUtility.HtmlEncode(cue.Text).ReplaceLineEndings("\n");
            output.Append(string.Join('\n', text.Split('\n').Select(line => string.IsNullOrWhiteSpace(line) ? "&#32;" : line)));
            if (speaker.Length > 0) output.Append("</v>");
            output.Append("\n\n");
            if (output.Length > MaximumBytes) throw new InvalidDataException("导出的字幕超过 1 MiB。");
        }
        string result = output.ToString();
        if (Utf8.GetByteCount(result) > MaximumBytes) throw new InvalidDataException("导出的字幕超过 1 MiB。");
        return Utf8.GetBytes(result);

        static string Stamp(long ms) => FormattableString.Invariant($"{ms / 3600000:00}:{ms / 60000 % 60:00}:{ms / 1000 % 60:00}.{ms % 1000:000}");
    }
}
