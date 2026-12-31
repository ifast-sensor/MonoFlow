using System.Security.Cryptography;
using System.Text;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed record PersonalTokenInfo(Guid Id,string Name,DateTime CreatedAt,DateTime? LastUsedAt,DateTime? RevokedAt);
public sealed record PersonalTokenIdentity(Guid Id,Guid UserId,Guid CompanyId,string Name);
public partial interface IWorkspace
{
    Task<IReadOnlyList<PersonalTokenInfo>> PersonalTokensAsync(Actor actor);
    Task AddPersonalTokenAsync(Actor actor,string name,string digest);
    Task RevokePersonalTokenAsync(Actor actor,Guid id);
    Task<PersonalTokenIdentity?> FindPersonalTokenAsync(string digest);
    Task<bool> ValidPersonalTokenAsync(PersonalTokenIdentity token);
    Task NoteTokenWriteAsync(Actor actor,PersonalTokenIdentity token,string operation,Guid id);
    Task<Guid> StageUploadAsync(Actor actor,DocumentAttachment file);
    Task<DocumentAttachment> ConsumeUploadAsync(Actor actor,Guid id);
}

public sealed class PersonalApiTokens(ICurrentUser current,IUnitOfWork database)
{
    readonly BusinessExecutor run=new(current,database);
    public Task<IReadOnlyList<PersonalTokenInfo>> ListAsync()=>run.Read((db,a)=>db.PersonalTokensAsync(a));
    public Task<string> CreateAsync(string name)=>run.Write(async(db,a)=>
    {
        name=Rules.Required(name,"Token 名称",80);
        if(name.Any(char.IsControl))throw new RuleViolation("Token 名称不能包含控制字符。");
        var secret="mf_"+Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await db.AddPersonalTokenAsync(a,name,Digest(secret));
        return secret;
    });
    public Task RevokeAsync(Guid id)=>run.Write(async(db,a)=>{await db.RevokePersonalTokenAsync(a,id);return true;});
    public static string Digest(string secret)=>Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(secret)));
}

// Token identity can cross a request boundary. Grants and token validity are checked inside each transaction.
public sealed class PersonalTokenUser(PersonalTokenIdentity identity):ITransactionalCurrentUser
{
    public bool IsAutomation=>false;
    public PersonalTokenIdentity Identity=>identity;
    public Task<Guid> GetIdAsync()=>Task.FromResult(identity.UserId);
    public async Task ValidateWithinAsync(IWorkspace db)
    {
        if(!await db.ValidPersonalTokenAsync(identity))throw SessionErrors.Revoked();
    }
}
