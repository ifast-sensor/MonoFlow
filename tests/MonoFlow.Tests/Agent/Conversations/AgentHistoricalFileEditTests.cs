using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 static async Task<Guid> SeedHistoricalFileEdit(Fixture f,Guid turn,string format,FileEditSource source,Guid? result)
 {
  var id=Guid.NewGuid();
  // Old persisted drafts have additional fields; history needs only the original source and result.
  var payload=JsonSerializer.Serialize(new{Source=source,SourceSha256=new string('A',64),ResultId=result,Name="edited.file"});
  await f.Sql.ExecuteAsync("INSERT INTO agent_proposals(id,company_id,conversation_id,turn_id,kind,operation,payload_json,preview_json,hash,state,result_id,expires_at,requested_by,executor_user_id,confirmation_source) SELECT @id,company_id,conversation_id,id,@format,'create',@payload,'{}',repeat('A',64),@state,@result,now()+interval '1 day',author_id,author_id,'manual' FROM agent_turns WHERE id=@turn",new{id,turn,format,payload,result,state=result.HasValue?"confirmed":"cancelled"});
  // Prove that proposal-specific source checks do not depend on a prepopulated turn guard.
  await f.Sql.ExecuteAsync("UPDATE agent_turns SET guard_json='{}' WHERE id=@turn",new{turn});return id;
 }
 [PostgreSqlFact]public Task Historical_file_edits_remain_readable_for_each_format_and_terminal_state()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(new HistoryProbe()));var files=new ConversationAttachmentService(new FixedUser(f.User),f.Db);
  foreach(var format in new[]{"pdf","word","excel"}){
   var bytes=format=="pdf"?PdfEditingTests.Source():OfficeSource(format);var extension=format=="pdf"?"pdf":OfficeExtension(format);var chat=await agent.CreateAsync();var turn=Guid.NewGuid();
   var source=await files.UploadAsync(chat,Guid.NewGuid(),"original."+extension,new MemoryStream(bytes));var result=await files.UploadAsync(chat,Guid.NewGuid(),"edited."+extension,new MemoryStream(bytes));await agent.SendAsync(chat,turn,"旧文件编辑结论");
   var answer=Assert.Single((await agent.GetAsync(chat)).Turns).Answer;var id=await SeedHistoricalFileEdit(f,turn,format,new("conversation",source),result);
   foreach(var state in new[]{"confirmed","cancelled","superseded"}){
    await f.Sql.ExecuteAsync("UPDATE agent_proposals SET state=@state,result_id=@result WHERE id=@id",new{id,state,result=state=="confirmed"?(Guid?)result:null});
    var view=await agent.GetAsync(chat);Assert.False(Assert.Single(view.Turns).ContentRestricted);Assert.Equal(answer,view.Turns[0].Answer);Assert.Equal(state,Assert.Single(view.Proposals).State);
   }
   await f.Sql.ExecuteAsync("UPDATE agent_proposals SET state='pending' WHERE id=@id",new{id});await Assert.ThrowsAsync<RuleViolation>(()=>agent.ConfirmAsync(chat,id,new string('A',64)));
  }
 });
 [PostgreSqlFact]public Task Historical_file_edits_distinguish_removed_files_from_unverifiable_sources()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var probe=new HistoryProbe();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(probe));var chat=await agent.CreateAsync();var turn=Guid.NewGuid();var files=new ConversationAttachmentService(new FixedUser(f.User),f.Db);var bytes=OfficeSource("word");
  var source=await files.UploadAsync(chat,Guid.NewGuid(),"original.docx",new MemoryStream(bytes));var result=await files.UploadAsync(chat,Guid.NewGuid(),"edited.docx",new MemoryStream(bytes));await agent.SendAsync(chat,turn,"文件编辑历史");var id=await SeedHistoricalFileEdit(f,turn,"word",new("conversation",source),result);
  await f.Sql.ExecuteAsync("UPDATE conversation_files SET removed_at=now() WHERE id=@source",new{source});var view=await agent.GetAsync(chat);Assert.False(Assert.Single(view.Turns).ContentRestricted);Assert.Contains("file/"+source,view.Turns[0].UnavailableSources);Assert.False(Assert.Single(view.Proposals).ResultUnavailable);Assert.Equal(bytes,(await files.DownloadAsync(result)).Data);
  await f.Sql.ExecuteAsync("UPDATE conversation_files SET removed_at=now() WHERE id=@result",new{result});view=await agent.GetAsync(chat);Assert.False(view.Turns[0].ContentRestricted);Assert.True(Assert.Single(view.Proposals).ResultUnavailable);Assert.Contains("file/"+result,view.Turns[0].UnavailableSources);await Assert.ThrowsAsync<RuleViolation>(()=>files.DownloadAsync(result));
  probe.Plan(new HistoryRequest("read_conversation_message",new{turnId=turn,part="answer",offset=0,limit=8000}));await agent.SendAsync(chat,Guid.NewGuid(),"回顾文件编辑历史");Assert.True(Assert.Single(probe.Results).GetProperty("sourcesUnavailable").GetBoolean());
  foreach(var payload in new[]{JsonSerializer.Serialize(new{Source=new FileEditSource("conversation",Guid.NewGuid())}),"{}","null"}){
   await f.Sql.ExecuteAsync("UPDATE agent_proposals SET payload_json=@payload WHERE id=@id",new{id,payload});Assert.True((await agent.GetAsync(chat)).Turns.Single(t=>t.Id==turn).ContentRestricted);
  }
  var otherChat=await agent.CreateAsync();var foreign=await files.UploadAsync(otherChat,Guid.NewGuid(),"foreign.docx",new MemoryStream(bytes));
  await f.Sql.ExecuteAsync("UPDATE agent_proposals SET payload_json=@payload WHERE id=@id",new{id,payload=JsonSerializer.Serialize(new{Source=new FileEditSource("conversation",foreign)})});Assert.True((await agent.GetAsync(chat)).Turns.Single(t=>t.Id==turn).ContentRestricted);
  await f.Sql.ExecuteAsync("UPDATE agent_proposals SET payload_json=@payload,result_id=@foreign WHERE id=@id",new{id,foreign,payload=JsonSerializer.Serialize(new{Source=new FileEditSource("conversation",source)})});Assert.True((await agent.GetAsync(chat)).Turns.Single(t=>t.Id==turn).ContentRestricted);
 });
 [PostgreSqlFact]public Task Historical_file_edits_recheck_knowledge_access_and_group_membership()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var document=await IndexedKnowledge(f,"旧编辑来源","历史工作温度",shared:true);var version=(await Knowledge(f).GetAsync(document)).LatestVersionId;var peer=await GroupUser(f,"legacy-editor",[new("knowledge.view",DataScope.All)]);await peer.Agent.SetPreferenceAsync("direct");
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(new HistoryProbe()));var chat=await agent.CreateGroupAsync(new(Guid.NewGuid(),"历史文件编辑",[peer.Id]));var turn=Guid.NewGuid();await agent.SendAsync(chat,turn,"旧文件编辑结论");await SeedHistoricalFileEdit(f,turn,"pdf",new("knowledge",version),null);
  Assert.False(Assert.Single((await peer.Agent.GetAsync(chat)).Turns).ContentRestricted);
  await f.Sql.ExecuteAsync("UPDATE knowledge_documents SET removed_at=now() WHERE id=@document",new{document});var view=await peer.Agent.GetAsync(chat);Assert.False(view.Turns[0].ContentRestricted);Assert.Contains("knowledge-document/"+document,view.Turns[0].UnavailableSources);
  await f.Sql.ExecuteAsync("UPDATE knowledge_documents SET visibility='private' WHERE id=@document",new{document});Assert.True((await peer.Agent.GetAsync(chat)).Turns[0].ContentRestricted);Assert.False((await agent.GetAsync(chat)).Turns[0].ContentRestricted);
  await f.Sql.ExecuteAsync("UPDATE knowledge_documents SET visibility='shared' WHERE id=@document;DELETE FROM role_grants WHERE permission='knowledge.view'",new{document});Assert.True((await peer.Agent.GetAsync(chat)).Turns[0].ContentRestricted);
  await agent.RemoveMemberAsync(chat,peer.Id);await Assert.ThrowsAsync<RuleViolation>(()=>peer.Agent.GetAsync(chat));
 });
}
