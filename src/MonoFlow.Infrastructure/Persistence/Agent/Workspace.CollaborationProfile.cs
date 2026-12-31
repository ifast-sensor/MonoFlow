using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public async Task<CollaborationProfile> CollaborationProfileAsync(Actor a)=>await One<CollaborationProfile>("SELECT *,profile_json::text AS profile_json FROM user_collaboration_profiles WHERE company_id=@CompanyId AND user_id=@Id",a)??new(){CompanyId=a.CompanyId,UserId=a.Id};
 async Task EnsureCollaborationProfile(Actor a)=>await Execute("INSERT INTO user_collaboration_profiles(company_id,user_id) VALUES(@CompanyId,@Id) ON CONFLICT DO NOTHING",a);
 public async Task SetCollaborationProfileEnabledAsync(Actor a,bool enabled,long revision)
 {
  var profile=await CollaborationProfileAsync(a);if(profile.Revision!=revision)throw new RuleViolation("协作偏好已变化，请刷新后重试。");
  await EnsureCollaborationProfile(a);
  await Execute("UPDATE user_collaboration_profiles SET enabled=@enabled,learning_since=clock_timestamp(),generation=generation+1,revision=revision+1 WHERE company_id=@CompanyId AND user_id=@Id;DELETE FROM user_collaboration_profile_jobs WHERE company_id=@CompanyId AND user_id=@Id",new{a.CompanyId,a.Id,enabled});
  await Audit(a,"agent.profile.preference",a.Id,enabled?"启用个人协作偏好自动学习":"暂停个人协作偏好自动学习");
 }
 public async Task ClearCollaborationProfileAsync(Actor a,long revision)
 {
  var profile=await CollaborationProfileAsync(a);if(profile.Revision!=revision)throw new RuleViolation("协作偏好已变化，请刷新后重试。");
  await EnsureCollaborationProfile(a);
  await Execute("UPDATE user_collaboration_profiles SET summary='',profile_json='{}'::jsonb,observed_turn_count=0,generated_by_model='',generated_at=NULL,learning_since=clock_timestamp(),generation=generation+1,revision=revision+1 WHERE company_id=@CompanyId AND user_id=@Id;DELETE FROM user_collaboration_profile_jobs WHERE company_id=@CompanyId AND user_id=@Id",new{a.CompanyId,a.Id});
  await Audit(a,"agent.profile.clear",a.Id,"清除个人协作偏好摘要及待处理学习任务");
 }
 public async Task ObserveCollaborationProfileTurnAsync(Actor a,Guid turn)
 {
  await EnsureCollaborationProfile(a);
  await Execute("""
   WITH updated AS (
    UPDATE user_collaboration_profiles p SET observed_turn_count=observed_turn_count+1
    WHERE p.company_id=@CompanyId AND p.user_id=@Id AND p.enabled AND p.memory_enabled AND p.learn_memory
    AND EXISTS(SELECT 1 FROM agent_turns t JOIN agent_conversations c ON c.company_id=t.company_id AND c.id=t.conversation_id
      WHERE t.company_id=@CompanyId AND t.id=@turn AND t.created_at>=p.learning_since AND t.state='ready' AND t.deleted_at IS NULL AND t.continuation_proposal_id IS NULL AND t.author_id=@Id AND t.invoke_agent AND NOT c.temporary_chat AND c.origin<>'scheduled' AND c.kind='private' AND c.owner_id=@Id AND NOT c.closed)
    AND NOT EXISTS(SELECT 1 FROM user_collaboration_profile_jobs WHERE turn_id=@turn)
    RETURNING company_id,user_id,generation,observed_turn_count)
   INSERT INTO user_collaboration_profile_jobs(company_id,user_id,turn_id,generation,observed_number)
   SELECT company_id,user_id,@turn,generation,observed_turn_count FROM updated
   """,new{a.CompanyId,a.Id,turn});
 }
 public Task<IReadOnlyList<CollaborationProfileJob>> CollaborationProfileJobsAsync()=>Query<CollaborationProfileJob>("""
  SELECT j.* FROM user_collaboration_profile_jobs j WHERE j.next_attempt_at<=clock_timestamp()
  AND NOT EXISTS(SELECT 1 FROM user_collaboration_profile_jobs earlier WHERE earlier.company_id=j.company_id AND earlier.user_id=j.user_id AND earlier.observed_number<j.observed_number)
  ORDER BY j.next_attempt_at,j.turn_id LIMIT 10
  """);
 public Task<CollaborationProfileJob?> CollaborationProfileJobAsync(Actor a,Guid turn)=>One<CollaborationProfileJob>("SELECT * FROM user_collaboration_profile_jobs WHERE company_id=@CompanyId AND user_id=@Id AND turn_id=@turn",new{a.CompanyId,a.Id,turn});
 public Task<AgentTurn?> CollaborationProfileTurnAsync(Actor a,Guid turn)=>One<AgentTurn>("SELECT t.* FROM agent_turns t JOIN agent_conversations c ON c.company_id=t.company_id AND c.id=t.conversation_id WHERE t.company_id=@CompanyId AND t.id=@turn AND c.kind='private' AND NOT c.closed AND c.owner_id=@Id AND t.author_id=@Id AND t.state='ready' AND t.deleted_at IS NULL AND t.continuation_proposal_id IS NULL",new{a.CompanyId,a.Id,turn});
 public async Task CompleteCollaborationProfileJobAsync(Actor a,CollaborationProfileJob job,CollaborationProfile profile,CollaborationProfileProjection? projection,string model)
 {
  if(projection is not null)Changed(await Execute("UPDATE user_collaboration_profiles SET summary=@summary,profile_json=CAST(@json AS jsonb),generated_by_model=@model,generated_at=clock_timestamp(),revision=revision+1 WHERE company_id=@CompanyId AND user_id=@Id AND generation=@Generation AND revision=@Revision AND enabled",new{a.CompanyId,a.Id,profile.Generation,profile.Revision,summary=projection.Summary,json=projection.ToJson(),model}));
  await DiscardCollaborationProfileJobAsync(a,job.TurnId);
 }
 public async Task DiscardCollaborationProfileJobAsync(Actor a,Guid turn)=>await Execute("DELETE FROM user_collaboration_profile_jobs WHERE company_id=@CompanyId AND user_id=@Id AND turn_id=@turn",new{a.CompanyId,a.Id,turn});
}
