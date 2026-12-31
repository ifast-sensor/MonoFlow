using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed record MasterDataRemoval(string Kind,DeleteItem Item,string Label,string Action,string Explanation);
public partial interface IWorkspace
{
 Task<MasterDataRemoval> PreviewMasterDataRemovalAsync(Actor a,string kind,DeleteItem item);
 Task RemoveMasterDataAsync(Actor a,MasterDataRemoval plan);
}
public sealed partial class WorkspaceService
{
 static void RequireMasterDataRemoval(Actor a,string kind,DeleteItem item)
 {
  if(kind is not ("category" or "parameter")||item.Id==Guid.Empty||item.Version<1)throw new RuleViolation("请选择有效的分类或参数定义。");
  a.Require("product.view");a.Require("product.write");a.Require("product.delete");
 }
 public Task<MasterDataRemoval> PreviewMasterDataRemovalAsync(string kind,DeleteItem item)=>Run((db,a)=>PreviewMasterDataRemovalWithinAsync(db,a,kind,item));
 // Shared transaction boundary for the page and confirmed agent proposals.
 public static Task<MasterDataRemoval> PreviewMasterDataRemovalWithinAsync(IWorkspace db,Actor a,string kind,DeleteItem item){RequireMasterDataRemoval(a,kind,item);return db.PreviewMasterDataRemovalAsync(a,kind,item);}
 public Task<string> RemoveMasterDataAsync(MasterDataRemoval plan)=>Run((db,a)=>RemoveMasterDataWithinAsync(db,a,plan));
 public static async Task<string> RemoveMasterDataWithinAsync(IWorkspace db,Actor a,MasterDataRemoval plan){RequireMasterDataRemoval(a,plan.Kind,plan.Item);await db.LockSalesAsync(a.CompanyId);await db.RemoveMasterDataAsync(a,plan);return plan.Action;}
}
