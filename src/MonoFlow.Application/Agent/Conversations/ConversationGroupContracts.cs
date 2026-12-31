using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed record CreateConversationGroup(Guid Key,string Title,Guid[] Members,string SharedText="");
public partial interface IWorkspace
{
 Task<string> ConversationPreferenceAsync(Actor a);
 Task SetConversationPreferenceAsync(Actor a,string mode);
 Task<IReadOnlyList<ConversationPerson>> ConversationPeopleAsync(Actor a,string search);
 Task<IReadOnlyList<ConversationInvitation>> ConversationInvitationsAsync(Actor a);
 Task<IReadOnlyList<ConversationNotice>> ConversationNoticesAsync(Actor a);
 Task ReadConversationNoticeAsync(Actor a,Guid id);
 Task CreateConversationGroupAsync(Actor a,Guid id,string title);
 Task<IReadOnlyList<ConversationMember>> ConversationMembersAsync(Actor a,Guid id);
 Task AddConversationMemberAsync(Actor a,Guid id,Guid user);
 Task InviteConversationMemberAsync(Actor a,Guid id,Guid user,bool direct);
 Task<ConversationInvitation?> ConversationInvitationAsync(Actor a,Guid invitation);
 Task RespondConversationInvitationAsync(Actor a,Guid invitation,string state);
 Task RemoveConversationMemberAsync(Actor a,Guid id,Guid user);
 Task TransferConversationGroupAsync(Actor a,Guid id,Guid user);
 Task ClearConversationGroupHistoryAsync(Actor a,Guid id);
 Task CloseConversationGroupAsync(Actor a,Guid id);
 Task InvalidateConversationContextAsync(Actor a,Guid id);
 Task<long> NextConversationSequenceAsync(Actor a,Guid id);
 Task StartConversationMessageAsync(Actor a,AgentTurn turn);
}
