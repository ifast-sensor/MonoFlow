using System.Reflection;
using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed class DocumentCorrectionSchemaTests
{
 static JsonElement Schema(string kind)=>AgentService.AvailableTools(new(Guid.NewGuid(),Guid.NewGuid(),"test",true,PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToArray())).Single(t=>t.Name=="prepare_"+kind+"_update").Schema;
 static Dictionary<string,object> Args(string kind,object changes,bool correction=true)=>new(){[kind switch{"order"=>"documentId","contract"=>"contractId","shipment"=>"shipmentId",_=>"loanId"}]=Guid.NewGuid(),["correction"]=correction,["reason"]="按原件纠正",["changes"]=changes};
 static void Validate(string kind,object args)=>typeof(AgentService).GetMethod("CheckToolFields",BindingFlags.Static|BindingFlags.NonPublic)!.Invoke(null,[Schema(kind),JsonSerializer.SerializeToElement(args),"$"]);
 static void Reject(string kind,object args)=>Assert.IsType<ToolArgumentsException>(Assert.Throws<TargetInvocationException>(()=>Validate(kind,args)).InnerException);
 [Theory][InlineData("order")][InlineData("contract")][InlineData("shipment")][InlineData("loan")]
 public void Document_correction_schema_requires_reason_and_existing_identity_and_rejects_ordinary_fields(string kind)
 {
  Validate(kind,Args(kind,new{date="2026-11-20"}));
  Validate(kind,Args(kind,new{lineChanges=new[]{new{lineId=Guid.NewGuid(),quantity=2}}}));
  Reject(kind,Args(kind,new{lineChanges=new[]{new{quantity=2}}}));
  Reject(kind,Args(kind,new{title="普通修改"}));
  var missing=Args(kind,new{date="2026-11-20"});missing.Remove("reason");Reject(kind,missing);
  var normal=Args(kind,new{date="2026-11-20"},false);normal.Remove("reason");Reject(kind,normal);
 }
 [Theory][InlineData("order")][InlineData("contract")][InlineData("loan")]
 public void Document_correction_schema_separates_added_removed_and_updated_lines(string kind)
 {
  var add=new Dictionary<string,object>{{"operation","add"},{"productId",Guid.NewGuid()},{"specificationId",Guid.NewGuid()},{"quantity",1}};
  Validate(kind,Args(kind,new{lineChanges=new[]{add}}));add["lineId"]=Guid.NewGuid();Reject(kind,Args(kind,new{lineChanges=new[]{add}}));
  Validate(kind,Args(kind,new{lineChanges=new[]{new{operation="remove",lineId=Guid.NewGuid()}}}));
  Reject(kind,Args(kind,new{lineChanges=new[]{new{operation="remove",lineId=Guid.NewGuid(),quantity=5}}}));
 }
 [Theory][InlineData("shipment")][InlineData("loan")]
 public void Document_correction_schema_rejects_commercial_fields_on_inventory_lines(string kind)
 {
  Reject(kind,Args(kind,new{lineChanges=new[]{new{lineId=Guid.NewGuid(),unitPrice=5}}}));
  Reject(kind,Args(kind,new{lineChanges=new[]{new{lineId=Guid.NewGuid(),description="商业说明"}}}));
  if(kind=="shipment")Reject(kind,Args(kind,new{lineChanges=new[]{new{operation="add",lineId=Guid.NewGuid(),quantity=1}}}));
 }
 [Theory][InlineData("order")][InlineData("contract")]
 public void Document_correction_schema_keeps_ordinary_contact_changes_and_revision_controls(string kind)
 {
  var args=Args(kind,new{contact=new{id=(Guid?)null,name="张",phone="123",email=""}},false);args.Remove("reason");args["expectedHash"]="hash";Validate(kind,args);
  args["correction"]=true;args["reason"]="纠正";Reject(kind,args);
  var ordinary=Args(kind,new{lineChanges=new[]{new{lineId=Guid.NewGuid(),operation="remove"}}},false);if(kind=="contract")ordinary.Remove("reason");Reject(kind,ordinary);
 }
 [Theory][InlineData("order")][InlineData("contract")][InlineData("shipment")][InlineData("loan")]
 public void Document_correction_customization_requires_explicit_product_and_sku_in_the_schema(string kind)
 {
  var line=new Dictionary<string,object>{{"lineId",Guid.NewGuid()},{"customSpecifications",new[]{new{name="长度",number=(decimal?)8,text=(string?)null,unit="m"}}}};
  Reject(kind,Args(kind,new{lineChanges=new[]{line}}));line["productId"]=Guid.NewGuid();Reject(kind,Args(kind,new{lineChanges=new[]{line}}));line["specificationId"]=Guid.NewGuid();Validate(kind,Args(kind,new{lineChanges=new[]{line}}));
  line.Remove("customSpecifications");line.Remove("productId");Reject(kind,Args(kind,new{lineChanges=new[]{line}}));
  // Existing ordinary order customization does not require changing product identity.
  if(kind=="order")Validate(kind,Args(kind,new{lineChanges=new[]{new{lineId=Guid.NewGuid(),customSpecifications=new[]{new{name="长度",number=(decimal?)8,text=(string?)null,unit="m"}}}}},false));
 }
 [Theory][InlineData("order")][InlineData("contract")][InlineData("shipment")][InlineData("loan")]
 public void Document_correction_schema_rejects_non_positive_quantities(string kind)
 {
  Reject(kind,Args(kind,new{lineChanges=new[]{new{lineId=Guid.NewGuid(),quantity=0}}}));Reject(kind,Args(kind,new{lineChanges=new[]{new{lineId=Guid.NewGuid(),quantity=-1}}}));
  Validate(kind,Args(kind,new{lineChanges=new[]{new{lineId=Guid.NewGuid(),quantity=1}}}));
 }
 [Theory][InlineData("0")][InlineData("10")][InlineData("-1")][InlineData("11")]
 public void Document_correction_numeric_exclusive_bounds_apply_to_numbers_and_numeric_strings(string number)
 {
  var schema=JsonSerializer.SerializeToElement(new{type="object",properties=new{value=new{type="number",exclusiveMinimum=0,exclusiveMaximum=10}},required=new[]{"value"}});
  var method=typeof(AgentService).GetMethod("CheckToolFields",BindingFlags.Static|BindingFlags.NonPublic)!;
  foreach(var args in new[]{JsonSerializer.SerializeToElement(new{value=decimal.Parse(number)}),JsonSerializer.SerializeToElement(new{value=number})})Assert.IsType<ToolArgumentsException>(Assert.Throws<TargetInvocationException>(()=>method.Invoke(null,[schema,args,"$"])).InnerException);
  method.Invoke(null,[schema,JsonSerializer.SerializeToElement(new{value=5}),"$"]);
 }
 [Fact]public void Document_correction_unknown_reason_remains_missing_input_instead_of_a_shape_error()
 {
  var args=Args("contract",new{date="2026-11-20"});args["reason"]=null!;
  var method=typeof(AgentService).GetMethod("ValidateKnownInputs",BindingFlags.Static|BindingFlags.NonPublic)!;
  var error=Assert.Throws<TargetInvocationException>(()=>method.Invoke(null,[Schema("contract"),JsonSerializer.SerializeToElement(args)])).InnerException!;
  Assert.Equal("MissingInputException",error.GetType().Name);
 }
 [Fact]public void Archived_contract_contact_patch_is_limited_to_contact_text_and_correction_mode()
 {
  var patch=new{contact=new{phone="123"}};
  Validate("contract",Args("contract",patch));
  Reject("order",Args("order",patch));
  var ordinary=Args("contract",patch,false);ordinary.Remove("reason");Reject("contract",ordinary);
  Reject("contract",Args("contract",new{contact=new{}}));
  Reject("contract",Args("contract",new{contact=new{id=Guid.NewGuid(),name="客户"}}));
 }
 [Fact]public void Document_correction_schema_accepts_percentage_payment_plans_only_in_correction_mode()
 {
  var changes=new{payments=new[]{new{label="全款",trigger="签署后",dueDate=(string?)null,amount=100,percentage=100}}};
  var empty=Args("contract",new{payments=Array.Empty<object>()},false);empty.Remove("reason");Validate("contract",empty);Reject("contract",Args("contract",new{payments=Array.Empty<object>()}));
  Assert.Equal(0,Schema("contract").GetProperty("properties").GetProperty("changes").GetProperty("properties").GetProperty("payments").GetProperty("minItems").GetInt32());
  Validate("contract",Args("contract",changes));var ordinary=Args("contract",changes,false);ordinary.Remove("reason");Reject("contract",ordinary);
 }
}
