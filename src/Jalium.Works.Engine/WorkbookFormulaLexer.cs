namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private sealed class FormulaLexer(string source, bool german = false, bool pivotItems = false)
    {
        private readonly string _source = source;
        private readonly char _decimalSeparator = german ? ',' : '.';
        private int _cursor;
        private int _tokens;
        private int _arrayDepth;

        internal int TokenStart { get; private set; }
        internal int Cursor => _cursor;
        internal bool HasSpaceAfter(int end) => TokenStart > end && _source.AsSpan(end, TokenStart - end).Contains(' ');
        internal bool FollowedByColon => _source.AsSpan(_cursor).TrimStart().StartsWith(":");
        internal FormulaSyntaxException Error(WorksheetFormulaIssue code) => new(code, TokenStart, _cursor);

        internal bool HasSheetEndpoint() => ReadEndpoint((endpoint, following, _) =>
            endpoint.Kind is TokenKind.Word or TokenKind.SheetName or TokenKind.Number &&
            following is { Kind: TokenKind.Symbol, Text: "!" });

        internal bool HasDirectEndpoint(Func<Token, bool> accepts) => ReadEndpoint((endpoint, following, space) =>
            accepts(endpoint) && following is not { Kind: TokenKind.Symbol, Text: "!" or "#" } &&
            (following is not { Kind: TokenKind.Symbol, Text: "(" } || space));

        private bool ReadEndpoint(Func<Token, Token, bool, bool> accepts)
        {
            int cursor = _cursor, tokens = _tokens, arrayDepth = _arrayDepth, start = TokenStart;
            try
            {
                var endpoint = Next();
                int end = _cursor;
                var following = Next();
                return accepts(endpoint, following, HasSpaceAfter(end));
            }
            finally
            {
                _cursor = cursor;
                _tokens = tokens;
                _arrayDepth = arrayDepth;
                TokenStart = start;
            }
        }

        internal Token Next()
        {
            while (_cursor < _source.Length && char.IsWhiteSpace(_source[_cursor]))
                _cursor++;
            TokenStart = _cursor;
            if (++_tokens > 1024)
                throw Error(WorksheetFormulaIssue.ComplexityLimit);
            if (_cursor == _source.Length)
                return new(TokenKind.End, "");
            int start = _cursor;
            char first = _source[_cursor++];
            if (first == '[' && pivotItems) return PivotItemBracket(start);
            if (first == '[')
            {
                if (!StructuredTableSelection.TryReadBracket(_source, start, out int bracketEnd))
                    throw new FormulaSyntaxException(WorksheetFormulaIssue.UnclosedBracket, start, _source.Length);
                _cursor = bracketEnd;
                return new(TokenKind.TableSpecifier, _source[start.._cursor]);
            }
            if (first is '"' or '\'')
                return Quoted(first);
            if (german)
            {
                if (first == '{') _arrayDepth++;
                if (first == '}') _arrayDepth--;
                if (_arrayDepth > 0 && first is ('.' or '\\') || _arrayDepth == 0 && first == ';')
                    return new(TokenKind.Symbol, ",");
            }
            if (char.IsAsciiDigit(first) || (first == _decimalSeparator && _cursor < _source.Length && char.IsAsciiDigit(_source[_cursor])))
            {
                while (_cursor < _source.Length && (char.IsAsciiDigit(_source[_cursor]) || _source[_cursor] == _decimalSeparator))
                    _cursor++;
                if (_cursor < _source.Length && _source[_cursor] is 'e' or 'E')
                {
                    _cursor++;
                    if (_cursor < _source.Length && _source[_cursor] is '+' or '-')
                        _cursor++;
                    while (_cursor < _source.Length && char.IsAsciiDigit(_source[_cursor]))
                        _cursor++;
                }
                string number = _source[start.._cursor];
                return new(TokenKind.Number, german ? number.Replace(',', '.') : number);
            }
            if (char.IsLetter(first) || first is '_' or '$' or '\\')
            {
                while (_cursor < _source.Length && (char.IsLetterOrDigit(_source[_cursor]) ||
                       _source[_cursor] is '_' or '$' || _arrayDepth == 0 && _source[_cursor] is ('.' or '\\')))
                    _cursor++;
                string word = _source[start.._cursor];
                if (_arrayDepth > 0 && GermanBooleans.TryGetValue(word, out var boolean)) word = boolean;
                return new(TokenKind.Word, word);
            }
            if (first == '#')
            {
                if (_cursor == _source.Length || !IsErrorLetter(_source[_cursor]) && _source[_cursor] != '0')
                    return new(TokenKind.Symbol, "#");
                while (_cursor < _source.Length && (IsErrorLetter(_source[_cursor]) || char.IsAsciiDigit(_source[_cursor]) ||
                       _source[_cursor] is '/' or '!' or '?' or '_'))
                    _cursor++;
                string error = _source[start.._cursor].ToUpperInvariant();
                return new(TokenKind.Error, german && CanonicalErrors.TryGetValue(error, out var canonical) ? canonical : error);
            }
            if (german && first == ',')
                throw Error(WorksheetFormulaIssue.InvalidSeparator);
            if (_cursor < _source.Length && (first is '<' or '>' && _source[_cursor] == '=' || first == '<' && _source[_cursor] == '>'))
                _cursor++;
            return new(TokenKind.Symbol, _source[start.._cursor]);
        }

        private Token PivotItemBracket(int start)
        {
            bool quoted = false;
            while (_cursor < _source.Length)
            {
                char next = _source[_cursor++];
                if (next == '\'')
                {
                    if (quoted && _cursor < _source.Length && _source[_cursor] == '\'') _cursor++;
                    else quoted = !quoted;
                }
                else if (!quoted && next == ']')
                    return new(TokenKind.TableSpecifier, _source[start.._cursor]);
            }
            throw Error(WorksheetFormulaIssue.UnclosedBracket);
        }

        private bool IsErrorLetter(char value) => german ? char.IsLetter(value) : char.IsAsciiLetter(value);

        private Token Quoted(char delimiter)
        {
            var result = new System.Text.StringBuilder();
            while (_cursor < _source.Length)
            {
                char next = _source[_cursor++];
                if (next == delimiter)
                {
                    if (_cursor == _source.Length || _source[_cursor] != delimiter)
                        return new(delimiter == '"' ? TokenKind.String : TokenKind.SheetName, result.ToString());
                    _cursor++;
                }
                result.Append(next);
            }
            throw Error(delimiter == '"' ? WorksheetFormulaIssue.UnclosedString : WorksheetFormulaIssue.UnclosedSheetName);
        }
    }
}
