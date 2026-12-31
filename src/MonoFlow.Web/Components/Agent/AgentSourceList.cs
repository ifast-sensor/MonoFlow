using MonoFlow.Domain;
namespace MonoFlow.Web.Components.Agent;

internal sealed class AgentSourceList(IReadOnlyList<AgentProgressEvent> events)
{
 public static readonly AgentSourceList Empty=new([]);
 public IReadOnlyList<AgentProductReference> Customers{get;}=events.SelectMany(e=>e.Customers).GroupBy(c=>c.Id).Select(g=>g.Last()).ToArray();
 public IReadOnlyList<AgentKnowledgeDocumentReference> KnowledgeDocuments{get;}=events.SelectMany(e=>e.KnowledgeDocuments).DistinctBy(d=>(d.Id,d.Version)).ToArray();
 public static int WebRank(string kind)=>kind=="cited"?2:kind is "opened" or "extracted"?1:0;
 public IReadOnlyList<AgentWebReference> Web{get;}=events.SelectMany(e=>e.Web).GroupBy(w=>w.Url).Select(g=>{var best=g.OrderByDescending(w=>WebRank(w.Kind)).First();return best with{Title=best.Title.Length>0?best.Title:g.LastOrDefault(w=>w.Title.Length>0)?.Title??"",Description=g.LastOrDefault(w=>w.Description.Length>0)?.Description??""};}).ToArray();
 public int CandidateCount=>Web.Count(w=>WebRank(w.Kind)==0);
 public int SourceCount=>Files.Count+Knowledge.Count+Products.Count+Documents.Count+Customers.Count+KnowledgeDocuments.Count+Web.Count-CandidateCount;
 public IReadOnlyList<AgentFileReference> Files{get;}=events.SelectMany(e=>e.Files).GroupBy(f=>f.Id).Select(g=>(g.LastOrDefault(f=>f.ReadPages.HasValue)??g.Last()) with{Locations=g.SelectMany(f=>f.Locations).Distinct().ToArray()}).ToArray();
 public IReadOnlyList<KnowledgeReference> Knowledge{get;}=events.SelectMany(e=>e.Knowledge).DistinctBy(k=>k.ChunkId).ToArray();
 public IReadOnlyList<AgentProductReference> Products{get;}=events.SelectMany(e=>e.Products).DistinctBy(p=>(p.Id,p.Version)).ToArray();
 public IReadOnlyList<AgentDocumentReference> Documents{get;}=events.SelectMany(e=>e.Documents).DistinctBy(d=>(d.Kind,d.Id)).ToArray();
}
