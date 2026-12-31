using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
// The advertised schema defines accepted shapes and the shared prompt explains unknown inputs. It must not offer an answer the
// validator then rejects: null is accepted only where the contract demands the key, and an optional key is
// answered by leaving it out. A batch step is validated against a contract the batch schema never restated.
public sealed class AgentToolSchemaTests
{
 static AgentTool Definition(string name)
 {
  var actor=new Actor(Guid.NewGuid(),Guid.NewGuid(),"test",true,PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToArray());
  return AgentService.AvailableTools(actor,stateActions:true).Single(t=>t.Name==name);
 }
 static JsonElement Schema(string name)=>Definition(name).Schema;
 static string[] Type(JsonElement field)=>field.GetProperty("type").ValueKind==JsonValueKind.Array?field.GetProperty("type").EnumerateArray().Select(x=>x.GetString()!).ToArray():[field.GetProperty("type").GetString()!];
 [Fact]public void Unknown_input_shapes_are_preserved_without_repeating_shared_instructions()
 {
  var action=Schema("prepare_business_action");var fields=action.GetProperty("properties");
  Assert.Equal(new[]{"kind","id","action"},action.GetProperty("required").EnumerateArray().Select(x=>x.GetString()!).ToArray());
  Assert.DoesNotContain("null",Type(fields.GetProperty("checked")));Assert.DoesNotContain("未知则省略该键",fields.GetProperty("checked").GetProperty("description").GetString());
  Assert.DoesNotContain("null",Type(fields.GetProperty("note")));Assert.DoesNotContain("未知填 null",fields.GetProperty("note").GetProperty("description").GetString());
  Assert.Contains("null",Type(fields.GetProperty("date")));Assert.Contains("省略",fields.GetProperty("date").GetProperty("description").GetString());
  Assert.Contains("null",Type(fields.GetProperty("fileId")));Assert.Contains("省略",fields.GetProperty("fileId").GetProperty("description").GetString());
  Assert.Contains("null",Type(fields.GetProperty("transition")));Assert.DoesNotContain("省略该键",fields.GetProperty("transition").GetProperty("description").GetString());
  var attachment=Schema("prepare_file_attachment");
  Assert.Contains("containsPrices",attachment.GetProperty("required").EnumerateArray().Select(x=>x.GetString()!));
  Assert.Contains("shipment",attachment.GetProperty("properties").GetProperty("containsPrices").GetProperty("description").GetString());
  Assert.Contains("boolean",Type(attachment.GetProperty("properties").GetProperty("containsPrices")));
 }
 [Fact]public void Credential_actions_can_name_the_file_they_need()
 {
  // Approval with several bodies, and contract termination, both need a file id even though only signing
  // declares requiredFields. The old wording told the model to send null for every non-signing action.
  var fileId=Schema("prepare_business_action").GetProperty("properties").GetProperty("fileId").GetProperty("description").GetString()!;
  Assert.Contains("签署",fileId);Assert.Contains("批准",fileId);Assert.Contains("解除",fileId);
 }
 [Fact]public void Commit_tool_distinguishes_new_proposals_from_message_confirmation_and_server_time()
 {
  var description=Definition("commit_proposal").Description;
  Assert.Contains("本回合",description);Assert.Contains("confirmationMessages",description);Assert.Contains("expiresInSeconds",description);Assert.Contains("approvalRequested",description);
  var schema=Schema("commit_proposal");var properties=schema.GetProperty("properties");
  Assert.Equal("uuid",properties.GetProperty("confirmationMessageId").GetProperty("format").GetString());
  Assert.Contains("完整原文",properties.GetProperty("confirmationText").GetProperty("description").GetString());
  Assert.Equal(new[]{"proposalId","expectedHash"},schema.GetProperty("required").EnumerateArray().Select(x=>x.GetString()));
 }
 [Fact]public void Contract_tool_distinguishes_internal_and_external_numbers()
 {
  var description=Definition("prepare_contract").Description;
  Assert.Contains("内部合同编号",description);Assert.Contains("externalNumber",description);Assert.Contains("terms",description);
 }
 [Fact]public void Shipment_arguments_only_demand_what_the_order_does_not_already_record()
 {
  var shipment=Schema("prepare_shipment");var required=shipment.GetProperty("required").EnumerateArray().Select(x=>x.GetString()!).ToArray();
  Assert.Equal(new[]{"date","lines"},required);
  Assert.DoesNotContain("address",required);Assert.DoesNotContain("null",Type(shipment.GetProperty("properties").GetProperty("address")));
 }
}
