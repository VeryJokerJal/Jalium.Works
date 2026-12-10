using System.Text;

namespace Jalium.Works.Engine;

public static partial class WorkbookReferences
{
    internal static string RemapTableTokens(string formula, IReadOnlyDictionary<string, string> renamed,
        IReadOnlySet<string> scopedNames)
    {
        if (renamed.Count == 0) return formula;
        var tokens = Scan(formula);
        var bindings = CopyFormulaBindings(formula, tokens, renamed.ContainsKey);
        StringBuilder? rewritten = null;
        int start = 0;
        for (int index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (token.Kind != ReferenceTokenKind.Word || !renamed.TryGetValue(token.Text, out string? name)) continue;
            var prior = index == 0 ? default : tokens[index - 1];
            var next = index + 1 < tokens.Count ? tokens[index + 1] : default;
            if (prior.Text == "!" || prior.Kind == ReferenceTokenKind.Bracket && prior.End == token.Start || next.Text is "!" or "(")
                continue;
            bool structured = next.Kind == ReferenceTokenKind.Bracket && token.End == next.Start;
            if (!structured && (scopedNames.Contains(token.Text) ||
                bindings?.Any(binding => binding.Shadows(token.Text, index)) == true)) continue;
            (rewritten ??= new StringBuilder(formula.Length)).Append(formula.AsSpan(start, token.Start - start)).Append(name);
            if (structured && name == "#REF!") index++;
            start = tokens[index].End;
        }
        return rewritten is null ? formula : rewritten.Append(formula.AsSpan(start)).ToString();
    }

    internal static IEnumerable<string> CopiedNameDependencies(string formula, IReadOnlySet<string> names) =>
        UnqualifiedNames(formula, names).Select(token => token.Text);

    internal readonly record struct ClipboardNameReference(string Name, string? Scope, int Start, int End);

    internal static IEnumerable<ClipboardNameReference> ClipboardNameReferences(string formula, IReadOnlySet<string> names)
    {
        foreach (var reference in ReadDefinedNameTokens(formula, names))
            yield return new(reference.Name, reference.Scope, reference.QualifiedStart, reference.End);
    }

    internal readonly record struct DefinedNameToken(string Name, string? Scope, int QualifiedStart, int NameStart, int End,
        bool IsCall, bool IsRangeEndpoint, bool ReplacementIsShadowed);

    internal static string RewriteDefinedNameTokens(string formula, IReadOnlySet<string> names, string replacement,
        Func<DefinedNameToken, string?> rewrite)
    {
        StringBuilder? result = null;
        int copied = 0;
        foreach (var reference in ReadDefinedNameTokens(formula, names, replacement))
        {
            if (rewrite(reference) is not { } text || formula.AsSpan(reference.NameStart, reference.End - reference.NameStart).SequenceEqual(text)) continue;
            result ??= new StringBuilder(formula.Length);
            if (reference.IsRangeEndpoint && TryRangeAxis(replacement, out _, out _))
            {
                // Parentheses keep a renamed endpoint such as A a name, even when the other endpoint is also a column.
                result.Append(formula.AsSpan(copied, reference.QualifiedStart - copied)).Append('(')
                    .Append(formula.AsSpan(reference.QualifiedStart, reference.NameStart - reference.QualifiedStart)).Append(text).Append(')');
            }
            else result.Append(formula.AsSpan(copied, reference.NameStart - copied)).Append(text);
            copied = reference.End;
        }
        return result is null ? formula : result.Append(formula.AsSpan(copied)).ToString();
    }

    private static IEnumerable<DefinedNameToken> ReadDefinedNameTokens(string formula, IReadOnlySet<string> names,
        string? replacement = null)
    {
        if (names.Count == 0) yield break;
        var tokens = Scan(formula);
        HashSet<string>? bindingNames = null;
        var bindings = CopyFormulaBindings(formula, tokens, name =>
            (bindingNames ??= names.Select(WorkbookCalculation.BindingName).ToHashSet(StringComparer.OrdinalIgnoreCase)).Contains(name));
        for (int index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (token.Kind != ReferenceTokenKind.Word) continue;
            var prior = index > 0 ? tokens[index - 1] : default;
            var next = index + 1 < tokens.Count ? tokens[index + 1] : default;
            bool call = next.Text == "(";
            string name = call && prior.Text != "!" ? NativeFunctionName(token.Text) : token.Text;
            if (!names.Contains(name)) continue;
            if (next.Text == "!" || next.Kind == ReferenceTokenKind.Bracket && token.End == next.Start ||
                prior.Kind == ReferenceTokenKind.Bracket && prior.End == token.Start) continue;
            if (IsSheetSpanStart(tokens, index) || IsWholeAxisEndpoint(tokens, index)) continue;
            bool rangeEndpoint = prior.Text == ":" || next.Text == ":";
            if (index >= 2 && prior.Text == "!")
            {
                var qualifier = tokens[index - 2];
                if (index >= 3 && tokens[index - 3].Kind == ReferenceTokenKind.Bracket || qualifier.Kind is not
                    (ReferenceTokenKind.Word or ReferenceTokenKind.Sheet or ReferenceTokenKind.Bracket) ||
                    index >= 4 && IsSheetSpanStart(tokens, index - 4)) continue;
                string scope = DecodeSheet(qualifier);
                if (scope.StartsWith('[') && scope != WorkbookNames.WorkbookQualifier) continue;
                yield return new(name, scope, qualifier.Start, token.Start, token.End, call, rangeEndpoint, false);
            }
            else if ((!call || WorkbookCalculation.MayCallDefinedName(name)) &&
                     bindings?.Any(binding => binding.Shadows(name, index)) != true)
                yield return new(name, null, token.Start, token.Start, token.End, call, rangeEndpoint,
                    replacement is not null && bindings?.Any(binding => binding.Shadows(replacement, index)) == true);
        }
    }

    internal static string NativeFunctionName(string name) => name.Replace(FutureFunctionPrefix, "", StringComparison.OrdinalIgnoreCase)
        .Replace("_xlws.", "", StringComparison.OrdinalIgnoreCase);

    private static bool IsSheetSpanStart(List<ReferenceToken> tokens, int index) => index + 3 < tokens.Count &&
        (index == 0 || tokens[index - 1].Text != "!") && tokens[index + 1].Text == ":" && tokens[index + 3].Text == "!" &&
        tokens[index + 2].Kind is ReferenceTokenKind.Word or ReferenceTokenKind.Sheet;

    private static bool IsWholeAxisEndpoint(List<ReferenceToken> tokens, int index)
    {
        if (!TryRangeAxis(tokens[index].Text, out var axis, out _)) return false;
        return index + 2 < tokens.Count && tokens[index + 1].Text == ":" &&
                   TryRangeAxis(tokens[index + 2].Text, out var lastAxis, out _) && lastAxis == axis ||
               index >= 2 && tokens[index - 1].Text == ":" &&
                   TryRangeAxis(tokens[index - 2].Text, out var firstAxis, out _) && firstAxis == axis;
    }

    internal static IEnumerable<string> ExplicitFormulaSheets(string formula)
    {
        var tokens = Scan(formula);
        for (int index = 1; index < tokens.Count; index++)
            if (tokens[index].Text == "!" && tokens[index - 1].Kind is ReferenceTokenKind.Word or ReferenceTokenKind.Sheet or ReferenceTokenKind.Bracket)
                yield return DecodeSheet(tokens[index - 1]);
    }

    internal static bool NeedsSourceWorkbookForName(string formula)
    {
        var tokens = Scan(formula);
        for (int i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            string? next = i + 1 < tokens.Count ? tokens[i + 1].Text : null;
            if (token.Kind == ReferenceTokenKind.Bracket && (token.Text != WorkbookNames.WorkbookQualifier || next != "!") ||
                token.Kind == ReferenceTokenKind.Word && next == "(" && token.Text.Equals("INDIRECT", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string DecodeSheet(ReferenceToken token) => token.Kind == ReferenceTokenKind.Sheet
        ? token.Text[1..^1].Replace("''", "'", StringComparison.Ordinal) : token.Text;

    internal static string QualifyCopiedNames(string formula, IReadOnlySet<string> names, string sheet)
    {
        if (names.Count == 0) return formula;
        string qualifier = sheet == WorkbookNames.WorkbookQualifier ? WorkbookNames.WorkbookQualifier + "!" :
            "'" + sheet.Replace("'", "''", StringComparison.Ordinal) + "'!";
        int position = 0;
        StringBuilder? result = null;
        foreach (var token in UnqualifiedNames(formula, names))
        {
            (result ??= new StringBuilder(formula.Length)).Append(formula.AsSpan(position, token.Start - position))
                .Append(qualifier).Append(token.Text);
            position = token.End;
        }
        return result is null ? formula : result.Append(formula.AsSpan(position)).ToString();
    }

    private static IEnumerable<ReferenceToken> UnqualifiedNames(string formula, IReadOnlySet<string> names)
    {
        var tokens = Scan(formula);
        var bindings = CopyFormulaBindings(formula, tokens, names.Contains);
        for (int index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (token.Kind != ReferenceTokenKind.Word || !names.Contains(token.Text)) continue;
            var prior = index == 0 ? default : tokens[index - 1];
            var next = index + 1 < tokens.Count ? tokens[index + 1] : default;
            if (prior.Text == "!" || prior.Kind == ReferenceTokenKind.Bracket && prior.End == token.Start ||
                next.Text == "!" || next.Kind == ReferenceTokenKind.Bracket && token.End == next.Start ||
                next.Text == "(" && !WorkbookCalculation.MayCallDefinedName(token.Text) ||
                bindings?.Any(binding => binding.Shadows(token.Text, index)) == true) continue;
            yield return token;
        }
    }

    private readonly record struct CopyFormulaBinding(string Name, int Declaration, int Start, int End)
    {
        internal bool Shadows(string name, int position) => Name.Equals(WorkbookCalculation.BindingName(name), StringComparison.OrdinalIgnoreCase) &&
            (position == Declaration || position >= Start && position < End);
    }

    private static List<CopyFormulaBinding>? CopyFormulaBindings(string formula, List<ReferenceToken> tokens, Func<string, bool> candidate)
    {
        if (!formula.Contains("LET", StringComparison.OrdinalIgnoreCase) &&
            !formula.Contains("LAMBDA", StringComparison.OrdinalIgnoreCase)) return null;
        var closings = new Dictionary<int, int>();
        var openings = new Stack<int>();
        for (int index = 0; index < tokens.Count; index++)
        {
            if (tokens[index].Text == "(") openings.Push(index);
            else if (tokens[index].Text == ")" && openings.TryPop(out int start)) closings.Add(start, index);
        }
        var bindings = new List<CopyFormulaBinding>();
        for (int index = 0; index + 1 < tokens.Count; index++)
        {
            if (tokens[index].Kind != ReferenceTokenKind.Word || (index > 0 && tokens[index - 1].Text == "!") ||
                !closings.TryGetValue(index + 1, out int closing))
                continue;
            string function = NativeFunctionName(tokens[index].Text);
            bool let = function.Equals("LET", StringComparison.OrdinalIgnoreCase);
            if (!let && !function.Equals("LAMBDA", StringComparison.OrdinalIgnoreCase)) continue;
            if (bindings.Any(binding => binding.Shadows(function, index))) continue;

            var arguments = new List<int> { index + 2 };
            int arrayDepth = 0;
            for (int argument = index + 2; argument < closing; argument++)
            {
                if (closings.TryGetValue(argument, out int inner)) argument = inner;
                else if (tokens[argument].Text == "{") arrayDepth++;
                else if (tokens[argument].Text == "}") arrayDepth--;
                else if (arrayDepth == 0 && tokens[argument].Text == ",") arguments.Add(argument + 1);
            }
            if (arguments.Count < 2 || let && arguments.Count % 2 == 0) continue;
            for (int parameter = 0; parameter < arguments.Count - 1; parameter += let ? 2 : 1)
            {
                int declaration = arguments[parameter];
                var token = tokens[declaration];
                string name = WorkbookCalculation.BindingName(token.Text);
                if (arguments[parameter + 1] != declaration + 2 || token.Kind != ReferenceTokenKind.Word ||
                    !(candidate(token.Text) || candidate(name) || name.Equals("LET", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("LAMBDA", StringComparison.OrdinalIgnoreCase)))
                    continue;
                int scope = let ? arguments[parameter + 2] : arguments[^1];
                bindings.Add(new(name, declaration, scope, closing));
            }
        }
        return bindings;
    }
}
