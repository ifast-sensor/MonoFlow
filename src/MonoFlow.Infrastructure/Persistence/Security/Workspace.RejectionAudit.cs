namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public Task RecordBusinessRejectionAsync(Guid user,string action,string code)=>Execute("INSERT INTO audit_log(company_id,actor_id,action,resource_id,details,safe_details) SELECT company_id,id,@action,id,@code,@safe FROM users WHERE id=@user",new{user,action="denied."+action,code,safe="业务操作被拒绝 · "+code});
}
