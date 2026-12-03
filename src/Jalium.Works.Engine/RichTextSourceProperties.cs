using System.Text;

namespace Jalium.Works.Engine;

internal static partial class RichTextFormat
{
    private sealed partial class Reader
    {
        private readonly HashSet<Group> _sourceProperties = [];

        private void InitializeDecoding()
        {
            _documentCodePage = root.Value("ansicpg") ?? (root.Has("mac") ? 10000 : root.Has("pca") ? 850 : root.Has("pc") ? 437 : 1252);
            _defaultFont = root.Value("deff") ?? 0;
            ReadFonts(root.Find("fonttbl"));
        }

        private void ReadSourceProperties()
        {
            foreach (var property in root.Groups)
                if (PassiveProperty(property) || UnicodeProperties(property) is not null)
                    _sourceProperties.Add(property);
            if (_sourceProperties.Count != 0 || root.Find("info") is { } info && info.Groups.Any(group => MetadataProperty(group.Destination)))
                Loss("RTF-METADATA", "文档属性", "文档属性与原有 RTF 专用数据可随 RTF 保存。");
        }

        internal void WriteSourceProperties(StringBuilder output)
        {
            InitializeDecoding();
            if (root.Find("info") is { } info)
            {
                output.Append(@"{\info ");
                foreach (var property in info.Groups)
                {
                    token.ThrowIfCancellationRequested();
                    if (property.Destination is not { } name || !MetadataProperty(name)) continue;
                    output.Append(property.IsIgnorable ? @"{\*" : "{");
                    Word(output, name);
                    if (name is "creatim" or "revtim" or "printim" or "buptim")
                    {
                        foreach (string part in new[] { "yr", "mo", "dy", "hr", "min", "sec" })
                            if (property.Value(part) is { } number) Word(output, part, number);
                    }
                    else Text(output, Plain(property, CharacterState.Empty, limit: 65_536));
                    output.Append('}');
                }
                output.AppendLine("}");
            }
            foreach (var group in root.Groups)
            {
                if (UnicodeProperties(group) is { } alternate)
                    foreach (var property in alternate.Groups) WriteProperty(property, alternate.Value("uc"));
                else WriteProperty(group);
            }

            void WriteProperty(Group property, int? unicodeFallback = null)
            {
                if (!PassiveProperty(property)) return;
                output.Append(@"{\*");
                Word(output, property.Destination!);
                if (property.Destination == "datastore")
                {
                    foreach (var item in property.Entries)
                        if (item.Kind == TokenKind.Text)
                            foreach (byte value in item.Bytes.Span)
                                if (HexDigit(value) >= 0) output.Append((char)value);
                }
                else Text(output, Plain(property, CharacterState.Empty, limit: MaximumControlText, unicodeFallback: unicodeFallback));
                output.AppendLine("}");
            }
        }

        private static bool PassiveProperty(Group group) => group.Destination switch
        {
            "datastore" => group.IsIgnorable && IsHexData(group),
            "fchars" or "lchars" or "wgrffmtfilter" => group.IsIgnorable,
            _ => false
        };

        private static Group? UnicodeProperties(Group group)
        {
            if (group.Destination != "upr" || group.Find("ud") is not { } branch || !branch.Groups.Any()) return null;
            foreach (var item in branch.Entries.Skip(2))
            {
                if (item.Child is { IsIgnorable: true, Destination: "fchars" or "lchars" }) continue;
                if (item is { Word: "uc", Number: >= 0 and <= 64 }) continue;
                if (item.Kind == TokenKind.Text && item.Bytes.Span.Trim((byte)' ').IsEmpty) continue;
                return null;
            }
            return branch;
        }

        private static bool IsHexData(Group group)
        {
            int digits = 0;
            for (int i = 2; i < group.Entries.Count; i++)
            {
                if (group.Entries[i] is not { Kind: TokenKind.Text, Bytes: var bytes }) return false;
                foreach (byte value in bytes.Span)
                {
                    if (value is 9 or 10 or 13 or 32) continue;
                    if (HexDigit(value) < 0 || ++digits > 16_000_000) return false;
                }
            }
            return digits > 0 && (digits & 1) == 0;
        }
    }
}
