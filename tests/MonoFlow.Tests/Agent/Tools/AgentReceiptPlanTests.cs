using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Existing_attachment_copy_and_receipt_preserve_the_source_and_need_one_confirmation()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableOperations(f);
  var (ships,old,receipt,files)=await ReceivedEvidence(f);
  var ids=await QueryDocumentsFixture(f);
  var order=await new SalesService(new FixedUser(f.User),f.Db).OrderAsync(ids.Order);
  var shipId=new Dictionary<string,string>{{"$ref","ship.id"}};
  var steps=new object[]{
   new{key="ship",tool="prepare_shipment",dependsOn=Array.Empty<string>(),arguments=new{orderId=order.Id,date=BusinessDate.Today,recipient=order.Recipient,phone=order.Phone,address=order.ShippingAddress,addressReason="",carrier="",trackingNo="",lines=new[]{new{orderItemId=order.Lines[0].Id,quantity=1m}}}},
   new{key="post",tool="prepare_business_action",dependsOn=new[]{"ship"},arguments=new{kind="shipment",id=shipId,action="post",date=BusinessDate.Today,note=""}},
   new{key="copy",tool="prepare_file_attachment",dependsOn=new[]{"ship","post"},arguments=new{sourceKind="attachment",fileId=receipt,kind="shipment",id=shipId,category="签字回单",description="复用原签收凭证",containsPrices=false}},
   new{key="receive",tool="prepare_business_action",dependsOn=new[]{"ship","post","copy"},arguments=new{kind="shipment",id=shipId,action="receive",date=BusinessDate.Today,note="张工",fileId=new Dictionary<string,string>{{"$ref","copy.id"}}}}
  };
  var (agent,chat,proposal)=await PrepareSequence(f,("get_shipment",new{id=old.Id}),("get_order",new{id=order.Id}),("prepare_operations",new{steps}));
  Assert.Contains(old.Number,proposal.PreviewJson);
  var target=System.Text.Json.JsonSerializer.Deserialize<AgentOperationsPlan>(proposal.PreviewJson)!.Steps.First().ResultId;
  await Assert.ThrowsAsync<RuleViolation>(()=>ships.GetAsync(target));
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  Assert.Equal("received",(await ships.GetAsync(target)).Status);
  var copy=Assert.Single(await files.ListAsync(new("shipment",target)));
  Assert.NotEqual(receipt,copy.Id);Assert.True(copy.Evidence);
  var original=await files.DownloadAsync(receipt);Assert.True(original.Evidence);Assert.Equal(old.Id,original.ShipmentId);
  Assert.Equal(original.Sha256,copy.Sha256);Assert.Equal(original.Data,(await files.DownloadAsync(copy.Id)).Data);
 });

 [PostgreSqlFact]public Task Existing_attachment_copy_rechecks_the_source_before_commit_and_cannot_downgrade_prices()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var ids=await QueryDocumentsFixture(f);
  var files=new AttachmentService(new FixedUser(f.User),f.Db);
  var order=await new SalesService(new FixedUser(f.User),f.Db).OrderAsync(ids.Order);
  var source=await files.UploadAsync(new(new("order",order.Id),order.Version,Guid.NewGuid(),"客户采购单","",true,true),"order.pdf",EvidenceBytes("price"));
  object Copy(bool containsPrices)=>new{sourceKind="attachment",fileId=source,kind="shipment",id=ids.Shipment,category="其他",description="采购资料",containsPrices};
  var probe=new HistoryProbe();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(probe));var chat=await agent.CreateAsync();
  probe.Plan(new HistoryRequest("get_order",new{id=order.Id}),new HistoryRequest("get_shipment",new{id=ids.Shipment}),new HistoryRequest("prepare_file_attachment",Copy(false)));
  await agent.SendAsync(chat,Guid.NewGuid(),"关联原件");Assert.Equal("blocked",probe.Results.Last().GetProperty("status").GetString());
  Assert.Empty((await agent.GetAsync(chat)).Proposals);
  var plan=await PrepareSequence(f,("get_order",new{id=order.Id}),("get_shipment",new{id=ids.Shipment}),("prepare_file_attachment",Copy(true)));
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='order.attachment.read'");
  await Assert.ThrowsAsync<RuleViolation>(()=>plan.Agent.ConfirmAsync(plan.Chat,plan.Proposal.Id,plan.Proposal.Hash));
  Assert.Empty(await files.ListAsync(new("shipment",ids.Shipment)));
 });

 [PostgreSqlFact]public Task Same_plan_receipt_upload_and_receive_share_one_confirmation()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableOperations(f);var ids=await QueryDocumentsFixture(f);
  var ships=new ShipmentService(new FixedUser(f.User),f.Db);var draft=await ships.GetAsync(ids.Shipment);await ships.ActAsync(new(draft.Id,draft.Version,Guid.NewGuid(),BusinessDate.Today),"post");var posted=await ships.GetAsync(ids.Shipment);
  var setupAgent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(f.Model));var chat=await setupAgent.CreateAsync();
  var upload=new ConversationAttachmentService(new FixedUser(f.User),f.Db);var file=await upload.UploadAsync(chat,Guid.NewGuid(),"签字回单.pdf",new MemoryStream("%PDF-1.7 receipt"u8.ToArray()));
  var steps=new object[]{
   new{key="receipt",tool="prepare_file_attachment",dependsOn=Array.Empty<string>(),arguments=(object)new{fileId=file,kind="shipment",id=posted.Id,category="签字回单",description="周炜签收",containsPrices=false}},
   new{key="receive",tool="prepare_business_action",dependsOn=new[]{"receipt"},arguments=(object)new{kind="shipment",id=posted.Id,action="receive",date=BusinessDate.Today,note="周炜签收",fileId=new Dictionary<string,string>{{"$ref","receipt.id"}}}}
  };
  var brain=new OperationSequenceBrain(("list_conversation_files",new{}),("get_shipment",new{id=posted.Id}),("prepare_operations",new{steps}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));await agent.SendAsync(chat,Guid.NewGuid(),"上传回单并登记签收");
  var view=await agent.GetAsync(chat);var turn=Assert.Single(view.Turns,t=>t.Input=="上传回单并登记签收");Assert.True(turn.State=="ready",turn.Error);
  var p=Assert.Single(view.Proposals);await agent.ConfirmAsync(chat,p.Id,p.Hash);
  Assert.Equal("received",(await ships.GetAsync(posted.Id)).Status);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM shipment_receipt_files WHERE shipment_id=@id",new{id=posted.Id}));
 });
 [PostgreSqlFact]public Task Same_plan_receipt_upload_and_link_share_one_confirmation()=>ConfirmReceiptLink("normal");
 [PostgreSqlFact]public Task Receipt_link_survives_unrelated_history_file_removal_and_four_clicks()=>ConfirmReceiptLink("history");
 [PostgreSqlFact]public Task Receipt_link_still_rejects_removed_receipt()=>ConfirmReceiptLink("receipt");
 [PostgreSqlFact]public Task Receipt_link_still_rejects_changed_shipment_after_history_file_removal()=>ConfirmReceiptLink("version");
 static Task ConfirmReceiptLink(string scenario)=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableOperations(f);var ids=await QueryDocumentsFixture(f);
  var ships=new ShipmentService(new FixedUser(f.User),f.Db);var draft=await ships.GetAsync(ids.Shipment);await ships.ActAsync(new(draft.Id,draft.Version,Guid.NewGuid(),BusinessDate.Today),"post");var posted=await ships.GetAsync(ids.Shipment);await ships.ActAsync(new(posted.Id,posted.Version,Guid.NewGuid(),BusinessDate.Today,"周炜签收"),"receive");posted=await ships.GetAsync(ids.Shipment);
  var setupAgent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(f.Model));var chat=await setupAgent.CreateAsync();
  var upload=new ConversationAttachmentService(new FixedUser(f.User),f.Db);var file=await upload.UploadAsync(chat,Guid.NewGuid(),"签字回单.pdf",new MemoryStream("%PDF-1.7 receipt"u8.ToArray()));
  var old=await upload.UploadAsync(chat,Guid.NewGuid(),"无关历史文件.pdf",new MemoryStream("%PDF-1.7 old"u8.ToArray()));
  var steps=new object[]{
   new{key="receipt",tool="prepare_file_attachment",dependsOn=Array.Empty<string>(),arguments=(object)new{fileId=file,kind="shipment",id=posted.Id,category="签字回单",description="周炜签收",containsPrices=false}},
   new{key="link",tool="prepare_attachment_action",dependsOn=new[]{"receipt"},arguments=(object)new{action="link_receipt",shipmentId=posted.Id,fileId=new Dictionary<string,string>{{"$ref","receipt.id"}}}}
  };
  var brain=new OperationSequenceBrain(("list_conversation_files",new{}),("get_shipment",new{id=posted.Id}),("prepare_operations",new{steps}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));await agent.SendAsync(chat,Guid.NewGuid(),"上传回单并登记凭证");
  var view=await agent.GetAsync(chat);var turn=Assert.Single(view.Turns,t=>t.Input=="上传回单并登记凭证");Assert.True(turn.State=="ready",turn.Error);
  var p=Assert.Single(view.Proposals);
  if(scenario!="normal")await f.Sql.ExecuteAsync("UPDATE conversation_files SET removed_at=now() WHERE id=@id",new{id=scenario=="receipt"?file:old});
  if(scenario is "receipt" or "version"){
   if(scenario=="version")await f.Sql.ExecuteAsync("UPDATE shipments SET version=version+1 WHERE id=@Id",new{posted.Id});
   var error=await Assert.ThrowsAsync<RuleViolation>(()=>agent.ConfirmAsync(chat,p.Id,p.Hash));
   Assert.Contains(scenario=="receipt"?"原件":$"版本 {posted.Version} 更新至 {posted.Version+1}",error.Message);
   Assert.Empty(await new AttachmentService(new FixedUser(f.User),f.Db).ListAsync(new("shipment",posted.Id)));
   Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM shipment_receipt_files WHERE shipment_id=@id",new{id=posted.Id}));
   var refreshed=await agent.GetAsync(chat,new(Limit:10,DeferHistory:true));
   Assert.DoesNotContain(refreshed.Proposals,x=>x.HasConfirmationCard());
   if(scenario=="version"){
    var failure=Assert.Single(refreshed.Events,e=>e.Tool=="commit_proposal"&&e.Status=="blocked");
    Assert.Equal(error.Message,string.Format(failure.Summary!.Key,failure.Summary.Values));
   }
   Assert.Equal("superseded",await f.Sql.QuerySingleAsync<string>("SELECT state FROM agent_proposals WHERE id=@Id",p));
   return;
  }
  await agent.RespondToProposalAsync(chat,p.Id,p.Hash,true,liveInput:new AgentRunInput());
  var after=await agent.GetAsync(chat);
  Assert.True(Assert.Single(after.Proposals).State=="confirmed",after.Turns.Last().Error);
  Assert.Equal("ready",after.Turns.Last().State);
  if(scenario=="history"){
   for(var i=1;i<4;i++)Assert.Equal(after.Proposals.Single().ResultId,await agent.ConfirmAsync(chat,p.Id,p.Hash));
   Assert.Single((await agent.GetAsync(chat)).Turns,t=>t.ContinuationProposalId==p.Id);
   Assert.Equal("manual",after.Proposals.Single().ConfirmationSource);
  }
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM shipment_receipt_files WHERE shipment_id=@id",new{id=posted.Id}));
 });
}
