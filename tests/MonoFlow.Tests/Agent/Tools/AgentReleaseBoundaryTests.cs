using System.Reflection;
using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed class AgentReleaseBoundaryTests
{
 static Actor Reader(params string[] permissions)=>new(Guid.NewGuid(),Guid.NewGuid(),"reader",true,permissions.Select(p=>new Grant(p,DataScope.All)).ToArray());
 static IWorkspace Workspace(Func<string,object?[],object?> read)
 {
  var db=DispatchProxy.Create<IWorkspace,AgentOptionalReadToolTests.ReadWorkspace>();
  ((AgentOptionalReadToolTests.ReadWorkspace)db).Read=read;return db;
 }
 static Task<T> Invoke<T>(string method,params object?[] args)=>(Task<T>)typeof(AgentService).GetMethod(method,BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,args)!;
 static Task Check(IWorkspace db,Actor a,AgentGuard guard)=>(Task)typeof(AgentService).GetMethod("CheckGuard",BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,[db,a,guard,null])!;

 [Theory][InlineData(false)][InlineData(true)]
 public async Task Work_item_text_needs_every_members_amount_permission(bool targeted)
 {
  var a=Reader("order.view","order.amount.read");var member=a with{Id=Guid.NewGuid(),Grants=[new("order.view",DataScope.All)]};
  var order=new SalesDocument{Id=Guid.NewGuid(),CompanyId=a.CompanyId,OwnerId=a.Id};
  var item=new WorkItem{Id=Guid.NewGuid(),Kind="order",DocumentId=order.Id,Title="price 100",Result="discount 20",Version=1};
  var db=Workspace((name,_)=>name switch{
   "CollaborationDocumentAsync"=>Task.FromResult<CollaborationDocument?>(new(new("order",order.Id),"O1",1,"draft",order.Access)),
   "OrderAsync"=>Task.FromResult<SalesDocument?>(order),
   "WorkItemPageAsync"=>Task.FromResult(new PageResult<WorkItem>([item],1,1,20)),_=>throw new InvalidOperationException(name)
  });
  var guard=new AgentGuard();
  var args=targeted?JsonSerializer.SerializeToElement(new{mine=true,status="open",page=1,kind="order",documentId=order.Id}):JsonSerializer.SerializeToElement(new{mine=true,status="open",page=1});
  var call=BusinessAgentReads.WorkItems.Read(db,a,[a,member],args,guard);
  if(targeted)await Assert.ThrowsAsync<RuleViolation>(()=>call);
  else{var reply=await call;Assert.Empty(JsonDocument.Parse(reply.Text).RootElement.GetProperty("items").EnumerateArray());}
  Assert.Empty(guard.Documents);Assert.Empty(guard.WorkItems);
 }
 [Fact]public async Task Work_item_reads_register_documents_and_old_history_rechecks_revoked_permissions()
 {
  var a=Reader("order.view","order.amount.read");var order=new SalesDocument{Id=Guid.NewGuid(),CompanyId=a.CompanyId,OwnerId=a.Id};
  var item=new WorkItem{Id=Guid.NewGuid(),Kind="order",DocumentId=order.Id,Number="O1",Title="price 100",Version=3};
  var db=Workspace((name,_)=>name switch{
   "OrderAsync"=>Task.FromResult<SalesDocument?>(order),"WorkItemAsync"=>Task.FromResult<WorkItem?>(item),
   "WorkItemPageAsync"=>Task.FromResult(new PageResult<WorkItem>([item],1,1,20)),_=>throw new InvalidOperationException(name)
  });
  var guard=new AgentGuard();
  var reply=await BusinessAgentReads.WorkItems.Read(db,a,[a],JsonSerializer.SerializeToElement(new{mine=true,status="open",page=1}),guard);
  Assert.Contains("price 100",reply.Text);Assert.True(Assert.Single(guard.Documents).Amounts);Assert.Equal(3,guard.WorkItems[item.Id]);
  // Persisted turns from before this fix may have no document references.
  var legacy=new AgentGuard();legacy.WorkItems[item.Id]=item.Version;
  await Check(db,a,legacy);
  await Assert.ThrowsAsync<RuleViolation>(()=>Check(db,a with{Grants=[new("order.view",DataScope.All)]},legacy));
  await Assert.ThrowsAsync<RuleViolation>(()=>Check(db,a with{Grants=[]},legacy));
  var merged=new AgentGuard();typeof(AgentService).GetMethod("MergeGuard",BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,[merged,legacy]);
  Assert.Equal(item.Version,merged.WorkItems[item.Id]);
  var missing=Workspace((name,_)=>name switch{
   "WorkItemAsync"=>Task.FromResult<WorkItem?>(null),
   "DeletedDocumentSourceAsync"=>Task.FromResult<DeletedDocumentSource?>(null),
   _=>throw new InvalidOperationException(name)
  });
  await Assert.ThrowsAsync<RuleViolation>(()=>Check(missing,a,legacy));
 }
 [Theory][InlineData("create")][InlineData("complete")]
 public async Task Work_item_proposal_read_also_requires_amount_access(string action)
 {
  var a=Reader("order.view");var order=new SalesDocument{Id=Guid.NewGuid(),CompanyId=a.CompanyId,OwnerId=a.Id};
  var item=new WorkItem{Id=Guid.NewGuid(),Kind="order",DocumentId=order.Id};
  var db=Workspace((name,_)=>name switch{"OrderAsync"=>Task.FromResult<SalesDocument?>(order),"WorkItemAsync"=>Task.FromResult<WorkItem?>(item),_=>throw new InvalidOperationException(name)});
  var proposal=new AgentProposal{PayloadJson=JsonSerializer.Serialize(new{Action=action,Kind="order",DocumentId=order.Id,Id=item.Id})};
  var read=(Task)typeof(AgentService).GetMethod("ReadWorkItem",BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,[db,a,proposal])!;
  await Assert.ThrowsAsync<RuleViolation>(()=>read);
 }
 [Theory]
 [InlineData("create")][InlineData("complete")]
 public async Task Work_item_preparation_checks_group_amount_access_before_creating_a_preview(string action)
 {
  var a=Reader("order.view","order.amount.read","workitem.assign","workitem.complete");
  var member=a with{Id=Guid.NewGuid(),Grants=[new("order.view",DataScope.All)]};
  var order=new SalesDocument{Id=Guid.NewGuid(),CompanyId=a.CompanyId,OwnerId=a.Id};
  var item=new WorkItem{Id=Guid.NewGuid(),Kind="order",DocumentId=order.Id,Version=1,AssigneeId=a.Id};
  var db=Workspace((name,_)=>name switch{"OrderAsync"=>Task.FromResult<SalesDocument?>(order),"WorkItemAsync"=>Task.FromResult<WorkItem?>(item),_=>throw new InvalidOperationException("Preview created before authorization: "+name)});
  var guard=new AgentGuard();guard.Documents.Add(new("order",order.Id,"O1",false));guard.People.Add(a.Id);guard.WorkItems[item.Id]=1;
  var args=action=="create"?JsonSerializer.SerializeToElement(new{action,kind="order",documentId=order.Id,assigneeId=a.Id,title="price 100"}):
   JsonSerializer.SerializeToElement(new{action,workItemId=item.Id,result="discount"});
  await Assert.ThrowsAsync<RuleViolation>(()=>Invoke<(string Text,bool Prepared)>("PrepareWorkItem",db,a,a,new[]{a,member},Guid.NewGuid(),new AgentTurn(),args,guard));
 }
 [Theory]
 [InlineData("save","revision")][InlineData("save","source")][InlineData("save","legacy")]
 [InlineData("submit","revision")][InlineData("submit","source")][InlineData("submit","legacy")]
 public async Task Correction_confirmation_rejects_stale_or_unbound_proposals_before_writes(string action,string conflict)
 {
  var a=Reader("knowledge.view","knowledge.write");
  var doc=new KnowledgeDocument{Id=Guid.NewGuid(),CompanyId=a.CompanyId,OwnerId=a.Id,LatestVersionId=Guid.NewGuid()};
  var source=new KnowledgeVersion{Id=doc.LatestVersionId,Status="extracted",SectionsJson=JsonSerializer.Serialize(new[]{new KnowledgeSection("p1","original")})};
  var correction=new KnowledgeCorrection{DocumentId=doc.Id,SourceVersionId=source.Id,Revision=2,SectionsJson=source.SectionsJson};
  var db=Workspace((name,_)=>name switch{
   "KnowledgeAsync"=>Task.FromResult<KnowledgeDocument?>(doc),"KnowledgeVersionAsync"=>Task.FromResult<KnowledgeVersion?>(source),
   "KnowledgeCorrectionAsync"=>Task.FromResult<KnowledgeCorrection?>(correction),_=>throw new InvalidOperationException("Unexpected write: "+name)
  });
  var input=new AgentCorrectionInput(doc.Id,action,conflict=="revision"?1:2,"review",[new(0,"stale edit")],conflict=="source"?Guid.NewGuid():conflict=="legacy"?Guid.Empty:source.Id);
  var proposal=new AgentProposal{Id=Guid.NewGuid(),Kind="knowledge",Operation="correction_"+action,PayloadJson=JsonSerializer.Serialize(input)};
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>Invoke<Guid>("SaveProposalWithin",db,a,proposal,false));
  Assert.Equal("version_conflict",error.Code);
 }
 [Fact]public async Task Current_correction_saves_against_captured_revision_and_preserves_other_sections()
 {
  var a=Reader("knowledge.view","knowledge.write");
  var doc=new KnowledgeDocument{Id=Guid.NewGuid(),CompanyId=a.CompanyId,OwnerId=a.Id,LatestVersionId=Guid.NewGuid()};
  var source=new KnowledgeVersion{Id=doc.LatestVersionId,Status="extracted",SectionsJson=JsonSerializer.Serialize(new[]{new KnowledgeSection("p1","original"),new KnowledgeSection("p2","unchanged")})};
  var correction=new KnowledgeCorrection{Id=Guid.NewGuid(),DocumentId=doc.Id,SourceVersionId=source.Id,Revision=2,SectionsJson=source.SectionsJson};
  CorrectKnowledge? saved=null;
  object Save(object?[] args){saved=(CorrectKnowledge)args[1]!;return Task.CompletedTask;}
  var db=Workspace((name,args)=>name switch{
   "KnowledgeAsync"=>Task.FromResult<KnowledgeDocument?>(doc),"KnowledgeVersionAsync"=>Task.FromResult<KnowledgeVersion?>(source),
   "KnowledgeCorrectionAsync"=>Task.FromResult<KnowledgeCorrection?>(correction),"SalesResultAsync"=>Task.FromResult<Guid?>(null),
   "LockSalesAsync"=>Task.CompletedTask,"SaveKnowledgeCorrectionAsync"=>Save(args),"RecordSalesResultAsync"=>Task.CompletedTask,_=>throw new InvalidOperationException(name)
  });
  var proposal=new AgentProposal{Id=Guid.NewGuid(),Kind="knowledge",Operation="correction_save",PayloadJson=JsonSerializer.Serialize(new AgentCorrectionInput(doc.Id,"save",2,"review",[new(0,"corrected")],source.Id))};
  Assert.Equal(correction.Id,await Invoke<Guid>("SaveProposalWithin",db,a,proposal,false));
  Assert.NotNull(saved);Assert.Equal(2,saved.Revision);Assert.Equal(source.Id,saved.SourceVersionId);
  Assert.Equal("corrected",saved.Sections[0].Text);Assert.Equal("p1",saved.Sections[0].Location);Assert.Equal("unchanged",saved.Sections[1].Text);
 }
}
