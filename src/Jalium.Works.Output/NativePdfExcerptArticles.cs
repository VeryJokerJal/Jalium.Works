namespace Jalium.Works.Output;

internal sealed partial class NativePdfStructure
{
    private bool VerifyExcerptArticles(NativePdfValueRange value)
    {
        var articles = ReadExcerptReferenceArray(value);
        var pages = _pageReferences.ToHashSet();
        var beads = new Dictionary<NativePdfReference, NativePdfReference>();
        var threads = new HashSet<NativePdfReference>();
        foreach (var article in articles)
        {
            if (!threads.Add(article)) throw Invalid();
            var thread = ReadNonstreamObject(article);
            if (thread.TryGetValue("Type", out var type) && ReadName(type) != "Thread") throw Invalid();
            if (thread.TryGetValue("I", out var info)) _ = ReadDictionary(info);
            NativePdfReference first = ReadReference(Required(thread, "F"));
            NativePdfReference bead = first, previous = default, last = default;
            do
            {
                var entries = ReadNonstreamObject(bead);
                var page = ReadReference(Required(entries, "P"));
                if (beads.Count >= MaximumExcerptFields || !pages.Contains(page) || !beads.TryAdd(bead, page) ||
                    entries.TryGetValue("Type", out type) && ReadName(type) != "Bead") throw Invalid();
                if (entries.TryGetValue("T", out var owner))
                {
                    if (ReadReference(owner) != article) throw Invalid();
                }
                else if (bead == first) throw Invalid();
                _ = ReadBox(Required(entries, "R"));
                var back = ReadReference(Required(entries, "V"));
                if (bead == first) last = back;
                else if (back != previous) throw Invalid();
                previous = bead;
                bead = ReadReference(Required(entries, "N"));
            } while (bead != first);
            if (last != previous) throw Invalid();
        }

        foreach (var page in _pageReferences)
            if (GetPageObject(page).TryGetValue("B", out var entries))
                foreach (var bead in ReadExcerptReferenceArray(entries))
                    if (!beads.Remove(bead, out var owner) || owner != page) throw Invalid();
        if (beads.Count != 0) throw Invalid();
        return articles.Count != 0;
    }
}
