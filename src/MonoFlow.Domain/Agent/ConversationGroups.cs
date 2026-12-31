namespace MonoFlow.Domain;
public sealed record ConversationMember(Guid Id,string Name,bool Active,long JoinedAfter,string Login="");
public sealed record ConversationPerson(Guid Id,string Name,string Mode);
public sealed record ConversationInvitation(Guid Id,Guid ConversationId,string Title,string Inviter,string State,DateTime ExpiresAt);
public sealed record ConversationNotice(Guid Id,Guid ConversationId,string Title,string Kind,DateTime CreatedAt);
public sealed record ConversationPreferences(string Mode,IReadOnlyList<ConversationInvitation> Invitations,IReadOnlyList<ConversationNotice> Notices);
