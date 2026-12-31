using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed record SalesCustomerDraft(Guid Id,SalesCustomerCreate Input);
public sealed record SalesProductDraft(Guid Id,SalesProductCreate Input);
public sealed record SalesCustomerPreview(Guid Id,string Code,string Name,string CustomerType,string ContactName,string Phone,string Email,string TaxNo,string Address,Guid OwnerId){public string AccountName{get;init;}="";public string BankName{get;init;}="";public string BankAccount{get;init;}="";public string BankCode{get;init;}="";}
public sealed record SalesProductPreview(Guid Id,string Code,string Name,Guid CategoryId,string CategoryName,string Unit,decimal? UnitPrice){[System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public decimal? GrossUnitPrice{get;init;}[System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public decimal? TaxRate{get;init;}public string Description{get;init;}="";public string Kind{get;init;}=ProductKinds.Goods;public string[] Tags{get;init;}=[];public string SkuCode{get;init;}="";public string Brand{get;init;}="";public Guid? BrandId{get;init;}}
public sealed record MasterDataCandidate(Guid Id,string Code,string Name,bool Active);
public sealed class MasterDataConflictException(string kind,IReadOnlyList<MasterDataCandidate> candidates):Exception("发现已有基础资料，请核对后复用。")
{public string Kind{get;}=kind;public IReadOnlyList<MasterDataCandidate> Candidates{get;}=candidates;}
public partial interface IWorkspace
{
 Task<IReadOnlyList<MasterDataCandidate>> MasterDataCandidatesAsync(Actor actor,string kind,string code,string name);
 Task<string> AllocateCustomerCodeAsync(Guid company,int year);
 Task<bool> CustomerCodeExistsAsync(Guid company,string code,Guid exceptId);
}
// Shared by manual quick creation and agent proposals. Every write uses the caller's transaction.
public static class SalesMasterDataService
{
 public static string Code(string code,Guid id,string prefix)=>string.IsNullOrWhiteSpace(code)?prefix+"-"+id.ToString("N").ToUpperInvariant():Rules.Code(code);
 static Customer Customer(Actor a,SalesCustomerDraft draft,string code)
 {
  var i=draft.Input;if(draft.Id==Guid.Empty)throw new RuleViolation("客户标识无效。");
  if(i.CustomerType is not("企业" or "个人" or "其他"))throw new RuleViolation("客户类型无效。");
  var c=new Customer{Id=draft.Id,CompanyId=a.CompanyId,OwnerId=a.Id,Code=code,Name=i.Name,CustomerType=i.CustomerType,TaxNo=i.TaxNo,AccountName=i.AccountName,BankName=i.BankName,BankAccount=i.BankAccount,BankCode=i.BankCode};
  if(!string.IsNullOrWhiteSpace(i.ContactName)||!string.IsNullOrWhiteSpace(i.Phone)||!string.IsNullOrWhiteSpace(i.Email)){
   if(string.IsNullOrWhiteSpace(i.ContactName))throw new RuleViolation("请填写联系人姓名，或留空联系信息。");
   c.Contacts.Add(new(){Id=DocumentFlowService.StableId($"{draft.Id:N}/customer-contact/0"),Name=i.ContactName,Phone=i.Phone.Trim(),Email=i.Email.Trim(),Primary=true});
  }
  if(!string.IsNullOrWhiteSpace(i.Address))c.Addresses.Add(new(){Id=DocumentFlowService.StableId($"{draft.Id:N}/customer-address/0"),Label="公司地址",Line=i.Address});
  c.Validate();return c;
 }
 public static async Task<SalesCustomerPreview> PrepareCustomerAsync(IWorkspace db,Actor a,SalesCustomerDraft draft)
 {
  var access=new ResourceAccess(a.CompanyId,a.Id);a.Require("customer.view",access);a.Require("customer.write",access);
  // Validate supplied business data before consuming an automatic number.
  var c=Customer(a,draft,string.IsNullOrWhiteSpace(draft.Input.Code)?"C":Rules.Code(draft.Input.Code));
  var found=await db.MasterDataCandidatesAsync(a,"customer",string.IsNullOrWhiteSpace(draft.Input.Code)?"":c.Code,c.Name);if(found.Count>0)throw new MasterDataConflictException("customer",found);
  if(string.IsNullOrWhiteSpace(draft.Input.Code))c.Code=await db.AllocateCustomerCodeAsync(a.CompanyId,BusinessDate.Today.Year);
  await CheckCustomerCodeAsync(db,a.CompanyId,c.Code,c.Id);
  var contact=c.Contacts.SingleOrDefault();return new(c.Id,c.Code,c.Name,c.CustomerType,contact?.Name??"",contact?.Phone??"",contact?.Email??"",c.TaxNo,c.Addresses.SingleOrDefault()?.Line??"",c.OwnerId){AccountName=c.AccountName,BankName=c.BankName,BankAccount=c.BankAccount,BankCode=c.BankCode};
 }
 public static async Task<Guid> SaveCustomerWithinAsync(IWorkspace db,Actor a,SalesCustomerDraft draft,Guid key,string action="customer.create-proposal")=>await BusinessExecutor.Once(db,a,action,key,draft,async()=>{
  SalesCustomerPreview preview;try{preview=await PrepareCustomerAsync(db,a,draft);}catch(MasterDataConflictException){throw new RuleViolation("已有匹配客户，请核对后复用。","operation_conflict");}var c=Customer(a,draft,preview.Code);await db.SaveCustomerAsync(a,c);return c.Id;
 });
 internal static async Task<string> CheckCustomerCodeAsync(IWorkspace db,Guid company,string code,Guid id)
 {
  var normalized=Rules.Code(code);
  if(await db.CustomerCodeExistsAsync(company,normalized,id))throw new RuleViolation("客户编码已被使用，请更换编码。","customer_code_conflict");
  return normalized;
 }
 public static async Task<SalesProductPreview> PrepareProductAsync(IWorkspace db,Actor a,SalesProductDraft draft)
 {
  a.Require("product.view");a.Require("product.write");var i=draft.Input;if(draft.Id==Guid.Empty)throw new RuleViolation("产品标识无效。");
  var p=new Product{Id=draft.Id,CompanyId=a.CompanyId,Code=Code(i.Code,draft.Id,"P"),Name=i.Name,Description=i.Description,Kind=i.Kind,CategoryId=i.CategoryId,Unit=i.Unit,Tags=i.Tags,BrandId=i.BrandId};p.Validate();await ProductBrandService.BindAsync(db,a,p);
  var category=(await db.CategoriesAsync(a.CompanyId)).SingleOrDefault(c=>c.Id==p.CategoryId&&c.Active)??throw new RuleViolation("请选择启用的产品分类。");
  PriceTier? price=null;
  if(i.UnitPrice.HasValue||i.GrossUnitPrice.HasValue){a.Require("product.price.read");a.Require("product.price.write");if(i.UnitPrice.HasValue&&i.GrossUnitPrice.HasValue)throw new RuleViolation("含税单价与未税单价只填写一项。");price=TierPricing.Normalize([new(){Minimum=1,UnitPrice=i.UnitPrice??0,GrossUnitPrice=i.GrossUnitPrice,TaxRate=i.TaxRate??(i.GrossUnitPrice.HasValue?ProductKinds.DefaultTaxRate(p.Kind):null)}])[0];}
  // Explicit model codes can share a generic name; generated codes must not duplicate an exact name.
  var found=await db.MasterDataCandidatesAsync(a,"product",p.Code,string.IsNullOrWhiteSpace(i.Code)?p.Name:"");if(found.Count>0)throw new MasterDataConflictException("product",found);
  var skuCode=string.IsNullOrWhiteSpace(i.SkuCode)?(string.IsNullOrWhiteSpace(i.Code)?Code("",draft.Id,"SKU"):p.Code):Rules.Code(i.SkuCode);
  return new(p.Id,p.Code,p.Name,p.CategoryId,category.Name,p.Unit,price?.UnitPrice){GrossUnitPrice=price?.GrossUnitPrice,TaxRate=price?.TaxRate,Description=p.Description,Kind=p.Kind,Tags=p.Tags,SkuCode=skuCode,Brand=p.Brand,BrandId=p.BrandId};
 }
 public static async Task<Guid> SaveProductWithinAsync(IWorkspace db,Actor a,SalesProductDraft draft,Guid key,string action="product.create-proposal")=>await BusinessExecutor.Once(db,a,action,key,draft,async()=>{
  SalesProductPreview preview;try{preview=await PrepareProductAsync(db,a,draft);}catch(MasterDataConflictException){throw new RuleViolation("已有匹配产品，请核对后复用。","operation_conflict");}await db.SaveProductAsync(a,new(){Id=draft.Id,CompanyId=a.CompanyId,Code=preview.Code,Name=preview.Name,Description=preview.Description,Kind=preview.Kind,CategoryId=preview.CategoryId,Unit=preview.Unit,Tags=preview.Tags,BrandId=preview.BrandId});
  var sku=(await db.ProductSpecificationsAsync(a.CompanyId,draft.Id,true)).Single(s=>s.IsDefault);
  if(sku.Code!=preview.SkuCode){sku.Code=preview.SkuCode;await WorkspaceService.SaveSpecificationsWithinAsync(db,a,draft.Id,1,[sku]);sku=(await db.ProductSpecificationsAsync(a.CompanyId,draft.Id,true)).Single(s=>s.IsDefault);}
  if(preview.UnitPrice.HasValue){var product=(await db.ProductAsync(a.CompanyId,draft.Id,false))!;await WorkspaceService.SaveSpecificationPricesWithinAsync(db,a,draft.Id,product.Version,new(sku.Id,sku.Version,[new(){Minimum=1,UnitPrice=preview.UnitPrice.Value,GrossUnitPrice=preview.GrossUnitPrice,TaxRate=preview.TaxRate}]));}return draft.Id;
 });
}
