using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [Fact]public Task Word_tools_use_document_discovery_and_existing_file_policy()=>Office_tools_discovery("word");
 [Fact]public Task Excel_tools_use_document_discovery_and_existing_file_policy()=>Office_tools_discovery("excel");
 static async Task Office_tools_discovery(string kind)
 {
  var actor=new Actor(Guid.NewGuid(),Guid.NewGuid(),"tester",true,[]);
  Assert.DoesNotContain(AgentService.AvailableTools(actor),t=>t.Name=="edit_"+kind);
  Assert.DoesNotContain(AgentService.AvailableTools(actor with{CustomerId=Guid.NewGuid()},artifacts:true),t=>t.Name=="edit_"+kind);
  var tools=AgentService.AvailableTools(actor,artifacts:true);var found=await new AgentToolCatalog().SearchAsync(tools,"inspect_"+kind+" edit_"+kind,"document",limit:10);
  Assert.Contains(found.Tools,t=>t.Name=="inspect_"+kind);Assert.Contains(found.Tools,t=>t.Name=="edit_"+kind);
  Assert.Equal(AgentToolEffect.AuxiliaryWrite,tools.Single(t=>t.Name=="edit_"+kind).Effect);
  var batch=tools.Single(t=>t.Name=="prepare_operations");Assert.DoesNotContain("edit_"+kind,batch.Schema.GetProperty("properties").GetProperty("tool").GetProperty("enum").EnumerateArray().Select(n=>n.GetString()));
 }
 [PostgreSqlFact]public Task Word_direct_edit_saves_new_file_and_reuses_knowledge_version_flow()=>Office_flow("word");
 [PostgreSqlFact]public Task Excel_direct_edit_saves_new_file_and_reuses_knowledge_version_flow()=>Office_flow("excel");
 static Task Office_flow(string kind)=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableFileEditing(f);
  var original=OfficeSource(kind);var knowledge=Knowledge(f);var document=await knowledge.UploadAsync(new(Guid.NewGuid(),0,Guid.NewGuid(),"产品说明"),"source."+OfficeExtension(kind),new MemoryStream(original));
  var old=await knowledge.GetAsync(document);var source=new FileEditSource("knowledge",old.LatestVersionId);
  var (agent,chat,generated)=await EditOffice(f,kind,source,original);
  var id=generated.Id;var file=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).DownloadAsync(id);
  var origin=JsonSerializer.Deserialize<KnowledgeOrigin>(file.OriginJson)!;Assert.Equal(kind,origin.Kind);Assert.Equal(source.Id,Assert.Single(origin.Sources).Id);Assert.Equal("knowledge_version",origin.Sources[0].Kind);
  Assert.Equal(original,(await knowledge.VersionAsync(old.LatestVersionId,true)).Data);
  var brain=new OperationSequenceBrain(("get_knowledge_document",new{documentId=document}),("prepare_knowledge_version",new{documentId=document,fileId=id}));
  agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));await agent.SendAsync(chat,Guid.NewGuid(),"将修改文件保存为资料新版本");
  var next=Assert.Single((await agent.GetAsync(chat)).Proposals,p=>p.State=="pending");await agent.ConfirmAsync(chat,next.Id,next.Hash);
  var after=await knowledge.GetAsync(document);Assert.NotEqual(old.LatestVersionId,after.LatestVersionId);
  var version=await knowledge.VersionAsync(after.LatestVersionId,true);Assert.Equal(file.Data,version.Data);Assert.Equal(file.OriginJson,version.OriginJson);
 });
 [PostgreSqlFact]public Task Word_direct_edit_rechecks_policy_and_keeps_source()=>Office_policy("word");
 [PostgreSqlFact]public Task Excel_direct_edit_rechecks_policy_and_keeps_source()=>Office_policy("excel");
 static Task Office_policy(string kind)=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableFileEditing(f);var bytes=OfficeSource(kind);
  var chat=await f.Agent.CreateAsync();var files=new ConversationAttachmentService(new FixedUser(f.User),f.Db);var sourceId=await files.UploadAsync(chat,Guid.NewGuid(),"original."+OfficeExtension(kind),new MemoryStream(bytes));
  await f.Db.RunAsync(async db=>{var a=await db.ActorAsync(f.User);var policy=await db.AgentPolicyAsync(a.CompanyId);policy.EnableArtifacts=false;await db.SaveAgentPolicyAsync(a,policy);return true;});
  var blocked=await EditOfficeAttempt(f,kind,new("conversation",sourceId),bytes,chat);Assert.Empty(blocked.View.Proposals);Assert.Single(await files.ListAsync(chat));
  await EnableFileEditing(f);
  var (_,_,generated)=await EditOffice(f,kind,new("conversation",sourceId),bytes,chat);Assert.Equal(kind,generated.Format);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM conversation_files WHERE conversation_id=@chat AND id<>@source",new{chat,source=sourceId}));
  Assert.Equal(bytes,(await files.DownloadAsync(sourceId)).Data);
 });
 [PostgreSqlFact]public Task Word_direct_edit_group_requires_shared_source()=>Office_group("word");
 [PostgreSqlFact]public Task Excel_direct_edit_group_requires_shared_source()=>Office_group("excel");
 static Task Office_group(string kind)=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableFileEditing(f);var other=await GroupUser(f,kind+"-colleague",[new("knowledge.view",DataScope.All)]);await other.Agent.SetPreferenceAsync("direct");
  var chat=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"Office 协作",[other.Id]));var original=OfficeSource(kind);var files=new ConversationAttachmentService(new FixedUser(f.User),f.Db);
  var source=await files.UploadAsync(chat,Guid.NewGuid(),"group."+OfficeExtension(kind),new MemoryStream(original));var (_,_,generated)=await EditOffice(f,kind,new("conversation",source),original,chat);
  var viewerFiles=new ConversationAttachmentService(new FixedUser(other.Id),f.Db);var seen=await viewerFiles.DownloadAsync(generated.Id);Assert.Equal(generated.Name,seen.Name);Assert.Equal(generated.Size,seen.Size);
  var knowledge=Knowledge(f);var document=await knowledge.UploadAsync(new(Guid.NewGuid(),0,Guid.NewGuid(),"私有 Office"),"private."+OfficeExtension(kind),new MemoryStream(original));var version=(await knowledge.GetAsync(document)).LatestVersionId;
  var brain=new OperationSequenceBrain(("inspect_"+kind,new{source=new{kind="knowledge",id=version}}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),wordEditor:new DocxEditor(),excelEditor:new XlsxEditor());
  await agent.SendAsync(chat,Guid.NewGuid(),"检查这份私有 Office");Assert.DoesNotContain(kind=="word"?"设备型号":"报价说明",brain.Feedback);Assert.Contains("blocked",brain.Feedback);
 });
 static string OfficeExtension(string kind)=>kind=="word"?"docx":"xlsx";
 static byte[] OfficeSource(string kind)=>kind=="word"?WordEditingTests.Source():ExcelEditingTests.Source();
 static async Task<(AgentService Agent,Guid Chat,AgentGeneratedFileReference File)> EditOffice(Fixture f,string kind,FileEditSource source,byte[] bytes,Guid? conversation=null)
 {
  var attempt=await EditOfficeAttempt(f,kind,source,bytes,conversation);Assert.DoesNotContain(attempt.View.Proposals,p=>p.Kind is "pdf" or "word" or "excel");var file=Assert.Single(attempt.View.Events.SelectMany(e=>e.GeneratedFiles).DistinctBy(f=>f.Id));return(attempt.Agent,attempt.Chat,file);
 }
 static async Task<(AgentService Agent,Guid Chat,AgentConversationView View,OperationSequenceBrain Brain)> EditOfficeAttempt(Fixture f,string kind,FileEditSource source,byte[] bytes,Guid? conversation=null,bool renameResult=false)
 {
  var hash=Convert.ToHexString(SHA256.HashData(bytes));object edits;
  if(kind=="word"){
   var block=Assert.Single((await new DocxEditor().InspectAsync(bytes,"设备型号",0,default)).Blocks);
   edits=new[]{new{operation="replace_text",blockId=block.BlockId,expectedText="J20",text="J30（升级版）"}};
  }else edits=new[]{new{operation="set_values",sheet="销售表",startCell="A1",rows=new[]{new[]{"更新报价说明"}}}};
  var input=new{source=new{kind=source.Kind,id=source.Id},sha256=hash,name="modified."+OfficeExtension(kind),edits};
  var calls=new List<(string Tool,object Args)>();
  if(source.Kind=="attachment"){var file=await new AttachmentService(new FixedUser(f.User),f.Db).DownloadAsync(source.Id);calls.Add(("get_"+file.Target.Kind,new{id=file.Target.Id}));}
  calls.Add(("inspect_"+kind,new{source=new{kind=source.Kind,id=source.Id}}));calls.Add(("edit_"+kind,input));
  var brain=new OperationSequenceBrain(calls.ToArray());
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(renameResult?new EditedFileFollowupModel(brain):brain),wordEditor:new DocxEditor(),excelEditor:new XlsxEditor());var chat=conversation??await agent.CreateAsync();
  await agent.SendAsync(chat,Guid.NewGuid(),"按已明确要求修改文件");var view=await agent.GetAsync(chat);return(agent,chat,view,brain);
 }
}
