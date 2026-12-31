using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
    public Task<IReadOnlyList<PersonalTokenInfo>> PersonalTokensAsync(Actor a)=>Query<PersonalTokenInfo>(
        "SELECT id,name,created_at,last_used_at,revoked_at FROM personal_api_tokens WHERE company_id=@CompanyId AND user_id=@Id ORDER BY created_at DESC",new{a.CompanyId,a.Id});
    public async Task AddPersonalTokenAsync(Actor a,string name,string digest)
    {
        var id=Guid.NewGuid();
        await Execute("INSERT INTO personal_api_tokens(id,company_id,user_id,name,digest) VALUES(@id,@company,@user,@name,@digest)",new{id,company=a.CompanyId,user=a.Id,name,digest});
        await Audit(a,"agent_access.token_created",id,name);
    }
    public async Task RevokePersonalTokenAsync(Actor a,Guid id)
    {
        var changed=await Execute("UPDATE personal_api_tokens SET revoked_at=now() WHERE id=@id AND user_id=@user AND company_id=@company AND revoked_at IS NULL",new{id,user=a.Id,company=a.CompanyId});
        if(changed!=0)await Audit(a,"agent_access.token_revoked",id,"撤销个人 Token");
    }
    public async Task<PersonalTokenIdentity?> FindPersonalTokenAsync(string digest)
    {
        var token=await One<PersonalTokenIdentity>("SELECT t.id,t.user_id,t.company_id,t.name FROM personal_api_tokens t JOIN users u ON u.id=t.user_id AND u.company_id=t.company_id AND u.active WHERE digest=@digest AND revoked_at IS NULL",new{digest});
        if(token is not null)await Execute("UPDATE personal_api_tokens SET last_used_at=now() WHERE id=@Id AND revoked_at IS NULL AND (last_used_at IS NULL OR last_used_at<now()-interval '1 minute')",token);
        return token;
    }
    public Task<bool> ValidPersonalTokenAsync(PersonalTokenIdentity t)=>One<bool>("SELECT EXISTS(SELECT 1 FROM personal_api_tokens t JOIN users u ON u.id=t.user_id AND u.company_id=t.company_id AND u.active WHERE t.id=@Id AND t.company_id=@CompanyId AND t.user_id=@UserId AND t.revoked_at IS NULL)",t);
    public Task NoteTokenWriteAsync(Actor a,PersonalTokenIdentity t,string operation,Guid id)=>Audit(a,"agent_access."+operation,id,System.Text.Json.JsonSerializer.Serialize(new{tokenId=t.Id,tokenName=t.Name}));
    public async Task<Guid> StageUploadAsync(Actor a,DocumentAttachment file)
    {
        var size=await One<long>("SELECT coalesce(sum(f.size),0)::bigint FROM agent_access_uploads s JOIN stored_files f ON f.id=s.file_id WHERE s.company_id=@CompanyId AND s.user_id=@Id AND s.expires_at>now()",new{a.CompanyId,a.Id});
        if(size+file.Size>100L*1024*1024)throw new RuleViolation("待归档文件总量超限，请先归档已有文件。");
        var fileId=await fileService.UploadAsync(a,file.Name,file.ContentType,file.Data,file.Sha256);
        await Execute("INSERT INTO agent_access_uploads(id,company_id,user_id,file_id) VALUES(@id,@company,@user,@fileId)",new{file.Id,company=a.CompanyId,user=a.Id,fileId});
        return file.Id;
    }
    public async Task<DocumentAttachment> ConsumeUploadAsync(Actor a,Guid id)=>await ReadFile(One<DocumentAttachment>(
        "DELETE FROM agent_access_uploads s USING stored_files f WHERE s.company_id=@company AND s.user_id=@user AND s.id=@id AND s.expires_at>now() AND f.id=s.file_id AND f.company_id=s.company_id RETURNING s.id,s.file_id,f.name,f.size,f.sha256,f.content_type",new{company=a.CompanyId,user=a.Id,id}))??throw new RuleViolation("上传文件已过期或不可访问。");
}
