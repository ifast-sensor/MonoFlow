using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 public Task<ConversationPreferences> PreferencesAsync()=>run.AgentWrite<ConversationPreferences>(async(db,a)=>a.IsCustomer?new("blocked",[],[]):new(await db.ConversationPreferenceAsync(a),await db.ConversationInvitationsAsync(a),await db.ConversationNoticesAsync(a)));
 public Task SetPreferenceAsync(string mode)=>run.Write(async(db,a)=>{if(mode is not("direct" or "ask" or "blocked"))throw new RuleViolation("加入偏好无效。");await db.SetConversationPreferenceAsync(a,mode);return true;});
 public Task ReadNoticeAsync(Guid id)=>run.Write(async(db,a)=>{await db.ReadConversationNoticeAsync(a,id);return true;});
 public Task<IReadOnlyList<ConversationPerson>> PeopleAsync(string search)=>run.Read((db,a)=>{Rules.Length(search,100);return a.IsCustomer?Task.FromResult<IReadOnlyList<ConversationPerson>>([]):db.ConversationPeopleAsync(a,search.Trim());});
 static async Task<AgentConversation> Group(IWorkspace db,Actor a,Guid id,bool owner=false)
 {var c=await db.AgentConversationAsync(a,id)??throw new RuleViolation("群聊不存在或已无法访问。");if(c.Kind!="group"||owner&&c.OwnerId!=a.Id)throw new RuleViolation("只有当前群主可以执行此操作。");return c;}
 static async Task Invite(IWorkspace db,Actor a,AgentConversation c,Guid user)
 {
  if(a.IsCustomer)throw new RuleViolation("客户账号仅可使用个人资料会话。");if(user==a.Id)throw new RuleViolation("本人已经在群聊中。");var person=await db.ActorAsync(user);if(person.IsCustomer)throw new RuleViolation("内部群聊仅可邀请内部人员。");if(person.CompanyId!=a.CompanyId)throw new RuleViolation("成员不在当前公司。");var members=await db.ConversationMembersAsync(a,c.Id);if(members.Any(m=>m.Id==user))return;
  if(members.Count>=10)throw new RuleViolation("群聊最多 10 人。");var mode=await db.ConversationPreferenceAsync(person);if(mode=="blocked")throw new RuleViolation("该同事当前不接受群聊邀请。");await db.InviteConversationMemberAsync(a,c.Id,user,mode=="direct");
 }
 public Task<Guid> CreateGroupAsync(CreateConversationGroup input)=>run.Write((db,a)=>BusinessExecutor.Once(db,a,"group.create",input.Key,input,async()=>
 {
  if(a.IsCustomer)throw new RuleViolation("客户账号仅可使用个人资料会话。");var title=Rules.Required(input.Title,"群聊名称",80);Rules.Length(input.SharedText,4000);if(input.Members.Length>9||input.Members.Distinct().Count()!=input.Members.Length)throw new RuleViolation("最多选择 9 位同事，且不能重复。");var id=Guid.NewGuid();await db.CreateConversationGroupAsync(a,id,title);var c=await Group(db,a,id);foreach(var user in input.Members)await Invite(db,a,c,user);
  if(!string.IsNullOrWhiteSpace(input.SharedText)){c=await Group(db,a,id);await db.StartConversationMessageAsync(a,new(){Id=Guid.NewGuid(),ConversationId=id,Input=input.SharedText.Trim(),Sequence=await db.NextConversationSequenceAsync(a,id),ContextRevision=c.ContextRevision});}return id;
 }));
 public Task InviteAsync(Guid conversation,Guid user)=>run.Write(async(db,a)=>{await Invite(db,a,await Group(db,a,conversation,true),user);return true;});
 public Task RespondInvitationAsync(Guid id,bool accept)=>run.Write(async(db,a)=>
 {
  if(accept&&a.IsCustomer)throw new RuleViolation("客户账号仅可使用个人资料会话。");var invitation=await db.ConversationInvitationAsync(a,id)??throw new RuleViolation("邀请不存在或已撤销。");if(invitation.State=="accepted"&&accept)return true;if(invitation.State!="pending"||invitation.ExpiresAt<=DateTime.UtcNow)throw new RuleViolation("邀请已处理或过期。");if(accept){if(await db.ConversationPreferenceAsync(a)=="blocked")throw new RuleViolation("当前偏好不接受邀请。");if((await db.ConversationMembersAsync(a,invitation.ConversationId)).Count>=10)throw new RuleViolation("群聊最多 10 人。");await db.AddConversationMemberAsync(a,invitation.ConversationId,a.Id);}await db.RespondConversationInvitationAsync(a,id,accept?"accepted":"declined");return true;
 });
 public Task RemoveMemberAsync(Guid conversation,Guid user)=>run.Write(async(db,a)=>{var c=await Group(db,a,conversation);if(c.OwnerId==user)throw new RuleViolation("群主须先移交或解散群聊。");if(a.Id!=user&&c.OwnerId!=a.Id)throw new RuleViolation("只有群主可以移除其他成员。");await db.RemoveConversationMemberAsync(a,conversation,user);return true;});
 public Task TransferGroupAsync(Guid conversation,Guid user)=>run.Write(async(db,a)=>{await Group(db,a,conversation,true);if((await db.ActorAsync(user)).IsCustomer)throw new RuleViolation("内部群聊负责人必须是内部人员。");if(!(await db.ConversationMembersAsync(a,conversation)).Any(m=>m.Id==user&&m.Active))throw new RuleViolation("请选择当前启用成员。");await db.TransferConversationGroupAsync(a,conversation,user);return true;});
 static async Task LockIdleOwnedGroupAsync(IWorkspace db,Actor a,Guid conversation,string busyMessage)
 {
  RequireSession(a);
  await db.LockOpenArtifactConversationAsync(a,conversation);
  await Group(db,a,conversation,owner:true);
  await db.RecoverAgentTurnsAsync(a,conversation);
  if(await db.AgentConversationRunningAsync(a,conversation))throw new RuleViolation(busyMessage);
 }
 public Task ClearGroupHistoryAsync(Guid conversation)=>run.Write(async(db,a)=>
 {
  await LockIdleOwnedGroupAsync(db,a,conversation,"小易正在处理，请停止或等待本轮结束后清空群聊历史。");
  await db.ClearConversationGroupHistoryAsync(a,conversation);
  return true;
 });
 public Task CloseGroupAsync(Guid conversation)=>run.Write(async(db,a)=>
 {
  await LockIdleOwnedGroupAsync(db,a,conversation,"小易正在处理，请停止或等待本轮结束后解散群聊。");
  await db.CloseConversationGroupAsync(a,conversation);
  return true;
 });
 public Task<bool> SendGroupMessageAsync(Guid conversation,Guid key,string input,IReadOnlyList<ConversationUpload>? uploads=null,CancellationToken token=default,IReadOnlyList<ConversationMention>? mentions=null)=>run.Write(async(db,a)=>
 {
  mentions=ConversationMention.Validate(mentions);uploads??=[];input=MessageInput(input,uploads);if(key==Guid.Empty)throw new RuleViolation("缺少消息标识。");var c=await Group(db,a,conversation);RequireOpen(c);mentions=await ValidateMentions(db,a,c,mentions);await db.RecoverAgentTurnsAsync(a,conversation);var turns=await db.AgentTurnsAsync(a,conversation);var old=turns.SingleOrDefault(t=>t.Id==key);if(old is not null){await CheckMessageFiles(db,a,conversation,key,uploads);if(old.AuthorId!=a.Id||old.Input!=input||old.InvokeAgent||!ConversationMention.SameTargets(ConversationTurnMetadata.Mentions(old),mentions))throw new RuleViolation("消息标识已被使用。");return false;}var attached=await CommitMessageAttachmentsAsync(db,a,conversation,uploads,token);await db.StartConversationMessageAsync(a,new(){Id=key,ConversationId=conversation,Input=input,PolicyJson=JsonSerializer.Serialize(new{mentions,confirmationMode=c.ConfirmationMode,confirmationCandidates=ConfirmationCandidates(await db.AgentProposalsAsync(a,conversation),turns)}),Sequence=await db.NextConversationSequenceAsync(a,conversation),ContextRevision=c.ContextRevision});await db.AddTurnFilesAsync(a,conversation,key,attached);return true;
 });
 static async Task<IReadOnlyList<Actor>> Audience(IWorkspace db,Actor a,AgentConversation c)
 {if(c.Kind!="group")return [a];var members=await db.ConversationMembersAsync(a,c.Id);if(members.Any(m=>!m.Active))throw new RuleViolation("群内有停用成员，请群主移除后再请求小易。");return await db.ActorsAsync(members.Select(m=>m.Id).ToArray());}
 // Recheck recipients when sending, including instructions appended during an active run.
 static async Task<IReadOnlyList<ConversationMention>> ValidateMentions(IWorkspace db,Actor a,AgentConversation c,IReadOnlyList<ConversationMention>? mentions)
 {
  var valid=ConversationMention.Validate(mentions);if(!valid.Any(m=>m.Type=="user"))return valid;
  var members=c.Kind=="group"?await db.ConversationMembersAsync(a,c.Id):[];
  return valid.Select(m=>m.Type!="user"?m:members.FirstOrDefault(u=>u.Active&&u.Id==Guid.Parse(m.Id)) is {} member?m with{Name=member.Name}:throw new RuleViolation("被提及的同事已不在群聊或账号已停用，请重新选择。")).ToArray();
 }
 static string AudienceStamp(IReadOnlyList<Actor> audience)=>Hash(audience.OrderBy(a=>a.Id).Select(a=>new{a.Id,Stamp=Stamp(a)}).ToArray());
 static IReadOnlyList<AgentTool> GroupTools(Actor requester,Actor executor,IReadOnlyList<Actor> audience,bool stateActions=false,bool artifacts=false)
 {
  var readerTools=audience.Select(a=>CachedTools(a,stateActions:stateActions,artifacts:artifacts).Select(t=>t.Name).ToHashSet(StringComparer.Ordinal)).ToArray();
  var executorTools=CachedTools(executor,stateActions:stateActions,artifacts:artifacts);
  var allowed=CachedTools(requester,stateActions:stateActions,artifacts:artifacts).Where(t=>t.Effect is AgentToolEffect.Read or AgentToolEffect.AuxiliaryWrite&&readerTools.All(names=>names.Contains(t.Name))).ToList();
  var access=new ResourceAccess(executor.CompanyId,executor.Id);
  allowed.AddRange(executorTools.Where(t=>t.Effect==AgentToolEffect.Prepare&&!t.Batchable&&SettlementVisible(t.Name,executor,audience)&&audience.All(v=>(!t.InternalAudience||!v.IsCustomer)&&t.AudiencePermissions.All(v.Has)&&(t.AudienceAnyPermissions.Length==0||t.AudienceAnyPermissions.Any(v.Has))&&t.AudienceOwnerPermissions.All(p=>v.Can(p,access)))));
  if(allowed.Any(t=>t.Effect==AgentToolEffect.Prepare)){
   if(!allowed.Any(t=>t.Name=="discard_proposal"))allowed.Add(executorTools.Single(t=>t.Name=="discard_proposal"));
   AddOperationsTool(allowed);allowed.Add(CommitProposalTool);
  }
  return allowed.Where(t=>!PersonalTool(t.Name)&&!IsScheduleTool(t.Name)&&!IsSystemReadTool(t.Name)&&t.Name!="list_inbox").DistinctBy(t=>t.Name).Select(t=>ToolCapabilities(t)).ToArray();
 }
}
