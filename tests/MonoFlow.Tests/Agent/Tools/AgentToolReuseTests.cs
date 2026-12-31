using System.Reflection;
using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed class AgentToolReuseTests
{
 static Actor Reader(params string[] permissions)=>new(Guid.NewGuid(),Guid.NewGuid(),"reader",true,permissions.Select(p=>new Grant(p,DataScope.All)).ToArray());
 static IWorkspace Workspace(Func<string,object?[],object?> read)
 {
  var db=DispatchProxy.Create<IWorkspace,AgentOptionalReadToolTests.ReadWorkspace>();
  ((AgentOptionalReadToolTests.ReadWorkspace)db).Read=read;return db;
 }
 static async Task<JsonElement> Query(string method,IWorkspace db,Actor a,Actor[] audience,object args,AgentGuard? guard=null)
 {
  var call=BusinessAgentReads.ByName[method].Read(db,a,audience,JsonSerializer.SerializeToElement(args),guard??new());
  var reply=await call;Assert.False(reply.Prepared);return JsonDocument.Parse(reply.Text).RootElement.Clone();
 }
 [Fact]public void Eight_read_tools_use_read_metadata_and_group_catalog_intersection()
 {
  string[] names=["search_people","get_document_collaboration","list_work_items","get_order_delivery","list_document_comments","get_knowledge_document","get_knowledge_correction","get_document_history"];
  var a=Reader("order.view","order.amount.read","knowledge.view","workitem.assign","document.comment");
  var tools=AgentService.AvailableTools(a);
  foreach(var name in names){var tool=Assert.Single(tools,t=>t.Name==name);Assert.Equal(AgentToolEffect.Read,tool.Effect);Assert.True(tool.InternalAudience);}
  var member=a with{Id=Guid.NewGuid(),Grants=[]};
  var group=(IReadOnlyList<AgentTool>)typeof(AgentService).GetMethod("GroupTools",BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,[a,a,new[]{a,member},false,false])!;
  foreach(var name in names.Where(n=>!AgentService.AvailableTools(member).Any(t=>t.Name==n)))Assert.DoesNotContain(group,t=>t.Name==name);
  Assert.DoesNotContain(AgentService.AvailableTools(a with{CustomerId=Guid.NewGuid()}),t=>names.Contains(t.Name));
 }
 [Theory][InlineData("get_knowledge_document")][InlineData("get_knowledge_correction")]
 public async Task Knowledge_reads_require_each_members_actual_visibility_before_reading_contents(string method)
 {
  var a=Reader("knowledge.view");var member=a with{Id=Guid.NewGuid()};
  var doc=new KnowledgeDocument{Id=Guid.NewGuid(),CompanyId=a.CompanyId,OwnerId=a.Id};
  var db=Workspace((name,_)=>name=="KnowledgeAsync"?Task.FromResult<KnowledgeDocument?>(doc):throw new InvalidOperationException("Content read before authorization: "+name));
  var guard=new AgentGuard();
  await Assert.ThrowsAsync<RuleViolation>(()=>Query(method,db,a,[a,member],new{documentId=doc.Id},guard));
  Assert.Empty(guard.KnowledgeDocuments);
 }
 [Fact]public async Task Correction_accepts_page_two_and_preserves_section_indices()
 {
  var a=Reader("knowledge.view");var doc=new KnowledgeDocument{Id=Guid.NewGuid(),CompanyId=a.CompanyId,OwnerId=a.Id,LatestVersionId=Guid.NewGuid()};
  var source=new KnowledgeVersion{Id=doc.LatestVersionId,SectionsJson=JsonSerializer.Serialize(Enumerable.Range(0,11).Select(i=>new KnowledgeSection("P"+i,"body"+i)))};
  var db=Workspace((name,_)=>name switch{
   "KnowledgeAsync"=>Task.FromResult<KnowledgeDocument?>(doc),"KnowledgeVersionAsync"=>Task.FromResult<KnowledgeVersion?>(source),
   "KnowledgeCorrectionAsync"=>Task.FromResult<KnowledgeCorrection?>(null),_=>throw new InvalidOperationException(name)
  });
  var guard=new AgentGuard();var page=await Query("get_knowledge_correction",db,a,[a],new{documentId=doc.Id,page=2},guard);
  Assert.Equal(2,page.GetProperty("page").GetInt32());Assert.Equal(3,page.GetProperty("totalPages").GetInt32());
  Assert.Equal(Enumerable.Range(5,5),page.GetProperty("items").EnumerateArray().Select(i=>i.GetProperty("index").GetInt32()));
  Assert.Contains(doc.Id,guard.KnowledgeDocuments);
 }
 [Theory][InlineData("quotation")][InlineData("order")][InlineData("contract")][InlineData("shipment")]
 public async Task History_rejects_out_of_scope_group_members_before_reading_any_section(string kind)
 {
  var a=Reader(kind+".view","order.view");var member=a with{Id=Guid.NewGuid(),Grants=a.Grants.Select(g=>g with{Scope=DataScope.Owner}).ToArray()};var id=Guid.NewGuid();
  var db=Workspace((name,_)=>name switch{
   "QuoteAsync" or "OrderAsync"=>Task.FromResult<SalesDocument?>(new(){Id=id,CompanyId=a.CompanyId,OwnerId=a.Id}),
   "ContractAsync"=>Task.FromResult<Contract?>(new(){Id=id,CompanyId=a.CompanyId,OwnerId=a.Id}),
   "ShipmentAsync"=>Task.FromResult<Shipment?>(new(){Id=id,CompanyId=a.CompanyId,OwnerId=a.Id,OrderId=Guid.NewGuid()}),
   _=>throw new InvalidOperationException("History read before authorization: "+name)
  });
  var guard=new AgentGuard();await Assert.ThrowsAsync<RuleViolation>(()=>Query("get_document_history",db,a,[a,member],new{kind,id,sections=new[]{"flow"}},guard));Assert.Empty(guard.Documents);
  if(kind=="shipment"){
   member=a with{Id=Guid.NewGuid(),Grants=[new("shipment.view",DataScope.All)]};
   await Assert.ThrowsAsync<RuleViolation>(()=>Query("get_document_history",db,a,[a,member],new{kind,id,sections=new[]{"corrections"}}));
  }
 }
 [Theory][InlineData("quotation")][InlineData("contract")]
 public async Task Revisions_use_twenty_item_disjoint_pages_and_register_history(string kind)
 {
  var a=Reader(kind+".view");var id=Guid.NewGuid();
  var db=Workspace((name,_)=>name switch{
   "QuoteAsync"=>Task.FromResult<SalesDocument?>(new(){Id=id,Number="Q1",CompanyId=a.CompanyId,OwnerId=a.Id}),
   "ContractAsync"=>Task.FromResult<Contract?>(new(){Id=id,Number="C1",CompanyId=a.CompanyId,OwnerId=a.Id}),
   "QuoteRevisionsAsync"=>Task.FromResult<IReadOnlyList<QuoteRevision>>(Enumerable.Range(1,45).Select(i=>new QuoteRevision(Guid.NewGuid(),i,"draft",default,default)).ToArray()),
   "ContractRevisionsAsync"=>Task.FromResult<IReadOnlyList<ContractRevision>>(Enumerable.Range(1,45).Select(i=>new ContractRevision(Guid.NewGuid(),i,"draft",null)).ToArray()),
   _=>throw new InvalidOperationException(name)
  });
  var guard=new AgentGuard();var pages=new List<int[]>();
  for(var p=1;p<=3;p++){
   var result=await Query("get_document_history",db,a,[a],new{kind,id,sections=new[]{"revisions"},page=p},guard);
   pages.Add(result.GetProperty("items").GetProperty("revisions").EnumerateArray().Select(v=>v.GetProperty("revision").GetInt32()).ToArray());
   var meta=result.GetProperty("pagination").GetProperty("revisions");Assert.Equal(20,meta.GetProperty("pageSize").GetInt32());Assert.Equal(p<3,meta.GetProperty("hasMore").GetBoolean());
  }
  Assert.Equal(new[]{20,20,5},pages.Select(p=>p.Length));Assert.Equal(Enumerable.Range(1,45).Reverse(),pages.SelectMany(p=>p));
  var reference=Assert.Single(guard.Documents);Assert.Equal(id,reference.Id);Assert.False(reference.Amounts);
  var revoked=a with{Id=Guid.NewGuid(),Grants=[new(kind+".view",DataScope.Owner)]};
  var check=(Task)typeof(AgentService).GetMethod("CheckGuard",BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,[db,revoked,guard,null])!;
  await Assert.ThrowsAsync<RuleViolation>(()=>check);
 }
 [Fact]public async Task Flow_pages_are_disjoint_and_notes_follow_all_members_amount_permissions()
 {
  var a=Reader("quotation.view","quotation.amount.read");var member=a with{Id=Guid.NewGuid(),Grants=[new("quotation.view",DataScope.All)]};
  var doc=new SalesDocument{Id=Guid.NewGuid(),CompanyId=a.CompanyId,OwnerId=a.Id,Status="draft"};
  var definition=DocumentFlowDefinition.Default("quotation");
  var instance=new DocumentFlowInstance{Id=Guid.NewGuid(),DefinitionId=definition.Id,Stage=definition.Start};
  var db=Workspace((name,_)=>name switch{
   "QuoteAsync"=>Task.FromResult<SalesDocument?>(doc),"FlowInstanceAsync"=>Task.FromResult<DocumentFlowInstance?>(instance),
   "FlowDefinitionAsync"=>Task.FromResult<DocumentFlowDefinition?>(definition),
   "FlowEventsAsync"=>Task.FromResult<IReadOnlyList<DocumentFlowEvent>>(Enumerable.Range(1,65).Select(i=>new DocumentFlowEvent("draft","draft","edit",i.ToString(),"price=100","actor",new DateTime(2026,1,1).AddMinutes(i))).ToArray()),
   _=>throw new InvalidOperationException(name)
  });
  var guard=new AgentGuard();var labels=new List<string>();
  for(var p=1;p<=2;p++){
   var page=await Query("get_document_history",db,a,[a,member],new{kind="quotation",id=doc.Id,sections=new[]{"flow"},page=p},guard);
   var events=page.GetProperty("items").GetProperty("flow").GetProperty("events").EnumerateArray().ToArray();
   Assert.Equal(p==1?50:15,events.Length);Assert.All(events,e=>Assert.Equal("",e.GetProperty("note").GetString()));
   labels.AddRange(events.Select(e=>e.GetProperty("label").GetString()!));
  }
  Assert.Equal(Enumerable.Range(1,65).Reverse().Select(i=>i.ToString()),labels);Assert.False(Assert.Single(guard.Documents).Amounts);
  var full=await Query("get_document_history",db,a,[a],new{kind="quotation",id=doc.Id,sections=new[]{"flow"}},guard);
  Assert.Equal("price=100",full.GetProperty("items").GetProperty("flow").GetProperty("events")[0].GetProperty("note").GetString());Assert.True(Assert.Single(guard.Documents).Amounts);
 }
 [Fact]public async Task Snapshot_is_read_only_and_amount_denial_prevents_its_query()
 {
  var a=Reader("order.view","order.amount.read");var member=a with{Id=Guid.NewGuid(),Grants=[new("order.view",DataScope.All)]};
  var doc=new SalesDocument{Id=Guid.NewGuid(),CompanyId=a.CompanyId,OwnerId=a.Id};var reads=0;
  var db=Workspace((name,_)=>name switch{
   "OrderAsync"=>Task.FromResult<SalesDocument?>(doc),"OrderSnapshotAsync"=>Snapshot(),_=>throw new InvalidOperationException("Unexpected write: "+name)
  });
  object Snapshot(){reads++;return Task.FromResult<OrderConfirmationSnapshot?>(null);}
  var args=new{kind="order",id=doc.Id,sections=new[]{"snapshot"}};
  var denied=await Query("get_document_history",db,a,[a,member],args);Assert.True(denied.GetProperty("items").GetProperty("snapshot").TryGetProperty("unavailable",out _));Assert.Equal(0,reads);
  var guard=new AgentGuard();var page=await Query("get_document_history",db,a,[a],args,guard);Assert.False(page.GetProperty("items").GetProperty("snapshot").GetProperty("available").GetBoolean());Assert.Equal(1,reads);Assert.True(Assert.Single(guard.Documents).Amounts);
 }
 [Theory][InlineData(false)][InlineData(true)]
 public async Task Page_image_upload_revalidates_product_at_save_and_preserves_normalized_input(bool removedBeforeSave)
 {
  var a=Reader("product.write");var product=new Product{Id=Guid.NewGuid()};var lookups=0;var writes=0;
  var bytes=File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"Fixtures","product.png"));
  var db=Workspace((name,args)=>name switch{
   "ActorAsync"=>Task.FromResult(a),"ProductAsync"=>ProductLookup(),"AddProductImageAsync"=>Save(args),_=>throw new InvalidOperationException(name)
  });
  object ProductLookup(){lookups++;return Task.FromResult<Product?>(removedBeforeSave&&lookups>1?null:product);}
  object Save(object?[] args){writes++;Assert.Equal(7L,args[2]);Assert.Equal(bytes,Assert.IsType<byte[]>(args[3]));Assert.Equal("image/png",args[4]);Assert.Equal("caption",args[5]);return Task.CompletedTask;}
  var service=new WorkspaceService(new Current(a.Id),new Unit(db));
  var upload=service.UploadImageAsync(product.Id,7,new MemoryStream(bytes)," caption ");
  if(removedBeforeSave){await Assert.ThrowsAsync<RuleViolation>(()=>upload);Assert.Equal(0,writes);}else{await upload;Assert.Equal(1,writes);}
  Assert.Equal(2,lookups);
 }
 sealed class Current(Guid id):ICurrentUser{public Task<Guid> GetIdAsync()=>Task.FromResult(id);}
 sealed class Unit(IWorkspace db):IUnitOfWork
 {
  public Task<T> RunAsync<T>(Func<IWorkspace,Task<T>> action)=>action(db);
  public Task<T> RunBusinessAsync<T>(Func<IWorkspace,Task<T>> action)=>action(db);
 }
}
