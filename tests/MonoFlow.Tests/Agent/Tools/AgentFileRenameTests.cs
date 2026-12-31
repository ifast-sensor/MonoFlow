using System.Text;
using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task File_rename_group_requires_uploader_or_owner_and_current_membership()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var peer=await GroupUser(f,"rename-peer");await peer.Agent.SetPreferenceAsync("direct");var chat=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"附件重命名群",[peer.Id]));
  var files=new ConversationAttachmentService(new FixedUser(f.User),f.Db);var id=await files.UploadAsync(chat,Guid.NewGuid(),"owner.txt",new MemoryStream(Encoding.UTF8.GetBytes("群文件")));
  var brain=new OperationSequenceBrain(("list_conversation_files",new{}),("prepare_file_rename",new{source="conversation",id,name="peer.txt"}));var member=new AgentService(new FixedUser(peer.Id),f.Db,new ProposalRequestModel(brain));await member.SendAsync(chat,Guid.NewGuid(),"重命名附件",default,peer.Id);var view=await member.GetAsync(chat);Assert.Contains(view.Events,e=>e.Tool=="prepare_file_rename"&&e.Kind=="tool_completed");Assert.Empty(view.Proposals);Assert.Equal("owner.txt",(await files.DownloadAsync(id)).Name);
  var ownFiles=new ConversationAttachmentService(new FixedUser(peer.Id),f.Db);var own=await ownFiles.UploadAsync(chat,Guid.NewGuid(),"my.txt",new MemoryStream(Encoding.UTF8.GetBytes("我的附件")));brain=new OperationSequenceBrain(("list_conversation_files",new{}),("prepare_file_rename",new{source="conversation",id=own,name="改名.txt"}));member=new AgentService(new FixedUser(peer.Id),f.Db,new ProposalRequestModel(brain));await member.SendAsync(chat,Guid.NewGuid(),"重命名自己的附件",default,peer.Id);var proposal=Assert.Single((await member.GetAsync(chat)).Proposals);await f.Agent.RemoveMemberAsync(chat,peer.Id);await Assert.ThrowsAsync<RuleViolation>(()=>member.ConfirmAsync(chat,proposal.Id,proposal.Hash));Assert.Equal("my.txt",(await files.DownloadAsync(own)).Name);
 });
 [Fact]public async Task File_rename_tool_is_discoverable_without_artifact_generation_and_hidden_from_customers()
 {
  var actor=new Actor(Guid.NewGuid(),Guid.NewGuid(),"internal",true,[]);var tools=AgentService.AvailableTools(actor);Assert.Contains(tools,t=>t.Name=="prepare_file_rename");
  var result=await new AgentToolCatalog().SearchAsync(tools,"重命名文件",group:"document");Assert.Contains(result.Tools,t=>t.Name=="prepare_file_rename");Assert.DoesNotContain(AgentService.AvailableTools(actor with{CustomerId=Guid.NewGuid()}),t=>t.Name=="prepare_file_rename");
 }
 static async Task<(AgentService Agent,Guid Chat,AgentProposal Proposal,ConversationUpload Upload,Guid Turn)> PrepareRename(Fixture f,string name="标准版转运箱.txt")
 {
  var upload=MessageFile("image.txt",Encoding.UTF8.GetBytes("不可改变的原件"));
  var brain=new OperationSequenceBrain(("list_conversation_files",new{}),("prepare_file_rename",new{source="conversation",id=upload.Id,name}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();var turn=Guid.NewGuid();await agent.SendAsync(chat,turn,"重命名附件",uploads:[upload]);
  var view=await agent.GetAsync(chat);Assert.True(view.Proposals.Count==1,brain.Feedback+view.Turns.Single().Error);return(agent,chat,view.Proposals.Single(),upload,turn);
 }
 [PostgreSqlFact]public Task File_rename_preserves_content_identity_and_shared_names_and_message_replay()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var s=await PrepareRename(f);var files=new ConversationAttachmentService(new FixedUser(f.User),f.Db);var before=await files.DownloadAsync(s.Upload.Id);Assert.Equal("image.txt",before.Name);
  var other=await s.Agent.CreateAsync();var copy=await files.UploadAsync(other,Guid.NewGuid(),"independent.txt",new MemoryStream(before.Data));
  // Deliberately share a blob to verify the rename targets the attachment, not storage.
  await f.Sql.ExecuteAsync("UPDATE conversation_files SET file_id=@FileId WHERE id=@copy",new{before.FileId,copy});
  Assert.Equal(s.Upload.Id,await s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash));Assert.Equal(s.Upload.Id,await s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash));
  var after=await files.DownloadAsync(s.Upload.Id);Assert.Equal("标准版转运箱.txt",after.Name);Assert.Equal(before.Data,after.Data);Assert.Equal(before.FileId,after.FileId);Assert.Equal(before.Sha256,after.Sha256);Assert.Equal(before.Sequence,after.Sequence);Assert.Equal("image.txt",(await files.DownloadAsync(copy)).Name);
  var view=await s.Agent.GetAsync(s.Chat);Assert.Equal("标准版转运箱.txt",Assert.Single(view.Turns.Single(t=>t.Id==s.Turn).Attachments).Name);Assert.All(view.Turns,t=>Assert.False(t.ContentRestricted));Assert.Equal("confirmed",Assert.Single(view.Proposals).State);
  await s.Agent.SendAsync(s.Chat,s.Turn,"重命名附件",uploads:[s.Upload]);Assert.Equal(view.Turns.Count,(await s.Agent.GetAsync(s.Chat)).Turns.Count);
  await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.SendAsync(s.Chat,s.Turn,"重命名附件",uploads:[s.Upload with{Name="伪造名称.txt"}]));
 });
 [PostgreSqlFact]public Task File_rename_rechecks_concurrent_names_and_removed_files()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var s=await PrepareRename(f);
  await f.Sql.ExecuteAsync("UPDATE conversation_files SET display_name='人工修改.txt',name_version=name_version+1 WHERE id=@Id",new{s.Upload.Id});
  await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash));Assert.Equal("人工修改.txt",(await new ConversationAttachmentService(new FixedUser(f.User),f.Db).DownloadAsync(s.Upload.Id)).Name);
  s=await PrepareRename(f);await f.Sql.ExecuteAsync("UPDATE conversation_files SET removed_at=now() WHERE id=@Id",new{s.Upload.Id});await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash));
 });
 [PostgreSqlFact]public Task File_rename_rejects_paths_extensions_and_unobserved_or_foreign_files()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var files=new ConversationAttachmentService(new FixedUser(f.User),f.Db);
  foreach(var name in new[]{"../逃逸.txt","子目录\\逃逸.txt","伪装.pdf","bad\n.txt",".txt","bad:name.txt"}){
   var upload=MessageFile("image.txt",Encoding.UTF8.GetBytes("原件"));var brain=new OperationSequenceBrain(("list_conversation_files",new{}),("prepare_file_rename",new{source="conversation",id=upload.Id,name}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"重命名",uploads:[upload]);var view=await agent.GetAsync(chat);Assert.Contains(view.Events,e=>e.Tool=="prepare_file_rename"&&e.Kind=="tool_completed");Assert.Empty(view.Proposals);Assert.Equal("image.txt",(await files.DownloadAsync(upload.Id)).Name);
  }
  var existing=await PrepareRename(f);var foreign=new OperationSequenceBrain(("list_conversation_files",new{}),("prepare_file_rename",new{source="conversation",id=existing.Upload.Id,name="不应成功.txt"}));var other=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(foreign));var c=await other.CreateAsync();await other.SendAsync(c,Guid.NewGuid(),"跨会话改名");Assert.Contains((await other.GetAsync(c)).Events,e=>e.Tool=="prepare_file_rename"&&e.Kind=="tool_completed");Assert.Empty((await other.GetAsync(c)).Proposals);
 });
 [PostgreSqlFact]public Task File_rename_knowledge_preserves_title_index_and_version_id_but_rechecks_permissions()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var id=await IndexedKnowledge(f,"知识标题","工作温度20℃");var doc=await Knowledge(f).GetAsync(id);var before=await f.Sql.QuerySingleAsync<(Guid FileId,string Name,string Sha256)>("SELECT file_id,name,sha256 FROM knowledge_versions_read WHERE id=@id",new{id=doc.LatestVersionId});var chunks=await f.Sql.QueryAsync<Guid>("SELECT id FROM knowledge_chunks WHERE version_id=@id",new{id=doc.LatestVersionId});
  var s=await PrepareSequence(f,("get_knowledge_document",new{documentId=id}),("prepare_file_rename",new{source="knowledge",id=doc.LatestVersionId,name="更清晰的资料"+Path.GetExtension(before.Name)}));
  await s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash);var after=await Knowledge(f).GetAsync(id);Assert.Equal(doc.Title,after.Title);Assert.Equal(doc.LatestVersionId,after.LatestVersionId);Assert.Equal(doc.ActiveVersionId,after.ActiveVersionId);Assert.Equal(doc.Version+1,after.Version);Assert.StartsWith("更清晰的资料",after.Filename);Assert.Equal(chunks,await f.Sql.QueryAsync<Guid>("SELECT id FROM knowledge_chunks WHERE version_id=@id",new{id=doc.LatestVersionId}));Assert.Equal(before.FileId,await f.Sql.ExecuteScalarAsync<Guid>("SELECT file_id FROM knowledge_versions WHERE id=@id",new{id=doc.LatestVersionId}));
  var pending=await PrepareSequence(f,("get_knowledge_document",new{documentId=id}),("prepare_file_rename",new{source="knowledge",id=doc.LatestVersionId,name=before.Name}));await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='knowledge.write'");await Assert.ThrowsAsync<RuleViolation>(()=>pending.Agent.ConfirmAsync(pending.Chat,pending.Proposal.Id,pending.Proposal.Hash));Assert.Equal("confirmed",Assert.Single((await s.Agent.GetAsync(s.Chat)).Proposals).State);
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='knowledge.view'");Assert.Empty((await s.Agent.GetAsync(s.Chat)).Proposals);
 });
 [PostgreSqlFact]public Task File_rename_batch_uses_existing_atomic_proposal_flow()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var uploads=new[]{MessageFile("一.txt",Encoding.UTF8.GetBytes("一")),MessageFile("二.txt",Encoding.UTF8.GetBytes("二"))};var steps=uploads.Select((u,i)=>new{key="rename"+i,tool="prepare_file_rename",arguments=new{source="conversation",id=u.Id,name=$"附件{i}.txt"}}).ToArray();var brain=new OperationSequenceBrain(("list_conversation_files",new{}),("prepare_operations",new{steps}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"批量重命名附件",uploads:uploads);var view=await agent.GetAsync(chat);Assert.True(view.Proposals.Count==1,brain.Feedback);var p=view.Proposals.Single();var files=new ConversationAttachmentService(new FixedUser(f.User),f.Db);Assert.Equal("一.txt",(await files.DownloadAsync(uploads[0].Id)).Name);
  await agent.ConfirmAsync(chat,p.Id,p.Hash);await agent.ConfirmAsync(chat,p.Id,p.Hash);for(var i=0;i<uploads.Length;i++)Assert.Equal($"附件{i}.txt",(await files.DownloadAsync(uploads[i].Id)).Name);Assert.Equal("confirmed",Assert.Single((await agent.GetAsync(chat)).Proposals).State);
  await f.Sql.ExecuteAsync("UPDATE conversation_files SET removed_at=now() WHERE id=@Id",new{uploads[0].Id});var historical=Assert.Single((await agent.GetAsync(chat)).Proposals);Assert.True(JsonSerializer.Deserialize<AgentOperationsPlan>(historical.PreviewJson)!.Steps[0].Proposal.ResultUnavailable);
 });
}
