using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private const string SlidePartAction = "ppaction://hlinksldjump";
    private const string ShowJumpAction = "ppaction://hlinkshowjump?jump=";
    private const string CustomShowAction = "ppaction://customshow?";

    private sealed class SlideActionReader(PackageReader package, string part, IReadOnlyDictionary<string, Guid> slideIds,
        IReadOnlyList<Guid> slideOrder, IReadOnlyDictionary<uint, Guid> showIds, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        private bool _reported;

        internal SlideAction? Read(XElement shape)
        {
            var properties = shape.Elements().FirstOrDefault(element => element.Name.LocalName is "nvSpPr" or "nvCxnSpPr" or "nvPicPr" or "nvGraphicFramePr" or "nvGrpSpPr");
            var click = Child(Child(properties, "cNvPr"), "hlinkClick");
            if (!_reported && shape.Descendants().Any(element => element.Name.LocalName == "hlinkHover" ||
                element.Name.LocalName == "hlinkClick" && !ReferenceEquals(element, click))) Report();
            if (click is null) return null;

            string? action = Attr(click, "action"), id = RelationshipId(click), tip = Attr(click, "tooltip");
            SlideAction? item = null;
            if (string.Equals(action, SlidePartAction, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(id) && package.Related(part, "slide", id) is { } target && slideIds.TryGetValue(target, out Guid slide))
                    item = new(SlideActionKind.Slide, slide, ScreenTip: tip);
            }
            else if (action?.StartsWith(ShowJumpAction, StringComparison.OrdinalIgnoreCase) == true && string.IsNullOrEmpty(id))
            {
                string jump = action[ShowJumpAction.Length..];
                var kind = jump.ToLowerInvariant() switch
                {
                    "nextslide" => SlideActionKind.Next, "previousslide" => SlideActionKind.Previous,
                    "firstslide" => SlideActionKind.First, "lastslide" => SlideActionKind.Last,
                    "lastslideviewed" => SlideActionKind.LastViewed, "endshow" => SlideActionKind.EndShow,
                    _ => (SlideActionKind?)null
                };
                if (kind is { } relative) item = new(relative, ScreenTip: tip);
                else if (int.TryParse(jump, NumberStyles.None, CultureInfo.InvariantCulture, out int number) && number > 0 && number <= slideOrder.Count)
                    item = new(SlideActionKind.Slide, slideOrder[number - 1], ScreenTip: tip);
            }
            else if (action?.StartsWith(CustomShowAction, StringComparison.OrdinalIgnoreCase) == true && string.IsNullOrEmpty(id))
                item = ReadCustomShowAction(action.AsSpan(CustomShowAction.Length), tip, showIds);
            else if (string.IsNullOrEmpty(action) && !string.IsNullOrEmpty(id) && package.ExternalHyperlink(part, id) is { } address)
                item = new(SlideActionKind.External, Address: address, ScreenTip: tip);

            if (item is not { IsValid: true }) { Report(); return null; }
            if (click.HasElements || click.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration &&
                attribute.Name.LocalName is not ("id" or "action" or "tooltip" or "history"))) Report();
            if (item.Kind == SlideActionKind.External) package.PreserveExternal(part, id!);
            return item;
        }

        private void Report()
        {
            if (_reported) return;
            _reported = true;
            notices.Add(Loss("PPT-ACTIONS", part, "部分文字范围链接、悬停、声音或扩展放映动作仅随原件保留。"));
        }
    }

    private static SlideAction? ReadCustomShowAction(ReadOnlySpan<char> query, string? tip, IReadOnlyDictionary<uint, Guid> shows)
    {
        uint? number = null;
        bool? returns = null;
        foreach (var range in query.Split('&'))
        {
            var option = query[range];
            if (option.StartsWith("id=", StringComparison.OrdinalIgnoreCase) && number is null &&
                uint.TryParse(option[3..], NumberStyles.None, CultureInfo.InvariantCulture, out uint id))
                number = id;
            else if (option.StartsWith("return=", StringComparison.OrdinalIgnoreCase) && returns is null &&
                bool.TryParse(option[7..], out bool back))
                returns = back;
            else return null;
        }
        if (number is not { } target || !shows.TryGetValue(target, out var show)) return null;
        return new(SlideActionKind.CustomShow, ScreenTip: tip) { TargetCustomShowId = show, ReturnToCaller = returns == true };
    }

    private static string CustomShowTarget(SlideAction action, IReadOnlyDictionary<Guid, uint> showNumbers) =>
        CustomShowAction + "id=" + showNumbers[action.TargetCustomShowId!.Value].ToString(CultureInfo.InvariantCulture) +
        (action.ReturnToCaller ? "&return=true" : "");

    private static void PatchCustomShowAction(XElement shape, SlideAction? action, IReadOnlyDictionary<Guid, uint> showNumbers)
    {
        var properties = SlideNonVisualProperties(shape) ?? throw InvalidPresentationPatch();
        var click = Child(properties, "hlinkClick");
        if (action is null) { click?.Remove(); return; }
        XNamespace drawing = properties.Name.Namespace == P ? A : "http://purl.oclc.org/ooxml/drawingml/main";
        XNamespace relations = properties.Name.Namespace == P ? R : StrictRelationship.TrimEnd('/');
        var replacement = new XElement(drawing + "hlinkClick", new XAttribute(relations + "id", ""),
            new XAttribute("action", CustomShowTarget(action, showNumbers)),
            action.ScreenTip is { } tip ? new XAttribute("tooltip", tip) : null);
        if (click is null) properties.AddFirst(replacement);
        else click.ReplaceWith(replacement);
    }

    private static XElement? WriteSlideAction(SlideAction? item, int objectIndex, IReadOnlyDictionary<Guid, int> slideNumbers,
        IReadOnlyDictionary<Guid, uint> showNumbers, List<(string Id, string Type, string Target)> local, List<(string Id, string Type, string Target)> external)
    {
        if (item is null) return null;
        string id = "", action = "";
        switch (item.Kind)
        {
            case SlideActionKind.Slide:
                id = $"rIdAction{objectIndex + 1}";
                local.Add((id, "slide", $"slide{slideNumbers[item.TargetSlideId!.Value]}.xml"));
                action = SlidePartAction;
                break;
            case SlideActionKind.CustomShow:
                action = CustomShowTarget(item, showNumbers);
                break;
            case SlideActionKind.External:
                id = $"rIdAction{objectIndex + 1}";
                external.Add((id, "hyperlink", item.Address!));
                break;
            default:
                action = ShowJumpAction + (item.Kind switch
                {
                    SlideActionKind.Next => "nextslide", SlideActionKind.Previous => "previousslide",
                    SlideActionKind.First => "firstslide", SlideActionKind.Last => "lastslide",
                    SlideActionKind.LastViewed => "lastslideviewed", SlideActionKind.EndShow => "endshow",
                    _ => throw new InvalidDataException("未知的放映动作。")
                });
                break;
        }
        return new XElement(A + "hlinkClick", new XAttribute(R + "id", id),
            action.Length > 0 ? new XAttribute("action", action) : null,
            item.ScreenTip is { } tip ? new XAttribute("tooltip", tip) : null);
    }
}
