namespace Jalium.Works.Engine;

/// <summary>Non-evaluating help for an in-progress formula. Index and name offsets are zero-based.
/// Positions refer to the UTF-16 draft, including the leading equals sign.</summary>
public sealed record WorksheetFormulaHint(WorkbookFunctionDefinition Function, string DisplayName, string Signature,
    int NameStart, int NameLength, int ArgumentIndex, string? Parameter, bool IsOptional, bool IsExtraArgument);

public sealed partial class WorkbookCalculation
{
    /// <summary>Finds the call containing the caret, even when strings or nested expressions are unfinished.</summary>
    public static WorksheetFormulaHint? GetFormulaHint(string formula, int caretIndex,
        WorksheetFormulaLocale locale = WorksheetFormulaLocale.EnUs, WorkbookDocument? workbook = null, Guid? sheetId = null)
    {
        ValidateFormulaLocale(formula, locale);
        if (caretIndex < 0 || caretIndex > formula.Length) throw new ArgumentOutOfRangeException(nameof(caretIndex));
        if (caretIndex < 3 || formula[0] != '=' || formula.Length > WorkbookNames.MaximumFormulaLength) return null;
        bool german = locale == WorksheetFormulaLocale.DeDe;
        if (WorkbookReferences.ActiveCall(formula[..caretIndex], german) is not { } call) return null;
        string name = WorkbookFunctionCatalog.CanonicalName(call.Name);
        if (workbook is not null && MayCallDefinedName(name) && workbook.DefinedNames.Any(item =>
            (item.WorksheetId is null || item.WorksheetId == sheetId) && item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            return null;
        string canonical = german ? CanonicalFunctions.GetValueOrDefault(name, name) : name;
        if (WorkbookFunctionCatalog.Find(canonical) is not { } definition) return null;

        string display = german ? GermanFunctions.GetValueOrDefault(definition.Name, definition.Name) : definition.Name;
        string arguments = definition.Signature[(definition.Name.Length + 1)..^1];
        string signature = display + "(" + arguments.Replace(",", german ? "; " : ", ", StringComparison.Ordinal) + ")";
        string[] parts = arguments.Length > 0 ? arguments.Split(',') : [];
        bool repeating = arguments.Contains('…');
        bool optional = false;
        string? parameter = null;
        for (int i = 0; i < parts.Length && i <= call.Argument; i++)
        {
            string part = parts[i];
            if (part.Contains('…')) break;
            if (part.StartsWith('[')) optional = true;
            if (i == call.Argument)
            {
                parameter = part.Trim('[', ']');
                break;
            }
            if (part.EndsWith(']')) optional = false;
        }
        bool extra = !repeating && call.Argument >= parts.Length && (parts.Length > 0 || call.HasInput);
        return new(definition, display, signature, call.Start, call.Name.Length,
            call.Argument, parameter, parameter is not null && optional, extra);
    }
}

public static partial class WorkbookReferences
{
    internal static (string Name, int Start, int Argument, bool HasInput)? ActiveCall(string draft, bool german)
    {
        var tokens = Scan(draft);
        var stack = new Stack<(int Open, int Argument)>();
        int braces = 0, brackets = 0;
        for (int index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            // Complete structured references, quoted sheet names and string literals are already atomic tokens.
            if (token.Text == "[") brackets++;
            if (token.Text == "]" && brackets > 0) { brackets--; continue; }
            if (brackets > 0) continue;
            if (token.Text == "{") braces++;
            if (token.Text == "}" && braces > 0) { braces--; continue; }
            if (braces > 0) continue;
            if (token.Text == "(") stack.Push((index, 0));
            else if (token.Text == ")")
            {
                if (!stack.TryPop(out _)) return null;
            }
            else if (token.Text == (german ? ";" : ",") && stack.TryPop(out var current))
            {
                stack.Push((current.Open, current.Argument + 1));
                if (german) tokens[index] = token with { Text = "," };
            }
            else if (german && token.Text == ",") tokens[index] = token with { Text = "." };
        }

        foreach (var (open, argument) in stack)
        {
            int index = open - 1;
            if (index < 0 || tokens[index].Kind != ReferenceTokenKind.Word) continue;
            if (index > 0 && (tokens[index - 1].Text == "!" || tokens[index - 1].Kind == ReferenceTokenKind.Bracket)) return null;
            var name = tokens[index];
            bool hasInput = open + 1 < tokens.Count;
            // Supply missing closing tokens only to the scope reader. The user's draft remains untouched.
            for (int depth = 0; depth < stack.Count; depth++)
                tokens.Add(new(draft.Length, draft.Length, ")", ReferenceTokenKind.Other));
            var scopes = CopyFormulaBindings(draft, tokens, value => value.Equals(name.Text, StringComparison.OrdinalIgnoreCase));
            if (scopes?.Any(scope => scope.Shadows(name.Text, index)) == true) return null;
            return (name.Text, name.Start, argument, hasInput);
        }
        return null;
    }
}
