using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 // File ownership is conversation-scoped. Matching proposals and knowledge versions against the
 // file's own conversation keeps this check on indexed columns instead of scanning the company.
 const string FileNotReferencedByConversation="""
  NOT EXISTS(SELECT 1 FROM agent_proposals p WHERE p.company_id=f.company_id AND p.conversation_id=f.conversation_id
    AND p.state='confirmed' AND NOT(p.kind='artifact' AND p.operation='create')
    AND (strpos(p.payload_json,f.id::text)>0 OR strpos(p.preview_json,f.id::text)>0))
  AND NOT EXISTS(SELECT 1 FROM knowledge_versions v WHERE v.company_id=f.company_id
    AND v.origin_json->>'ConversationId'=f.conversation_id::text
    AND jsonb_path_exists(v.origin_json,'$.** ? (@ == $file)',jsonb_build_object('file',f.id::text)))
  """;
 // Management can close a private conversation even when business permissions have changed.
 // It must not expose the locked messages or permit management of another user's conversation.
 public Task<AgentConversation?> PersonalAgentConversationAsync(Actor a,Guid id)=>One<AgentConversation>("SELECT * FROM agent_conversations WHERE company_id=@CompanyId AND owner_id=@Id AND kind='private' AND id=@conversation",new{a.CompanyId,a.Id,conversation=id});
 public async Task DeleteAgentConversationAsync(Actor a,Guid id)
 {
  Changed(await Execute("UPDATE agent_conversations SET closed=true WHERE company_id=@CompanyId AND owner_id=@Id AND kind='private' AND NOT closed AND id=@conversation",new{a.CompanyId,a.Id,conversation=id}));
  await Execute("DELETE FROM weixin_bindings WHERE conversation_id=@id AND user_id=@owner",new{id,owner=a.Id});
  await CleanupConversationResourcesAsync(a,id);
  await Audit(a,"agent.conversation.delete",id,"删除个人会话，保留已保存业务及关联来源，清理未引用附件与待处理学习任务");
 }
 public async Task ClearConversationGroupHistoryAsync(Actor a,Guid id)
 {
  // 清空覆盖全群，不依赖群主可见的分页。保留递增序号和各成员的入群边界。
  var args=new{a.CompanyId,conversation=id};
  await Execute("UPDATE agent_turns SET deleted_at=clock_timestamp() WHERE company_id=@CompanyId AND conversation_id=@conversation AND deleted_at IS NULL",args);
  await InvalidateConversationContextAsync(a,id);
  await CleanupConversationResourcesAsync(a,id);
  // 群仍然开放，作为业务或资料库来源保留的原件不能再出现在群文件和小易上下文中。
  await Execute("UPDATE conversation_files SET removed_at=clock_timestamp() WHERE company_id=@CompanyId AND conversation_id=@conversation AND removed_at IS NULL",args);
  await Audit(a,"group.history.clear",id,"清空全群聊天记录、会话附件和生成文件，重置小易上下文，保留业务单据及来源证据");
 }
 // 删除回执时仅按调用顺序保留工具名，供用量筛选和耗时统计使用。
 Task RemoveToolResultsAsync(Guid company,Guid conversation,Guid[]? turns=null)=>Execute("""
  WITH removed AS (
   DELETE FROM agent_tool_results r USING agent_turns t
   WHERE r.company_id=@company AND t.company_id=r.company_id AND t.id=r.turn_id
    AND t.conversation_id=@conversation AND (@turns::uuid[] IS NULL OR t.id=ANY(@turns))
   RETURNING r.turn_id,r.tool,r.round
  )
  UPDATE agent_turns t SET policy_json=jsonb_set(t.policy_json::jsonb,'{usageTools}',s.tools)::text
  FROM (SELECT turn_id,jsonb_agg(tool ORDER BY round) tools FROM removed GROUP BY turn_id) s
  WHERE t.company_id=@company AND t.id=s.turn_id
  """,new{company,conversation,turns});
 async Task CleanupConversationResourcesAsync(Actor a,Guid id)
 {
  await Execute("DELETE FROM agent_memories m USING agent_turns t WHERE m.company_id=@CompanyId AND m.company_id=t.company_id AND m.source_turn_id=t.id AND t.conversation_id=@conversation AND m.pending<>''",new{a.CompanyId,conversation=id});
  await Execute("DELETE FROM user_collaboration_profile_jobs j USING agent_turns t WHERE j.company_id=@CompanyId AND j.company_id=t.company_id AND j.turn_id=t.id AND t.conversation_id=@conversation",new{a.CompanyId,conversation=id});
  await RemoveToolResultsAsync(a.CompanyId,id);
  // Saved business documents have independent originals. Retain source evidence referenced
  // by a confirmed operation or imported knowledge in the same conversation; only unreferenced
  // session files are purged. GUIDs are serialized lowercase, so the two payload columns are
  // searched separately instead of lowercasing and concatenating every proposal's JSON.
  var unused=await Query<Guid>("SELECT f.id FROM conversation_files f WHERE f.company_id=@CompanyId AND f.conversation_id=@conversation AND "+FileNotReferencedByConversation,new{a.CompanyId,conversation=id});
  await Execute("DELETE FROM agent_turn_files WHERE company_id=@CompanyId AND conversation_id=@conversation AND file_id=ANY(@unused);DELETE FROM conversation_files WHERE company_id=@CompanyId AND conversation_id=@conversation AND id=ANY(@unused);UPDATE conversation_files SET extraction_json=NULL,extraction_error='' WHERE company_id=@CompanyId AND conversation_id=@conversation",new{a.CompanyId,conversation=id,unused=unused.ToArray()});
  await RemoveConversationArtifactsAsync(a,id,true);
 }
 public async Task DeleteAgentExchangeAsync(Actor a,Guid conversation,IReadOnlyList<Guid> turns)
 {
  await LockOpenArtifactConversationAsync(a,conversation);
  var ids=turns.ToArray();var args=new{a.CompanyId,a.Id,conversation,turns=ids};
  if(await Execute("UPDATE agent_turns SET deleted_at=clock_timestamp() WHERE company_id=@CompanyId AND conversation_id=@conversation AND id=ANY(@turns) AND deleted_at IS NULL",args)!=ids.Length)throw new RuleViolation("本轮对话不存在或已删除。");
  // Every pending card was prepared against the prior context; confirmed business is untouched.
  await SupersedeAgentProposalsAsync(a,conversation);
  await Execute("DELETE FROM agent_memories WHERE company_id=@CompanyId AND source_turn_id=ANY(@turns) AND pending<>'';DELETE FROM user_collaboration_profile_jobs WHERE company_id=@CompanyId AND turn_id=ANY(@turns)",args);
  await RemoveToolResultsAsync(a.CompanyId,conversation,ids);
  var orphaned=await Query<Guid>("""
   SELECT DISTINCT l.file_id FROM agent_turn_files l
   WHERE l.company_id=@CompanyId AND l.conversation_id=@conversation AND EXISTS(SELECT 1 FROM agent_turns owner WHERE owner.company_id=l.company_id AND owner.id=l.turn_id AND owner.deleted_at IS NOT NULL)
   AND NOT EXISTS(SELECT 1 FROM agent_turns t WHERE t.company_id=l.company_id AND t.conversation_id=l.conversation_id AND t.deleted_at IS NULL
     AND (t.guard_json::jsonb->'Files' @> jsonb_build_array(l.file_id::text)
       OR EXISTS(SELECT 1 FROM agent_turn_files other WHERE other.company_id=t.company_id AND other.turn_id=t.id AND other.file_id=l.file_id)))
   """,args);
  var files=orphaned.ToArray();
  await Execute("UPDATE conversation_files SET removed_at=clock_timestamp(),extraction_json=NULL,extraction_error='' WHERE company_id=@CompanyId AND conversation_id=@conversation AND id=ANY(@files)",new{a.CompanyId,conversation,files});
  // Retain only originals used as confirmed business/knowledge evidence. Stored file GC owns bytes.
  var unused=await Query<Guid>("SELECT f.id FROM conversation_files f WHERE f.company_id=@CompanyId AND f.conversation_id=@conversation AND f.id=ANY(@files) AND "+FileNotReferencedByConversation,new{a.CompanyId,conversation,files});
  await Execute("DELETE FROM agent_turn_files WHERE company_id=@CompanyId AND conversation_id=@conversation AND file_id=ANY(@unused);DELETE FROM conversation_files WHERE company_id=@CompanyId AND conversation_id=@conversation AND id=ANY(@unused)",new{a.CompanyId,conversation,unused=unused.ToArray()});
  await Execute("UPDATE agent_turns SET guard_json=jsonb_set(guard_json::jsonb,'{Files}',coalesce((SELECT jsonb_agg(value) FROM jsonb_array_elements(coalesce(guard_json::jsonb->'Files','[]'::jsonb)) WHERE NOT (value #>> '{}'=ANY(@removed))),'[]'::jsonb))::text WHERE company_id=@CompanyId AND conversation_id=@conversation AND deleted_at IS NULL",new{a.CompanyId,conversation,removed=files.Select(f=>f.ToString()).ToArray()});
  var removedArtifacts=await RemoveConversationArtifactsAsync(a,conversation,false);
  var c=(await AgentConversationAsync(a,conversation))!;
  var guard=System.Text.Json.JsonSerializer.Deserialize<AgentGuard>(c.GuardJson)!;guard.Files.ExceptWith(files);guard.Artifacts.ExceptWith(removedArtifacts);await UpdateAgentGuardAsync(a,conversation,guard);
  var remaining=await AgentTurnsAsync(a,conversation);var first=remaining.FirstOrDefault(t=>t.ContinuationProposalId is null);
  var resetTitle=c.Kind=="private"&&c.TitleSource!="manual"&&c.TitleTurnId is Guid source&&ids.Contains(source);
  await Execute("""
   UPDATE agent_conversations SET maf_state_json='',maf_state_scope='',context_revision=context_revision+1,
     last_activity_at=coalesce((SELECT max(t.created_at) FROM agent_turns t WHERE t.company_id=@CompanyId AND t.conversation_id=@conversation AND t.deleted_at IS NULL),created_at),
     title=CASE WHEN @resetTitle THEN @title ELSE title END,
     title_turn_id=CASE WHEN @resetTitle THEN @titleTurn ELSE title_turn_id END,
     title_source=CASE WHEN @resetTitle THEN @titleSource ELSE title_source END
   WHERE company_id=@CompanyId AND id=@conversation
   """,new{a.CompanyId,conversation,resetTitle,title=first is null?"独立对话":ConversationText.Compact(first.Input),titleTurn=first?.Id,titleSource=first is null?"default":"fallback"});
  await Audit(a,"agent.exchange.delete",ids[0],"删除本轮消息与全部确认续行，移出模型历史；保留已保存业务和来源证据");
 }

 async Task<Guid[]> RemoveConversationArtifactsAsync(Actor a,Guid conversation,bool all)
 {
  var ids=(await Query<Guid>("""
   SELECT a.id FROM agent_artifacts a WHERE a.company_id=@CompanyId AND a.conversation_id=@conversation
   AND (@all OR (EXISTS(SELECT 1 FROM agent_turns owner WHERE owner.company_id=a.company_id AND owner.id=a.turn_id AND owner.deleted_at IS NOT NULL) AND NOT EXISTS(
     SELECT 1 FROM agent_turns t WHERE t.company_id=a.company_id AND t.conversation_id=a.conversation_id
     AND t.deleted_at IS NULL AND t.guard_json::jsonb->'Artifacts' @> jsonb_build_array(a.id::text))))
   """,new{a.CompanyId,conversation,all})).ToArray();
  await Execute("DELETE FROM agent_artifact_files WHERE company_id=@CompanyId AND artifact_id=ANY(@ids); DELETE FROM agent_artifacts WHERE company_id=@CompanyId AND id=ANY(@ids)",new{a.CompanyId,ids});
  return ids;
 }

}
