using System.Text;

namespace Jalium.Works.Engine;

internal static partial class RichTextFormat
{
    private enum TokenKind { Word, Symbol, Text, Hex, Binary, Group }

    private readonly record struct Token(TokenKind Kind, string? Word = null, int? Number = null,
        ReadOnlyMemory<byte> Bytes = default, Group? Child = null);

    private sealed class Group
    {
        internal List<Token> Entries { get; } = [];
        internal bool IsIgnorable => Entries.Count > 0 && Entries[0] is { Kind: TokenKind.Symbol, Number: '*' };
        internal string? Destination => Entries.Count > (IsIgnorable ? 1 : 0) &&
            Entries[IsIgnorable ? 1 : 0] is { Kind: TokenKind.Word, Word: { } name } ? name : null;
        internal IEnumerable<Group> Groups => Entries.Where(item => item.Kind == TokenKind.Group).Select(item => item.Child!);
        internal Group? Find(string destination) => Groups.FirstOrDefault(group => group.Destination == destination);
        internal int? Value(string word) => Entries.FirstOrDefault(item => item.Word == word).Number;
        internal bool Has(string word) => Entries.Any(item => item.Word == word && item.Number != 0);
    }

    internal static bool Matches(ReadOnlySpan<byte> content)
    {
        content = content[HeaderOffset(content)..];
        return content.Length >= 6 && content.StartsWith("{\\rtf"u8) && IsDigit(content[5]);
    }

    private static int HeaderOffset(ReadOnlySpan<byte> input)
    {
        int cursor = input.StartsWith("\uFEFF"u8) ? 3 : 0;
        while (cursor < input.Length && input[cursor] is (byte)'\r' or (byte)'\n' or (byte)' ' or (byte)'\t') cursor++;
        return cursor;
    }

    private static Group Parse(byte[] bytes, CancellationToken token)
    {
        const int maximumTokens = 1_200_000;
        const int maximumDepth = 96;
        if (!Matches(bytes)) throw Invalid("文件头");
        int cursor = HeaderOffset(bytes);
        var parents = new Stack<Group>();
        var root = new Group();
        var current = root;
        int count = 0;
        bool closed = false;
        cursor++;
        while (cursor < bytes.Length)
        {
            if ((count & 1023) == 0) token.ThrowIfCancellationRequested();
            int start = cursor;
            byte value = bytes[cursor++];
            if (closed)
            {
                if (value is 0 or 9 or 10 or 13 or 32) continue;
                throw Invalid("结尾");
            }
            if (++count > maximumTokens) throw Invalid("控制项数量");
            switch (value)
            {
                case (byte)'{':
                    if (parents.Count == maximumDepth) throw Invalid("分组深度");
                    var child = new Group();
                    current.Entries.Add(new(TokenKind.Group, Child: child));
                    parents.Push(current);
                    current = child;
                    break;
                case (byte)'}':
                    if (!parents.TryPop(out var outer)) closed = true;
                    else current = outer;
                    break;
                case (byte)'\r' or (byte)'\n':
                    break;
                case (byte)'\\':
                    if (cursor == bytes.Length) throw Invalid("转义符");
                    byte control = bytes[cursor++];
                    if (IsLetter(control))
                    {
                        int first = cursor - 1;
                        while (cursor < bytes.Length && IsLetter(bytes[cursor])) cursor++;
                        if (cursor - first > 64) throw Invalid("控制字");
                        string word = Encoding.ASCII.GetString(bytes, first, cursor - first);
                        bool negative = cursor + 1 < bytes.Length && bytes[cursor] == '-' && IsDigit(bytes[cursor + 1]);
                        if (negative) cursor++;
                        int numberStart = cursor;
                        long number = 0;
                        while (cursor < bytes.Length && IsDigit(bytes[cursor]))
                        {
                            number = Math.Min((long)uint.MaxValue + 1, number * 10 + bytes[cursor++] - '0');
                        }
                        int? parameter = cursor == numberStart || number > uint.MaxValue ? null :
                            unchecked((int)(negative ? -number : number));
                        if (cursor < bytes.Length && bytes[cursor] == ' ') cursor++;
                        if (word == "bin")
                        {
                            if (parameter is not { } length || length < 0 || length > bytes.Length - cursor)
                                throw Invalid("二进制数据");
                            current.Entries.Add(new(TokenKind.Binary, Number: length, Bytes: bytes.AsMemory(cursor, length)));
                            cursor += length;
                        }
                        else current.Entries.Add(new(TokenKind.Word, word, parameter));
                    }
                    else if (control == '\'')
                    {
                        if (cursor > bytes.Length - 2 || HexDigit(bytes[cursor]) is not (>= 0 and var high) ||
                            HexDigit(bytes[cursor + 1]) is not (>= 0 and var low))
                            throw Invalid("十六进制文字");
                        cursor += 2;
                        current.Entries.Add(new(TokenKind.Hex, Number: high * 16 + low));
                    }
                    else if (control is 10 or 13)
                    {
                        if (control == 13 && cursor < bytes.Length && bytes[cursor] == 10) cursor++;
                        current.Entries.Add(new(TokenKind.Word, "par"));
                    }
                    else current.Entries.Add(new(TokenKind.Symbol, Number: control));
                    break;
                default:
                    while (cursor < bytes.Length && bytes[cursor] is not ((byte)'{' or (byte)'}' or (byte)'\\' or 10 or 13)) cursor++;
                    current.Entries.Add(new(TokenKind.Text, Bytes: bytes.AsMemory(start, cursor - start)));
                    break;
            }
        }
        if (!closed || root.Destination != "rtf" || root.Value("rtf") != 1) throw Invalid("文档结构");
        return root;
    }

    private static int HexDigit(byte value) => value switch
    {
        >= (byte)'0' and <= (byte)'9' => value - '0',
        >= (byte)'A' and <= (byte)'F' => value - 'A' + 10,
        >= (byte)'a' and <= (byte)'f' => value - 'a' + 10,
        _ => -1
    };

    private static bool IsLetter(byte value) => value is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z';
    private static bool IsDigit(byte value) => value is >= (byte)'0' and <= (byte)'9';
    private static InvalidDataException Invalid(string part) => new($"RTF 的{part}无效或超出容量。");
}
