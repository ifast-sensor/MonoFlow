using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Direct_file_edits_can_prepare_rename_in_same_turn_for_all_source_kinds()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableFileEditing(f);var files=new ConversationAttachmentService(new FixedUser(f.User),f.Db);
  var (shipping,shipment,_,attachments)=await ReceivedEvidence(f);
  foreach(var format in new[]{"pdf","word","excel"})foreach(var sourceKind in new[]{"conversation","knowledge","attachment"}){
   var bytes=format=="pdf"?PdfEditingTests.Source():OfficeSource(format);var extension=format=="pdf"?"pdf":OfficeExtension(format);var chat=await f.Agent.CreateAsync();Guid sourceId;Guid? document=null;
   if(sourceKind=="conversation")sourceId=await files.UploadAsync(chat,Guid.NewGuid(),"source."+extension,new MemoryStream(bytes));
   else if(sourceKind=="knowledge"){document=await Knowledge(f).UploadAsync(new(Guid.NewGuid(),0,Guid.NewGuid(),"编辑来源"),"source."+extension,new MemoryStream(bytes));sourceId=(await Knowledge(f).GetAsync(document.Value)).LatestVersionId;}
   else{
    shipment=await shipping.GetAsync(shipment.Id);
    sourceId=await attachments.UploadAsync(new(new("shipment",shipment.Id),shipment.Version,Guid.NewGuid(),"其他","",false,true),"source."+extension,new MemoryStream(bytes));
   }
   var source=new FileEditSource(sourceKind,sourceId);
   var attempt=format=="pdf"?await EditPdfAttempt(f,source,bytes,chat,true):await EditOfficeAttempt(f,format,source,bytes,chat,true);
   Assert.True(attempt.View.Proposals.Count==1,$"{format}/{sourceKind}: {attempt.Brain.Feedback}");
   var proposal=Assert.Single(attempt.View.Proposals);Assert.Equal("file",proposal.Kind);Assert.Equal("rename",proposal.Operation);Assert.Equal("pending",proposal.State);
   var generated=Assert.Single(attempt.View.Events.SelectMany(e=>e.GeneratedFiles).DistinctBy(file=>file.Id));
   var draft=JsonSerializer.Deserialize<FileRenameDraft>(proposal.PayloadJson)!;Assert.Equal(generated.Id,draft.Id);
   foreach(var json in new[]{await f.Sql.ExecuteScalarAsync<string>("SELECT guard_json FROM agent_conversations WHERE id=@chat",new{chat}),attempt.View.Turns.Last().GuardJson}){
    var guard=JsonSerializer.Deserialize<AgentGuard>(json!)!;Assert.Contains(generated.Id,guard.Files);
    if(document.HasValue)Assert.Contains(document.Value,guard.KnowledgeDocuments);else if(sourceKind=="attachment")Assert.Contains(sourceId,guard.AttachmentReads);else Assert.Contains(sourceId,guard.Files);
   }
   await attempt.Agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);Assert.Equal("renamed."+extension,(await files.DownloadAsync(generated.Id)).Name);
   if(sourceKind=="attachment")Assert.Equal(bytes,(await attachments.DownloadAsync(sourceId)).Data);
  }
 });
 [PostgreSqlFact]public Task File_readers_return_independent_references_without_OCR_optimization_or_artifact_feature()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var (_,shipment,_,attachments)=await ReceivedEvidence(f);
  var attachment=await attachments.UploadAsync(new(new("shipment",shipment.Id),shipment.Version,Guid.NewGuid(),"交付照片","",false,true),"photo.jpg",new MemoryStream(ImageOptimizationTests.DocumentPhoto(600,400)));
  var original=await attachments.DownloadAsync(attachment);
  var brain=new OperationSequenceBrain(("get_shipment",new{id=shipment.Id}),("read_document_attachment",new{attachmentId=attachment,mode="file"}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();
  await agent.SendAsync(chat,Guid.NewGuid(),"获取单据附件原件引用");
  using(var json=JsonDocument.Parse(JsonSerializer.Deserialize<JsonElement>(brain.Feedback).GetProperty("content").GetString()!)){
   var reply=json.RootElement;Assert.Equal("available",reply.GetProperty("status").GetString());
   Assert.Equal("attachment",reply.GetProperty("fileSource").GetProperty("kind").GetString());Assert.Equal(attachment,reply.GetProperty("fileSource").GetProperty("id").GetGuid());
   Assert.False(reply.GetProperty("contentIncluded").GetBoolean());Assert.False(reply.TryGetProperty("sections",out _));
  }
  Assert.Empty((await agent.GetAsync(chat)).Proposals);
  var files=new ConversationAttachmentService(new FixedUser(f.User),f.Db);Assert.Empty(await files.ListAsync(chat));
  Assert.Equal(original.Sha256,(await attachments.DownloadAsync(attachment)).Sha256);
  // The reference survives turns; processing rechecks access without forcing another detail/OCR call.
  await EnableFileEditing(f);brain=new OperationSequenceBrain(("optimize_image",new{source=new{kind="attachment",id=attachment}}));
  await new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),images:new MonoFlow.Infrastructure.ImageOptimizer()).SendAsync(chat,Guid.NewGuid(),"优化已读取的图片");
  Assert.Contains("unchanged",brain.Feedback);Assert.Empty(await files.ListAsync(chat));
  var conversationFile=await files.UploadAsync(chat,Guid.NewGuid(),"photo.jpg",new MemoryStream(ImageOptimizationTests.DocumentPhoto(600,400)));
  brain=new OperationSequenceBrain(("read_conversation_file",new{fileId=conversationFile,offset=0,mode="file"}));
  agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));await agent.SendAsync(chat,Guid.NewGuid(),"获取会话附件原件引用");
  using(var json=JsonDocument.Parse(JsonSerializer.Deserialize<JsonElement>(brain.Feedback).GetProperty("content").GetString()!)){
   Assert.Equal("available",json.RootElement.GetProperty("status").GetString());
   Assert.Equal("conversation",json.RootElement.GetProperty("fileSource").GetProperty("kind").GetString());
   Assert.Equal(conversationFile,json.RootElement.GetProperty("fileSource").GetProperty("id").GetGuid());
  }
  Assert.Single(await files.ListAsync(chat));
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='shipment.attachment.read'");
  brain=new OperationSequenceBrain(("read_document_attachment",new{attachmentId=attachment,mode="file"}));
  await new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain)).SendAsync(chat,Guid.NewGuid(),"再次读取单据原件");
  Assert.DoesNotContain("fileSource",brain.Feedback);Assert.DoesNotContain("available",brain.Feedback);
  await Assert.ThrowsAsync<RuleViolation>(()=>attachments.DownloadAsync(attachment));
 });
 // Follow the actual edit receipt immediately, without refreshing the file list or starting a new turn.
 sealed class EditedFileFollowupModel(IAgentModel editing):IAgentModel
 {
  bool requested;
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   var last=JsonSerializer.SerializeToElement(messages.Last());
   if(!requested&&last.GetProperty("role").GetString()=="tool"){
    using var receipt=JsonDocument.Parse(last.GetProperty("content").GetString()!);var result=receipt.RootElement;
    if(result.TryGetProperty("resultId",out var id)&&result.TryGetProperty("file",out var file)){
     requested=true;return Task.FromResult(new AgentModelReply("",new AgentCall(Guid.NewGuid().ToString(),"prepare_file_rename",JsonSerializer.Serialize(new{source="conversation",id=id.GetGuid(),name="renamed"+Path.GetExtension(file.GetProperty("name").GetString())}))));
    }
   }
   return editing.CompleteAsync(connection,messages,tools,token);
  }
 }
}
