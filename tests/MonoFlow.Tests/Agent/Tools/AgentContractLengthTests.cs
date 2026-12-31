using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Contract_create_reports_length_to_model_then_saves_corrected_full_text()=>ContractLengthRepair(false,false);
 [PostgreSqlFact]public Task Contract_update_reports_length_to_model_then_saves_corrected_full_text()=>ContractLengthRepair(true,false);
 [PostgreSqlFact]public Task Contract_batch_reports_length_to_model_before_creating_confirmation()=>ContractLengthRepair(true,true);
 static Task ContractLengthRepair(bool update,bool batch)=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var s=await ContractSetup(f);var contracts=new ContractService(new FixedUser(s.User),f.Db);Contract? existing=null;
  if(update){var id=await contracts.SaveAsync(new(){OrderId=s.Order.Id,Title="原合同",Terms="原正文",Payments=[new(){Label="预付",Amount=1000}]},Guid.NewGuid());existing=await contracts.GetAsync(id);}
  var shortText=new string('条',ContractRules.TermsMaxLength);var longText=shortText+"款";
  object Arguments(string text)=>update?(object)new{contractId=existing!.Id,changes=new{terms=text}}:new{orderId=s.Order.Id,date=BusinessDate.Today,title="完整合同",externalNumber="",effectiveFrom=(DateOnly?)null,effectiveTo=(DateOnly?)null,terms=text,payments=new[]{new{label="预付",trigger="签署后",dueDate=(DateOnly?)null,amount=1000}}};
  var target=existing?.Id??s.Order.Id;var number=existing?.Number??s.Order.Number;
  var model=new ContractLengthBrain(update,batch,target,number,Arguments,longText,shortText);var agent=new AgentService(new FixedUser(s.User),f.Db,new ProposalRequestModel(model));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"核对正文长度并准备合同");
  Assert.NotNull(model.LengthError);var error=model.LengthError!.Value.GetRawText();Assert.Contains("terms",error);Assert.Contains("60000",error);Assert.Contains("60001",error);Assert.Contains("invalid_arguments",error);Assert.DoesNotContain(longText,error);
  var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);Assert.Equal("pending",proposal.State);
  if(update)Assert.Equal("原正文",(await contracts.GetAsync(existing!.Id)).Terms);else Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);var idAfter=update?existing!.Id:await f.Sql.ExecuteScalarAsync<Guid>("SELECT id FROM contracts");
  Assert.Equal(shortText,(await contracts.GetAsync(idAfter)).Terms);Assert.Equal(batch?3:2,model.PrepareAttempts);if(batch){Assert.NotNull(model.BatchError);Assert.Equal("$.steps",model.BatchError!.Value.GetProperty("path").GetString());Assert.Contains("prepare_contract_update",model.BatchError.Value.GetProperty("expected").GetString());}
 });
 sealed class ContractLengthBrain(bool update,bool batch,Guid id,string number,Func<string,object> arguments,string tooLong,string shortened):IAgentModel
 {
  int step;public int PrepareAttempts;public JsonElement? LengthError;public JsonElement? BatchError;
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   if(PreparedReceipt(messages))return Task.FromResult(new AgentModelReply("正文已核对，请确认卡片。"));
   AgentModelReply Call(string name,object args)=>new("",new("contract-length-"+step,name,JsonSerializer.Serialize(args)));
   var current=step++;
   if(current==0)return Task.FromResult(Call(update?"search_contracts":"search_orders",new{search=number,page=1}));
   if(current==1)return Task.FromResult(Call(update?"get_contract":"get_order",new{id}));
   if(current==3)LengthError=RepairReceipt(messages);
   if(batch&&current==4)BatchError=RepairReceipt(messages);
   if(current>(batch?4:3))return Task.FromResult(new AgentModelReply("无法准备，请核对错误。"));
   PrepareAttempts++;var tool=update?"prepare_contract_update":"prepare_contract";var input=arguments(current==2?tooLong:shortened);
   return Task.FromResult(batch&&current<4?Call("prepare_operations",new{steps=new[]{new{key="contract",tool,dependsOn=Array.Empty<string>(),arguments=input}}}):Call(tool,input));
  }
 }
 [PostgreSqlFact]public Task Contract_confirmation_keeps_length_error_in_model_receipt_instead_of_version_conflict()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var s=await ContractUpdateSetup(f);var chat=await s.Agent.CreateAsync();await s.Agent.SendAsync(chat,Guid.NewGuid(),"准备修改合同");var proposal=Assert.Single((await s.Agent.GetAsync(chat)).Proposals);
  var payload=JsonSerializer.Deserialize<ContractDraft>(proposal.PayloadJson)!;payload.Terms=new string('条',ContractRules.TermsMaxLength+1);
  // Simulate an already-issued invalid card from an older deployment. The confirmed payload
  // must produce an actionable tool result rather than a misleading source/version conflict.
  await f.Sql.ExecuteAsync("UPDATE agent_proposals SET payload_json=@payload WHERE id=@Id",new{proposal.Id,payload=JsonSerializer.Serialize(payload)});
  await s.Agent.RespondToProposalAsync(chat,proposal.Id,proposal.Hash,true);
  var continuation=(await s.Agent.GetAsync(chat)).Turns.Last().Id;
  var receipts=await f.Db.RunBusinessAsync(async db=>await db.AgentToolResultsAsync(await db.ActorAsync(s.User),continuation,true));
  var json=JsonSerializer.Serialize(receipts);Assert.Contains("text_too_long",json);Assert.Contains("60001",json);Assert.Contains("60000",json);
  Assert.Equal("原交付条款",(await new ContractService(new FixedUser(s.User),f.Db).GetAsync(s.Contract.Id)).Terms);
 });
 [Fact]public void Contract_body_limit_is_shared_and_never_truncates()
 {
  var text=new string('条',ContractRules.TermsMaxLength);ContractRules.Terms(text);
  var error=Assert.Throws<RuleViolation>(()=>ContractRules.Terms(text+"款"));Assert.Equal("text_too_long",error.Code);Assert.Contains("60001",error.Message);
  var actor=new Actor(Guid.NewGuid(),Guid.NewGuid(),"test",true,PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToArray());
  foreach(var tool in AgentService.AvailableTools(actor).Where(t=>t.Name is "prepare_contract" or "prepare_contract_update")){
   var fields=tool.Schema.GetProperty("properties");if(tool.Name.EndsWith("_update"))fields=fields.GetProperty("changes").GetProperty("properties");
   Assert.Equal(ContractRules.TermsMaxLength,fields.GetProperty("terms").GetProperty("maxLength").GetInt32());
  }
 }
}
