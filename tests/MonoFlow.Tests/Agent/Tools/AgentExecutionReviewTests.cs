using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task Preparation_receipt_allows_model_correction_then_only_latest_hash_can_save()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var model=new ReviewModel(f.Model,"replace");var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var c=await agent.CreateAsync();AgentProposal? old=null;
  model.AfterReceipt=async()=>{old=Assert.Single((await agent.GetAsync(c)).Proposals);await Assert.ThrowsAsync<RuleViolation>(()=>agent.ConfirmAsync(c,old.Id,old.Hash));};
  await agent.SendAsync(c,Guid.NewGuid(),"准备并核对条款");var view=await agent.GetAsync(c);var p=Assert.Single(view.Proposals);Assert.Equal(2,model.Receipts);Assert.NotNull(old);Assert.Equal(old.Id,p.Id);Assert.NotEqual(old.Hash,p.Hash);Assert.Equal("核对后的条款",JsonSerializer.Deserialize<AgentQuotePreview>(p.PreviewJson)!.Terms);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("select count(*) from quotations"));await Assert.ThrowsAsync<RuleViolation>(()=>agent.ConfirmAsync(c,p.Id,old.Hash));await agent.ConfirmAsync(c,p.Id,p.Hash);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("select count(*) from quotations"));
 });
 [PostgreSqlFact]
 // 税率未给出时按目录默认税率出具可确认提案（实物 13%、服务 6%），不要求模型先追问。
 public Task Unknown_tax_is_filled_with_the_catalog_default_rate_and_stays_confirmable()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var kind=(await f.Workspace.ProductAsync(f.Product)).Kind;foreach(var mode in new[]{"unknown","unknown-after-prepare"}){
   var model=new ReviewModel(f.Model,mode);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var c=await agent.CreateAsync();await agent.SendAsync(c,Guid.NewGuid(),"税率未确定");var v=await agent.GetAsync(c);var p=Assert.Single(v.Proposals);Assert.Equal("pending",p.State);Assert.False(model.NeedsInput);
   var preview=JsonSerializer.Deserialize<AgentQuotePreview>(p.PreviewJson)!;Assert.Equal((decimal?)ProductKinds.DefaultTaxRate(kind),Assert.Single(preview.Lines).TaxRate);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("select count(*) from quotations"));
  }
 });
 [PostgreSqlFact]
 public Task Model_can_discard_and_reprepare_same_turn_without_business_write()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);foreach(var mode in new[]{"discard","discard-reprepare","fail"}){
   var model=new ReviewModel(f.Model,mode);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var c=await agent.CreateAsync();await agent.SendAsync(c,Guid.NewGuid(),"自行核对");var v=await agent.GetAsync(c);var p=Assert.Single(v.Proposals);Assert.Equal(mode=="discard-reprepare"?"pending":"superseded",p.State);Assert.Equal(mode=="fail"?"failed":"ready",v.Turns.Single().State);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("select count(*) from quotations"));
  }
 });
 [PostgreSqlFact]
 public Task Legacy_generated_text_is_not_model_history_and_saved_operation_remains_distinct()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var c=await f.Agent.CreateAsync();await f.Agent.SendAsync(c,Guid.NewGuid(),"准备");var p=Assert.Single((await f.Agent.GetAsync(c)).Proposals);await f.Agent.ConfirmAsync(c,p.Id,p.Hash);await f.Sql.ExecuteAsync("update agent_turns set policy_json='{}',maf_messages_json='',answer='旧系统生成的已准备文字' where conversation_id=@c",new{c});
  var model=new ContextProbeModel(f.Model){AnswerOnly=true};await new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model)).SendAsync(c,Guid.NewGuid(),"这张是否保存");var messages=InitialRequest(model);Assert.DoesNotContain(messages,m=>m.GetProperty("role").GetString()=="assistant");Assert.DoesNotContain("旧系统生成的已准备文字",JsonSerializer.Serialize(messages));var facts=RuntimeFacts(messages);Assert.True(Assert.Single(facts.GetProperty("priorProposals").EnumerateArray()).GetProperty("businessSaved").GetBoolean());
 });
 sealed class ReviewModel(IAgentModel inner,string mode):IAgentModel
 {
  public int Receipts;public bool NeedsInput;public Func<Task>? AfterReceipt;AgentCall? original;
  public async Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   var last=JsonSerializer.SerializeToElement(messages).EnumerateArray().LastOrDefault(m=>m.GetProperty("role").GetString()=="tool");
   AgentModelReply Changed(bool unknown){var n=JsonNode.Parse(original!.Arguments)!;
    if(last.ValueKind!=JsonValueKind.Undefined){var current=JsonDocument.Parse(last.GetProperty("content").GetString()!).RootElement;if(current.TryGetProperty("proposalHash",out var hash)&&hash.ValueKind==JsonValueKind.String)n["expectedHash"]=hash.GetString();}
    if(unknown)n["lines"]![0]!["taxRate"]=null;else n["terms"]="核对后的条款";return new("",original with{Id=Guid.NewGuid().ToString(),Arguments=n.ToJsonString()});}
   if(last.ValueKind!=JsonValueKind.Undefined){var data=JsonDocument.Parse(last.GetProperty("content").GetString()!).RootElement;if(data.TryGetProperty("status",out var status)){
    if(status.GetString()=="needs_input"){NeedsInput=true;Assert.Contains("taxRate",data.GetProperty("missingFields")[0].GetProperty("path").GetString());if(data.GetProperty("activeProposal").GetBoolean())return new("",new(Guid.NewGuid().ToString(),"discard_proposal","{}"));return new("请确认税率，尚未生成可保存卡片。");}
    if(status.GetString()=="prepared"){
     Assert.False(data.GetProperty("businessSaved").GetBoolean());Assert.True(data.GetProperty("requiresUserConfirmation").GetBoolean());Assert.True(data.GetProperty("preview").TryGetProperty("totals",out _));Receipts++;
     if(Receipts==1){if(AfterReceipt is not null)await AfterReceipt();if(mode=="replace")return Changed(false);if(mode=="unknown-after-prepare")return Changed(true);if(mode=="fail")throw new RuleViolation("校核失败");if(mode.StartsWith("discard",StringComparison.Ordinal))return new("",new(Guid.NewGuid().ToString(),"discard_proposal","{}"));}
     return new("已核对当前提案，请点击卡片确认，尚未保存。");
    }
    if(status.GetString()=="discarded"&&NeedsInput)return new("请确认税率，已撤回此前草稿。");
    if(status.GetString()=="discarded")return mode=="discard-reprepare"?Changed(false):new("已撤回本轮提案，没有保存业务单据。");
   }}
   var result=await inner.CompleteAsync(c,messages,tools,token);if(result.Call?.Name=="prepare_quotation"){original=result.Call;if(mode=="unknown")return Changed(true);}return result;
  }
 }
}
