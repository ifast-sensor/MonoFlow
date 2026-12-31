using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Legacy_pending_constraint_blocks_second_business_proposal_until_migrated_without_changing_sources()=>DbUpMigrationTests.InPreviousDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableFileEditing(f);var chat=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"旧约束复现",[]));await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价");var original=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);
  var bytes=PdfEditingTests.Source();var file=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).UploadAsync(chat,Guid.NewGuid(),"source.pdf",new MemoryStream(bytes));
  await f.Sql.ExecuteAsync("CREATE UNIQUE INDEX agent_one_pending_proposal ON agent_proposals(company_id,conversation_id) WHERE state='pending'");
  var checkedFailure=false;var brain=new CallbackRepairBrain(
   _=>Task.FromResult(RepairCall("search_products",new{search="AGENT-P"})),
   _=>Task.FromResult(RepairCall("prepare_product_document",ProductDocumentArgs(f.Product,file,null,"shared"))),
   messages=>{var r=RepairReceipt(messages);Assert.Equal("blocked",r.GetProperty("status").GetString());Assert.Equal("proposal_schema_conflict",r.GetProperty("code").GetString());Assert.Equal("apply_migrations",r.GetProperty("recovery").GetProperty("action").GetString());Assert.False(r.GetProperty("businessSaved").GetBoolean());Assert.DoesNotContain("agent_one_pending_proposal",r.GetRawText());checkedFailure=true;return Task.FromResult(Final("需先应用数据库迁移。"));});
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),pdfEditor:PdfEditingTests.Editor());await agent.SendAsync(chat,Guid.NewGuid(),"准备原件入库");Assert.True(checkedFailure,brain.Feedback);
  Assert.Equal(original.Id,Assert.Single((await f.Agent.GetAsync(chat)).Proposals).Id);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge_documents"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM conversation_files"));
  await f.Sql.ExecuteAsync("DELETE FROM schemaversions WHERE scriptname LIKE '%20261027_001_pending_proposals.sql'");await f.Db.MigrateAsync();
  var intake=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(new OperationSequenceBrain(("search_products",new{search="AGENT-P"}),("prepare_product_document",ProductDocumentArgs(f.Product,file,null,"shared")))));await intake.SendAsync(chat,Guid.NewGuid(),"准备原件入库");var proposals=(await intake.GetAsync(chat)).Proposals;Assert.Equal(2,proposals.Count);var publication=Assert.Single(proposals,p=>p.Kind=="knowledge");
  await intake.ConfirmAsync(chat,publication.Id,publication.Hash);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge_documents"));
  Assert.Equal(bytes,(await new ConversationAttachmentService(new FixedUser(f.User),f.Db).DownloadAsync(file)).Data);
 });
 [PostgreSqlFact]public Task Direct_file_edit_does_not_consume_pending_business_slot()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableFileEditing(f);var chat=await f.Agent.CreateAsync();await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价");var pending=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);
  var bytes=PdfEditingTests.Source();var files=new ConversationAttachmentService(new FixedUser(f.User),f.Db);var file=await files.UploadAsync(chat,Guid.NewGuid(),"source.pdf",new MemoryStream(bytes));
  var (_,_,generated)=await EditPdf(f,new("conversation",file),bytes,chat);
  var view=await f.Agent.GetAsync(chat);Assert.Equal(pending.Id,Assert.Single(view.Proposals).Id);Assert.Equal("pdf",generated.Format);
  Assert.Equal(bytes,(await files.DownloadAsync(file)).Data);
 });
 [PostgreSqlFact]public Task Pending_card_can_retry_confirmation_after_interruption_without_duplicate_execution()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价");var p=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);
  using var stop=new CancellationTokenSource();
  await f.Agent.RespondToProposalAsync(chat,p.Id,p.Hash,true,stop.Token,e=>{if(e.Kind=="started")stop.Cancel();return Task.CompletedTask;});
  var view=await f.Agent.GetAsync(chat);Assert.Equal("failed",view.Turns.Last().State);Assert.Equal("pending",Assert.Single(view.Proposals).State);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  await f.Agent.ConfirmAsync(chat,p.Id,p.Hash);await f.Agent.ConfirmAsync(chat,p.Id,p.Hash);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });

 [PostgreSqlFact]public Task Pending_card_migration_removes_conversation_uniqueness_and_keeps_turn_uniqueness()=>DbUpMigrationTests.InPreviousDatabase(async cs=>{
  await using var f=await Setup(cs);await f.Sql.ExecuteAsync("DROP INDEX agent_pending_proposals; CREATE UNIQUE INDEX agent_one_pending_proposal ON agent_proposals(company_id,conversation_id) WHERE state='pending'; DROP INDEX agent_one_continuation; CREATE UNIQUE INDEX agent_one_continuation ON agent_turns(company_id,continuation_proposal_id) WHERE continuation_proposal_id IS NOT NULL; DELETE FROM schemaversions WHERE scriptname LIKE '%20261027_001_pending_proposals.sql'");
  await f.Db.MigrateAsync();await f.Db.MigrateAsync();Assert.Null(await f.Sql.ExecuteScalarAsync<string?>("SELECT to_regclass('agent_one_pending_proposal')::text"));
  Assert.False(await f.Sql.ExecuteScalarAsync<bool>("SELECT indisunique FROM pg_index WHERE indexrelid='agent_pending_proposals'::regclass"));Assert.True(await f.Sql.ExecuteScalarAsync<bool>("SELECT indisunique FROM pg_index WHERE indexrelid='agent_proposals_draft_turn'::regclass"));
  Assert.Contains("running",await f.Sql.ExecuteScalarAsync<string>("SELECT pg_get_expr(indpred,indrelid) FROM pg_index WHERE indexrelid='agent_one_continuation'::regclass"));
 });

 [PostgreSqlFact]public Task Explicit_revision_target_disambiguates_identical_pending_cards()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);AgentService Create(string name,string? hash=null,Guid? target=null)=>new(new FixedUser(f.User),f.Db,new ProposalRequestModel(new OperationSequenceBrain(("search_customers",new{search="AGENT-C"}),("get_customer",new{id=f.Customer}),("prepare_customer_update",new{id=f.Customer,changes=new{name},expectedHash=hash,replaceProposalId=target}))));
  var first=Create("相同客户名称");var chat=await first.CreateAsync();await first.SendAsync(chat,Guid.NewGuid(),"准备第一份");await Create("相同客户名称").SendAsync(chat,Guid.NewGuid(),"另外准备一份相同内容");var cards=(await first.GetAsync(chat)).Proposals;Assert.Equal(2,cards.Count);Assert.Equal(cards[0].Hash,cards[1].Hash);
  await Create("未指定目标的修订",cards[0].Hash).SendAsync(chat,Guid.NewGuid(),"模拟目标不明确");Assert.All((await first.GetAsync(chat)).Proposals,p=>Assert.Equal(cards[0].Hash,p.Hash));
  var revision=Create("明确修改第一份",cards[0].Hash,cards[0].Id);await revision.SendAsync(chat,Guid.NewGuid(),"修改第一份");var updated=(await revision.GetAsync(chat)).Proposals;
  Assert.NotEqual(cards[0].Hash,updated.Single(p=>p.Id==cards[0].Id).Hash);Assert.Equal(cards[1].Hash,updated.Single(p=>p.Id==cards[1].Id).Hash);Assert.True(updated.Single(p=>p.Id==cards[1].Id).ApprovalReady);
 });

 [PostgreSqlFact]public Task Historical_proposal_append_preserves_batch_dependencies_and_only_saves_after_confirmation()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);AgentService Agent(object args)=>new(new FixedUser(f.User),f.Db,new ProposalRequestModel(new OperationSequenceBrain(("prepare_operations",args))));
  var first=Agent(new{tool="prepare_customer",steps=new[]{new{key="customer",arguments=new{code="HISTORIC-BATCH",name="跨轮追加客户"}}}});var chat=await first.CreateAsync();await first.SendAsync(chat,Guid.NewGuid(),"准备客户");var old=Assert.Single((await first.GetAsync(chat)).Proposals);
  var append=Agent(new{appendTo=old.Id,expectedHash=old.Hash,tool="prepare_customer_update",steps=new[]{new{key="amend",arguments=new{id=new Dictionary<string,string>{{"$ref","customer.id"}},changes=new{shortName="追加简称"}}}}});await append.SendAsync(chat,Guid.NewGuid(),"再补充简称");var updated=Assert.Single((await append.GetAsync(chat)).Proposals);var plan=JsonSerializer.Deserialize<AgentOperationsPlan>(updated.PayloadJson)!;
  Assert.Equal(old.Id,updated.Id);Assert.Equal(2,plan.Steps.Count);Assert.Equal(new[]{"customer"},plan.Steps[1].DependsOn);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers WHERE code='HISTORIC-BATCH'"));
  await append.ConfirmAsync(chat,updated.Id,updated.Hash);Assert.Equal("追加简称",await f.Sql.ExecuteScalarAsync<string>("SELECT short_name FROM customers WHERE code='HISTORIC-BATCH'"));
 });

 [PostgreSqlFact]public Task Consecutive_appends_keep_every_step_in_one_card_within_and_across_turns()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  foreach(var separateTurns in new[]{false,true}){
   var code=separateTurns?"REPEAT-APPEND-CROSS":"REPEAT-APPEND-SAME";Guid proposalId=Guid.Empty;var hashes=new List<string>();
   object Addition(int index,string hash)=>new{appendTo=proposalId,expectedHash=hash,tool="prepare_customer_update",steps=new[]{new{key="amend"+index,arguments=new{id=new Dictionary<string,string>{{"$ref",index==1?"prior.id":"amend"+(index-1)+".id"}},changes=new{shortName="连续追加"+index}}}}};
   void Observe(JsonElement receipt){Assert.Equal("prepared",receipt.GetProperty("status").GetString());var id=receipt.GetProperty("outcome").GetProperty("proposalId").GetGuid();if(proposalId!=Guid.Empty)Assert.Equal(proposalId,id);proposalId=id;var hash=receipt.GetProperty("proposalHash").GetString()!;Assert.DoesNotContain(hash,hashes);hashes.Add(hash);}
   var calls=new List<Func<IReadOnlyList<object>,Task<AgentModelReply>>>{_=>Task.FromResult(RepairCall("prepare_customer",new{code,name="连续追加客户"+code}))};
   if(!separateTurns)for(var i=1;i<=3;i++){var index=i;calls.Add(messages=>{Observe(RepairReceipt(messages));return Task.FromResult(RepairCall("prepare_operations",Addition(index,hashes[^1])));});}
   calls.Add(messages=>{Observe(RepairReceipt(messages));return Task.FromResult(Final("请核对整组。"));});
   var brain=new CallbackRepairBrain(calls.ToArray());var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"准备客户资料");
   if(separateTurns)for(var i=1;i<=3;i++){
    var arguments=Addition(i,hashes[^1]);var appendBrain=new CallbackRepairBrain(_=>Task.FromResult(RepairCall("prepare_operations",arguments)),messages=>{Observe(RepairReceipt(messages));return Task.FromResult(Final("请核对整组。"));});
    agent=new(new FixedUser(f.User),f.Db,new ProposalRequestModel(appendBrain));await agent.SendAsync(chat,Guid.NewGuid(),"再追加客户资料");
    var current=Assert.Single((await agent.GetAsync(chat)).Proposals);Assert.Equal(i+1,JsonSerializer.Deserialize<AgentOperationsPlan>(current.PayloadJson)!.Steps.Count);
   }
   Assert.Equal(4,hashes.Count);var card=Assert.Single((await agent.GetAsync(chat)).Proposals);Assert.Equal(proposalId,card.Id);Assert.Equal(hashes[^1],card.Hash);
   var plan=JsonSerializer.Deserialize<AgentOperationsPlan>(card.PayloadJson)!;Assert.Equal(new[]{"prior","amend1","amend2","amend3"},plan.Steps.Select(s=>s.Key));
   for(var i=1;i<plan.Steps.Count;i++)Assert.Equal(new[]{plan.Steps[i-1].Key},plan.Steps[i].DependsOn);
   Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers WHERE code=@code",new{code}));
   await Assert.ThrowsAsync<RuleViolation>(()=>agent.ConfirmAsync(chat,card.Id,hashes[0]));await agent.ConfirmAsync(chat,card.Id,card.Hash);await agent.ConfirmAsync(chat,card.Id,card.Hash);
   Assert.Equal("连续追加3",await f.Sql.QuerySingleAsync<string>("SELECT short_name FROM customers WHERE code=@code",new{code}));
  }
 });

 [PostgreSqlFact]public Task Original_group_preparer_can_recheck_requesters_card_without_changing_its_authorship()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var member=await GroupUser(f,"proposal-requester");await member.Agent.SetPreferenceAsync("direct");var other=await GroupUser(f,"unrelated-reviewer");await other.Agent.SetPreferenceAsync("direct");var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"原准备人核对",[member.Id,other.Id]));
  var requester=new AgentService(new FixedUser(member.Id),f.Db,new ProposalRequestModel(new OperationSequenceBrain(("prepare_product_category",new{name="同事提出的分类",parentId=(Guid?)null}))));await requester.SendAsync(group,Guid.NewGuid(),"准备分类",executorUserId:f.User);var old=Assert.Single((await f.Agent.GetAsync(group)).Proposals);
  await f.Sql.ExecuteAsync("UPDATE agent_proposals SET expires_at=now()-interval '1 second' WHERE id=@Id",old);await Assert.ThrowsAsync<RuleViolation>(()=>other.Agent.RecheckProposalAsync(group,old.Id,old.Hash));
  var confirmer=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(new OperationSequenceBrain(("prepare_product_category",new{name="原准备人重新核对",parentId=(Guid?)null,expectedHash=old.Hash,replaceProposalId=old.Id}))));await confirmer.RecheckProposalAsync(group,old.Id,old.Hash);var revised=Assert.Single((await confirmer.GetAsync(group)).Proposals);
  Assert.Equal(old.Id,revised.Id);Assert.Equal(member.Id,revised.RequestedBy);Assert.Equal(f.User,revised.ExecutorUserId);Assert.True(revised.ApprovalReady);await confirmer.ConfirmAsync(group,revised.Id,revised.Hash);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM product_categories WHERE name='原准备人重新核对'"));
 });

 [PostgreSqlFact]public Task Pending_card_survives_private_discussion_another_chat_and_an_unrelated_failed_turn()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价");var p=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);
  Assert.Contains("monoflow.approvalSession",await f.Sql.ExecuteScalarAsync<string>("SELECT maf_approval_json FROM agent_proposals WHERE id=@Id",p));
  f.Model.Mode="text";await f.Agent.SendAsync(chat,Guid.NewGuid(),"解释一下金额");var other=await f.Agent.CreateAsync();await f.Agent.SendAsync(other,Guid.NewGuid(),"另一个问题");
  f.Model.Mode="forbidden";await f.Agent.SendAsync(chat,Guid.NewGuid(),"模拟另一轮失败");Assert.Equal("failed",(await f.Agent.GetAsync(chat)).Turns.Last().State);
  var retained=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);Assert.Equal("pending",retained.State);Assert.Equal(p.Hash,retained.Hash);Assert.True(retained.ApprovalReady);
  f.Model.Mode="text";await f.Agent.ConfirmAsync(chat,p.Id,p.Hash);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });

 [PostgreSqlFact]public Task Independent_pending_cards_can_be_confirmed_in_reverse_order()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价");f.Model.Kind="order";await f.Agent.SendAsync(chat,Guid.NewGuid(),"另外准备订单");
  var view=await f.Agent.GetAsync(chat);var cards=view.Proposals;Assert.Equal(2,cards.Count);Assert.All(cards,p=>{Assert.Equal("pending",p.State);Assert.True(p.ApprovalReady);});
  foreach(var p in cards.Reverse())await f.Agent.ConfirmAsync(chat,p.Id,p.Hash);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
 });

 [PostgreSqlFact]public Task New_message_temporarily_blocks_old_confirmation_without_invalidating_it()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价");var p=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);var checkedBusy=false;
  f.Model.Mode="text";f.Model.During=async()=>{var error=await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.ConfirmAsync(chat,p.Id,p.Hash));Assert.Contains("正在处理",error.Message);checkedBusy=true;};
  await f.Agent.SendAsync(chat,Guid.NewGuid(),"先解释金额");Assert.True(checkedBusy);f.Model.During=null;
  Assert.Equal("pending",Assert.Single((await f.Agent.GetAsync(chat)).Proposals).State);await f.Agent.ConfirmAsync(chat,p.Id,p.Hash);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });

 [PostgreSqlFact]public Task Historical_proposal_revision_reuses_identity_requires_new_hash_and_rolls_back_failed_revision()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  foreach(var group in new[]{false,true}){
   AgentService Agent(params (string Name,object Args)[] calls)=>new(new FixedUser(f.User),f.Db,new ProposalRequestModel(new OperationSequenceBrain(calls)));
   var first=Agent(("prepare_product_category",new{name="原分类"+group,parentId=(Guid?)null}));var chat=group?await first.CreateGroupAsync(new(Guid.NewGuid(),"修订确认",[])):await first.CreateAsync();await first.SendAsync(chat,Guid.NewGuid(),"准备分类");var p=Assert.Single((await first.GetAsync(chat)).Proposals);
   var failed=Agent(("prepare_product_category",new{name="",parentId=(Guid?)null,expectedHash=p.Hash}));await failed.SendAsync(chat,Guid.NewGuid(),"模拟无效修订");var retained=Assert.Single((await first.GetAsync(chat)).Proposals);Assert.Equal(p.TurnId,retained.TurnId);Assert.Equal(p.Hash,retained.Hash);Assert.True(retained.ApprovalReady);
   var revised=Agent(("prepare_product_category",new{name="修订分类"+group,parentId=(Guid?)null,expectedHash=p.Hash}));var turn=Guid.NewGuid();await revised.SendAsync(chat,turn,"修改分类名称");var current=Assert.Single((await revised.GetAsync(chat)).Proposals);
   Assert.Equal(p.Id,current.Id);Assert.Equal(turn,current.TurnId);Assert.NotEqual(p.Hash,current.Hash);Assert.True(current.ApprovalReady);await Assert.ThrowsAsync<RuleViolation>(()=>revised.ConfirmAsync(chat,p.Id,p.Hash));
   await revised.ConfirmAsync(chat,current.Id,current.Hash);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM product_categories WHERE name=@name",new{name="修订分类"+group}));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM product_categories WHERE name=@name",new{name="原分类"+group}));
  }
 });

 [PostgreSqlFact]public Task Explicit_historical_discard_only_retires_the_named_card()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价");f.Model.Kind="order";await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备订单");var cards=(await f.Agent.GetAsync(chat)).Proposals;var old=cards[0];var retained=cards[1];
  var brain=new OperationSequenceBrain(("discard_proposal",new{proposalId=old.Id,expectedHash="stale"}),("discard_proposal",new{proposalId=old.Id,expectedHash=old.Hash}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));await agent.SendAsync(chat,Guid.NewGuid(),"撤回旧报价，保留订单");
  var view=await agent.GetAsync(chat);Assert.Equal("superseded",view.Proposals.Single(p=>p.Id==old.Id).State);Assert.Equal("pending",view.Proposals.Single(p=>p.Id==retained.Id).State);await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.ConfirmAsync(chat,old.Id,old.Hash));await f.Agent.ConfirmAsync(chat,retained.Id,retained.Hash);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
 });

 [PostgreSqlFact]public Task Discard_of_resolved_proposal_returns_authorized_final_state_without_undoing_saved_records()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价");var proposal=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);var saved=await f.Agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  var probe=new HistoryProbe();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(probe));
  probe.Plan(new HistoryRequest("discard_proposal",new{proposalId=proposal.Id,expectedHash="old-hash"}));await agent.SendAsync(chat,Guid.NewGuid(),"核对这张提案是否已结束");var result=Assert.Single(probe.Results);Assert.Equal("already_resolved",result.GetProperty("status").GetString());Assert.False(result.GetProperty("businessSaved").GetBoolean());Assert.True(result.GetProperty("outcome").GetProperty("businessSaved").GetBoolean());Assert.Equal(saved,result.GetProperty("outcome").GetProperty("resultId").GetGuid());Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  await f.Agent.SendAsync(chat,Guid.NewGuid(),"另准备一份报价");var pending=(await f.Agent.GetAsync(chat)).Proposals.Single(p=>p.State=="pending");
  probe.Plan(new HistoryRequest("discard_proposal",new{proposalId=pending.Id,expectedHash=pending.Hash}),new("discard_proposal",new{proposalId=pending.Id,expectedHash=pending.Hash}));await agent.SendAsync(chat,Guid.NewGuid(),"撤回尚未保存的报价");Assert.Equal("discarded",probe.Results[0].GetProperty("status").GetString());Assert.Equal("already_resolved",probe.Results[1].GetProperty("status").GetString());Assert.Equal("superseded",probe.Results[1].GetProperty("outcome").GetProperty("state").GetString());
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='quotation.amount.read'");probe.Plan(new HistoryRequest("discard_proposal",new{proposalId=proposal.Id,expectedHash=proposal.Hash}));await agent.SendAsync(chat,Guid.NewGuid(),"再核对旧提案");AssertBlockedReceipt(probe.Results);
 });

 [PostgreSqlFact]public Task Expired_card_recheck_prepares_current_content_and_stays_manual_in_automatic_mode()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var first=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(new OperationSequenceBrain(("prepare_product_category",new{name="过期分类",parentId=(Guid?)null}))));var chat=await first.CreateAsync();await first.SendAsync(chat,Guid.NewGuid(),"准备分类");var old=Assert.Single((await first.GetAsync(chat)).Proposals);
  await f.Sql.ExecuteAsync("UPDATE agent_proposals SET expires_at=now()-interval '1 second' WHERE id=@Id",old);var expired=Assert.Single((await first.GetAsync(chat)).Proposals);Assert.Equal("pending",expired.State);Assert.True(expired.ExpiresAt<=DateTime.UtcNow);await Assert.ThrowsAsync<RuleViolation>(()=>first.ConfirmAsync(chat,old.Id,old.Hash));
  await first.SetConfirmationModeAsync(chat,"automatic");var model=new ContextProbeModel(new OperationSequenceBrain(("prepare_product_category",new{name="重新核对分类",parentId=(Guid?)null,expectedHash=old.Hash})));var reviewer=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));
  await reviewer.RecheckProposalAsync(chat,old.Id,old.Hash);var view=await reviewer.GetAsync(chat);var current=Assert.Single(view.Proposals);Assert.Equal(old.Id,current.Id);Assert.NotEqual(old.Hash,current.Hash);Assert.Equal("pending",current.State);Assert.True(current.ApprovalReady);Assert.True(current.ExpiresAt>DateTime.UtcNow);Assert.False(AgentService.AutomaticConfirmation(view.Turns.Last()));
  var facts=RuntimeFacts(model.Snapshots[0]);Assert.Equal("proposal_recheck",facts.GetProperty("activation").GetString());var target=facts.GetProperty("recheckProposal");Assert.Equal(old.Id,target.GetProperty("replaceProposalId").GetGuid());Assert.Equal(old.TurnId,target.GetProperty("sourceTurnId").GetGuid());Assert.Equal(old.Hash,target.GetProperty("expectedHash").GetString());Assert.True(target.GetProperty("requiresUserConfirmation").GetBoolean());Assert.Equal("重新核对这份提案，准备好后由我确认。",view.Turns.Last().Input);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM product_categories WHERE name='重新核对分类'"));await reviewer.ConfirmAsync(chat,current.Id,current.Hash);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM product_categories WHERE name='重新核对分类'"));
 });

 [PostgreSqlFact]public Task Expired_card_can_be_cancelled_without_resuming_expired_approval()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价");var p=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);await f.Sql.ExecuteAsync("UPDATE agent_proposals SET expires_at=now()-interval '1 second' WHERE id=@Id",p);
  await f.Agent.CancelProposalAsync(chat,p.Id);Assert.Equal("cancelled",Assert.Single((await f.Agent.GetAsync(chat)).Proposals).State);await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.RecheckProposalAsync(chat,p.Id,p.Hash));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 [PostgreSqlFact]public Task Cancelling_an_approval_ready_card_only_withdraws_without_resuming_the_model()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价");var p=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);Assert.True(p.ApprovalReady);
  var turns=await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_turns WHERE conversation_id=@chat",new{chat});var calls=f.Model.CallsInTurn;
  await f.Agent.CancelProposalAsync(chat,p.Id);
  var view=await f.Agent.GetAsync(chat);Assert.Equal("cancelled",Assert.Single(view.Proposals).State);Assert.Equal(turns,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_turns WHERE conversation_id=@chat",new{chat}));Assert.Equal(calls,f.Model.CallsInTurn);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
}
