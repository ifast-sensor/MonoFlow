using MonoFlow.Domain;
using Npgsql;
namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
 // The hot path reads both active scopes in one request, without loading drafts or joining chat history.
 public Task<IReadOnlyList<AgentMemory>> ActiveMemoriesAsync(Actor a,bool personal,bool company)
  =>Query<AgentMemory>("""
   SELECT id,user_id,category,content,updated_at,revision FROM agent_memories
   WHERE company_id=@CompanyId AND pending='' AND ((@personal AND user_id=@Id) OR (@company AND user_id IS NULL))
   ORDER BY updated_at DESC,id
   """,new{a.CompanyId,a.Id,personal,company=company&&!a.IsCustomer});

 public async Task SetMemorySettingsAsync(Actor a,MemorySettings settings,long revision)
 {
  await EnsureCollaborationProfile(a);
  Changed(await Execute("""
   UPDATE user_collaboration_profiles SET memory_enabled=@Enabled,learn_memory=@Learn,recall_history=@Recall,
     revision=revision+1,generation=generation+1,learning_since=clock_timestamp()
   WHERE company_id=@CompanyId AND user_id=@Id AND revision=@revision
   """,new{a.CompanyId,a.Id,settings.Enabled,settings.Learn,settings.Recall,revision}));
  await Execute("DELETE FROM user_collaboration_profile_jobs WHERE company_id=@CompanyId AND user_id=@Id",a);
  await Audit(a,"agent.memory.settings",a.Id,"更改个人记忆与历史回忆设置");
 }

 public Task<IReadOnlyList<AgentMemory>> MemoriesAsync(Actor a,bool shared,Guid? turn=null)
 {
  if(shared&&a.IsCustomer)throw new RuleViolation("仅限内部成员。");
  return Query<AgentMemory>("""
   SELECT m.*,c.id AS conversation_id,original.content AS previous_content FROM agent_memories m
   LEFT JOIN agent_memories original ON original.company_id=m.company_id AND original.user_id=m.user_id AND original.id=m.target_id AND original.revision=m.target_revision
   LEFT JOIN agent_turns t ON t.company_id=m.company_id AND t.id=m.source_turn_id AND t.deleted_at IS NULL
   LEFT JOIN agent_conversations c ON c.company_id=t.company_id AND c.id=t.conversation_id AND c.owner_id=@Id AND NOT c.closed
   WHERE m.company_id=@CompanyId AND ((@shared AND m.user_id IS NULL) OR (NOT @shared AND m.user_id=@Id))
     AND (CAST(@turn AS uuid) IS NULL OR m.source_turn_id=@turn)
   ORDER BY m.updated_at DESC,m.id
   """,new{a.CompanyId,a.Id,shared,turn});
 }

 public async Task SaveMemoryAsync(Actor a,bool shared,AgentMemory item)
 {
  if(shared)a.Require("system.model");
  var args=new{a.CompanyId,owner=shared?(Guid?)null:a.Id,item.Id,item.Content,item.Category,item.Source,item.SourceTurnId,
   item.Pending,item.TargetId,item.TargetRevision,item.Revision};
  try{
   if(item.Revision==0)
    Changed(await Execute("""
     INSERT INTO agent_memories(id,company_id,user_id,content,category,source,source_turn_id,pending,target_id,target_revision)
     VALUES(@Id,@CompanyId,@owner,@Content,@Category,@Source,@SourceTurnId,@Pending,@TargetId,@TargetRevision)
     """,args));
   else
    Changed(await Execute("""
     UPDATE agent_memories SET content=@Content,category=@Category,source=@Source,source_turn_id=@SourceTurnId,
       revision=revision+1,updated_at=clock_timestamp()
     WHERE company_id=@CompanyId AND user_id IS NOT DISTINCT FROM CAST(@owner AS uuid) AND id=@Id AND revision=@Revision AND pending=''
     """,args));
  }catch(PostgresException ex)when(ex.SqlState==PostgresErrorCodes.UniqueViolation){throw new RuleViolation("该记忆已存在。");}
  await Audit(a,shared?"agent.memory.publish":"agent.memory.save",item.Id,shared?"维护企业共享记忆":"保存个人记忆或待确认变更");
 }

 public async Task DeleteMemoryAsync(Actor a,bool shared,Guid id,long revision)
 {
  if(shared)a.Require("system.model");
  Changed(await Execute("DELETE FROM agent_memories WHERE company_id=@CompanyId AND user_id IS NOT DISTINCT FROM CAST(@owner AS uuid) AND id=@id AND revision=@revision",
   new{a.CompanyId,owner=shared?(Guid?)null:a.Id,id,revision}));
  await Audit(a,shared?"agent.memory.unpublish":"agent.memory.delete",id,shared?"删除企业共享记忆":"删除个人记忆或待确认变更");
 }

 public async Task ClearMemoriesAsync(Actor a,Guid? conversation=null)
 {
  await Execute("""
   DELETE FROM agent_memories m WHERE m.company_id=@CompanyId AND m.user_id=@Id AND
    (CAST(@conversation AS uuid) IS NULL OR EXISTS(SELECT 1 FROM agent_turns t WHERE t.company_id=m.company_id
     AND t.id=m.source_turn_id AND t.conversation_id=@conversation))
   """,new{a.CompanyId,a.Id,conversation});
  await Audit(a,"agent.memory.clear",conversation??a.Id,"清除个人记忆条目");
 }

 // Search and direct reads share exactly the same ownership and visibility predicates.
 public Task<IReadOnlyList<AgentTurn>> PastTurnsAsync(Actor a,Guid except,string query,Guid[]? ids,int offset,int limit)
  =>Query<AgentTurn>("SELECT "+(except==Guid.Empty?"t.id,t.conversation_id,t.guard_json,t.continuation_proposal_id":TurnColumns)+" "+"""
    FROM agent_turns t JOIN agent_conversations c ON c.company_id=t.company_id AND c.id=t.conversation_id
    WHERE t.company_id=@CompanyId AND t.author_id=@Id AND c.owner_id=@Id AND c.kind='private'
      AND NOT c.closed AND NOT c.temporary_chat AND c.origin<>'scheduled' AND c.template_id IS NULL
      AND t.state='ready' AND t.deleted_at IS NULL AND t.invoke_agent AND t.conversation_id<>@except
      AND coalesce(t.policy_json::jsonb->>'executionOrigin','manual')<>'scheduled'
      AND (CAST(@ids AS uuid[]) IS NULL OR t.id=ANY(@ids))
      AND (@query='' OR t.input ILIKE @pattern ESCAPE '!' OR t.answer ILIKE @pattern ESCAPE '!')
    ORDER BY t.created_at DESC,t.id DESC OFFSET @offset LIMIT @limit
    """,new{a.CompanyId,a.Id,except,ids,query,pattern=Pattern(query),offset,limit});
}
