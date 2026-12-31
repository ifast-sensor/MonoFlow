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
 [Fact]public void Pdf_inspection_pages_by_final_receipt_size_without_losing_blocks_or_text()
 {
  var blocks=Enumerable.Range(0,51).Select(i=>new PdfTextBlock(i,new string('文',400)+i,new(0,0,100,100),12,true)).ToArray();var offset=0;var read=new List<string>();
  do{
   var inspection=new PdfInspection(1,3,600,800,offset,blocks.Length,blocks.Skip(offset).ToArray(),[],"");
   var raw=JsonSerializer.Serialize(AgentService.PdfInspectionResult(new{name="规格书.pdf",sha256=new string('a',64)},inspection),AgentService.ContextJson);
   Assert.True(raw.Length<=AgentToolResultProjection.DefaultMaximum-512);
   using var json=JsonDocument.Parse(AgentToolResultProjection.Reduce(raw,Guid.NewGuid(),1));
   Assert.False(json.RootElement.TryGetProperty("resultTruncated",out _));
   var returned=json.RootElement.GetProperty("inspection").GetProperty("blocks").EnumerateArray().ToArray();Assert.NotEmpty(returned);
   read.AddRange(returned.Select(b=>b.GetProperty("text").GetString()!));offset+=returned.Length;
   var next=json.RootElement.GetProperty("nextOffset");if(next.ValueKind==JsonValueKind.Null)break;Assert.Equal(offset,next.GetInt32());
  }while(true);
  Assert.Equal(blocks.Select(b=>b.Text),read);
 }
 [Fact]
 public async Task Pdf_tools_use_document_discovery_and_existing_file_policy()
 {
  var actor=new Actor(Guid.NewGuid(),Guid.NewGuid(),"tester",true,[]);
  Assert.DoesNotContain(AgentService.AvailableTools(actor),t=>t.Name=="edit_pdf");
  Assert.DoesNotContain(AgentService.AvailableTools(actor with{CustomerId=Guid.NewGuid()},artifacts:true),t=>t.Name=="edit_pdf");
  var tools=AgentService.AvailableTools(actor,artifacts:true);var found=await new AgentToolCatalog().SearchAsync(tools,"inspect_pdf edit_pdf","document",limit:10);
  Assert.Contains(found.Tools,t=>t.Name=="inspect_pdf");Assert.Contains(found.Tools,t=>t.Name=="edit_pdf");
  Assert.Equal(AgentToolEffect.AuxiliaryWrite,tools.Single(t=>t.Name=="edit_pdf").Effect);
  var batch=tools.Single(t=>t.Name=="prepare_operations");Assert.DoesNotContain("edit_pdf",batch.Schema.GetProperty("properties").GetProperty("tool").GetProperty("enum").EnumerateArray().Select(n=>n.GetString()));
 }
 [PostgreSqlFact]
 public Task Pdf_direct_edit_saves_new_file_and_reuses_knowledge_version_flow()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableFileEditing(f);
  var original=PdfEditingTests.Source();var knowledge=Knowledge(f);var document=await knowledge.UploadAsync(new(Guid.NewGuid(),0,Guid.NewGuid(),"产品说明"),"source.pdf",new MemoryStream(original));
  var old=await knowledge.GetAsync(document);var source=new FileEditSource("knowledge",old.LatestVersionId);
  var (agent,chat,generated)=await EditPdf(f,source,original);
  var id=generated.Id;var file=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).DownloadAsync(id);
  var origin=JsonSerializer.Deserialize<KnowledgeOrigin>(file.OriginJson)!;Assert.Equal("pdf",origin.Kind);Assert.Equal(source.Id,Assert.Single(origin.Sources).Id);Assert.Equal("knowledge_version",origin.Sources[0].Kind);
  Assert.Equal(original,(await knowledge.VersionAsync(old.LatestVersionId,true)).Data);
  var brain=new OperationSequenceBrain(("get_knowledge_document",new{documentId=document}),("prepare_knowledge_version",new{documentId=document,fileId=id}));
  agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));await agent.SendAsync(chat,Guid.NewGuid(),"将修改文件保存为资料新版本");
  var next=Assert.Single((await agent.GetAsync(chat)).Proposals,p=>p.State=="pending");await agent.ConfirmAsync(chat,next.Id,next.Hash);
  var after=await knowledge.GetAsync(document);Assert.NotEqual(old.LatestVersionId,after.LatestVersionId);
  var version=await knowledge.VersionAsync(after.LatestVersionId,true);Assert.Equal(file.Data,version.Data);Assert.Equal(file.OriginJson,version.OriginJson);
  Assert.NotEqual(after.PublishedVersionId,after.LatestVersionId);
 });
 [PostgreSqlFact]
 public Task Pdf_direct_edit_rechecks_policy_and_keeps_source()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableFileEditing(f);var bytes=PdfEditingTests.Source();
  var chat=await f.Agent.CreateAsync();var files=new ConversationAttachmentService(new FixedUser(f.User),f.Db);var sourceId=await files.UploadAsync(chat,Guid.NewGuid(),"original.pdf",new MemoryStream(bytes));
  await f.Db.RunAsync(async db=>{var a=await db.ActorAsync(f.User);var policy=await db.AgentPolicyAsync(a.CompanyId);policy.EnableArtifacts=false;await db.SaveAgentPolicyAsync(a,policy);return true;});
  var blocked=await EditPdfAttempt(f,new("conversation",sourceId),bytes,chat);Assert.Empty(blocked.View.Proposals);Assert.Single(await files.ListAsync(chat));
  await EnableFileEditing(f);
  var (_,_,generated)=await EditPdf(f,new("conversation",sourceId),bytes,chat);
  Assert.Equal("pdf",generated.Format);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM conversation_files WHERE conversation_id=@chat AND id<>@source",new{chat,source=sourceId}));
  Assert.Equal(bytes,(await files.DownloadAsync(sourceId)).Data);
 });
 [PostgreSqlFact]
 public Task Pdf_direct_edit_group_requires_shared_source()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableFileEditing(f);var other=await GroupUser(f,"pdf-colleague",[new("knowledge.view",DataScope.All)]);await other.Agent.SetPreferenceAsync("direct");
  var chat=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"PDF 协作",[other.Id]));var original=PdfEditingTests.Source();var files=new ConversationAttachmentService(new FixedUser(f.User),f.Db);
  var source=await files.UploadAsync(chat,Guid.NewGuid(),"group.pdf",new MemoryStream(original));var (_,_,generated)=await EditPdf(f,new("conversation",source),original,chat);
  var viewerFiles=new ConversationAttachmentService(new FixedUser(other.Id),f.Db);var seen=await viewerFiles.DownloadAsync(generated.Id);Assert.Equal(generated.Name,seen.Name);Assert.Equal(generated.Size,seen.Size);
  var knowledge=Knowledge(f);var document=await knowledge.UploadAsync(new(Guid.NewGuid(),0,Guid.NewGuid(),"私有 PDF"),"private.pdf",new MemoryStream(original));var version=(await knowledge.GetAsync(document)).LatestVersionId;
  var brain=new OperationSequenceBrain(("inspect_pdf",new{source=new{kind="knowledge",id=version},page=1}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),pdfEditor:PdfEditingTests.Editor());
  await agent.SendAsync(chat,Guid.NewGuid(),"检查这份私有 PDF");Assert.DoesNotContain("设备型号",brain.Feedback);Assert.Contains("blocked",brain.Feedback);
 });
 static Task EnableFileEditing(Fixture f)=>f.Db.RunAsync(async db=>{var a=await db.ActorAsync(f.User);var policy=await db.AgentPolicyAsync(a.CompanyId);policy.EnableArtifacts=true;await db.SaveAgentPolicyAsync(a,policy);return true;});
 static async Task<(AgentService Agent,Guid Chat,AgentGeneratedFileReference File)> EditPdf(Fixture f,FileEditSource source,byte[] bytes,Guid? conversation=null)
 {
  var attempt=await EditPdfAttempt(f,source,bytes,conversation);Assert.DoesNotContain(attempt.View.Proposals,p=>p.Kind is "pdf" or "word" or "excel");
  var file=Assert.Single(attempt.View.Events.SelectMany(e=>e.GeneratedFiles).DistinctBy(f=>f.Id));return(attempt.Agent,attempt.Chat,file);
 }
 static async Task<(AgentService Agent,Guid Chat,AgentConversationView View,OperationSequenceBrain Brain)> EditPdfAttempt(Fixture f,FileEditSource source,byte[] bytes,Guid? conversation=null,bool renameResult=false)
 {
  var editor=PdfEditingTests.Editor();var inspection=await editor.InspectAsync(bytes,1,0,default);var block=inspection.Blocks.Single(b=>b.Text.Contains("设备型号"));var hash=Convert.ToHexString(SHA256.HashData(bytes));
  var input=new{source=new{kind=source.Kind,id=source.Id},sha256=hash,name="modified.pdf",edits=new[]{new{page=1,objectIds=new[]{block.ObjectId},expectedText=block.Text,text="设备型号：J30（升级版）"}}};
  var calls=new List<(string Tool,object Args)>();
  if(source.Kind=="attachment"){var file=await new AttachmentService(new FixedUser(f.User),f.Db).DownloadAsync(source.Id);calls.Add(("get_"+file.Target.Kind,new{id=file.Target.Id}));}
  calls.Add(("inspect_pdf",new{source=new{kind=source.Kind,id=source.Id},page=1}));calls.Add(("edit_pdf",input));
  var brain=new OperationSequenceBrain(calls.ToArray());
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(renameResult?new EditedFileFollowupModel(brain):brain),pdfEditor:editor);var chat=conversation??await agent.CreateAsync();
  await agent.SendAsync(chat,Guid.NewGuid(),"将设备型号改为 J30（升级版）");var view=await agent.GetAsync(chat);return(agent,chat,view,brain);
 }
}
