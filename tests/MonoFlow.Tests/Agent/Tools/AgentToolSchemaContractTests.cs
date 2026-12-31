using System.Reflection;
using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

/// <summary>
/// 小易 follows the model-facing schema, and the server validates arguments against it before any handler runs, so the
/// two halves of that contract have to agree. A required name the schema never declared can never be satisfied, and a
/// properties object with no required list used to mean "every field is required" to the schema rewrite while the
/// validator read the same absence as "nothing is required" — which advertised 未知填 null on fields the handler
/// rejects as null. These checks keep both readings pinned to what the schema states.
/// </summary>
public sealed class AgentToolSchemaContractTests
{
 [Fact]public void Confirmed_order_patch_keeps_revision_contract_and_reports_all_invalid_fields()
 {
  var tool=Tools().Single(t=>t.Name=="prepare_order_update");var root=tool.Schema.GetProperty("properties");
  Assert.True(root.TryGetProperty("expectedHash",out _));Assert.True(root.TryGetProperty("replaceProposalId",out _));
  var fields=root.GetProperty("changes").GetProperty("properties");var patch=fields.GetProperty("lineChanges").GetProperty("items").GetProperty("properties");
  Assert.Equal("string",root.GetProperty("reason").GetProperty("type").GetString());Assert.Equal("string",patch.GetProperty("description").GetProperty("type").GetString());
  Assert.Contains("保留复核结果，不重算金额",tool.Description);Assert.Contains("最终完整定制属性列表",patch.GetProperty("customSpecifications").GetProperty("description").GetString());
  var validate=typeof(AgentService).GetMethod("CheckToolFields",BindingFlags.NonPublic|BindingFlags.Static)!;
  validate.Invoke(null,[tool.Schema,JsonSerializer.SerializeToElement(new{documentId=Guid.NewGuid(),reason="客户要求",changes=new{lineChanges=new[]{new{lineId=Guid.NewGuid(),description="仅补说明"}}}}),"$"]);
  var error=Reject(tool.Name,new{documentId=Guid.NewGuid(),reason=new string('r',1001),changes=new{lineChanges=new[]{new{lineId=Guid.NewGuid(),description=new string('d',2001),quantity="two"}}}});
  var issues=JsonSerializer.SerializeToElement(error.GetType().GetProperty("Errors")!.GetValue(error)).EnumerateArray().Select(i=>i.GetProperty("Path").GetString()).ToArray();
  Assert.Contains("$.reason",issues);Assert.Contains("$.changes.lineChanges[0].description",issues);Assert.Contains("$.changes.lineChanges[0].quantity",issues);
  Assert.False(Tools().Single(t=>t.Name=="prepare_quotation_update").Schema.GetProperty("properties").TryGetProperty("reason",out _));
 }
 [Fact]public void Document_correction_quantity_does_not_relax_ordinary_order_adjustments()
 {
  var line=new QuoteLineInput{Quantity=3};var draft=new OrderDraft{Lines=[line]};var changes=JsonSerializer.SerializeToElement(new{lineChanges=new[]{new{lineId=line.Id,quantity=2}}});var args=JsonSerializer.SerializeToElement(new{reason="普通调整"});
  var method=typeof(AgentService).GetMethod("ApplyOrderAdjustmentChanges",BindingFlags.NonPublic|BindingFlags.Static)!;
  var failure=Assert.Throws<TargetInvocationException>(()=>method.Invoke(null,[draft,changes,args,new AgentGuard()]));Assert.Equal("$.changes.lineChanges[0].quantity",Assert.IsType<ToolArgumentsException>(failure.InnerException).Path);Assert.Equal(3,line.Quantity);
 }
 [Fact]public void State_action_date_accepts_null_and_rejects_empty_string()
 {
  var schema=Tools().Single(t=>t.Name=="prepare_business_action").Schema;
  var validate=typeof(AgentService).GetMethod("CheckToolFields",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!;
  object Args(string? date)=>new{kind="order",id=Guid.NewGuid(),action="confirm",note="",date,fileId=(string?)null};
  validate.Invoke(null,[schema,JsonSerializer.SerializeToElement(Args(null)),"$"]);
  var error=Reject("prepare_business_action",Args(""));
  Assert.Contains("$.date",JsonSerializer.Serialize(error.GetType().GetProperty("Errors")!.GetValue(error)));
 }
 [Fact]public void Misplaced_fields_get_schema_derived_paths_for_single_tools()
 {
  var customer=Reject("prepare_customer_update",new{id=Guid.NewGuid(),accountName="账户"});
  Assert.Contains("$.changes.accountName",customer.GetType().GetProperty("Expected")!.GetValue(customer)!.ToString());
  var order=Reject("prepare_order",new{description="本行说明"});
  Assert.Contains("$.lines[i].description",order.GetType().GetProperty("Expected")!.GetValue(order)!.ToString());
 }
 [Fact]public void Whole_batch_feedback_is_bounded_and_rejects_malformed_references()
 {
  var validate=typeof(AgentService).GetMethod("CheckOperationArguments",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!;
  var steps=JsonSerializer.SerializeToElement(Enumerable.Range(0,25).Select(i=>new{key="s"+i,tool="prepare_customer",arguments=new{name="客户",unknown=true}}));
  var error=Assert.Throws<System.Reflection.TargetInvocationException>(()=>validate.Invoke(null,[steps,Tools(),null,null])).InnerException!;
  var errors=JsonSerializer.SerializeToElement(error.GetType().GetProperty("Errors")!.GetValue(error));Assert.Equal(20,errors.GetArrayLength());Assert.Equal(true,error.GetType().GetProperty("ErrorsTruncated")!.GetValue(error));
  var malformed=JsonSerializer.SerializeToElement(new object[]{new{key="first",tool="prepare_customer",arguments=new{name="客户"}},new{key="second",tool="prepare_customer",arguments=new{name=new Dictionary<string,object>{{"$ref","first.code"},{"extra",true}}}}});
  error=Assert.Throws<System.Reflection.TargetInvocationException>(()=>validate.Invoke(null,[malformed,Tools(),null,null])).InnerException!;
  Assert.Equal("$.steps[1].arguments.name",error.GetType().GetProperty("Path")!.GetValue(error));
 }
 static Exception Reject(string tool,object args)
 {
  var validate=typeof(AgentService).GetMethod("CheckToolFields",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!;
  return Assert.Throws<System.Reflection.TargetInvocationException>(()=>validate.Invoke(null,[Tools().Single(t=>t.Name==tool).Schema,JsonSerializer.SerializeToElement(args),"$"])).InnerException!;
 }
 [Fact]public void Document_contracts_report_enum_type_and_length_errors_together()
 {
  var error=Reject("prepare_product_document",new{productId=Guid.NewGuid(),title=new string('x',181),visibility="company",fileId=(Guid?)null,content="正文",sourceFiles=Array.Empty<Guid>(),sourceChunks="not-an-array"});
  var issues=JsonSerializer.SerializeToElement(error.GetType().GetProperty("Errors")!.GetValue(error)).EnumerateArray().ToArray();
  Assert.Equal(new[]{"$.title","$.visibility","$.sourceChunks"},issues.Select(i=>i.GetProperty("Path").GetString()));
  Assert.Contains("shared",issues[1].GetProperty("Context").GetProperty("allowedValues").EnumerateArray().Select(v=>v.GetString()));
  Assert.Equal(180,issues[0].GetProperty("Context").GetProperty("maximum").GetInt32());
 }
 [Fact]public void File_contracts_keep_numeric_strings_and_nullable_inputs_but_reject_wrong_source_kinds()
 {
  var validate=typeof(AgentService).GetMethod("CheckToolFields",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!;
  validate.Invoke(null,[Tools().Single(t=>t.Name=="inspect_pdf").Schema,JsonSerializer.SerializeToElement(new{source=new{kind="conversation",id=Guid.NewGuid()},page="1",offset="0"}),"$"]);
  var error=Reject("inspect_pdf",new{source=new{kind="library",id=Guid.NewGuid()},page=1});Assert.Equal("$.source.kind",error.GetType().GetProperty("Path")!.GetValue(error));
  var product=Tools().Single(t=>t.Name=="prepare_product_document");
  validate.Invoke(null,[product.Schema,JsonSerializer.SerializeToElement(new{productId=(Guid?)null,title=(string?)null,visibility=(string?)null,fileId=(Guid?)null,content=(string?)null,sourceFiles=Array.Empty<Guid>(),sourceChunks=Array.Empty<Guid>()}),"$"]);
 }
 [Fact]
 public void Field_feedback_bounds_large_error_lists_and_marks_incomplete_checks()
 {
  var validate=typeof(AgentService).GetMethod("CheckToolFields",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!;
  var schema=Tools().Single(t=>t.Name=="prepare_product_specifications").Schema;
  var args=JsonSerializer.SerializeToElement(new{id=Guid.NewGuid(),specifications=Enumerable.Range(0,25).Select(_=>new{unknown=true}).ToArray()});
  var wrapper=Assert.Throws<System.Reflection.TargetInvocationException>(()=>validate.Invoke(null,[schema,args,"$"]));var error=wrapper.InnerException!;
  var errors=JsonSerializer.SerializeToElement(error.GetType().GetProperty("Errors")!.GetValue(error));
  Assert.Equal(20,errors.GetArrayLength());Assert.Equal(true,error.GetType().GetProperty("ErrorsTruncated")!.GetValue(error));
 }
 [Fact]
 public void Every_catalog_tool_reports_its_complete_allowed_and_required_fields()
 {
  var validate=typeof(AgentService).GetMethod("CheckToolFields",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!;
  foreach(var tool in AgentService.ToolSearchIndex()){
   var args=JsonSerializer.SerializeToElement(new{unexpected_field=true});
   var wrapper=Assert.Throws<System.Reflection.TargetInvocationException>(()=>validate.Invoke(null,[tool.Schema,args,"$"]));var error=wrapper.InnerException!;
   var context=JsonSerializer.SerializeToElement(error.GetType().GetProperty("Context")!.GetValue(error));
   Assert.Equal("$.unexpected_field",error.GetType().GetProperty("Path")!.GetValue(error));
   Assert.Equal(tool.Schema.GetProperty("properties").EnumerateObject().Select(p=>p.Name).Order(),context.GetProperty("allowedFields").EnumerateArray().Select(p=>p.GetString()).Order());
   var required=tool.Schema.GetProperty("required").EnumerateArray().Select(p=>p.GetString()).ToArray();
   Assert.Equal(required,context.GetProperty("requiredFields").EnumerateArray().Select(p=>p.GetString()));
   Assert.Equal(required,(string[])error.GetType().GetProperty("Missing")!.GetValue(error)!);
  }
 }
 static IReadOnlyList<AgentTool> Tools()
 {
  var root=new Actor(Guid.NewGuid(),Guid.NewGuid(),"根权限",true,PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToArray());
  return AgentService.AvailableTools(root,true,null,true);
 }
 [Fact]
 public void Operations_allow_shared_tool_and_optional_dependencies_but_keep_step_identity()
 {
  var tool=Tools().Single(t=>t.Name=="prepare_operations");var root=tool.Schema.GetProperty("properties");var item=root.GetProperty("steps").GetProperty("items");
  Assert.Empty(tool.Schema.GetProperty("required").EnumerateArray());
  Assert.Equal(new[]{"key","arguments"},item.GetProperty("required").EnumerateArray().Select(v=>v.GetString()));
  var fields=item.GetProperty("properties");
  Assert.Equal("string",root.GetProperty("tool").GetProperty("type").GetString());
  Assert.Equal("string",fields.GetProperty("tool").GetProperty("type").GetString());
  Assert.Equal(root.GetProperty("tool").GetProperty("enum").GetRawText(),fields.GetProperty("tool").GetProperty("enum").GetRawText());
  Assert.Equal("array",fields.GetProperty("dependsOn").GetProperty("type").GetString());
  var repair=root.GetProperty("repairOf");Assert.Equal(new[]{"turnId","round"},repair.GetProperty("required").EnumerateArray().Select(v=>v.GetString()));
  var changes=root.GetProperty("changes").GetProperty("items");Assert.Equal(new[]{"stepKey","path"},changes.GetProperty("required").EnumerateArray().Select(v=>v.GetString()));
  Assert.Equal(2,changes.GetProperty("oneOf").GetArrayLength());
 }
 [Fact]
 public void EveryToolDeclaresTheFieldsItRequires()
 {
  var problems=Tools().SelectMany(t=>Problems(t.Schema,t.Name).Select(p=>t.Name+" → "+p)).ToArray();
  Assert.Empty(problems);
 }
 static IEnumerable<string> Problems(JsonElement node,string path)
 {
  if(node.ValueKind!=JsonValueKind.Object)yield break;
  if(node.TryGetProperty("properties",out var properties)&&properties.ValueKind==JsonValueKind.Object)
  {
   if(node.TryGetProperty("required",out var required)&&required.ValueKind==JsonValueKind.Array)
   {
    var names=required.EnumerateArray().Select(x=>x.GetString()?? "").ToArray();
    if(names.Distinct(StringComparer.Ordinal).Count()!=names.Length)yield return path+"：required 列表包含重复字段";
    foreach(var missing in names.Except(properties.EnumerateObject().Select(p=>p.Name),StringComparer.Ordinal))
     yield return path+"：必填 "+missing+" 不在 properties 中";
   }
   foreach(var property in properties.EnumerateObject())
    foreach(var problem in Problems(property.Value,path+"."+property.Name))yield return problem;
  }
  if(node.TryGetProperty("items",out var items))foreach(var problem in Problems(items,path+"[]"))yield return problem;
  if(node.TryGetProperty("additionalProperties",out var extra)&&extra.ValueKind==JsonValueKind.Object)
   foreach(var problem in Problems(extra,path+"{}"))yield return problem;
 }
 [Fact]
 public void OptionalPatchFieldsAreNeverAdvertisedAsNullable()
 {
  // Every *_update tool and the brand patch read "省略保留": a field the model leaves out keeps the stored value, and
  // the handler refuses a null change ("清空文本请使用空字符串"). The rewrite used to treat a changes object without a
  // required list as all-required and appended 未知填 null to each field, which taught 小易 a shape the tool rejected.
  var patchTools=Tools().Where(t=>t.Name.EndsWith("_update",StringComparison.Ordinal)||t.Name=="prepare_product_brand").ToArray();
  Assert.NotEmpty(patchTools);
  var advertised=new List<string>();
  foreach(var tool in patchTools)
  {
   if(!tool.Schema.TryGetProperty("properties",out var root)||!root.TryGetProperty("changes",out var changes)
    ||!changes.TryGetProperty("properties",out var fields))continue;
   foreach(var field in fields.EnumerateObject())
    if(field.Value.TryGetProperty("description",out var text)&&(text.GetString()?? "").Contains("未知填 null"))
     advertised.Add(tool.Name+".changes."+field.Name);
  }
  Assert.Empty(advertised);
 }
}
