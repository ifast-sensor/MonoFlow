using System.Text.Json;
using System.Text.Json.Nodes;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed record AgentMaintenanceInput(Guid Id,long Version,JsonElement Changes);
public sealed record AgentMaintenancePreview(string Kind,string Operation,Guid Id,long Version,string Name,JsonElement Before,JsonElement After)
{
 [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
 public string? Number{get;init;}

 // 只转换确认卡和模型看到的系统字段，保留参与校验的原始快照以及用户填写的内容。
 public AgentMaintenancePreview ForDisplay()
 {
  if(After.ValueKind!=JsonValueKind.Object||Operation is not ("receipt" or "invoice" or "archive_import"))return this;
  var fields=After.EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value);
  if(Operation=="archive_import"&&fields.Remove("期初已收",out var received))
   fields["历史已收金额"]=received;
  if(Operation=="receipt"){
   Rename("操作","核实期初",ContractReceiptCalculator.ActionName("opening"));
   Rename("原记录类型","核实期初","历史已收金额");
  }
  if(Operation=="invoice")Rename("操作","核实期初开票","确认历史已开票金额");
  return this with{After=JsonSerializer.SerializeToElement(fields)};

  void Rename(string key,string oldText,string newText)
  {
   if(fields.TryGetValue(key,out var value)&&value.ValueKind==JsonValueKind.String&&value.GetString()==oldText)
    fields[key]=JsonSerializer.SerializeToElement(newText);
  }
 }
}
// Patches explicitly identify changed fields. Unmentioned rows and fields always survive.
internal static class AgentMaintenanceService
{
 static readonly JsonSerializerOptions Json=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase,UnmappedMemberHandling=System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow};
 static T Copy<T>(T value)=>JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;
 static JsonElement Snapshot(object value)=>AgentJson.Snapshot(value);
 internal static void Patch(object target,JsonElement changes,params string[] allowed)
 {
  if(changes.ValueKind!=JsonValueKind.Object||!changes.EnumerateObject().Any())throw new RuleViolation("请选择需要变更的字段。");
  foreach(var field in changes.EnumerateObject()){
   if(!allowed.Contains(field.Name)||field.Value.ValueKind==JsonValueKind.Null&&!(target is Product&&field.Name=="brandId"))throw new RuleViolation("变更字段无效；清空文本请使用空字符串。");
   var property=target.GetType().GetProperties().Single(p=>Json.PropertyNamingPolicy!.ConvertName(p.Name)==field.Name&&p.CanWrite);
   property.SetValue(target,field.Value.Deserialize(property.PropertyType,Json));
  }
 }
 static void Upsert<T>(List<T> rows,JsonElement values,Func<T,Guid> id,Func<T> create,params string[] allowed)
 {
  if(values.ValueKind!=JsonValueKind.Array||values.GetArrayLength()>50)throw new RuleViolation("资料明细格式无效。");
  var seen=new HashSet<Guid>();
  foreach(var value in values.EnumerateArray()){
   var rowId=value.GetProperty("id").GetGuid();if(rowId==Guid.Empty||!seen.Add(rowId))throw new RuleViolation("资料明细标识无效或重复。");
   var row=rows.SingleOrDefault(r=>id(r)==rowId);
   if(row is null){if(!value.GetProperty("new").GetBoolean())throw new RuleViolation("资料明细不属于当前客户。");row=create();row!.GetType().GetProperty("Id")!.SetValue(row,rowId);rows.Add(row);}
   else if(value.GetProperty("new").GetBoolean())throw new RuleViolation("新明细标识已存在。");
   Patch(row!,value.GetProperty("changes"),allowed);
  }
 }
 static JsonElement CustomerSnapshot(Customer c)=>Snapshot(new{c.Code,c.Name,c.ShortName,c.CustomerType,c.TaxNo,c.PaymentTerms,c.AccountName,c.BankName,c.BankAccount,c.BankCode,c.Active,c.Contacts,c.Addresses});
 internal static async Task<(Customer Before,Customer After)> CustomerChange(IWorkspace db,Actor a,AgentMaintenanceInput input,bool write)
 {
  var before=await db.CustomerAsync(a.CompanyId,input.Id)??throw new RuleViolation("客户不存在。");ResourceAuthorization.For("customer",before.Access).Require(a,"customer.view");if(write)ResourceAuthorization.For("customer",before.Access).Require(a,"customer.write");BusinessExecutor.Version(before.Version,input.Version,new{kind="customer",id=input.Id,path="$.id",refreshTool="get_customer",arguments=new{id=input.Id}});
  if(input.Changes.ValueKind!=JsonValueKind.Object||!input.Changes.EnumerateObject().Any())throw new RuleViolation("请选择需要变更的字段。");
  var after=new Customer{Id=before.Id,CompanyId=before.CompanyId,OwnerId=before.OwnerId,OwnerName=before.OwnerName,BusinessUsers=before.BusinessUsers,Code=before.Code,Name=before.Name,ShortName=before.ShortName,CustomerType=before.CustomerType,TaxNo=before.TaxNo,PaymentTerms=before.PaymentTerms,AccountName=before.AccountName,BankName=before.BankName,BankAccount=before.BankAccount,BankCode=before.BankCode,Active=before.Active,Version=before.Version,Contacts=before.Contacts.Select(Copy).ToList(),Addresses=before.Addresses.Select(Copy).ToList()};var scalars=new JsonObject();
  foreach(var field in input.Changes.EnumerateObject()){
   if(field.Name=="contacts")Upsert(after.Contacts,field.Value,c=>c.Id,()=>new(),"name","jobTitle","phone","email","primary","active");
   else if(field.Name=="addresses")Upsert(after.Addresses,field.Value,c=>c.Id,()=>new(),"label","line","country","province","city","district","postalCode","recipient","phone","defaultShipping","defaultBilling","active");
   else scalars[field.Name]=JsonNode.Parse(field.Value.GetRawText());
  }
  if(scalars.Count>0)Patch(after,JsonSerializer.SerializeToElement(scalars),"code","name","shortName","customerType","taxNo","paymentTerms","accountName","bankName","bankAccount","bankCode","active");
  after.Validate();await SalesMasterDataService.CheckCustomerCodeAsync(db,a.CompanyId,after.Code,after.Id);return(before,after);
 }
 internal static async Task<AgentMaintenancePreview> Prepare(IWorkspace db,Actor a,string kind,string operation,AgentMaintenanceInput input,bool write=true)
 {
  if(kind=="customer"){
   var c=await CustomerChange(db,a,input,write);return new(kind,operation,input.Id,input.Version,c.Before.Name,CustomerSnapshot(c.Before),CustomerSnapshot(c.After));
  }
  a.Require("product.view");var p=await db.ProductAsync(a.CompanyId,input.Id,operation=="prices")??throw new RuleViolation("型号不存在。");BusinessExecutor.Version(p.Version,input.Version,new{kind="product",id=input.Id,path="$.id",refreshTool="get_product",arguments=new{id=input.Id,sections=new[]{operation=="parameters"?"parameters":"specifications"}}});
  object before,after;var name=p.Code+" · "+p.Name;
  if(operation=="update"){
   if(write)a.Require("product.write");var updated=Copy(p);Patch(updated,input.Changes,"kind","code","name","categoryId","tags","unit","brandId","description","active","fulfillmentBlocked");updated.Validate();await ProductBrandService.BindAsync(db,a,updated);
   if(updated.CategoryId!=p.CategoryId){if(!(await db.CategoriesAsync(a.CompanyId)).Any(c=>c.Id==updated.CategoryId&&c.Active))throw new RuleViolation("请选择启用的产品分类。");if((await db.ParameterValuesAsync(a.CompanyId,p.Id)).Count>0)throw new RuleViolation("已有参数记录的型号不能直接更换分类。");}
   updated.CategoryName=(await db.CategoriesAsync(a.CompanyId)).Single(c=>c.Id==updated.CategoryId).Name;before=p;after=updated;
  }else if(operation=="prices"){
   a.Require("product.price.read");if(write)a.Require("product.price.write");var change=input.Changes.Deserialize<SpecificationPriceChange>(Json)??throw new RuleViolation("阶梯价格格式无效。");if(change.Tiers.Count>0)TierPricing.Validate(change.Tiers);var sku=(await db.ProductSpecificationsAsync(a.CompanyId,p.Id,true)).SingleOrDefault(s=>s.Id==change.SpecificationId)??throw new RuleViolation("标准规格不存在。");BusinessExecutor.Version(sku.Version,change.SpecificationVersion,new{kind="sku",id=sku.Id,path="$.specificationId",refreshTool="search_sales_skus",arguments=new{search=sku.Code}});before=new{sku.Code,sku.Name,prices=sku.Prices??[]};after=new{sku.Code,sku.Name,prices=change.Tiers};
  }else if(operation=="specification_delete"){
   var change=input.Changes.Deserialize<SpecificationDeletion>(Json)??throw new RuleViolation("规格格式无效。");
   var sku=await WorkspaceService.PrepareSpecificationDeletion(db,a,p.Id,input.Version,change.SpecificationId,change.SpecificationVersion,write);
   name+=" / "+sku.Code+" · "+sku.Name;
   before=new{sku.Code,sku.Name,values=sku.Values,removed=false};after=new{sku.Code,sku.Name,values=sku.Values,removed=true};
  }else if(operation=="specifications"){
   a.Require("product.price.read");if(write)a.Require("product.price.write");var changes=input.Changes.Deserialize<ProductSpecification[]>(Json)??throw new RuleViolation("规格格式无效。");
   before=await db.ProductSpecificationsAsync(a.CompanyId,p.Id,true);after=await WorkspaceService.PrepareSpecifications(db,a,p.Id,input.Version,changes);
  }else if(operation=="parameters"){
   if(write)a.Require("product.write");var definitions=await db.ParameterDefinitionsAsync(a.CompanyId,p.CategoryId);var old=(await db.ParameterValuesAsync(a.CompanyId,p.Id)).Where(v=>definitions.Any(d=>d.Id==v.DefinitionId&&d.Active)).ToArray();var values=old.Select(Copy).ToList();
   var updates=input.Changes.Deserialize<ParameterValue[]>(Json)??throw new RuleViolation("参数格式无效。");if(updates.Length==0||updates.Select(v=>v.DefinitionId).Distinct().Count()!=updates.Length)throw new RuleViolation("参数不能重复或为空。");
   foreach(var v in updates){values.RemoveAll(r=>r.DefinitionId==v.DefinitionId);values.Add(v);}ProductParameters.Validate(definitions,values);
   object View(IReadOnlyList<ParameterValue> rows)=>definitions.Where(d=>d.Active).Select(d=>new{d.Id,d.Label,d.Kind,d.Unit,value=rows.SingleOrDefault(v=>v.DefinitionId==d.Id)}).ToArray();before=View(old);after=View(values);
  }else throw new RuleViolation("维护操作无效。");
  return new(kind,operation,p.Id,p.Version,name,Snapshot(before),Snapshot(after));
 }
 internal static async Task<Guid> Save(IWorkspace db,Actor a,string kind,string operation,AgentMaintenanceInput input)
 {
  var preview=await Prepare(db,a,kind,operation,input);
  if(kind=="customer")return await WorkspaceService.SaveCustomerWithinAsync(db,a,(await CustomerChange(db,a,input,true)).After);
  if(operation=="update")return await WorkspaceService.SaveProductWithinAsync(db,a,preview.After.Deserialize<Product>(Json)!);
  if(operation=="specifications")return await WorkspaceService.SaveSpecificationsWithinAsync(db,a,input.Id,input.Version,input.Changes.Deserialize<ProductSpecification[]>(Json)!);
  if(operation=="prices")return await WorkspaceService.SaveSpecificationPricesWithinAsync(db,a,input.Id,input.Version,input.Changes.Deserialize<SpecificationPriceChange>(Json)!);
  if(operation=="specification_delete"){
   var change=input.Changes.Deserialize<SpecificationDeletion>(Json)!;await WorkspaceService.DeleteSpecificationWithinAsync(db,a,input.Id,input.Version,change.SpecificationId,change.SpecificationVersion);return input.Id;
  }
  var p=(await db.ProductAsync(a.CompanyId,input.Id,false))!;var definitions=await db.ParameterDefinitionsAsync(a.CompanyId,p.CategoryId);var values=(await db.ParameterValuesAsync(a.CompanyId,p.Id)).Where(v=>definitions.Any(d=>d.Id==v.DefinitionId&&d.Active)).ToList();
  foreach(var v in input.Changes.Deserialize<ParameterValue[]>(Json)!){values.RemoveAll(r=>r.DefinitionId==v.DefinitionId);values.Add(v);}return await WorkspaceService.SaveParameterValuesWithinAsync(db,a,input.Id,input.Version,values);
 }
}
