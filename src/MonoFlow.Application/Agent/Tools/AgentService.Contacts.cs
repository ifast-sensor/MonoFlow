using System.Text.Json;
using System.Text.Json.Nodes;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 static ContactSnapshot? ReadContact(JsonElement args,string key="contact")
 {
  if(!args.TryGetProperty(key,out var value))return null;
  CheckObjectAt(value,"$."+key,"id","name","phone","email");
  var id=value.GetProperty("id");var contact=new ContactSnapshot(id.ValueKind==JsonValueKind.Null?null:ReadReference(id,"$."+key+".id"),ReadText(value.GetProperty("name"),"$."+key+".name"),ReadText(value.GetProperty("phone"),"$."+key+".phone"),ReadText(value.GetProperty("email"),"$."+key+".email"));contact.Validate();return contact;
 }
 static AgentTool ContactTool(AgentTool tool)
 {
  if(tool.Name is not("prepare_quotation" or "prepare_order" or "prepare_quotation_update" or "prepare_order_update" or "prepare_contract" or "prepare_contract_archive" or "prepare_contract_update" or "prepare_shipment" or "prepare_shipment_update"))return tool;
  var schema=JsonNode.Parse(tool.Schema.GetRawText())!;var update=tool.Name.EndsWith("_update",StringComparison.Ordinal);var properties=update?schema["properties"]!["changes"]!["properties"]!:schema["properties"]!;
  if(tool.Name.Contains("shipment",StringComparison.Ordinal))
  {
   foreach(var name in new[]{"recipientContactId","shippingAddressId"})properties[name]=new JsonObject{["type"]=new JsonArray("string","null"),["description"]="可选来源标识：使用 search_customers 当前客户返回的联系人/地址 id；null 表示临时手填，不改其他收货字段。标识与收货资料文本独立。"};
  }
  else
  {
   properties["contact"]=JsonNode.Parse("""{"type":"object","additionalProperties":false,"properties":{"id":{"type":["string","null"],"description":"当前客户的联系人 id；临时联系人用 null"},"name":{"type":"string","description":"来源明确的联系人姓名；全部空字符串且 id=null 明确清空商务联系人"},"phone":{"type":"string","description":"明确的电话；无则空字符串"},"email":{"type":"string","description":"明确的邮箱；无则空字符串"}},"required":["id","name","phone","email"]}""");
   properties["contact"]!["description"]=update?"可选商务联系人快照，省略保留；提供时必须是完整对象，不能传 null，明确清空提交 id=null 且姓名、电话、邮箱都是空字符串。已有联系人先 search_customers 选择所属客户的有效联系人。临时联系人 id=null。不能将收货人当商务联系人。":"可选商务联系人快照，省略时采用当前客户的有效主联系人（如有）；提供时必须是完整对象，不能传 null，明确清空提交 id=null 且姓名、电话、邮箱都是空字符串。用户指定其他联系人时先查询、消歧，不能猜测；临时联系人 id=null。";
   if(tool.Name=="prepare_contract")properties["contact"]!["description"]="客户一方的商务联系人快照。省略时，订单合同继承来源订单联系人，独立租赁合同留空。提供时填写 id/name/phone/email，临时联系人 id=null。";
   if(tool.Name=="prepare_contract_archive")properties["contact"]!["description"]="客户一方的合同商务联系人快照，省略时留空。提供时填写 id/name/phone/email，临时联系人 id=null。仅随合同保存。";
   if(tool.Name.Contains("contract",StringComparison.Ordinal))foreach(var name in new[]{"counterpartySigner","counterpartySignerTitle"})properties[name]=new JsonObject{["type"]=update?(JsonNode)JsonValue.Create("string")!:new JsonArray("string","null"),["description"]=update?"选填的对方签署人姓名/职务，使用原件或用户说明中明确的信息；空字符串清空，省略保留。不得从我方登记签署操作人或合同联系人推断。":"选填的对方签署人姓名/职务；未提供时省略或 null，不阻塞新建合同草稿，不登记签署事实。不得猜测。"};
  }
  // Contact decoration belongs to ordinary updates; correction mode keeps its own field contract.
  if(schema["else"]?["properties"]?["changes"]?["properties"] is JsonObject ordinary)
   foreach(var name in new[]{"contact","counterpartySigner","counterpartySignerTitle","recipientContactId","shippingAddressId"})
    if(properties[name] is {} field)ordinary[name]=field.DeepClone();
  if(tool.Name=="prepare_contract_update"&&schema["then"]?["properties"]?["changes"]?["properties"] is JsonObject correction){
   // 普通修改提交完整快照，录入纠正只提交变更字段。顶层声明两种模式的并集。
   var contact=properties["contact"]!.AsObject();
   contact.Remove("required");
   contact["minProperties"]=1;
   contact["description"]="普通修改提交完整商务联系人快照；录入纠正可仅传对方联系人的 name、phone 或 email，省略保留，空字符串清空该字段。";
   foreach(var key in new[]{"name","phone","email"})contact["properties"]![key]!.AsObject().Remove("description");
   var patch=contact.DeepClone();
   patch["properties"]!.AsObject().Remove("id");
   patch["description"]="对方商务联系人：仅提交需纠正的姓名(name)、电话(phone)或邮箱(email)，空字符串清空该字段。";
   correction["contact"]=patch;
  }
  return tool with{Schema=JsonSerializer.SerializeToElement(schema),Description=tool.Description};
 }
 static async Task ContactAudience(IWorkspace db,Actor executor,IReadOnlyList<Actor> audience,Guid customerId,ContactSnapshot? contact,Guid? recipient=null,Guid? address=null)
 {
  if(contact?.Id is null&&recipient is null&&address is null)return;
  var c=await db.CustomerAsync(executor.CompanyId,customerId)??throw new RuleViolation("客户不存在。");ResourceAuthorization.For("customer",c.Access).RequireAll(audience);
 }
}
