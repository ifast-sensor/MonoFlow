using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class AgentService
{
 // Keep dependencies separate from the working guard. A past conversation must never supply
 // current edit versions, attachment handles, approval state or tool evidence.
 static Task<IReadOnlyList<AgentProposal>> PastProposals(IWorkspace db,Actor a,Guid conversation,IEnumerable<AgentTurn> turns)
  =>db.AgentProposalsAsync(a,conversation,turns.Select(t=>t.Id).ToArray(),
    turns.Where(t=>t.ContinuationProposalId.HasValue).Select(t=>t.ContinuationProposalId!.Value).ToArray());

 static async Task VerifyPastTurns(IWorkspace db,Actor a,HashSet<Guid> ids,Dictionary<string,HistorySourceAccess>? cache)
 {
  var missing=ids.Where(id=>cache?.ContainsKey(a.Id+"/past/"+id)!=true).ToArray();
  if(missing.Length==0)return;
  var turns=await db.PastTurnsAsync(a,Guid.Empty,"",missing,0,missing.Length);
  if(turns.Count!=missing.Length)throw new RuleViolation("引用的个人会话已不可访问。");
  foreach(var group in turns.GroupBy(t=>t.ConversationId)){
   var proposals=await PastProposals(db,a,group.Key,group);
   foreach(var t in group){
    var guard=JsonSerializer.Deserialize<AgentGuard>(t.GuardJson)!;
    // All transitive dependencies were flattened when the source was recalled.
    if(!guard.PastTurns.IsSubsetOf(ids))throw new RuleViolation("历史来源已变化。");
    guard.PastTurns.Clear();
    await CheckHistoryGuard(db,a,guard,cache,t.UnavailableSources);
    foreach(var p in proposals.Where(p=>p.TurnId==t.Id||p.Id==t.ContinuationProposalId))
     await CheckHistoricalProposalRead(db,a,p,guard,t.UnavailableSources);
    if(t.UnavailableSources.Count>0)throw new RuleViolation("引用的历史资料已失效。");
   }
  }
  if(cache is not null)foreach(var id in missing)cache[a.Id+"/past/"+id]=HistorySourceAccess.Available;
 }
 static async Task<(string Text,bool Prepared)> RecallPast(IWorkspace db,Actor a,AgentConversation c,string tool,JsonElement args,AgentGuard? deferred)
 {
  var search=tool=="search_past_conversations";
  CheckObject(args,search?["query","offset"]:["turnId","part","offset"]);
  int offset=args.GetProperty("offset").GetInt32();
  var query=search?Rules.Required(args.GetProperty("query").GetString()??"","关键词",100):"";
  var part=search?"":args.GetProperty("part").GetString();
  if(offset<0||offset>int.MaxValue-50||!search&&part is not ("input" or "answer"))throw new RuleViolation("历史回忆参数无效。");
  var candidates=await db.PastTurnsAsync(a,c.Id,query,search?null:[args.GetProperty("turnId").GetGuid()],search?offset:0,search?50:1);
  var guard=deferred??JsonSerializer.Deserialize<AgentGuard>(c.GuardJson)!;
  var checks=new Dictionary<string,HistorySourceAccess>();
  var proposals=new Dictionary<Guid,IReadOnlyList<AgentProposal>>();
  var items=new List<object>();int scanned=0;
  const string scope="历史讨论，仅供参考。引用请附 url。业务状态和执行依据须另行查询核实。";
  string Slice(string value,int start,int size){
   if(start>0&&start<value.Length&&char.IsLowSurrogate(value[start]))start--;
   int end=Math.Min(value.Length,start+size);
   if(end<value.Length&&char.IsLowSurrogate(value[end]))end--;
   return value[start..end];
  }
  string Excerpt(string value){
   int at=value.IndexOf(query,StringComparison.OrdinalIgnoreCase);
   return at>=0?Slice(value,Math.Max(at-60,0),260):"";
  }
  foreach(var t in candidates){
   scanned++;
   if(!proposals.TryGetValue(t.ConversationId,out var list))proposals[t.ConversationId]=list=await PastProposals(db,a,t.ConversationId,candidates.Where(x=>x.ConversationId==t.ConversationId));
   if(!await CanReadTurn(db,a,t,list,checks)||t.UnavailableSources.Count>0)continue;
   var url=$"/xiaoyi/{t.ConversationId}?message={t.Id}";
   guard.PastTurns.Add(t.Id);guard.PastTurns.UnionWith(JsonSerializer.Deserialize<AgentGuard>(t.GuardJson)!.PastTurns);
   if(!search){
    var body=part=="input"?t.Input:t.Answer;
    if(offset>body.Length)throw new RuleViolation("读取位置超出原文。");
    if(offset>0&&offset<body.Length&&char.IsLowSurrogate(body[offset]))offset--;
    var text=Slice(body,offset,4000);var end=offset+text.Length;
    if(deferred is null)await db.UpdateAgentGuardAsync(a,c.Id,guard);
    return(JsonSerializer.Serialize(new{scope,turnId=t.Id,t.ConversationId,url,t.CreatedAt,part,text,nextOffset=end<body.Length?(int?)end:null},ContextJson),false);
   }
   items.Add(new{turnId=t.Id,t.ConversationId,url,t.CreatedAt,inputExcerpt=Excerpt(t.Input),answerExcerpt=Excerpt(t.Answer)});
   if(items.Count==10)break;
  }
  if(!search)throw new RuleViolation("历史消息不存在或不可访问。");
  if(items.Count>0&&deferred is null)await db.UpdateAgentGuardAsync(a,c.Id,guard);
  return(JsonSerializer.Serialize(new{scope,items,nextOffset=scanned<candidates.Count||scanned==50?(int?)(offset+scanned):null},ContextJson),false);
 }
}
