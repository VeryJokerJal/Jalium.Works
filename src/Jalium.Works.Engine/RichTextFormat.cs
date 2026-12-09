using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Jalium.Works.Engine;

internal static partial class RichTextFormat
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly PageSetup Letter = new(612, 792, 90, 72, 90, 72);
    private const int MaximumText = 24_000_000;
    private const int MaximumParagraphs = 100_000;
    private const int MaximumControlText = 8192;
    private const string IdentityDestination = "jaliumworksids";

    internal static (TextDocument Document, ImmutableArray<CompatibilityNotice> Notices) Read(byte[] bytes,
        CancellationToken token = default)
    {
        var root = Parse(bytes, token);
        var reader = new Reader(root, DocumentStore.Digest(bytes), token);
        var document = reader.Read();
        DocumentValidation.Validate(document);
        return (document, reader.Notices);
    }

    private readonly record struct CharacterState(int? Font, int? CodePage, TextFormat Format, bool Hidden = false)
    {
        internal static CharacterState Empty => new(null, null, new());
    }

    private readonly record struct ParagraphState(int? Style = null, ParagraphAlignment? Alignment = null, int? Outline = null,
        int Depth = 0, int? List = null, int Level = 0, TextParagraphLayout? Layout = null,
        TextParagraphPagination? Pagination = null, int? Leading = null, bool Multiple = false,
        TextTabAlignment TabAlignment = TextTabAlignment.Left, TextTabLeader TabLeader = TextTabLeader.None,
        bool SuppressLineNumbering = false);

    private readonly record struct State(CharacterState Character, ParagraphState Paragraph, int UnicodeFallback = 1);

    private static double Points(int value) => value / 20d;
    private static int Twips(double value) => (int)Math.Round(value * 20, MidpointRounding.AwayFromZero);
    private static string? Number(int? number) => number?.ToString(Invariant);
    private static bool Enabled(Token item) => item.Number != 0;
    private static string BookmarkKey(string name) => "bookmark:" + Convert.ToHexString(Encoding.UTF8.GetBytes(name.ToUpperInvariant()));
    private static bool MetadataProperty(string? name) => name is "title" or "subject" or "author" or "operator" or "keywords" or
        "comment" or "doccomm" or "category" or "company" or "manager" or "creatim" or "revtim" or "printim" or "buptim";

    private static ParagraphAlignment? Alignment(string? word) => word switch
    {
        "ql" => ParagraphAlignment.Left, "qr" => ParagraphAlignment.Right,
        "qc" => ParagraphAlignment.Center, "qj" => ParagraphAlignment.Justify, _ => null
    };

    private static string? Symbol(int? code) => code switch
    {
        (int)'\\' => "\\", (int)'{' => "{", (int)'}' => "}", (int)'~' => "\u00a0",
        (int)'_' => "\u2011", (int)'-' => "\u00ad", _ => null
    };

    private static string? Character(string? word) => word switch
    {
        "tab" => "\t", "line" or "softline" => "\n", "emdash" => "—", "endash" => "–", "emspace" => "\u2003",
        "enspace" => "\u2002", "qmspace" => "\u2005", "bullet" => "•", "lquote" => "‘", "rquote" => "’",
        "ldblquote" => "“", "rdblquote" => "”", "zwj" => "\u200d", "zwnj" => "\u200c", "ltrmark" => "\u200e", "rtlmark" => "\u200f",
        "page" => TextParagraphPagination.PageBreak.ToString(), "column" => TextColumnLayout.Break.ToString(), _ => null
    };

    private sealed class Identities(string seed)
    {
        private readonly Dictionary<string, Guid> _saved = new(StringComparer.Ordinal);
        private readonly HashSet<Guid> _used = [];

        internal void Import(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length > 8_000_000) return;
            foreach (var line in Encoding.ASCII.GetString(bytes).Split(' ', StringSplitOptions.RemoveEmptyEntries))
                if (line.Length > 33 && line[32] == ':' && Guid.TryParseExact(line.AsSpan(0, 32), "N", out var id) && id != Guid.Empty)
                    _saved.TryAdd(line[33..], id);
        }

        internal Guid Get(string key)
        {
            if (_saved.TryGetValue(key, out var prior) && _used.Add(prior)) return prior;
            var id = StableIds.From(seed, key);
            if (!_used.Add(id)) throw Invalid("对象标识");
            return id;
        }
    }
}
