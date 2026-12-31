using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MonoFlow.Domain;

namespace MonoFlow.Web;

// Only query inputs are retained. Rows, totals, selections and authorization are always re-read.
public sealed class WorkspaceListState
{
    readonly Dictionary<string,string> values=[];
    readonly HashSet<string> discarded=[];
    readonly Queue<string> returnViews=[];
    (Guid Company,Guid User)? owner;
    public void Bind(Guid company,Guid user){if(owner==(company,user))return;owner=(company,user);values.Clear();discarded.Clear();returnViews.Clear();}
    public T Open<T>(string key) where T:new(){discarded.RemoveWhere(x=>key==x||key.StartsWith(x+":"));return values.TryGetValue(key,out var value)?JsonSerializer.Deserialize<T>(value)!:new();}
    public bool Contains(string key)=>values.ContainsKey(key);
    public Guid RememberReturn<T>(string key,T query)
    {
        var json=JsonSerializer.Serialize(query);
        var token=new Guid(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(json)).AsSpan(0,16));
        var snapshotKey=key+":return:"+token;
        if(!discarded.Any(x=>key==x||key.StartsWith(x+":"))&&!values.ContainsKey(snapshotKey))
        {
            values[snapshotKey]=json;returnViews.Enqueue(snapshotKey);
            while(returnViews.Count>256)values.Remove(returnViews.Dequeue());
        }
        return token;
    }
    public T? ReadReturn<T>(string key,Guid token)=>values.TryGetValue(key+":return:"+token,out var value)?JsonSerializer.Deserialize<T>(value):default;
    public void Save<T>(string key,T value){if(!discarded.Any(x=>key==x||key.StartsWith(x+":")))values[key]=JsonSerializer.Serialize(value);}
    public void Discard(string key){discarded.Add(key);foreach(var k in values.Keys.Where(k=>k==key||k.StartsWith(key+":")).ToArray())values.Remove(k);}
}

public abstract class WorkspaceListComponentBase<TQuery>:LocalizedComponentBase where TQuery:new()
{
    [Inject] protected WorkspaceListState ListState {get;set;}=null!;
    [Inject] protected IJSRuntime ListJs {get;set;}=null!;
    protected TQuery query=new();
    protected virtual bool ListScrollReady=>true;
    string key="",scrollKey="";bool restore;Guid? loadedReturn;
    protected string ListOrigin(string path)=>DocumentNavigation.WithView(path,ListState.RememberReturn(key,query));
    protected bool RestoreList(Actor actor,string next,Guid? returnView=null)
    {
        if(key==next&&loadedReturn==returnView)return true;
        if(key.Length>0)ListState.Save(key,query);
        ListState.Bind(actor.CompanyId,actor.Id);key=next;var restored=ListState.Contains(key);
        query=ListState.Open<TQuery>(key);loadedReturn=returnView;
        if(returnView is Guid token&&ListState.ReadReturn<TQuery>(key,token) is {} snapshot){query=snapshot;restored=true;}
        scrollKey=actor.Id+":"+key;restore=true;
        return restored;
    }
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if(key.Length==0)return;ListState.Save(key,query);
        if(restore&&!ListScrollReady)return;
        try{await ListJs.InvokeVoidAsync("monoTabs.list",scrollKey+":"+ListState.RememberReturn(key,query),restore);restore=false;}catch(JSDisconnectedException){}
    }
    public override void Dispose(){if(key.Length>0)ListState.Save(key,query);base.Dispose();}
}
