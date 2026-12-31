using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed record SalesCustomerCreate(string Code,string Name,string CustomerType="企业",string ContactName="",string Phone="",string Email="")
{public string AccountName{get;init;}="";public string BankName{get;init;}="";public string BankAccount{get;init;}="";public string BankCode{get;init;}="";public string TaxNo{get;init;}="";public string Address{get;init;}="";}
public sealed record SalesProductCreate(string Code,string Name,Guid CategoryId,string Unit,decimal? UnitPrice){[System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public decimal? GrossUnitPrice{get;init;}[System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public decimal? TaxRate{get;init;}public string Description{get;init;}="";public string Kind{get;init;}=ProductKinds.Goods;public string[] Tags{get;init;}=[];public string SkuCode{get;init;}="";public Guid? BrandId{get;init;}}
public sealed partial class WorkspaceService
{
 public Task<Guid> CreateSalesCustomerAsync(Guid key,SalesCustomerCreate input)=>new BusinessExecutor(current,database).Write((db,a)=>SalesMasterDataService.SaveCustomerWithinAsync(db,a,new(key,input),key,"customer.quick-create"));
 public Task<Guid> CreateSalesProductAsync(Guid key,SalesProductCreate input)=>new BusinessExecutor(current,database).Write(async(db,a)=>{
  if(input.UnitPrice is null&&input.GrossUnitPrice is null)throw new RuleViolation("请输入起始销售价格。");
  return await SalesMasterDataService.SaveProductWithinAsync(db,a,new(key,input),key,"product.quick-create");
 });
}
