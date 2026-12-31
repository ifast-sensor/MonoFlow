using MonoFlow.Domain;
namespace MonoFlow.Application;

internal static class DocumentOwners
{
 internal static ResourceAccess Access(Actor actor,Guid? owner)=>new(actor.CompanyId,owner??actor.Id);

 internal static async Task<PersonOption> ResolveAsync(IWorkspace db,Actor actor,Guid? requested)
 {
  var id=requested??actor.Id;
  return (await db.ActiveStaffAsync(actor.CompanyId,id)).SingleOrDefault()
   ??throw new RuleViolation("负责人须为本公司启用的内部账号。");
 }

 internal static void EnsureUnchanged(Guid? requested,Guid current)
 {
  if(requested is Guid id&&id!=current)throw new RuleViolation("负责人只能通过协作交接或录入纠正变更。");
 }
}