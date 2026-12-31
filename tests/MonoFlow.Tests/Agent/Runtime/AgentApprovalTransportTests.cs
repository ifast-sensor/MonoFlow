using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.AI;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 // 走实际 Chat 客户端，在传输层检查最终请求。调用后须紧跟且仅跟对应的一组回执。
 sealed class ApprovalTransport:HttpMessageHandler
 {
  public readonly List<string> Errors=[];
  public readonly List<int> SavedReceipts=[];
  protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
  {
   using var body=JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
   var pending=new HashSet<string>();var saved=0;
   foreach(var message in body.RootElement.GetProperty("messages").EnumerateArray()){
    var role=message.GetProperty("role").GetString();
    if(role=="tool"){
     var id=message.GetProperty("tool_call_id").GetString()!;
     if(!pending.Remove(id))Errors.Add($"Unexpected result {id}");
     if(message.GetProperty("content").GetString()!.Contains("\"businessSaved\":true"))saved++;
    }else{
     if(pending.Count!=0)Errors.Add($"{role} before {string.Join(",",pending)}");
     if(message.TryGetProperty("tool_calls",out var calls))foreach(var call in calls.EnumerateArray())
      if(!pending.Add(call.GetProperty("id").GetString()!))Errors.Add("Duplicate call");
    }
   }
   if(pending.Count!=0)Errors.Add("Missing results");
   SavedReceipts.Add(saved);
   var response=Errors.Count>0?"""{"error":{"message":"unpaired tools","type":"invalid_request_error"}}""":
    """{"id":"reply","object":"chat.completion","created":1730000000,"model":"test","choices":[{"index":0,"message":{"role":"assistant","content":"收到"},"finish_reason":"stop"}]}""";
   return new(Errors.Count==0?HttpStatusCode.OK:HttpStatusCode.BadRequest){Content=new StringContent(response,Encoding.UTF8,"application/json")};
  }
 }
 [Fact]public void Approval_history_preserves_sibling_calls_and_repairs_legacy_results_even_when_ids_are_reused()
 {
  var delayed=new FunctionCallContent("same","commit_proposal");
  var sibling=new FunctionCallContent("query","search_products");
  var next=new FunctionCallContent("same","search_customers");
  var history=new List<ChatMessage>{
   new(ChatRole.Assistant,[new TextContent("说明"),delayed,sibling]){AdditionalProperties=new(){["monoflow.provider"]="stale"}},
   new(ChatRole.Tool,[new FunctionResultContent("query","one")]),
   new(ChatRole.User,"中途发言"),
   new(ChatRole.Tool,[new FunctionResultContent("same",JsonSerializer.SerializeToElement("saved"))]),
   new(ChatRole.Tool,[new FunctionResultContent("same","duplicate")]),
   new(ChatRole.Assistant,[next]),new(ChatRole.Tool,[new FunctionResultContent("same","two")]),
   new(ChatRole.Assistant,[new FunctionCallContent("pending","commit_proposal")])
  };
  AgentService.NormalizeApprovalHistory(history);
  Assert.Equal(7,history.Count);Assert.Equal("说明",history[0].Text);Assert.Contains(sibling,history[0].Contents);
  Assert.False(history[0].AdditionalProperties!.ContainsKey("monoflow.provider"));
  Assert.Equal("中途发言",history[2].Text);
  Assert.Same(delayed,Assert.Single(history[3].Contents));
  Assert.Equal("saved",Assert.IsType<FunctionResultContent>(Assert.Single(history[4].Contents)).Result);
  Assert.Same(next,Assert.Single(history[5].Contents));
  Assert.Equal("two",Assert.IsType<FunctionResultContent>(Assert.Single(history[6].Contents)).Result);
 }

 [PostgreSqlFact]public Task Approval_wire_pairs_survive_discussion_scope_changes_and_multiple_cards()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var peer=await GroupUser(f,"approval-wire");await peer.Agent.SetPreferenceAsync("direct");
  foreach(var scenario in new[]{"group","talk","talkFile","double","doubleFile","cancel"}){
   f.Model.Kind="quotation";
   var chat=scenario=="group"?await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"审批测试",[peer.Id])):await f.Agent.CreateAsync();
   var old=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).UploadAsync(chat,Guid.NewGuid(),"old.txt",new MemoryStream("old"u8.ToArray()));
   await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价");
   var first=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);
   var transport=new ApprovalTransport();using var http=new HttpClient(transport);
   var agent=new AgentService(new FixedUser(f.User),f.Db,f.Model,chatClients:new AgentChatClientFactory(http,new Secrets(),f.Model));
   if(scenario=="group")await peer.Agent.SendGroupMessageAsync(chat,Guid.NewGuid(),"普通消息");
   if(scenario.StartsWith("talk"))await agent.SendAsync(chat,Guid.NewGuid(),"请解释");
   if(scenario.StartsWith("double")){f.Model.Kind="order";await f.Agent.SendAsync(chat,Guid.NewGuid(),"另外准备订单");}
   if(scenario.EndsWith("File"))await f.Sql.ExecuteAsync("UPDATE conversation_files SET removed_at=now() WHERE id=@old",new{old});
   await agent.RespondToProposalAsync(chat,first.Id,first.Hash,scenario!="cancel",liveInput:new AgentRunInput());
   if(scenario.StartsWith("double")){
    var second=Assert.Single((await agent.GetAsync(chat)).Proposals,p=>p.Id!=first.Id);
    await agent.ConfirmAsync(chat,second.Id,second.Hash);
   }
   await agent.SendAsync(chat,Guid.NewGuid(),"继续");
   var view=await agent.GetAsync(chat);
   Assert.True(transport.Errors.Count==0,scenario+" "+string.Join(", ",transport.Errors));
   Assert.All(view.Turns.Where(t=>t.InvokeAgent),t=>Assert.True(t.State=="ready",t.Error));
   Assert.All(view.Proposals,p=>Assert.Equal(scenario=="cancel"?"cancelled":"confirmed",p.State));
   Assert.Equal(scenario=="cancel"?0:view.Proposals.Count,transport.SavedReceipts.Last());
  }
 });

 [PostgreSqlFact]public Task Legacy_approval_with_empty_session_still_checks_arguments_and_saves_once()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价");
  var p=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);
  var json=await f.Sql.QuerySingleAsync<string>("SELECT maf_approval_json FROM agent_proposals WHERE id=@Id",p);
  var approval=(ToolApprovalRequestContent)JsonSerializer.Deserialize<AIContent>(json)!;
  var state=((JsonElement)approval.AdditionalProperties!["monoflow.approvalSession"]!).Deserialize<AgentFrameworkState>()!;
  approval.AdditionalProperties["monoflow.approvalSession"]=state with{Json="{}"};
  var args=((FunctionCallContent)approval.ToolCall).Arguments!;
  async Task Save()=>await f.Sql.ExecuteAsync("UPDATE agent_proposals SET maf_approval_json=@json WHERE id=@Id",new{p.Id,json=JsonSerializer.Serialize<AIContent>(approval)});
  args["comment"]="多余字段";await Save();
  Assert.NotEmpty(Assert.Single((await f.Agent.GetAsync(chat)).Proposals).ConfirmationBlockedReason!);
  Assert.Equal("proposal_conflict",(await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.ConfirmAsync(chat,p.Id,p.Hash))).Code);
  Assert.Single((await f.Agent.GetAsync(chat)).Turns);
  args.Remove("comment");await Save();
  var result=await f.Agent.ConfirmAsync(chat,p.Id,p.Hash);
  Assert.Equal(result,await f.Agent.ConfirmAsync(chat,p.Id,p.Hash));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });

 [PostgreSqlFact]public Task Group_peer_with_owner_only_write_access_cannot_retire_another_owners_card()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var setup=await CommercialUpdateSetup(f,"order");
  var peer=await GroupUser(f,"peer-owner",PermissionCatalog.All.Select(p=>new Grant(p.Code,p.Code=="order.write"?DataScope.Owner:DataScope.All)).ToList());
  await peer.Agent.SetPreferenceAsync("direct");
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(setup.Model));
  var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"修改订单",[peer.Id]));
  await agent.SendAsync(group,Guid.NewGuid(),"调整订单条款和价格");
  var p=Assert.Single((await peer.Agent.GetAsync(group)).Proposals);
  Assert.Equal("access_denied",(await Assert.ThrowsAsync<RuleViolation>(()=>peer.Agent.ConfirmAsync(group,p.Id,p.Hash))).Code);
  Assert.Equal("pending",Assert.Single((await agent.GetAsync(group)).Proposals).State);
  await agent.ConfirmAsync(group,p.Id,p.Hash);
  Assert.Equal("confirmed",Assert.Single((await agent.GetAsync(group)).Proposals).State);
 });

 [PostgreSqlFact]public Task Group_peer_stale_preview_retires_the_card_for_all_members()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var peer=await GroupUser(f,"peer-stale");await peer.Agent.SetPreferenceAsync("direct");
  var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"核对报价",[peer.Id]));await f.Agent.SendAsync(group,Guid.NewGuid(),"准备报价");
  var p=Assert.Single((await peer.Agent.GetAsync(group)).Proposals);
  var product=await f.Workspace.ProductAsync(f.Product);await f.Workspace.SetDefaultSkuPricesAsync(product.Id,product.Version,[new(){UnitPrice=103}]);
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>peer.Agent.ConfirmAsync(group,p.Id,p.Hash));
  Assert.Equal("version_conflict",error.Code);
  foreach(var agent in new[]{peer.Agent,f.Agent}){
   Assert.Equal("superseded",Assert.Single((await agent.GetAsync(group)).Proposals).State);
   await Assert.ThrowsAsync<RuleViolation>(()=>agent.ConfirmAsync(group,p.Id,p.Hash));
  }
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
}
