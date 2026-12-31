using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Contact_tools_publish_query_and_confirm_independent_snapshots()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var customer=await f.Workspace.CustomerAsync(f.Customer);customer.Contacts=[new(){Name="报价采购",Phone="111",Primary=true},new(){Name="订单助理",Phone="222"}];await f.Workspace.SaveCustomerAsync(customer);
  var capture=new ContactBrain("quotation",ContactSnapshot.From(customer.Contacts[0]));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(capture));var c=await agent.CreateAsync();await agent.SendAsync(c,Guid.NewGuid(),"指定报价联系人");var p=Assert.Single((await agent.GetAsync(c)).Proposals);Assert.Contains("报价采购",capture.CustomerResult);Assert.Equal("报价采购",JsonSerializer.Deserialize<AgentQuotePreview>(p.PreviewJson)!.Contact!.Name);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("select count(*) from quotations"));var id=await agent.ConfirmAsync(c,p.Id,p.Hash);var sales=new SalesService(new FixedUser(f.User),f.Db);Assert.Equal("报价采购",(await sales.QuoteAsync(id)).ContactName);
  capture=new ContactBrain("order",new(null,"临时商务","333","temp@example.test"));agent=new(new FixedUser(f.User),f.Db,new ProposalRequestModel(capture));c=await agent.CreateAsync();await agent.SendAsync(c,Guid.NewGuid(),"临时订单联系人");p=Assert.Single((await agent.GetAsync(c)).Proposals);var order=await agent.ConfirmAsync(c,p.Id,p.Hash);Assert.Equal("临时商务",(await sales.OrderAsync(order)).ContactName);Assert.Equal(2,(await f.Workspace.CustomerAsync(customer.Id)).Contacts.Count);
  capture=new ContactBrain("quotation",new(Guid.NewGuid(),"冒用","",""));agent=new(new FixedUser(f.User),f.Db,new ProposalRequestModel(capture));c=await agent.CreateAsync();await agent.SendAsync(c,Guid.NewGuid(),"错误联系人");Assert.Empty((await agent.GetAsync(c)).Proposals);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("select count(*) from quotations"));
 });
 [PostgreSqlFact]public Task Quotation_sourced_order_contact_update_preserves_prices_and_review()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var qd=new QuoteDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=2,UnitPrice=100,TaxRate=0,DeliveryDate=BusinessDate.Today.AddDays(7)}]};var sales=new SalesService(new FixedUser(f.User),f.Db);await sales.SaveQuoteAsync(qd,Guid.NewGuid());var q=await sales.QuoteAsync(qd.Id);await sales.ActAsync(new(q.Id,q.Version,Guid.NewGuid()),"issue");q=await sales.QuoteAsync(q.Id);await sales.ActAsync(new(q.Id,q.Version,Guid.NewGuid(),"确认"),"accept");q=await sales.QuoteAsync(q.Id);var oid=await sales.ConvertAsync(new(q.Id,q.Version,Guid.NewGuid(),BusinessDate.Today,BusinessDate.Today.AddDays(7)));var order=await sales.OrderAsync(oid);
  var model=new ContactUpdateBrain(oid);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var c=await agent.CreateAsync();await agent.SendAsync(c,Guid.NewGuid(),"更换订单商务联系人");var p=Assert.Single((await agent.GetAsync(c)).Proposals);Assert.Equal("pending",p.State);var preview=JsonSerializer.Deserialize<CommercialUpdatePreview>(p.PreviewJson)!;Assert.Equal("新订单联系人",preview.After.Contact!.Name);Assert.Equal(preview.Before.Totals,preview.After.Totals);Assert.Equal(preview.Before.Reviewed,preview.After.Reviewed);Assert.Equal("",(await sales.OrderAsync(oid)).ContactName);await agent.ConfirmAsync(c,p.Id,p.Hash);Assert.Equal("新订单联系人",(await sales.OrderAsync(oid)).ContactName);Assert.Equal(200,(await sales.OrderAsync(oid)).Gross);
 });
 [PostgreSqlFact]public Task Contract_and_shipment_contacts_work_in_group_and_update_cards()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var customer=await f.Workspace.CustomerAsync(f.Customer);customer.Contacts=[new(){Name="法务联系人",Phone="123"},new(){Name="现场收货",Phone="456"}];await f.Workspace.SaveCustomerAsync(customer);var contact=customer.Contacts[0];var recipient=customer.Contacts[1];
  var member=await GroupUser(f,"contact-group",(await f.Workspace.MeAsync()).Grants.ToList());var sales=new SalesService(new FixedUser(f.User),f.Db);var draft=new OrderDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=10,UnitPrice=100,TaxRate=0,DeliveryDate=BusinessDate.Today.AddDays(7)}]};await sales.SaveDirectOrderAsync(draft,Guid.NewGuid());var order=await sales.OrderAsync(draft.Id);await sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));order=await sales.OrderAsync(order.Id);
  var brain=new ContactPipelineBrain([("search_orders",new{search=order.Number,page=1}),("get_order",new{id=order.Id}),("search_customers",new{search="AGENT-C"}),("prepare_contract",new{orderId=order.Id,date=BusinessDate.Today,title="联系人合同",externalNumber="",effectiveFrom=(DateOnly?)null,effectiveTo=(DateOnly?)null,terms="双方明确条款",payments=new[]{new{label="合同款",trigger="签署后",dueDate=(DateOnly?)null,amount=1000}},contact=new{id=(Guid?)contact.Id,name=contact.Name,phone=contact.Phone,email=contact.Email},counterpartySigner="刘总",counterpartySignerTitle="总经理"})]);
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"联系人协作",[member.Id]));await agent.SendAsync(group,Guid.NewGuid(),"准备合同",executorUserId:f.User);var p=Assert.Single((await agent.GetAsync(group)).Proposals);Assert.Equal("pending",p.State);var contractPreview=JsonSerializer.Deserialize<AgentContractPreview>(p.PreviewJson)!;Assert.Equal("法务联系人",contractPreview.Contact!.Name);Assert.Equal("刘总",contractPreview.CounterpartySigner);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("select count(*) from contracts"));var contractId=await agent.ConfirmAsync(group,p.Id,p.Hash);var contracts=new ContractService(new FixedUser(f.User),f.Db);var contract=await contracts.GetAsync(contractId);Assert.Equal(contact.Id,contract.ContactId);
  brain=new([("search_contracts",new{search=contract.Number,page=1}),("get_contract",new{id=contract.Id}),("prepare_contract_update",new{contractId=contract.Id,changes=new{contact=new{id=(Guid?)null,name="临时法务",phone="789",email=""},counterpartySigner="孙总"}})]);agent=new(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var conversation=await agent.CreateAsync();await agent.SendAsync(conversation,Guid.NewGuid(),"修改合同联系信息");p=Assert.Single((await agent.GetAsync(conversation)).Proposals);var update=JsonSerializer.Deserialize<AgentContractUpdatePreview>(p.PreviewJson)!;Assert.Equal("法务联系人",update.Before.Contact!.Name);Assert.Equal("临时法务",update.After.Contact!.Name);Assert.Equal("刘总",update.Before.CounterpartySigner);Assert.Equal("孙总",update.After.CounterpartySigner);await agent.ConfirmAsync(conversation,p.Id,p.Hash);Assert.Equal("孙总",(await contracts.GetAsync(contract.Id)).CounterpartySigner);
  var address=customer.Addresses[0];brain=new([("search_orders",new{search=order.Number,page=1}),("get_order",new{id=order.Id}),("search_customers",new{search="AGENT-C"}),("prepare_shipment",new{orderId=order.Id,date=BusinessDate.Today,plannedDate=(DateOnly?)null,recipient=recipient.Name,phone=recipient.Phone,address=address.Line,addressReason="本批交给现场",carrier="",trackingNo="",recipientContactId=(Guid?)recipient.Id,shippingAddressId=(Guid?)address.Id,lines=new[]{new{orderItemId=order.Lines[0].Id,quantity=4}}})]);agent=new(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"发货协作",[member.Id]));await agent.SendAsync(group,Guid.NewGuid(),"准备本批发货",executorUserId:f.User);p=Assert.Single((await agent.GetAsync(group)).Proposals);Assert.Equal(recipient.Id,JsonSerializer.Deserialize<AgentShipmentPreview>(p.PreviewJson)!.RecipientContactId);var shipmentId=await agent.ConfirmAsync(group,p.Id,p.Hash);var shipments=new ShipmentService(new FixedUser(f.User),f.Db);var shipment=await shipments.GetAsync(shipmentId);Assert.Equal("现场收货",shipment.Recipient);Assert.Equal(0,(await sales.OrderAsync(order.Id)).Lines[0].ShippedQuantity);
  brain=new([("search_shipments",new{search=shipment.Number,page=1}),("get_shipment",new{id=shipment.Id}),("prepare_shipment_update",new{shipmentId=shipment.Id,changes=new{recipient="临时收货",phone="999",recipientContactId=(Guid?)null,addressReason="本批临时交接"}})]);agent=new(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));conversation=await agent.CreateAsync();await agent.SendAsync(conversation,Guid.NewGuid(),"调整本批收货人");p=Assert.Single((await agent.GetAsync(conversation)).Proposals);var shipmentUpdate=JsonSerializer.Deserialize<AgentShipmentUpdatePreview>(p.PreviewJson)!;Assert.Equal(recipient.Id,shipmentUpdate.Before.RecipientContactId);Assert.Null(shipmentUpdate.After.RecipientContactId);await agent.ConfirmAsync(conversation,p.Id,p.Hash);Assert.Equal("临时收货",(await shipments.GetAsync(shipment.Id)).Recipient);
 });
 [PostgreSqlFact]public Task Confirmed_order_contact_tool_preserves_review_history_and_linked_documents()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var customer=await f.Workspace.CustomerAsync(f.Customer);
  customer.Contacts=[new(){Name="原商务",Phone="111",Primary=true},new(){Name="新商务",Phone="222"}];await f.Workspace.SaveCustomerAsync(customer);
  var setup=await CommercialUpdateSetup(f,"order");var sales=new SalesService(new FixedUser(f.User),f.Db);
  await sales.ConfirmAsync(new(setup.Document.Id,setup.Document.Version,Guid.NewGuid()));var before=await sales.OrderAsync(setup.Document.Id);
  var snapshot=(await sales.SnapshotAsync(before.Id))!.SnapshotJson;var master=JsonSerializer.Serialize(await f.Workspace.CustomerAsync(f.Customer));
  var contracts=new ContractService(new FixedUser(f.User),f.Db);var contractId=await contracts.SaveAsync(new(){OrderId=before.Id,Title="保持合同联系人",Terms="原约定",Payments=[new(){Label="合同款",Amount=before.Gross!.Value}]},Guid.NewGuid());
  var contractBefore=JsonSerializer.Serialize(await contracts.GetAsync(contractId));
  var ships=new ShipmentService(new FixedUser(f.User),f.Db);var shipmentId=await ships.SaveAsync(new(){OrderId=before.Id,Recipient="现场收货",Phone="999",Address="现场地址",AddressReason="本批交付",Lines=[new(){OrderItemId=before.Lines[0].Id,Quantity=1}]},Guid.NewGuid());
  var shipmentBefore=JsonSerializer.Serialize(await ships.GetAsync(shipmentId));
  var query=new OperationSequenceBrain(("search_orders",new{search=before.Number,page=1}),("get_order",new{id=before.Id}));
  var reader=new AgentService(new FixedUser(setup.User),f.Db,new ProposalRequestModel(query));var readChat=await reader.CreateAsync();await reader.SendAsync(readChat,Guid.NewGuid(),"核对订单可修改字段");
  using var result=JsonDocument.Parse(JsonDocument.Parse(query.Feedback).RootElement.GetProperty("content").GetString()!);
  Assert.Contains(result.RootElement.GetProperty("detail").GetProperty("adjustment").GetProperty("fields").EnumerateArray(),field=>field.GetString()=="contact");
  var target=customer.Contacts[1];var brain=new CommercialUpdateBrain(before,"order"){Reason="客户指定新的商务联系人",Changes=new{contact=new{id=(Guid?)target.Id,name=target.Name,phone=target.Phone,email=target.Email}}};
  var agent=new AgentService(new FixedUser(setup.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"更换商务联系人");
  var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);var preview=JsonSerializer.Deserialize<CommercialUpdatePreview>(proposal.PreviewJson)!;
  Assert.Equal("pending",proposal.State);Assert.Equal(before.BusinessContact,preview.Before.Contact);Assert.Equal(ContactSnapshot.From(target),preview.After.Contact);
  Assert.Equal(preview.Before.Totals,preview.After.Totals);Assert.True(preview.After.Reviewed);Assert.Null(preview.RelatedShipments);Assert.Null(preview.RelatedContracts);
  Assert.Equal(before.BusinessContact,(await sales.OrderAsync(before.Id)).BusinessContact);
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  var after=await sales.OrderAsync(before.Id);Assert.Equal(before.Version+1,after.Version);Assert.Equal("confirmed",after.Status);Assert.Equal(ContactSnapshot.From(target),after.BusinessContact);
  Assert.Equal(before.Gross,after.Gross);Assert.Equal(before.ReviewedBy,after.ReviewedBy);Assert.Equal(before.ReviewNote,after.ReviewNote);Assert.Equal(before.NeedsReview,after.NeedsReview);
  Assert.Equal(JsonSerializer.Serialize(before.Lines),JsonSerializer.Serialize(after.Lines));Assert.Equal(before.Recipient,after.Recipient);Assert.Equal(before.Phone,after.Phone);Assert.Equal(before.ShippingAddress,after.ShippingAddress);
  Assert.Equal(snapshot,(await sales.SnapshotAsync(before.Id))!.SnapshotJson);Assert.Equal(master,JsonSerializer.Serialize(await f.Workspace.CustomerAsync(f.Customer)));
  Assert.Equal(contractBefore,JsonSerializer.Serialize(await contracts.GetAsync(contractId)));Assert.Equal(shipmentBefore,JsonSerializer.Serialize(await ships.GetAsync(shipmentId)));
  using var audit=JsonDocument.Parse((await f.Sql.ExecuteScalarAsync<string>("SELECT details FROM audit_log WHERE resource_id=@Id AND action='order.adjust'",before))!);
  Assert.Equal("原商务",audit.RootElement.GetProperty("before").GetProperty("contact").GetProperty("Name").GetString());Assert.Equal("新商务",audit.RootElement.GetProperty("after").GetProperty("contact").GetProperty("Name").GetString());
 });
 [PostgreSqlFact]public Task Confirmed_order_contact_batch_can_clear_and_preserve_omitted_contact()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var setup=await CommercialUpdateSetup(f,"order");var sales=new SalesService(new FixedUser(f.User),f.Db);
  await sales.ConfirmAsync(new(setup.Document.Id,setup.Document.Version,Guid.NewGuid()));var before=await sales.OrderAsync(setup.Document.Id);
  var brain=new OperationSequenceBrain(("search_orders",new{search=before.Number,page=1}),("get_order",new{id=before.Id}),
   ("prepare_operations",new{tool="prepare_order_update",steps=new object[]{
    new{key="contact",arguments=new{documentId=before.Id,reason="补充商务联系信息",changes=new{contact=new{id=(Guid?)null,name="临时商务",phone="123",email=""}}}},
    new{key="title",arguments=new{documentId=new Dictionary<string,string>{{"$ref","contact.id"}},reason="补充业务标题",changes=new{title="联系人测试订单"}}}
   }}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"补充商务联系人和标题");
  var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);var plan=JsonSerializer.Deserialize<AgentOperationsPlan>(proposal.PayloadJson)!;
  Assert.Equal("临时商务",JsonSerializer.Deserialize<CommercialUpdatePreview>(plan.Steps[1].Proposal.PreviewJson)!.After.Contact!.Name);
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);var after=await sales.OrderAsync(before.Id);Assert.Equal("临时商务",after.ContactName);Assert.Equal(before.Version+2,after.Version);Assert.Equal("联系人测试订单",after.Title);
  var clear=new CommercialUpdateBrain(after,"order"){Reason="用户明确清空商务联系人",Changes=new{contact=new{id=(Guid?)null,name="",phone="",email=""}}};
  agent=new(new FixedUser(f.User),f.Db,new ProposalRequestModel(clear));chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"清空本单商务联系人");proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);
  Assert.Equal(ContactSnapshot.Empty,JsonSerializer.Deserialize<CommercialUpdatePreview>(proposal.PreviewJson)!.After.Contact);
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);Assert.Equal(ContactSnapshot.Empty,(await sales.OrderAsync(before.Id)).BusinessContact);
 });
 [PostgreSqlFact]public Task Confirmed_order_contact_rechecks_membership_version_and_write_permission()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var setup=await CommercialUpdateSetup(f,"order");var sales=new SalesService(new FixedUser(f.User),f.Db);
  await sales.ConfirmAsync(new(setup.Document.Id,setup.Document.Version,Guid.NewGuid()));var before=await sales.OrderAsync(setup.Document.Id);
  foreach(var change in new object[]{new{contact=new{id=(Guid?)Guid.NewGuid(),name="其他客户",phone="",email=""}},new{contact=new{id=(Guid?)null,name="",phone="123",email=""}}})
  {
   var invalid=new CommercialUpdateBrain(before,"order"){Reason="核对联系人",Changes=change};var blocked=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(invalid));var c=await blocked.CreateAsync();await blocked.SendAsync(c,Guid.NewGuid(),"修改联系信息");Assert.Empty((await blocked.GetAsync(c)).Proposals);Assert.NotNull(invalid.Rejection);
  }
  var customer=await f.Workspace.CustomerAsync(f.Customer);customer.Contacts=[new(){Name="将停用的联系人",Phone="456"}];await f.Workspace.SaveCustomerAsync(customer);var target=customer.Contacts[0];
  var model=new CommercialUpdateBrain(before,"order"){Reason="客户指定联系人",Changes=new{contact=new{id=(Guid?)target.Id,name=target.Name,phone=target.Phone,email=target.Email}}};
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"修改商务联系人");var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);
  customer=await f.Workspace.CustomerAsync(f.Customer);customer.Contacts[0].Active=false;await f.Workspace.SaveCustomerAsync(customer);
  await Assert.ThrowsAsync<RuleViolation>(()=>agent.ConfirmAsync(chat,proposal.Id,proposal.Hash));Assert.Equal(before.Version,(await sales.OrderAsync(before.Id)).Version);
  var pending=SalesService.AdjustmentDraft(before);pending.Contact=new(null,"临时商务","123","");
  await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveOrderDraftAsync(pending,Guid.NewGuid()));pending.AdjustmentReason="客户指定";
  var key=Guid.NewGuid();await sales.SaveOrderDraftAsync(pending,key);await sales.SaveOrderDraftAsync(pending,key);
  await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveOrderDraftAsync(pending,Guid.NewGuid()));var after=await sales.OrderAsync(before.Id);Assert.Equal(before.Version+1,after.Version);
  var denied=SalesService.AdjustmentDraft(after);denied.Contact=ContactSnapshot.Empty;denied.AdjustmentReason="清空联系人";
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='order.write'");await Assert.ThrowsAsync<RuleViolation>(()=>sales.SaveOrderDraftAsync(denied,Guid.NewGuid()));Assert.Equal(after.BusinessContact,(await sales.OrderAsync(before.Id)).BusinessContact);
 });
 // An optional object has no null meaning: contact:null is an argument the model can fix, not a
 // business value the user still owes, so it must not come back as needs_input.
 [PostgreSqlFact]public Task A_null_optional_contact_is_corrected_as_an_argument_not_requested_as_missing_input()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var lines=new[]{new{productCode="AGENT-P",quantity=1,unitPrice=(decimal?)null,discountPercent=0,taxRate=0,deliveryDate=(DateOnly?)null}};
  var brain=new CallbackRepairBrain(
   _=>Task.FromResult(RepairCall("search_customers",new{search="AGENT-C"})),
   _=>Task.FromResult(RepairCall("search_products",new{search="AGENT-P"})),
   _=>Task.FromResult(RepairCall("prepare_quotation",new{customerCode="AGENT-C",date=BusinessDate.Today,validUntil=BusinessDate.Today.AddDays(30),terms="",discountReason="",negotiatedGross=(decimal?)null,contact=(object?)null,lines})),
   messages=>{var failure=RepairReceipt(messages);Assert.Equal("invalid_arguments",failure.GetProperty("status").GetString());Assert.Equal("$.contact",failure.GetProperty("path").GetString());Assert.False(failure.TryGetProperty("missingFields",out _));Assert.False(failure.GetProperty("businessSaved").GetBoolean());
    return Task.FromResult(RepairCall("prepare_quotation",new{customerCode="AGENT-C",date=BusinessDate.Today,validUntil=BusinessDate.Today.AddDays(30),terms="",discountReason="",negotiatedGross=(decimal?)null,lines}));},
   messages=>{var prepared=RepairReceipt(messages);Assert.Equal("prepared",prepared.GetProperty("status").GetString());return Task.FromResult(Final("已按默认联系人规则准备。"));});
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"准备报价");
  var view=await agent.GetAsync(chat);var proposal=Assert.Single(view.Proposals);Assert.Equal("pending",proposal.State);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 sealed class ContactPipelineBrain((string Name,object Args)[] calls):IAgentModel
 {
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken t){if(PreparedReceipt(messages))return Task.FromResult(new AgentModelReply("请核对联系信息，确认后保存。"));var json=JsonSerializer.SerializeToElement(messages);var last=Array.FindLastIndex(json.EnumerateArray().ToArray(),m=>m.GetProperty("role").GetString()=="user");var step=json.EnumerateArray().Skip(last+1).Count(m=>m.GetProperty("role").GetString()=="tool");if(step>=calls.Length)return Task.FromResult(new AgentModelReply("无法准备，请核对。"));var call=calls[step];return Task.FromResult(new AgentModelReply("",new("c"+step,call.Name,JsonSerializer.Serialize(call.Args))));}
 }
 sealed class ContactBrain(string kind,ContactSnapshot contact):IAgentModel
 {
  public string CustomerResult="";
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   if(PreparedReceipt(messages))return Task.FromResult(new AgentModelReply("请核对联系人并确认卡片。"));var json=JsonSerializer.SerializeToElement(messages);var results=json.EnumerateArray().Where(m=>m.GetProperty("role").GetString()=="tool").ToArray();var current=Array.FindLastIndex(json.EnumerateArray().ToArray(),m=>m.GetProperty("role").GetString()=="user");var step=json.EnumerateArray().Skip(current+1).Count(m=>m.GetProperty("role").GetString()=="tool");
   AgentModelReply Call(string name,object args)=>new("",new("c"+step,name,JsonSerializer.Serialize(args)));
   if(step==0)return Task.FromResult(Call("search_customers",new{search="AGENT-C"}));if(step==1){CustomerResult=results.Last().GetProperty("content").GetString()!;return Task.FromResult(Call("search_products",new{search="AGENT-P"}));}
   var values=new Dictionary<string,object?>{{"customerCode","AGENT-C"},{"date",BusinessDate.Today},{"terms",""},{"discountReason",""},{"negotiatedGross",null},{"contact",new{id=contact.Id,name=contact.Name,phone=contact.Phone,email=contact.Email}},{"lines",new[]{new{productCode="AGENT-P",quantity=2,unitPrice=(decimal?)null,discountPercent=0,taxRate=0,deliveryDate=(DateOnly?)null}}}};if(kind=="quotation")values["validUntil"]=BusinessDate.Today.AddDays(30);return Task.FromResult(Call("prepare_"+kind,values));
  }
 }
 sealed class ContactUpdateBrain(Guid id):IAgentModel
 {
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken t){if(PreparedReceipt(messages))return Task.FromResult(new AgentModelReply("请确认联系人变更。"));var json=JsonSerializer.SerializeToElement(messages);var last=Array.FindLastIndex(json.EnumerateArray().ToArray(),m=>m.GetProperty("role").GetString()=="user");var step=json.EnumerateArray().Skip(last+1).Count(m=>m.GetProperty("role").GetString()=="tool");return Task.FromResult(new AgentModelReply("",new("c"+step,step==0?"search_orders":step==1?"get_order":"prepare_order_update",JsonSerializer.Serialize(step==0?(object)new{search="SO-",page=1}:step==1?new{id}:new{documentId=id,changes=new{contact=new{id=(Guid?)null,name="新订单联系人",phone="123",email=""}}}))));}
 }
}
