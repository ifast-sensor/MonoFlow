using System.Text;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task Personal_archive_preserves_files_sources_saved_drafts_and_never_revives_pending_proposals()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var id=await f.Agent.CreateAsync();await f.Agent.SendAsync(id,Guid.NewGuid(),"准备第一份报价");var confirmed=(await f.Agent.GetAsync(id)).Proposals.Single();var quote=await f.Agent.ConfirmAsync(id,confirmed.Id,confirmed.Hash);
  var files=new ConversationAttachmentService(new FixedUser(f.User),f.Db);var associations=new ConversationAssociationService(new FixedUser(f.User),f.Db);
  var file=await files.UploadAsync(id,Guid.NewGuid(),"notes.txt",new MemoryStream(Encoding.UTF8.GetBytes("business notes")));await associations.BindAsync(id,"quotation",quote,Guid.NewGuid());
  await f.Agent.SendAsync(id,Guid.NewGuid(),"准备第二份报价");var before=await f.Agent.GetAsync(id);var pending=before.Proposals.Last();Assert.Equal("pending",pending.State);
  await f.Agent.ArchiveAsync(id);await f.Agent.ArchiveAsync(id);Assert.Empty(await f.Agent.ListAsync());Assert.Equal(id,Assert.Single(await f.Agent.ListAsync(true)).Id);
  var archived=await f.Agent.GetAsync(id);Assert.True(archived.Conversation.Archived);Assert.Equal(before.Turns.Count,archived.Turns.Count);Assert.Equal(before.Events.Count,archived.Events.Count);Assert.Equal(before.Documents,archived.Documents);Assert.Equal("confirmed",archived.Proposals.First().State);Assert.Equal("superseded",archived.Proposals.Last().State);Assert.Equal("business notes",Encoding.UTF8.GetString((await files.DownloadAsync(file)).Data));Assert.True(Assert.Single(await associations.GetAsync(id)).Accessible);Assert.Equal(quote,archived.Proposals.First().ResultId);
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.SendAsync(id,Guid.NewGuid(),"继续"));await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.ConfirmAsync(id,pending.Id,pending.Hash));await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.CancelProposalAsync(id,pending.Id));
  await Assert.ThrowsAsync<RuleViolation>(()=>files.UploadAsync(id,Guid.NewGuid(),"new.txt",new MemoryStream(Encoding.UTF8.GetBytes("new"))));await Assert.ThrowsAsync<RuleViolation>(()=>associations.BindAsync(id,"quotation",quote,Guid.NewGuid()));
  await f.Agent.RestoreAsync(id);await f.Agent.RestoreAsync(id);Assert.Empty(await f.Agent.ListAsync(true));Assert.Equal(id,Assert.Single(await f.Agent.ListAsync()).Id);await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.ConfirmAsync(id,pending.Id,pending.Hash));f.Model.Mode="text";await f.Agent.SendAsync(id,Guid.NewGuid(),"恢复后继续");Assert.Equal(before.Turns.Count+1,(await f.Agent.GetAsync(id)).Turns.Count);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 [PostgreSqlFact]public Task Personal_titles_come_from_final_reply_and_preserve_manual_and_fallback_names()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);f.Model.Mode="text";var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(f.Model,"客户产品需求"));var id=await agent.CreateAsync();await agent.SendAsync(id,Guid.NewGuid(),"客户产品需求");Assert.Equal("客户产品需求",(await agent.GetAsync(id)).Conversation.Title);Assert.Equal("generated",(await agent.GetAsync(id)).Conversation.TitleSource);
  await agent.RenameAsync(id,"项目 A");await agent.SendAsync(id,Guid.NewGuid(),"再继续");Assert.Equal("项目 A",(await agent.GetAsync(id)).Conversation.Title);
  var fallback=await f.Agent.CreateAsync();await f.Agent.SendAsync(fallback,Guid.NewGuid(),"客户新产品需求");Assert.Equal("fallback",(await f.Agent.GetAsync(fallback)).Conversation.TitleSource);Assert.Equal("客户新产品需求",(await f.Agent.GetAsync(fallback)).Conversation.Title);
  var race=await agent.CreateAsync();f.Model.During=()=>agent.RenameAsync(race,"手工名称优先");await agent.SendAsync(race,Guid.NewGuid(),"模型命名中");Assert.Equal("手工名称优先",(await agent.GetAsync(race)).Conversation.Title);
 });
 [PostgreSqlFact]
 public Task Personal_management_is_owner_only_and_allows_restore_and_permission_changes()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);f.Model.Mode="text";var id=await f.Agent.CreateAsync();await f.Agent.SendAsync(id,Guid.NewGuid(),"本人任务");var role=new RoleInfo{Name="普通成员",Grants=[]};await f.Workspace.SaveRoleAsync(role);var person=new UserEdit{Login="other",Name="Other",Password="long-test-password",Roles=[role.Id]};await f.Workspace.SaveUserAsync(person);var other=new AgentService(new FixedUser(person.Id),f.Db,new ProposalRequestModel(f.Model));
  Assert.Empty(await other.ListAsync());Assert.Empty(await other.ListAsync(true));await Assert.ThrowsAsync<RuleViolation>(()=>other.RenameAsync(id,"越权"));await Assert.ThrowsAsync<RuleViolation>(()=>other.ArchiveAsync(id));await Assert.ThrowsAsync<RuleViolation>(()=>other.RestoreAsync(id));
  f.Model.During=async()=>{await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.ArchiveAsync(id));};await f.Agent.SendAsync(id,Guid.NewGuid(),"正在处理中");f.Model.During=null;
  var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"群聊",[]));await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.ArchiveAsync(group));await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.RenameAsync(group,"个人名"));
  await f.Agent.ArchiveAsync(id);await f.Agent.RestoreAsync(id);Assert.False((await f.Agent.GetAsync(id)).Conversation.Archived);
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='quotation.write'");Assert.NotEmpty((await f.Agent.ListAsync()).Single(c=>c.Id==id).Preview);Assert.NotEmpty((await f.Agent.GetAsync(id)).Turns);await f.Agent.RenameAsync(id,"继续使用的历史");await f.Agent.ArchiveAsync(id);await f.Agent.RestoreAsync(id);await f.Agent.SendAsync(id,Guid.NewGuid(),"权限调整后继续");Assert.Equal(3,(await f.Agent.GetAsync(id)).Turns.Count);Assert.DoesNotContain("prepare_quotation",f.Model.LastTools);
 });
 [PostgreSqlFact]
 public Task Recent_personal_conversations_follow_activity()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);f.Model.Mode="text";var old=await f.Agent.CreateAsync();await f.Agent.SendAsync(old,Guid.NewGuid(),"旧任务");var newer=await f.Agent.CreateAsync();await f.Agent.SendAsync(newer,Guid.NewGuid(),"新任务");await f.Agent.SendAsync(old,Guid.NewGuid(),"旧任务最新进度");Assert.Equal(old,(await f.Agent.ListAsync(limit:3,personalOnly:true)).First().Id);Assert.Equal("旧任务最新进度",(await f.Agent.ListAsync(limit:3,personalOnly:true)).First().Preview);await f.Agent.ArchiveAsync(old);Assert.Equal(newer,Assert.Single(await f.Agent.ListAsync(limit:3,personalOnly:true)).Id);
 });
}
