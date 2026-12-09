using System.Collections.Immutable;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentPresentation
{
    private sealed partial class Reader
    {
        private ImmutableArray<PresentationCustomShow> ReadCustomShows(XElement? settings, XElement[] pages, Guid[] pageIds, out Guid? initial)
        {
            initial = null;
            if (settings is null) return [];
            var pagesByName = pages.Select((page, index) => (Name: Value(page, Draw + "name"), Id: pageIds[index]))
                .Where(entry => !string.IsNullOrEmpty(entry.Name)).GroupBy(entry => entry.Name!, StringComparer.Ordinal)
                .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single().Id, StringComparer.Ordinal);
            var shows = ImmutableArray.CreateBuilder<PresentationCustomShow>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool limited = settings.Attributes().Any(attribute => !attribute.IsNamespaceDeclaration && attribute.Name != Presentation + "show");
            int entries = 0;
            foreach (var element in settings.Elements())
            {
                _token.ThrowIfCancellationRequested();
                if (shows.Count >= PresentationCustomShows.MaximumShows) { limited = true; break; }
                if (element.Name != Presentation + "show" || Value(element, Presentation + "name") is not { } name ||
                    !PresentationCustomShows.ValidName(name) || names.Contains(name) ||
                    Value(element, Presentation + "pages") is not { } reference)
                {
                    limited = true;
                    continue;
                }
                var members = ImmutableArray.CreateBuilder<Guid>();
                bool invalid = false;
                foreach (var range in reference.AsSpan().Split(','))
                {
                    if (members.Count >= PresentationCustomShows.MaximumEntries - entries ||
                        !pagesByName.TryGetValue(reference[range], out var id))
                    {
                        invalid = true;
                        break;
                    }
                    members.Add(id);
                }
                if (invalid || members.Count == 0) { limited = true; continue; }
                names.Add(name);
                entries += members.Count;
                shows.Add(new(StableIds.From(identity, "custom-show:" + name), name, members.ToImmutable()));
            }
            if (Value(settings, Presentation + "show") is { } selected && Value(settings, Presentation + "start-page") is null)
            {
                initial = shows.FirstOrDefault(show => show.Name == selected)?.Id;
                limited |= initial is null;
            }
            if (limited) Loss("ODP-SHOW-SETTINGS", "放映设置", "部分放映设置或无效的自定义放映仅随源文件保留。");
            return shows.ToImmutable();
        }
    }

    private sealed partial class Writer
    {
        private XElement? WriteCustomShows() => document.CustomShows.IsEmpty ? null : new XElement(Presentation + "settings",
            document.DefaultCustomShowId is { } selected
                ? new XAttribute(Presentation + "show", document.CustomShows.First(show => show.Id == selected).Name) : null,
            document.CustomShows.Select(show => new XElement(Presentation + "show", new XAttribute(Presentation + "name", show.Name),
                new XAttribute(Presentation + "pages", string.Join(",", show.SlideIds.Select(id => _pageNames[id]))))));
    }
}
