using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Message_acknowledgement_is_scoped_to_conversation_and_sender()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var peer=await GroupUser(f,"ack-peer");await peer.Agent.SetPreferenceAsync("direct");
  var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"发送回执",[peer.Id]));var key=Guid.NewGuid();
  Assert.False(await f.Agent.MessageSavedAsync(group,key));await f.Agent.SendGroupMessageAsync(group,key,"已保存");
  Assert.True(await f.Agent.MessageSavedAsync(group,key));Assert.False(await peer.Agent.MessageSavedAsync(group,key));
  var other=await f.Agent.CreateAsync();Assert.False(await f.Agent.MessageSavedAsync(other,key));
  await Assert.ThrowsAsync<RuleViolation>(()=>peer.Agent.MessageSavedAsync(other,key));
  f.Model.Mode="text";var privateKey=Guid.NewGuid();await f.Agent.SendAsync(other,privateKey,"私聊消息");Assert.True(await f.Agent.MessageSavedAsync(other,privateKey));
 });
 static ConversationUpload MessageFile(string name,byte[] bytes)=>new(Guid.NewGuid(),name,bytes.Length,Convert.ToHexString(SHA256.HashData(bytes)),()=>new MemoryStream(bytes,false));
 sealed class MessageFileBrain:IAgentModel{public string Context="";public int Calls;public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token){Calls++;Context=JsonSerializer.Serialize(messages);return Task.FromResult(new AgentModelReply("请说明需要如何处理这些附件。"));}}
 [PostgreSqlFact]public Task Message_files_are_atomic_ordered_idempotent_and_distinguished_in_model_context()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new MessageFileBrain();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();var key=Guid.NewGuid();var uploads=new[]{MessageFile("需求.txt",Encoding.UTF8.GetBytes("需求原文")),MessageFile("报价.md",Encoding.UTF8.GetBytes("参考报价"))};
  await agent.SendAsync(chat,key,"",uploads:uploads);var view=await agent.GetAsync(chat);var turn=Assert.Single(view.Turns);Assert.Equal("",turn.Input);Assert.Equal(uploads.Select(u=>u.Id),turn.Attachments.Select(a=>a.Id));Assert.Contains("currentMessageFiles",brain.Context);Assert.Contains(uploads[0].Id.ToString(),brain.Context);Assert.Empty(view.Events.SelectMany(e=>e.Files));Assert.Empty(view.Proposals);
  await agent.SendAsync(chat,key,"",uploads:uploads);Assert.Equal(1,brain.Calls);Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM conversation_files"));
  await Assert.ThrowsAsync<RuleViolation>(()=>agent.SendAsync(chat,key,"",uploads:[uploads[1],uploads[0]]));await Assert.ThrowsAsync<RuleViolation>(()=>agent.SendAsync(chat,key,"",uploads:[uploads[0]]));
  await agent.SendAsync(chat,Guid.NewGuid(),"继续核对");Assert.Contains("attachments",brain.Context);Assert.Contains(uploads[0].Id.ToString(),brain.Context);Assert.Equal(2,(await agent.GetAsync(chat)).Turns.Count);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge_documents"));
 });
 [PostgreSqlFact]public Task Invalid_or_cancelled_message_upload_rolls_back_all_files_and_keeps_old_proposals()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价");var proposal=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);
  var good=MessageFile("good.txt",Encoding.UTF8.GetBytes("正常"));var bad=MessageFile("bad.pdf",Encoding.UTF8.GetBytes("不是PDF"));await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.SendAsync(chat,Guid.NewGuid(),"核对",uploads:[good,bad]));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM conversation_files"));Assert.Single((await f.Agent.GetAsync(chat)).Turns);Assert.Equal("pending",Assert.Single((await f.Agent.GetAsync(chat)).Proposals).State);
  using var cancelled=new CancellationTokenSource();cancelled.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>f.Agent.SendAsync(chat,Guid.NewGuid(),"核对",cancelled.Token,uploads:[good]));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM conversation_files"));Assert.Equal("pending",Assert.Single((await f.Agent.GetAsync(chat)).Proposals).State);
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.SendAsync(chat,Guid.NewGuid(),"",uploads:[]));await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.SendAsync(chat,Guid.NewGuid(),"",uploads:Enumerable.Range(0,FileUploadLimits.MessageFiles+1).Select(i=>MessageFile($"{i}.txt",Encoding.UTF8.GetBytes("x"))).ToArray()));
 });
 [PostgreSqlFact]public Task Message_accepts_the_full_attachment_quota_and_rejects_one_more()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();f.Model.Mode="text";
  var uploads=Enumerable.Range(0,FileUploadLimits.MessageFiles).Select(i=>MessageFile($"{i}.txt",Encoding.UTF8.GetBytes($"附件 {i}"))).ToArray();
  await f.Agent.SendAsync(chat,Guid.NewGuid(),"",uploads:uploads);
  var turn=Assert.Single((await f.Agent.GetAsync(chat)).Turns);Assert.Equal(uploads.Select(u=>u.Id),turn.Attachments.Select(a=>a.Id));
  Assert.Equal(uploads.Length,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM conversation_files"));
  var over=Enumerable.Range(0,FileUploadLimits.MessageFiles+1).Select(i=>MessageFile($"over-{i}.txt",Encoding.UTF8.GetBytes("超出"))).ToArray();
  var rejected=await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.SendAsync(chat,Guid.NewGuid(),"超出额度",uploads:over));
  Assert.Equal($"每条消息最多添加 {FileUploadLimits.MessageFiles} 个附件。",rejected.Message);
  Assert.Equal(uploads.Length,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM conversation_files"));
 });
 [PostgreSqlFact]public Task Invalid_attachment_identifiers_are_reported_separately_from_the_quota()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();f.Model.Mode="text";var file=MessageFile("a.txt",Encoding.UTF8.GetBytes("a"));
  var empty=await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.SendAsync(chat,Guid.NewGuid(),"标识",uploads:[file with{Id=Guid.Empty}]));
  Assert.Equal("附件标识无效或重复，请重新选择附件。",empty.Message);
  var duplicate=await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.SendAsync(chat,Guid.NewGuid(),"标识",uploads:[file,file]));
  Assert.Equal("附件标识无效或重复，请重新选择附件。",duplicate.Message);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM conversation_files"));
 });
 [PostgreSqlFact]public Task Group_file_messages_do_not_invoke_model_and_preserve_membership_boundaries()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new MessageFileBrain();var owner=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var group=await owner.CreateGroupAsync(new(Guid.NewGuid(),"附件群",[]));var before=MessageFile("before.txt",Encoding.UTF8.GetBytes("加入前"));await owner.SendGroupMessageAsync(group,Guid.NewGuid(),"",[before]);Assert.Equal(0,brain.Calls);
  var user=new UserEdit{Login="message-files-member",Name="新成员",Password="long-test-password",Roles=[]};await f.Workspace.SaveUserAsync(user);var member=new AgentService(new FixedUser(user.Id),f.Db,new ProposalRequestModel(brain));await member.SetPreferenceAsync("direct");await owner.InviteAsync(group,user.Id);Assert.Empty((await member.GetAsync(group)).Turns);
  var after=MessageFile("after.md",Encoding.UTF8.GetBytes("加入后"));var key=Guid.NewGuid();await owner.SendGroupMessageAsync(group,key,"共同参考",[after]);await owner.SendGroupMessageAsync(group,key,"共同参考",[after]);var view=await member.GetAsync(group);Assert.Equal(after.Id,Assert.Single(Assert.Single(view.Turns).Attachments).Id);Assert.Equal(0,brain.Calls);await Assert.ThrowsAsync<RuleViolation>(()=>member.SendGroupMessageAsync(group,key,"共同参考",[after]));
  await owner.RemoveMemberAsync(group,user.Id);await Assert.ThrowsAsync<RuleViolation>(()=>new ConversationAttachmentService(new FixedUser(user.Id),f.Db).DownloadAsync(after.Id));
 });
 [PostgreSqlFact]public Task Long_conversation_accepts_more_files_and_pages_back_to_the_first_upload()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var chat=await f.Agent.CreateAsync();
  var files=new ConversationAttachmentService(new FixedUser(f.User),f.Db);
  var originalIds=new List<Guid>();
  for(var i=0;i<101;i++)
  {
   using var input=new MemoryStream("历史附件"u8.ToArray());
   originalIds.Add(await files.UploadAsync(chat,Guid.NewGuid(),$"history-{i}.txt",input));
  }
  var firstPage=await files.ListPageAsync(chat);
  var upload=MessageFile("new.txt","新附件"u8.ToArray());
  f.Model.Mode="text";
  var key=Guid.NewGuid();
  await f.Agent.SendAsync(chat,key,"",uploads:[upload]);
  await f.Agent.SendAsync(chat,key,"",uploads:[upload]);
  Assert.Equal(upload.Id,(await files.ListPageAsync(chat)).Items[0].Id);
  var seen=firstPage.Items.Select(item=>item.Id).ToList();
  var page=firstPage;
  long lastCursor=0;
  while(page.NextBeforeSequence is long cursor)
  {
   lastCursor=cursor;
   page=await files.ListPageAsync(chat,cursor);
   seen.AddRange(page.Items.Select(item=>item.Id));
  }
  Assert.Equal(originalIds.AsEnumerable().Reverse(),seen);
  var brain=new OperationSequenceBrain(("list_conversation_files",new{beforeSequence=lastCursor}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));
  await agent.SendAsync(chat,Guid.NewGuid(),"找最早的附件");
  Assert.Contains(originalIds[0].ToString(),brain.Feedback);
  Assert.DoesNotContain(upload.Id.ToString(),brain.Feedback);
 });
 [PostgreSqlFact]public Task Conversation_originals_accept_50_mb_and_reject_over_limit()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();var files=new ConversationAttachmentService(new FixedUser(f.User),f.Db);var bytes=new byte[FileUploadLimits.MaximumBytes];"%PDF-1.7"u8.CopyTo(bytes);var file=await files.UploadAsync(chat,Guid.NewGuid(),"large.pdf",new MemoryStream(bytes));Assert.Equal(bytes.Length,(await files.DownloadAsync(file)).Size);Assert.Equal(bytes.Length,await f.Sql.ExecuteScalarAsync<long>("SELECT size FROM conversation_files_read WHERE id=@file",new{file}));
  Array.Resize(ref bytes,FileUploadLimits.MaximumBytes+1);await Assert.ThrowsAsync<RuleViolation>(()=>files.UploadAsync(chat,Guid.NewGuid(),"large.pdf",new MemoryStream(bytes)));Assert.Single(await files.ListAsync(chat));
 });
}
