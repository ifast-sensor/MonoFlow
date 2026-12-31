using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using MonoFlow.Application;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task All_preparation_tools_share_unknown_feedback_and_keep_existing_null_meanings()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var tools=AgentService.AvailableTools(await f.Workspace.MeAsync()).Where(t=>t.Name.StartsWith("prepare_",StringComparison.Ordinal)&&t.Name!="prepare_operations").ToArray();Assert.Contains(tools,t=>t.Name=="prepare_customer_update");Assert.Contains(tools,t=>t.Name=="prepare_product_parameters");Assert.Contains(tools,t=>t.Name=="prepare_quotation_conversion");
  foreach(var tool in tools){
   var model=new UnknownInputModel(tool);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var c=await agent.CreateAsync();await agent.SendAsync(c,Guid.NewGuid(),"必要信息尚未明确，请指出缺项");var v=await agent.GetAsync(c);Assert.True(v.Turns.Single().State=="ready",tool.Name+": "+v.Turns.Single().Error);Assert.Empty(v.Proposals);Assert.NotNull(model.Feedback);var fields=model.Feedback.Value.GetProperty("missingFields").EnumerateArray().Select(x=>x.GetProperty("path").GetString()).ToArray();Assert.True(fields.Length>=1);Assert.DoesNotContain("$.negotiatedGross",fields);Assert.DoesNotContain("$.effectiveFrom",fields);Assert.DoesNotContain("$.plannedDate",fields);
  }
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("select count(*) from agent_proposals"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("select count(*) from quotations"));
 });
 sealed class UnknownInputModel(AgentTool tool):IAgentModel
 {
  public JsonElement? Feedback;
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   var last=JsonSerializer.SerializeToElement(messages).EnumerateArray().Last();if(last.GetProperty("role").GetString()=="tool"){Feedback=JsonDocument.Parse(last.GetProperty("content").GetString()!).RootElement.Clone();Assert.Equal("needs_input",Feedback.Value.GetProperty("status").GetString());Assert.False(Feedback.Value.GetProperty("businessSaved").GetBoolean());return Task.FromResult(new AgentModelReply("请补充以上必要信息。"));}
   JsonNode? Unknown(JsonElement schema){var type=schema.GetProperty("type");var types=type.ValueKind==JsonValueKind.Array?type.EnumerateArray().Select(t=>t.GetString()).ToArray():[type.GetString()];if(types.Contains("object")){var o=new JsonObject();// Generate one declared mode instead of mixing mutually exclusive branch fields.
    var properties=schema.GetProperty("properties").EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value);
    if(schema.TryGetProperty("else",out var ordinary)&&ordinary.TryGetProperty("properties",out var overrides))foreach(var property in overrides.EnumerateObject())properties[property.Name]=property.Value;
    foreach(var property in properties.Where(p=>p.Value.ValueKind!=JsonValueKind.False))o[property.Key]=Unknown(property.Value);return o;}if(types.Contains("array"))return new JsonArray(Unknown(schema.GetProperty("items")));return null;}
   var args=Unknown(tool.Schema)!;
   return Task.FromResult(new AgentModelReply("",new(Guid.NewGuid().ToString(),tool.Name,args.ToJsonString())));
  }
 }
}
