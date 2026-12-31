using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class KnowledgeService
{
 static async Task ProductReadable(IWorkspace db,Actor a,Guid id)
 {a.Require("product.view");if(await db.ProductAsync(a.CompanyId,id,false)is null)throw new RuleViolation("型号不存在或不可访问。");}
 static void CheckUploadProduct(KnowledgeDocument d,Guid? product)
 {if(product is Guid id&&d.ScopeKind!="general"&&(d.ScopeKind!="products"||!d.Products.Any(p=>p.Id==id)))throw new RuleViolation("资料未关联当前型号，请刷新后重试。");}
 public Task<PageResult<KnowledgeDocument>> ProductPageAsync(Guid product,ListQuery query,string mode="linked")=>run.Read(async(db,a)=>
 {
  a.Require("knowledge.view");await ProductReadable(db,a,product);query.Validate();
  if(mode is not("linked" or "general" or "available"))throw new RuleViolation("资料列表范围无效。");
  if(mode=="available")a.Require("knowledge.write");
  return await db.ProductKnowledgePageAsync(a,product,query,mode);
 });
 public Task<Guid> UploadForProductAsync(Guid product,KnowledgeUpload cmd,string visibility,string name,Stream input)=>UploadAsync(cmd with{ProductId=product,Visibility=visibility},name,input);
 public Task<Guid> LinkProductAsync(ProductKnowledgeLink cmd)=>ChangeProductLink(cmd,true);
 public Task<Guid> UnlinkProductAsync(ProductKnowledgeLink cmd)=>ChangeProductLink(cmd,false);
 Task<Guid> ChangeProductLink(ProductKnowledgeLink cmd,bool add)=>run.Write((db,a)=>ChangeProductLinkWithinAsync(db,a,cmd,add));
 internal static async Task<Guid> ChangeProductLinkWithinAsync(IWorkspace db,Actor a,ProductKnowledgeLink cmd,bool add)
 {
  await ProductReadable(db,a,cmd.ProductId);var d=await Readable(db,a,cmd.DocumentId,true);
  return await BusinessExecutor.Once(db,a,add?"knowledge.product.link":"knowledge.product.unlink",cmd.Key,cmd,async()=>
  {
   BusinessExecutor.Version(d.Version,cmd.Version);
   if(d.ScopeKind=="general")throw new RuleViolation("通用资料已适用于所有型号，无需单独关联。请在资料详情维护适用范围。");
   var products=d.Products.Select(p=>p.Id).ToList();
   if(add){if(products.Contains(cmd.ProductId))return d.Id;if(products.Count>=20)throw new RuleViolation("每份资料最多关联 20 个型号。");products.Add(cmd.ProductId);}
   else if(!products.Remove(cmd.ProductId))throw new RuleViolation("资料未关联当前型号，请刷新后重试。");
   await db.SetKnowledgeScopeAsync(a,d,new(d.Id,d.Version,cmd.Key,products.Count==0?"unassigned":"products",products.ToArray()));return d.Id;
  });
 }
}
