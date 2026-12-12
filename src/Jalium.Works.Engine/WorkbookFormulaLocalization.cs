using System.Text;

namespace Jalium.Works.Engine;

/// <summary>Formula entry and display conventions supported by the workbook engine.</summary>
public enum WorksheetFormulaLocale { EnUs, ZhCn, DeDe }

public sealed partial class WorkbookCalculation
{
    private static readonly Dictionary<string, string> GermanFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AND"] = "UND", ["AREAS"] = "BEREICHE", ["AVERAGE"] = "MITTELWERT", ["AVERAGEIF"] = "MITTELWERTWENN",
        ["AVERAGEIFS"] = "MITTELWERTWENNS", ["CONCAT"] = "TEXTKETTE", ["CONCATENATE"] = "VERKETTEN",
        ["CORREL"] = "KORREL", ["COUNT"] = "ANZAHL", ["COUNTA"] = "ANZAHL2", ["COUNTIF"] = "ZÄHLENWENN",
        ["COUNTIFS"] = "ZÄHLENWENNS", ["COVAR"] = "KOVAR", ["COVARIANCE.P"] = "KOVARIANZ.P",
        ["COVARIANCE.S"] = "KOVARIANZ.S", ["DATE"] = "DATUM", ["DATEVALUE"] = "DATWERT", ["DAY"] = "TAG",
        ["DAYS"] = "TAGE", ["DAYS360"] = "TAGE360", ["DROP"] = "WEGLASSEN", ["EDATE"] = "EDATUM", ["EOMONTH"] = "MONATSENDE",
        ["FALSE"] = "FALSCH", ["FORECAST"] = "SCHÄTZER", ["FORECAST.LINEAR"] = "PROGNOSE.LINEAR",
        ["FV"] = "ZW", ["HLOOKUP"] = "WVERWEIS", ["HOUR"] = "STUNDE", ["HSTACK"] = "HSTAPELN",
        ["IF"] = "WENN", ["IFERROR"] = "WENNFEHLER", ["IFNA"] = "WENNNV", ["INDIRECT"] = "INDIREKT", ["INT"] = "GANZZAHL",
        ["INTERCEPT"] = "ACHSENABSCHNITT", ["IPMT"] = "ZINSZ", ["IRR"] = "IKV",
        ["ISBLANK"] = "ISTLEER", ["ISERR"] = "ISTFEHL", ["ISERROR"] = "ISTFEHLER", ["ISLOGICAL"] = "ISTLOG",
        ["ISNA"] = "ISTNV", ["ISNONTEXT"] = "ISTKTEXT", ["ISNUMBER"] = "ISTZAHL", ["ISOMITTED"] = "ISTAUSGELASSEN",
        ["ISTEXT"] = "ISTTEXT", ["LEN"] = "LÄNGE", ["LOOKUP"] = "VERWEIS", ["LOWER"] = "KLEIN",
        ["CHAR"] = "ZEICHEN", ["UNICHAR"] = "UNIZEICHEN", ["NUMBERVALUE"] = "ZAHLENWERT",
        ["PROPER"] = "GROSS2", ["CLEAN"] = "SÄUBERN", ["REPT"] = "WIEDERHOLEN", ["EXACT"] = "IDENTISCH",
        ["LEFT"] = "LINKS", ["RIGHT"] = "RECHTS", ["MID"] = "TEIL", ["FIND"] = "FINDEN", ["SEARCH"] = "SUCHEN",
        ["REPLACE"] = "ERSETZEN", ["SUBSTITUTE"] = "WECHSELN", ["LENB"] = "LÄNGEB",
        ["LEFTB"] = "LINKSB", ["RIGHTB"] = "RECHTSB", ["MIDB"] = "TEILB", ["FINDB"] = "FINDENB",
        ["SEARCHB"] = "SUCHENB", ["REPLACEB"] = "ERSETZENB",
        ["MAP"] = "KARTE", ["MATCH"] = "VERGLEICH", ["MIRR"] = "QIKV", ["MOD"] = "REST",
        ["MONTH"] = "MONAT", ["NA"] = "NV", ["NETWORKDAYS"] = "NETTOARBEITSTAGE", ["NETWORKDAYS.INTL"] = "NETTOARBEITSTAGE.INTL",
        ["NORM.DIST"] = "NORM.VERT", ["NORM.S.DIST"] = "NORM.S.VERT",
        ["NORMDIST"] = "NORMVERT", ["NORMINV"] = "NORMINV", ["NORMSDIST"] = "STANDNORMVERT",
        ["NORMSINV"] = "STANDNORMINV", ["NOT"] = "NICHT", ["NOW"] = "JETZT", ["NPER"] = "ZZR",
        ["NPV"] = "NBW", ["OFFSET"] = "BEREICH.VERSCHIEBEN", ["OR"] = "ODER", ["PMT"] = "RMZ",
        ["POWER"] = "POTENZ", ["PPMT"] = "KAPZ", ["PV"] = "BW", ["RANDARRAY"] = "ZUFALLSMATRIX",
        ["RATE"] = "ZINS", ["ROUND"] = "RUNDEN", ["RSQ"] = "BESTIMMTHEITSMASS", ["SECOND"] = "SEKUNDE",
        ["SEQUENCE"] = "SEQUENZ", ["SLOPE"] = "STEIGUNG", ["SORT"] = "SORTIEREN", ["SORTBY"] = "SORTIERENNACH",
        ["SQRT"] = "WURZEL", ["STDEV"] = "STABW", ["STDEV.P"] = "STABW.N", ["STDEV.S"] = "STABW.S",
        ["STDEVP"] = "STABWN", ["SUBTOTAL"] = "TEILERGEBNIS", ["SUM"] = "SUMME", ["SUMIF"] = "SUMMEWENN",
        ["SUMIFS"] = "SUMMEWENNS", ["SUMPRODUCT"] = "SUMMENPRODUKT", ["TAKE"] = "ÜBERNEHMEN",
        ["TEXTAFTER"] = "TEXTNACH", ["TEXTBEFORE"] = "TEXTVOR", ["TEXTJOIN"] = "TEXTVERKETTEN", ["TEXTSPLIT"] = "TEXTTEILEN",
        ["TIME"] = "ZEIT",
        ["TIMEVALUE"] = "ZEITWERT", ["TOCOL"] = "ZUSPALTE", ["TODAY"] = "HEUTE", ["TOROW"] = "ZUZEILE", ["TRANSPOSE"] = "MTRANS",
        ["TRIM"] = "GLÄTTEN", ["TRUE"] = "WAHR", ["UNIQUE"] = "EINDEUTIG", ["UPPER"] = "GROSS",
        ["VALUE"] = "WERT", ["VAR"] = "VARIANZ",
        ["VARP"] = "VARIANZEN", ["VLOOKUP"] = "SVERWEIS", ["VSTACK"] = "VSTAPELN", ["WORKDAY"] = "ARBEITSTAG",
        ["WORKDAY.INTL"] = "ARBEITSTAG.INTL", ["XIRR"] = "XINTZINSFUSS", ["XLOOKUP"] = "XVERWEIS",
        ["XMATCH"] = "XVERGLEICH", ["XNPV"] = "XKAPITALWERT", ["YEAR"] = "JAHR", ["YEARFRAC"] = "BRTEILJAHRE"
    };

    private static readonly Dictionary<string, string> CanonicalFunctions = ReverseAliases(GermanFunctions);
    private static readonly Dictionary<string, string> GermanErrors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["#N/A"] = "#NV", ["#VALUE!"] = "#WERT!", ["#REF!"] = "#BEZUG!",
        ["#NUM!"] = "#ZAHL!", ["#SPILL!"] = "#ÜBERLAUF!", ["#CALC!"] = "#KALK!"
    };
    private static readonly Dictionary<string, string> CanonicalErrors = ReverseAliases(GermanErrors);
    private static readonly Dictionary<string, string> GermanBooleans = new(StringComparer.OrdinalIgnoreCase)
    {
        ["WAHR"] = "TRUE", ["FALSCH"] = "FALSE"
    };

    private static Dictionary<string, string> ReverseAliases(Dictionary<string, string> aliases) =>
        aliases.ToDictionary(alias => alias.Value, alias => alias.Key, StringComparer.OrdinalIgnoreCase);

    /// <summary>Formats a canonical formula in the selected locale. Unparseable stored expressions are returned verbatim.</summary>
    public static string LocalizeFormula(string formula, WorksheetFormulaLocale locale,
        WorkbookDocument? workbook = null, Guid? sheetId = null)
    {
        ValidateFormulaLocale(formula, locale);
        if (locale != WorksheetFormulaLocale.DeDe || !formula.StartsWith('=')) return formula;
        return TryTranslateGermanFormula(formula, toCanonical: false, workbook, sheetId, out var localized) ? localized : formula;
    }

    /// <summary>Converts a localized expression to workbook syntax. A German syntax error leaves the input unchanged and returns false.</summary>
    public static bool TryCanonicalFormula(string formula, WorksheetFormulaLocale locale, out string canonical,
        WorkbookDocument? workbook = null, Guid? sheetId = null)
    {
        ValidateFormulaLocale(formula, locale);
        canonical = formula;
        return locale != WorksheetFormulaLocale.DeDe || !formula.StartsWith('=') ||
            TryTranslateGermanFormula(formula, toCanonical: true, workbook, sheetId, out canonical);
    }

    internal static bool IsFormulaSyntaxValid(string formula)
    {
        if (formula is not { Length: > 1 } || formula[0] != '=') return false;
        try { _ = new FormulaParser(formula[1..]).Parse(); return true; }
        catch (FormulaSyntaxException) { return false; }
    }

    internal static bool IsDefinedNameFormulaSyntaxValid(string formula) => ReadAuditExpression(formula, definedName: true) is not null;

    internal static string LocalizeDefinedNameFormula(string formula, WorksheetFormulaLocale locale, WorkbookDocument workbook, Guid? scope)
    {
        ValidateFormulaLocale(formula, locale);
        return locale == WorksheetFormulaLocale.DeDe && formula.StartsWith('=') &&
            TryTranslateGermanFormula(formula, toCanonical: false, workbook, scope, out string localized, definedName: true)
            ? localized : formula;
    }

    internal static bool TryCanonicalDefinedNameFormula(string formula, WorksheetFormulaLocale locale, WorkbookDocument workbook,
        Guid? scope, out string canonical)
    {
        ValidateFormulaLocale(formula, locale);
        canonical = formula;
        return formula.StartsWith('=') && (locale == WorksheetFormulaLocale.DeDe
            ? TryTranslateGermanFormula(formula, toCanonical: true, workbook, scope, out canonical, definedName: true)
            : IsDefinedNameFormulaSyntaxValid(formula));
    }

    private static void ValidateFormulaLocale(string formula, WorksheetFormulaLocale locale)
    {
        ArgumentNullException.ThrowIfNull(formula);
        if (locale is not (WorksheetFormulaLocale.EnUs or WorksheetFormulaLocale.ZhCn or WorksheetFormulaLocale.DeDe))
            throw new ArgumentOutOfRangeException(nameof(locale));
    }

    private static bool TryTranslateGermanFormula(string formula, bool toCanonical, WorkbookDocument? workbook,
        Guid? sheetId, out string translated, bool definedName = false)
    {
        translated = formula;
        string source = formula[1..];
        Expression root;
        try { root = new FormulaParser(source, german: toCanonical, definedName: definedName).Parse(); }
        catch (FormulaSyntaxException) { return false; }

        var aliases = toCanonical ? CanonicalFunctions : GermanFunctions;
        var patches = new Dictionary<int, string>();
        var defined = workbook?.DefinedNames.Where(definition => definition.WorksheetId is null || definition.WorksheetId == sheetId)
            .Select(definition => definition.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Visit(root, defined);

        var result = new StringBuilder(formula.Length).Append('=');
        var lexer = new FormulaLexer(source, german: toCanonical);
        int end = 0;
        int arrayDepth = 0;
        for (Token token = lexer.Next(); token.Kind != TokenKind.End; token = lexer.Next())
        {
            int start = lexer.TokenStart;
            result.Append(source.AsSpan(end, start - end));
            end = lexer.Cursor;
            var raw = source.AsSpan(start, end - start);
            if (patches.TryGetValue(start, out string? replacement)) result.Append(replacement);
            else if (token.Kind == TokenKind.Number)
                result.Append(toCanonical ? token.Text : token.Text.Replace('.', ','));
            else if (token.Kind == TokenKind.Error && (toCanonical ? CanonicalErrors : GermanErrors).TryGetValue(raw.ToString(), out var error))
                result.Append(error);
            else if (toCanonical && token.Kind == TokenKind.Word && arrayDepth > 0)
                result.Append(token.Text);
            else if (token.Kind == TokenKind.Symbol && (token.Text == "," || token.Text == ";"))
                result.Append(toCanonical ? token.Text : token.Text == "," && arrayDepth > 0 ? "." : ";");
            else result.Append(raw);
            if (token.Kind != TokenKind.Symbol) continue;
            if (token.Text == "{") arrayDepth++;
            else if (token.Text == "}") arrayDepth--;
        }
        translated = result.Append(source.AsSpan(end)).ToString();
        return true;

        void Visit(Expression expression, HashSet<string>? scope)
        {
            switch (expression)
            {
                case Function function:
                    if (aliases.TryGetValue(function.NameText, out var alias) &&
                        scope?.Contains(BindingName(function.NameText)) != true && scope?.Contains(alias) != true)
                        patches[function.NameStart] = alias;
                    VisitArguments(function, scope);
                    break;
                case Literal { Value.Kind: FormulaValueKind.Boolean } literal when !toCanonical:
                    string boolean = literal.Value.Number == 0 ? "FALSE" : "TRUE";
                    if (scope?.Contains(GermanFunctions[boolean]) != true)
                        patches[literal.TokenStart] = GermanFunctions[boolean];
                    break;
                case NameReference { Sheet: null } name when toCanonical && scope?.Contains(BindingName(name.Name)) != true:
                    if (GermanBooleans.TryGetValue(name.Name, out string? canonical))
                        patches[name.NameStart] = canonical;
                    break;
                case Unary unary:
                    Visit(unary.Operand, scope);
                    break;
                case Binary binary:
                    Visit(binary.Left, scope);
                    Visit(binary.Right, scope);
                    break;
                case ComputedRange range:
                    Visit(range.First, scope);
                    Visit(range.Last, scope);
                    break;
                case ReferenceIntersection overlap:
                    Visit(overlap.Left, scope);
                    Visit(overlap.Right, scope);
                    break;
                case ImplicitIntersection intersection:
                    Visit(intersection.Operand, scope);
                    break;
                case LambdaCall call:
                    Visit(call.Target, scope);
                    foreach (var argument in call.Arguments) Visit(argument, scope);
                    break;
                case ArrayLiteral array:
                    // References and declarations are disallowed in a literal constant.
                    foreach (var item in array.Items) Visit(item, null);
                    break;
                case ReferenceUnion union:
                    foreach (var part in union.Parts) Visit(part, scope);
                    break;
            }
        }

        void VisitArguments(Function function, HashSet<string>? scope)
        {
            var arguments = function.Arguments;
            if (function.Name is not ("LAMBDA" or "LET") || arguments.Count == 0 ||
                scope?.Contains(BindingName(function.NameText)) == true)
            {
                foreach (var argument in arguments) Visit(argument, scope);
                return;
            }

            var local = scope is null ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : new(scope, StringComparer.OrdinalIgnoreCase);
            bool lambda = function.Name == "LAMBDA";
            for (int index = 0; index < arguments.Count - 1; index++)
            {
                if (!TryBindingName(arguments[index], lambda, out string variable))
                {
                    Visit(arguments[index], local);
                    continue;
                }
                if (!lambda && index + 1 < arguments.Count - 1)
                    Visit(arguments[++index], local);
                local.Add(variable);
            }
            Visit(arguments[^1], local);
        }
    }
}
