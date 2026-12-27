namespace Jalium.Works.Engine;

internal static class EastAsianLineBreaks
{
    internal const string Opening = "（〔［｛〈《「『【〖〘〚‘“";
    internal const string Closing = "、。，．：；！？）〕］｝〉》」』】〗〙〛’”·・‐‑–－々〻";

    internal static bool Prohibited(char left, char right) =>
        Opening.Contains(left) || Closing.Contains(right) || left is '(' or '[' or '{' ||
        right is ',' or '.' or ';' or ':' or '!' or '?' or ')' or ']' or '}' or '…' or '—' ||
        left is '\u00A0' or '\u202F' or '\u2060' || right is '\u00A0' or '\u202F' or '\u2060';
}
