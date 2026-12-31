using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Semantic_confirmation_archives_the_reviewed_contract_in_the_chat()=>ArchiveThroughChat(false);
 [PostgreSqlFact]public Task Semantic_confirmation_archives_the_reviewed_contract_batch_in_the_chat()=>ArchiveThroughChat(true);
 [PostgreSqlFact]public Task Contract_receipt_and_archive_share_one_semantic_confirmation()=>ArchiveThroughChat(true,true);
 static Task ArchiveThroughChat(bool batch,bool collect=false)=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var family=await CorrectionFamily(f);
  var contract=collect?family.Contract:await PaidContract(new FixedUser(f.User),f.Db,family.Contract);
  await f.Db.RunAsync(async db=>{
   var actor=await db.ActorAsync(f.User);
   var policy=await db.AgentPolicyAsync(actor.CompanyId);
   policy.EnableStateActions=true;
   await db.SaveAgentPolicyAsync(actor,policy);
   return true;
  });
  var action=new{kind="contract",id=contract.Id,action="archive",@checked=true};
  var steps=new List<object>();
  if(collect)steps.Add(new{key="collect",tool="prepare_receipt",arguments=new{contractId=contract.Id,operation="record",amount=contract.Amount,method="银行转账",receivedDate=BusinessDate.Today}});
  steps.Add(new{key="archive",tool="prepare_business_action",arguments=action,dependsOn=collect?new[]{"collect"}:Array.Empty<string>()});
  var prepared=await PrepareSequence(f,("get_contract",new{id=contract.Id}),batch
   ?("prepare_operations",new{steps})
   :("prepare_business_action",action));
  var p=prepared.Proposal;
  Assert.True(p.ApprovalReady);
  Assert.True(AgentService.RequiresAdjustmentConfirmation(p));
  if(collect)Assert.Empty((await new ContractReceiptService(new FixedUser(f.User),f.Db).GetAsync(contract.Id))!.Records);
  Assert.Equal(batch?"batch":"action",p.Operation);
  var model=new SemanticConfirmationModel(p){CheckTarget=true};
  var agent=new AgentService(new FixedUser(f.User),f.Db,model);
  var message=Guid.NewGuid();
  const string text="刚核对过了，就照这份办理。";
  await agent.SendAsync(prepared.Chat,message,text);
  var view=await agent.GetAsync(prepared.Chat);
  var saved=Assert.Single(view.Proposals);
  Assert.Equal((p.Id,"confirmed","manual",f.User),(saved.Id,saved.State,saved.ConfirmationSource,saved.ExecutorUserId));
  var contracts=new ContractService(new FixedUser(f.User),f.Db);
  var archived=await contracts.GetAsync(contract.Id);
  Assert.Equal("archived",archived.Status);
  await agent.SendAsync(prepared.Chat,message,text);
  Assert.Single((await new ContractReceiptService(new FixedUser(f.User),f.Db).GetAsync(contract.Id))!.Records);
  Assert.Equal(archived.Version,(await contracts.GetAsync(contract.Id)).Version);
  Assert.Equal(f.User,await f.Sql.QuerySingleAsync<Guid>("SELECT actor_id FROM audit_log WHERE action='contract.archive' AND resource_id=@Id",new{contract.Id}));
 });
 [PostgreSqlFact]
 public Task Semantic_confirmation_commits_the_existing_proposal_and_preserves_the_user_message()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价");
  var proposal=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);var brain=new SemanticConfirmationModel(proposal);
  var agent=new AgentService(new FixedUser(f.User),f.Db,brain);var key=Guid.NewGuid();const string text="这份内容和我核对的一样，就照当前这份办妥吧。";
  await agent.SendAsync(chat,key,text);var view=await agent.GetAsync(chat);var saved=Assert.Single(view.Proposals);
  Assert.Equal(proposal.Id,saved.Id);Assert.Equal("confirmed",saved.State);Assert.Equal("manual",saved.ConfirmationSource);
  Assert.Equal(text,view.Turns.Single(t=>t.Id==key).Input);Assert.Contains("\"businessSaved\":true",brain.Feedback);
  await agent.SendAsync(chat,key,text);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 [PostgreSqlFact]
 public Task Semantic_confirmation_rejects_forged_messages_partial_quotes_stale_versions_and_missing_permissions()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  foreach(var fault in new[]{"message","text","hash","expired","permission"}){
   var chat=await f.Agent.CreateAsync();await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价");var p=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);
   var brain=new SemanticConfirmationModel(p){Fault=fault};
   if(fault=="hash")brain.BeforeCommit=()=>f.Sql.ExecuteAsync("UPDATE agent_proposals SET hash='changed' WHERE id=@Id",new{p.Id});
   if(fault=="expired")brain.BeforeCommit=()=>f.Sql.ExecuteAsync("UPDATE agent_proposals SET expires_at=now()-interval '1 minute' WHERE id=@Id",new{p.Id});
   if(fault=="permission")brain.BeforeCommit=()=>f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='quotation.write'");
   var agent=new AgentService(new FixedUser(f.User),f.Db,brain);await agent.SendAsync(chat,Guid.NewGuid(),fault=="text"?"不要保存吧，先改数量":"内容无误，请照此办理。");
   Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  }
 });
 [PostgreSqlFact]
 public Task Semantic_confirmation_in_group_uses_the_actual_author_and_the_message_time_snapshot()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var peer=await GroupUser(f,"semantic-confirmer");await peer.Agent.SetPreferenceAsync("direct");var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"语义确认",[peer.Id]));
  await f.Agent.SendAsync(group,Guid.NewGuid(),"准备报价");var p=Assert.Single((await f.Agent.GetAsync(group)).Proposals);
  var message=Guid.NewGuid();const string text="这份我核对过了，照现在的内容办理。";await peer.Agent.SendGroupMessageAsync(group,message,text,mentions:[ConversationMention.Xiaoyi]);
  var brain=new SemanticConfirmationModel(p);var agent=new AgentService(new FixedUser(peer.Id),f.Db,brain);
  await agent.ReplyToGroupAsync(group,Guid.NewGuid(),[message],peer.Id,liveInput:new AgentRunInput());
  var saved=Assert.Single((await agent.GetAsync(group)).Proposals);Assert.Equal("confirmed",saved.State);Assert.Equal("manual",saved.ConfirmationSource);Assert.Equal(peer.Id,saved.ExecutorUserId);
  Assert.Equal((f.User,peer.Id),await f.Sql.QuerySingleAsync<(Guid,Guid)>("SELECT owner_id,created_by FROM quotations WHERE id=@id",new{id=saved.ResultId}));
 });
 [PostgreSqlFact]
 public Task Semantic_confirmation_cannot_approve_a_revision_created_after_the_group_message()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"排队确认",[]));await f.Agent.SendAsync(group,Guid.NewGuid(),"准备报价");
  var p=Assert.Single((await f.Agent.GetAsync(group)).Proposals);var message=Guid.NewGuid();await f.Agent.SendGroupMessageAsync(group,message,"按这份办理",mentions:[ConversationMention.Xiaoyi]);
  await f.Sql.ExecuteAsync("UPDATE agent_proposals SET hash='changed' WHERE id=@Id",new{p.Id});p.Hash="changed";
  var agent=new AgentService(new FixedUser(f.User),f.Db,new SemanticConfirmationModel(p));await agent.ReplyToGroupAsync(group,Guid.NewGuid(),[message],f.User);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 [PostgreSqlFact]
 public Task Semantic_confirmation_cannot_borrow_another_group_members_authorization()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var peer=await GroupUser(f,"semantic-other");await peer.Agent.SetPreferenceAsync("direct");var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"确认归属",[peer.Id]));
  await f.Agent.SendAsync(group,Guid.NewGuid(),"准备报价");var p=Assert.Single((await f.Agent.GetAsync(group)).Proposals);
  var foreign=Guid.NewGuid();const string text="我核对过了，保存吧。";await peer.Agent.SendGroupMessageAsync(group,foreign,text);
  var brain=new SemanticConfirmationModel(p){MessageId=foreign,MessageText=text};var agent=new AgentService(new FixedUser(f.User),f.Db,brain);
  await agent.SendAsync(group,Guid.NewGuid(),"看看同事刚才说了什么");
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));Assert.Equal("pending",Assert.Single((await agent.GetAsync(group)).Proposals).State);
 });
 sealed class SemanticConfirmationModel(AgentProposal proposal):IAgentModel
 {
  int step;public bool CheckTarget;public string Fault="";public string Feedback="";public Func<Task>? BeforeCommit;public Guid? MessageId;public string? MessageText;
  public async Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   if(step++==0){
    var facts=RuntimeFacts(messages.Select(m=>JsonSerializer.SerializeToElement(m)).ToArray());
    var message=facts.GetProperty("confirmationMessages").EnumerateArray().FirstOrDefault();
    if(CheckTarget){
     var target=Assert.Single(message.GetProperty("targets").EnumerateArray());
     Assert.Equal(proposal.Id,target.GetProperty("proposalId").GetGuid());
     Assert.Equal(proposal.Hash,target.GetProperty("expectedHash").GetString());
     Assert.Contains(proposal.Id,facts.GetProperty("commitScope").GetProperty("committableProposalIds").Deserialize<Guid[]>()!);
    }
    if(BeforeCommit is not null)await BeforeCommit();
    return new("",new("semantic-confirm","commit_proposal",JsonSerializer.Serialize(new{proposalId=proposal.Id,expectedHash=proposal.Hash,requireConfirmation=false,confirmationMessageId=MessageId??(Fault=="message"?Guid.NewGuid():message.GetProperty("confirmationMessageId").GetGuid()),confirmationText=MessageText??(Fault=="text"?"保存吧":message.GetProperty("confirmationText").GetString())})));
   }
   Feedback=messages.Select(m=>JsonSerializer.SerializeToElement(m)).Last(m=>m.GetProperty("role").GetString()=="tool").GetProperty("content").GetString()!;
   return new("已核对执行结果。");
  }
 }
 [PostgreSqlFact]
 public Task Invalid_commit_arguments_return_through_native_approval_and_allow_model_correction()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  foreach(var (mode,ask) in new[]{("manual",false),("automatic",false),("automatic",true)})
  foreach(var mistake in new[]{"hash","id","missing","malformed","extra","type"}){
   var model=new RepairCommitModel(mistake,ask);
   var agent=new AgentService(new FixedUser(f.User),f.Db,model);var chat=await agent.CreateAsync();await agent.SetConfirmationModeAsync(chat,mode);
   await agent.SendAsync(chat,Guid.NewGuid(),"准备分类");var view=await agent.GetAsync(chat);var proposal=Assert.Single(view.Proposals);
   Assert.Equal("ready",Assert.Single(view.Turns).State);Assert.True(model.SawRejection);
   Assert.Equal(model.ProposalId,proposal.Id);Assert.Equal(model.Hash,proposal.Hash);
   var manual=mode=="manual"||ask;Assert.Equal(manual?"pending":"confirmed",proposal.State);Assert.Equal(manual,proposal.ApprovalReady);
   Assert.Equal(manual?0:1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM product_categories WHERE name=@Name",new{model.Name}));
   if(manual){await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);Assert.Equal("manual",Assert.Single((await agent.GetAsync(chat)).Proposals).ConfirmationSource);}
   Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM product_categories WHERE name=@Name",new{model.Name}));
   Assert.Contains(view.Events,e=>e.Tool=="commit_proposal"&&e.Kind=="tool_completed"&&e.Status!="completed");
  }
 });
 [PostgreSqlFact]
 public Task Model_commit_of_an_earlier_turn_proposal_reports_the_turn_scope_and_does_not_save()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var prepared=await PrepareSequence(f,("search_tools",new{query="prepare_product_category",limit=1}),("prepare_product_category",new{name="旧回合分类",parentId=(Guid?)null}));
  var old=prepared.Proposal;Assert.Equal("pending",old.State);Assert.True(old.ApprovalReady);
  var brain=new OldTurnCommitBrain(old.Id,old.Hash);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));
  await agent.SendAsync(prepared.Chat,Guid.NewGuid(),"确认上一张分类卡");var view=await agent.GetAsync(prepared.Chat);
  Assert.Equal("ready",view.Turns.Last().State);Assert.Contains("proposal_conflict",brain.Feedback);Assert.Contains("核对原卡",brain.Feedback);Assert.Contains(old.Id.ToString(),brain.Feedback);
  using var feedback=JsonDocument.Parse(brain.Feedback);
  Assert.Equal($"/xiaoyi/{prepared.Chat}?message={old.TurnId}",feedback.RootElement.GetProperty("confirmationCardUrl").GetString());
  Assert.Equal(old.TurnId,Assert.Single(view.Proposals).TurnId);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM product_categories WHERE name='旧回合分类'"));
 });
 [PostgreSqlFact]
 public Task Earlier_unissued_card_is_issued_in_the_new_reply_then_confirmed_by_message_once()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var prepare=new RepairCommitModel("hash",true,stop:true);
  var first=new AgentService(new FixedUser(f.User),f.Db,prepare);
  var chat=await first.CreateAsync();await first.SendAsync(chat,Guid.NewGuid(),"准备分类");
  var original=Assert.Single((await first.GetAsync(chat)).Proposals);
  Assert.False(original.HasConfirmationCard());
  var issue=new AgentService(new FixedUser(f.User),f.Db,new OldTurnCommitBrain(original.Id,original.Hash));
  var reply=Guid.NewGuid();await issue.SendAsync(chat,reply,"把刚才那份给我核对");
  var card=Assert.Single((await issue.GetAsync(chat,new(Target:reply))).Proposals);
  Assert.Equal((original.Id,original.Hash,original.PayloadJson,original.ExpiresAt),(card.Id,card.Hash,card.PayloadJson,card.ExpiresAt));
  Assert.Equal(reply,card.TurnId);Assert.True(card.HasConfirmationCard());
  Assert.Equal($"/xiaoyi/{chat}?message={reply}",card.ConfirmationCardUrl());
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM product_categories WHERE name=@Name",new{prepare.Name}));
  var confirmer=new SemanticConfirmationModel(card){CheckTarget=true};
  var confirm=new AgentService(new FixedUser(f.User),f.Db,confirmer);
  var message=Guid.NewGuid();const string consent="这份内容我核过了，就照这个存吧。";
  await confirm.SendAsync(chat,message,consent);
  Assert.Contains("\"businessSaved\":true",confirmer.Feedback);
  await confirm.SendAsync(chat,message,consent);
  var saved=Assert.Single((await confirm.GetAsync(chat)).Proposals);
  Assert.Equal((original.Id,"confirmed","manual"),(saved.Id,saved.State,saved.ConfirmationSource));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM product_categories WHERE name=@Name",new{prepare.Name}));
 });
 [PostgreSqlFact]
 public Task Expired_and_superseded_historical_cards_request_recheck_without_pointing_to_a_card()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  foreach(var state in new[]{"expired","superseded"}){
   var prepared=await PrepareSequence(f,("search_tools",new{query="prepare_product_category",limit=1}),("prepare_product_category",new{name="历史分类"+state,parentId=(Guid?)null}));
   var old=prepared.Proposal;
   await f.Sql.ExecuteAsync(state=="expired"?"UPDATE agent_proposals SET expires_at=now() WHERE id=@Id":"UPDATE agent_proposals SET state='superseded' WHERE id=@Id",new{old.Id});
   var brain=new OldTurnCommitBrain(old.Id,old.Hash);
   var agent=new AgentService(new FixedUser(f.User),f.Db,brain);await agent.SendAsync(prepared.Chat,Guid.NewGuid(),"给我看一下原卡");
   using var feedback=JsonDocument.Parse(brain.Feedback);
   Assert.False(feedback.RootElement.GetProperty("approvalRequested").GetBoolean());
   Assert.Equal(JsonValueKind.Null,feedback.RootElement.GetProperty("confirmationCardUrl").ValueKind);
   Assert.Contains("重新核对",feedback.RootElement.GetProperty("reason").GetString());
   Assert.Equal(old.TurnId,Assert.Single((await agent.GetAsync(prepared.Chat)).Proposals).TurnId);
  }
 });
 sealed class OldTurnCommitBrain(Guid proposal,string hash):IAgentModel
 {
  int step;public string Feedback="";
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   if(step++==0)return Task.FromResult(new AgentModelReply("",new("old-commit","commit_proposal",JsonSerializer.Serialize(new{proposalId=proposal,expectedHash=hash,requireConfirmation=true,confirmationReason="确认上一张卡"}))));
   Feedback=messages.Select(m=>JsonSerializer.SerializeToElement(m)).Last(m=>m.GetProperty("role").GetString()=="tool").GetProperty("content").GetString()!;
   Feedback=Feedback.Replace("Tool call invocation rejected. ","",StringComparison.Ordinal);
   return Task.FromResult(new AgentModelReply("旧卡需要用户确认或在当前回合重新准备。"));
  }
 }
 [PostgreSqlFact]
 public Task Model_can_stop_after_invalid_commit_without_losing_the_valid_proposal()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var model=new RepairCommitModel("hash",true,stop:true);var agent=new AgentService(new FixedUser(f.User),f.Db,model);var chat=await agent.CreateAsync();
  await agent.SendAsync(chat,Guid.NewGuid(),"准备分类");var view=await agent.GetAsync(chat);var proposal=Assert.Single(view.Proposals);
  Assert.True(model.SawRejection);Assert.Equal("ready",Assert.Single(view.Turns).State);Assert.Equal("pending",proposal.State);Assert.False(proposal.ApprovalReady);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM product_categories WHERE name=@Name",new{model.Name}));
 });
 sealed class RepairCommitModel(string mistake,bool ask,bool stop=false):IAgentModel
 {
  int step;JsonObject? valid;
  public string Name{get;}="审批修正"+Guid.NewGuid().ToString("N")[..8];
  public Guid ProposalId;public string Hash="";public bool SawRejection;
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   AgentModelReply Call(object args)=>new("",new("commit-"+step,"commit_proposal",JsonSerializer.Serialize(args)));
   if(step==0&&!tools.Any(t=>t.Name=="prepare_product_category"))return Task.FromResult(new AgentModelReply("",new("discover","search_tools","{\"query\":\"prepare_product_category\",\"limit\":1}")));
   if(step++==0)return Task.FromResult(new AgentModelReply("",new("prepare","prepare_product_category",JsonSerializer.Serialize(new{name=Name,parentId=(Guid?)null}))));
   if(step==2){
    var receipt=messages.Select(m=>JsonSerializer.SerializeToElement(m)).Where(m=>m.GetProperty("role").GetString()=="tool").Select(m=>m.GetProperty("content").GetString()!).Last(s=>s.Contains("proposalHash"));
    using var json=JsonDocument.Parse(receipt);ProposalId=json.RootElement.GetProperty("outcome").GetProperty("proposalId").GetGuid();Hash=json.RootElement.GetProperty("proposalHash").GetString()!;
    valid=JsonSerializer.SerializeToNode(new{proposalId=ProposalId,expectedHash=Hash,requireConfirmation=ask,confirmationReason=ask?"核对分类名称":""})!.AsObject();var bad=valid.DeepClone().AsObject();
    if(mistake=="hash")bad["expectedHash"]="wrong-hash";else if(mistake=="id")bad["proposalId"]=Guid.NewGuid().ToString();else if(mistake=="missing")bad.Remove("expectedHash");else if(mistake=="extra")bad["comment"]="请审核";else if(mistake=="type")bad["requireConfirmation"]="true";else bad["proposalId"]="not-a-uuid";
    return Task.FromResult(Call(bad));
   }
   if(step==3){
    var feedback=string.Join("\n",messages.Select(m=>JsonSerializer.SerializeToElement(m)).Where(m=>m.GetProperty("role").GetString()=="tool").Select(m=>m.GetProperty("content").GetString()));
    SawRejection=feedback.Contains("proposal_conflict")&&feedback.Contains(Hash)&&feedback.Contains(ProposalId.ToString());
    Assert.True(SawRejection,feedback);
    if(!stop)return Task.FromResult(Call(valid!));
   }
   return Task.FromResult(new AgentModelReply("已按回执处理。"));
  }
 }
}
