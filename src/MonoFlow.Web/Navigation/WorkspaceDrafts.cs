namespace MonoFlow.Web;

// Circuit-scoped: business input never enters browser storage or another user's session.
public sealed class WorkspaceDrafts : IDisposable
{
    readonly Dictionary<string, object> entries = [];
    readonly HashSet<string> discarded = [];
    (Guid Company, Guid User)? owner;
    public event Action? Changed;
    public bool IsDirty(string key) => entries.Keys.Any(x => x == key || x.StartsWith(key + ":"));
    public bool Any => entries.Count > 0;
    public void Bind(Guid company, Guid user)
    {
        if (owner == (company, user)) return;
        entries.Clear(); discarded.Clear(); owner = (company, user); Changed?.Invoke();
    }
    public void Open(string key) => discarded.Remove(key);
    public T? Read<T>(string key) where T : class => entries.GetValueOrDefault(key) as T;
    public void Clear(string key)
    {
        if(entries.Remove(key))Changed?.Invoke();
    }
    public void Track<T>(string key, T state, bool dirty) where T : class
    {
        if (discarded.Any(x => x == key || key.StartsWith(x + ":"))) return;
        var changed = dirty != entries.ContainsKey(key);
        if (dirty) entries[key] = state; else entries.Remove(key);
        if (changed) Changed?.Invoke();
    }
    public void Discard(string key)
    {
        discarded.Add(key);
        var keys=entries.Keys.Where(x=>x==key||x.StartsWith(key+":")).ToArray();
        foreach(var entry in keys)entries.Remove(entry);
        if (keys.Length>0) Changed?.Invoke();
    }
    public void Dispose() { entries.Clear(); discarded.Clear(); owner = null; Changed = null; }
}
