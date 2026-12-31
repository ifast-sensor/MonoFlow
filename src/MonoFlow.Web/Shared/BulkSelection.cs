using MonoFlow.Application;
namespace MonoFlow.Web;

public sealed class BulkSelection
{
    private readonly HashSet<Guid> selected = [];
    public IReadOnlyList<DeleteItem> Page { get; private set; } = [];
    public bool Busy { get; set; }
    public int Revision { get; private set; }
    public int Count => selected.Count;
    public bool All => Page.Count > 0 && selected.Count == Page.Count;
    public bool Contains(Guid id) => selected.Contains(id);
    public DeleteItem[] Items => Page.Where(x => selected.Contains(x.Id)).ToArray();
    public void SetPage(IEnumerable<DeleteItem> page) { Page = page.ToArray(); Clear(); }
    // Background refreshes (for example the knowledge processing poll) keep what the user picked on rows that are
    // still present, so a status update cannot silently empty the selection mid-review.
    public void RetainPage(IEnumerable<DeleteItem> page)
    {
        Page = page.ToArray();
        var alive = Page.Select(x => x.Id).ToHashSet();
        if (selected.RemoveWhere(id => !alive.Contains(id)) > 0) Revision++;
    }
    public void Clear() { selected.Clear(); Revision++; }
    public void Toggle(Guid id, bool value) { if (Busy || !Page.Any(x => x.Id == id)) return; if (value) selected.Add(id); else selected.Remove(id); Revision++; }
    public void ToggleAll(bool value) { if (Busy) return; selected.Clear(); if (value) selected.UnionWith(Page.Select(x => x.Id)); Revision++; }
}
