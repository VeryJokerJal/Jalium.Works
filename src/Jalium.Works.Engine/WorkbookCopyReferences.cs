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
        if (names.Count == 0) yield break;
        var tokens = Scan(formula);
        var bindings = CopyFormulaBindings(formula, tokens, names.Contains);
        for (int index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (token.Kind != ReferenceTokenKind.Word || !names.Contains(token.Text)) continue;
            var next = index + 1 < tokens.Count ? tokens[index + 1] : default;
            if (next.Text == "!" || next.Kind == ReferenceTokenKind.Bracket && token.End == next.Start) continue;
            if (index >= 2 && tokens[index - 1].Text == "!")
            {
                var qualifier = tokens[index - 2];
                if (index >= 3 && tokens[index - 3].Kind == ReferenceTokenKind.Bracket || qualifier.Kind is not
                    (ReferenceTokenKind.Word or ReferenceTokenKind.Sheet or ReferenceTokenKind.Bracket)) continue;
                string scope = DecodeSheet(qualifier);
                if (scope.StartsWith('[') && scope != WorkbookNames.WorkbookQualifier) continue;
                yield return new(token.Text, scope, qualifier.Start, token.End);
            }
            else if ((next.Text != "(" || WorkbookCalculation.MayCallDefinedName(token.Text)) &&
                     bindings?.Any(binding => binding.Shadows(token.Text, index)) != true)
                yield return new(token.Text, null, token.Start, token.End);
        }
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
        internal bool Shadows(string name, int position) => Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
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
            if (tokens[index].Kind != ReferenceTokenKind.Word || !closings.TryGetValue(index + 1, out int closing))
                continue;
            string function = tokens[index].Text;
            if (function.StartsWith(FutureFunctionPrefix, StringComparison.OrdinalIgnoreCase)) function = function[FutureFunctionPrefix.Length..];
            bool let = function.Equals("LET", StringComparison.OrdinalIgnoreCase);
            if (!let && !function.Equals("LAMBDA", StringComparison.OrdinalIgnoreCase)) continue;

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
                if (arguments[parameter + 1] != declaration + 2 || token.Kind != ReferenceTokenKind.Word || !candidate(token.Text))
                    continue;
                int scope = let ? arguments[parameter + 2] : arguments[^1];
                bindings.Add(new(token.Text, declaration, scope, closing));
            }
        }
        return bindings;
    }
}
