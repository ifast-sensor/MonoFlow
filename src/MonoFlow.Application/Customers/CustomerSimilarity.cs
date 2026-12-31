using MonoFlow.Domain;
namespace MonoFlow.Application;
public partial interface IWorkspace{Task<IReadOnlyList<Customer>> SimilarCustomersAsync(Actor actor,Guid except,string name,string taxNo);}
public sealed partial class WorkspaceService
{
 public Task<IReadOnlyList<Customer>> SimilarCustomersAsync(Guid except,string name,string taxNo)=>Run((db,a)=>{a.Require("customer.view");Rules.Length(name,120);Rules.Length(taxNo,40);return db.SimilarCustomersAsync(a,except,name.Trim(),taxNo.Trim());});
}
