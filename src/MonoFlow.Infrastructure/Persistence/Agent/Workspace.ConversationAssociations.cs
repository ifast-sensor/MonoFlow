using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public Task<IReadOnlyList<ConversationAssociation>> ConversationAssociationsAsync(Actor a,Guid conversation,long? beforeSequence=null,int? limit=null,string? kind=null,Guid? resource=null)=>Query<ConversationAssociation>("SELECT x.id,x.kind,x.resource_id,x.sequence FROM conversation_associations x JOIN agent_conversations c ON c.company_id=x.company_id AND c.id=x.conversation_id WHERE "+ConversationVisible+" AND c.id=@conversation AND (c.kind='private' OR x.sequence>(SELECT joined_after FROM conversation_members m WHERE m.company_id=c.company_id AND m.conversation_id=c.id AND m.user_id=@viewer AND m.active)) AND (@beforeSequence::bigint IS NULL OR x.sequence<@beforeSequence) AND (@kind::text IS NULL OR x.kind=@kind) AND (@resource::uuid IS NULL OR x.resource_id=@resource) ORDER BY x.sequence DESC LIMIT @limit",new{a.CompanyId,viewer=a.Id,conversation,beforeSequence,limit,kind,resource});
 public async Task AddConversationAssociationAsync(Actor a,Guid conversation,ConversationAssociation x){if(x.Kind is not("quotation" or "order" or "contract" or "shipment"))throw new RuleViolation("关联对象类型无效。");await Execute("INSERT INTO conversation_associations(id,company_id,conversation_id,sequence,"+x.Kind+"_id,created_by) VALUES(@Id,@CompanyId,@conversation,@Sequence,@ResourceId,@actor)",new{x.Id,a.CompanyId,conversation,x.Sequence,x.ResourceId,actor=a.Id});await Audit(a,"conversation.bind",conversation,"关联业务对象，不自动分享或授予权限");}
}
