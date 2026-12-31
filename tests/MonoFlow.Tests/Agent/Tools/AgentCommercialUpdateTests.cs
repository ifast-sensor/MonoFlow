using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Commercial_inclusive_prices_are_created_updated_and_invalid_inputs_never_prepare()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);
  foreach(var kind in new[]{"quotation","order"})
  {
   var args=new Dictionary<string,object?>{["customerCode"]="AGENT-C",["date"]=BusinessDate.Today,["terms"]="",["discountReason"]="",["negotiatedGross"]=null,["lines"]=new[]{new{productCode="AGENT-P",quantity=3,unitPrice=(decimal?)null,grossUnitPrice=113,discountPercent=0,taxRate=13,deliveryDate=(DateOnly?)null}}};
   if(kind=="quotation")args["validUntil"]=BusinessDate.Today.AddDays(30);
   var creation=await PrepareSequence(f,("search_customers",new{search="AGENT-C"}),("search_products",new{search="AGENT-P"}),("prepare_"+kind,args));
   var preview=JsonSerializer.Deserialize<AgentQuotePreview>(creation.Proposal.PreviewJson)!;Assert.Equal(PricingCalculator.Inclusive,preview.PriceBasis);Assert.Equal(339m,preview.Totals.Gross);
   var id=await creation.Agent.ConfirmAsync(creation.Chat,creation.Proposal.Id,creation.Proposal.Hash);var doc=await CommercialGet(f,kind,id);
   Assert.Equal(113m,doc.Lines[0].GrossUnitPrice);Assert.Equal(100m,doc.Lines[0].UnitPrice);
   object Changes(decimal? net,decimal? rate)=>new{discountReason="客户确认含税价格",lines=new[]{new{id=doc.Lines[0].Id,productId=f.Product,quantity=3,unitPrice=net,grossUnitPrice=100,discountPercent=0,taxRate=rate,deliveryDate=(DateOnly?)null}}};
   var update=await PrepareSequence(f,("search_"+(kind=="order"?"orders":"quotations"),new{search=doc.Number,page=1}),("get_"+kind,new{id}),("prepare_"+kind+"_update",new{documentId=id,changes=Changes(null,13)}));
   var changed=JsonSerializer.Deserialize<CommercialUpdatePreview>(update.Proposal.PreviewJson)!;Assert.Equal(300m,changed.After.Totals.Gross);
   await update.Agent.ConfirmAsync(update.Chat,update.Proposal.Id,update.Proposal.Hash);doc=await CommercialGet(f,kind,id);
   Assert.Equal(100m,doc.Lines[0].GrossUnitPrice);Assert.Equal(300m,doc.Gross);
   foreach(var invalid in new[]{Changes(88.495575m,13),Changes(null,null)})
   {
    var brain=new CommercialUpdateBrain(doc,kind){Changes=invalid};var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();
    await agent.SendAsync(chat,Guid.NewGuid(),"核对含税价格");Assert.Empty((await agent.GetAsync(chat)).Proposals);Assert.NotNull(brain.Rejection);Assert.Equal(300m,(await CommercialGet(f,kind,id)).Gross);
   }
  }
 });
 static async Task<(SalesDocument Document,Guid User,AgentService Agent,CommercialUpdateBrain Model)> CommercialUpdateSetup(Fixture f,string kind)
 {
  var u=await GroupUser(f,"commercial-"+kind,[new("customer.view",DataScope.All),new("product.view",DataScope.All),new("product.price.read",DataScope.All),new(kind+".view",DataScope.Owner),new(kind+".write",DataScope.Owner),new(kind+".amount.read",DataScope.Owner),new(kind+".price.override",DataScope.Owner)]);
  var sales=new SalesService(new FixedUser(u.Id),f.Db);CommercialDraft d=kind=="quotation"?new QuoteDraft():new OrderDraft();d.CustomerId=f.Customer;d.Terms="原条款";d.NegotiatedGross=500.01m;d.DiscountReason="初始优惠";d.Lines=[new(){ProductId=f.Product,Quantity=3,UnitPrice=100,TaxRate=13,DeliveryDate=BusinessDate.Today.AddDays(7)},new(){ProductId=f.Product,Quantity=2,UnitPrice=100,TaxRate=13,DeliveryDate=BusinessDate.Today.AddDays(7)}];
  if(d is QuoteDraft q)await sales.SaveQuoteAsync(q,Guid.NewGuid());else await sales.SaveDirectOrderAsync((OrderDraft)d,Guid.NewGuid());var doc=kind=="quotation"?await sales.QuoteAsync(d.Id):await sales.OrderAsync(d.Id);var admin=new SalesService(new FixedUser(f.User),f.Db);if(kind=="quotation")await admin.ActAsync(new(doc.Id,doc.Version,Guid.NewGuid(),"批准初始优惠"),"review");else await admin.ReviewOrderAsync(new(doc.Id,doc.Version,Guid.NewGuid(),"批准初始优惠"));doc=kind=="quotation"?await sales.QuoteAsync(d.Id):await sales.OrderAsync(d.Id);var brain=new CommercialUpdateBrain(doc,kind);return(doc,u.Id,new(new FixedUser(u.Id),f.Db,new ProposalRequestModel(brain)),brain);
 }
 static Task<SalesDocument> CommercialGet(Fixture f,string kind,Guid id)=>kind=="quotation"?new SalesService(new FixedUser(f.User),f.Db).QuoteAsync(id):new SalesService(new FixedUser(f.User),f.Db).OrderAsync(id);
 [PostgreSqlFact]public Task Commercial_updates_preview_recompute_and_save_original_once_requiring_new_review()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);foreach(var kind in new[]{"quotation","order"}){var s=await CommercialUpdateSetup(f,kind);var c=await s.Agent.CreateAsync();await s.Agent.SendAsync(c,Guid.NewGuid(),"整单优惠改450.03并调整条款");var p=Assert.Single((await s.Agent.GetAsync(c)).Proposals);var preview=JsonSerializer.Deserialize<CommercialUpdatePreview>(p.PreviewJson)!;Assert.True(preview.Before.Reviewed);Assert.False(preview.After.Reviewed);Assert.Equal(450.03m,preview.After.Totals.Gross);Assert.Equal(450.03m,preview.After.Lines.Sum(l=>l.Gross));Assert.Equal(500.01m,(await CommercialGet(f,kind,s.Document.Id)).Gross);await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(c,p.Id,"bad"));var ids=await Task.WhenAll(s.Agent.ConfirmAsync(c,p.Id,p.Hash),s.Agent.ConfirmAsync(c,p.Id,p.Hash));Assert.All(ids,id=>Assert.Equal(s.Document.Id,id));var saved=await CommercialGet(f,kind,s.Document.Id);Assert.Equal(s.Document.Version+1,saved.Version);Assert.Equal(s.Document.Number,saved.Number);Assert.Equal(s.Document.VersionId,saved.VersionId);Assert.Equal(s.Document.OwnerId,saved.OwnerId);Assert.Equal(s.Document.Lines.Select(l=>l.Id),saved.Lines.Select(l=>l.Id));Assert.Equal(450.03m,saved.Gross);Assert.Null(saved.ReviewedBy);Assert.True(saved.NeedsReview);Assert.Equal("draft",saved.Status);var admin=new SalesService(new FixedUser(f.User),f.Db);await Assert.ThrowsAsync<RuleViolation>(()=>kind=="quotation"?admin.ActAsync(new(saved.Id,saved.Version,Guid.NewGuid()),"issue"):admin.ConfirmAsync(new(saved.Id,saved.Version,Guid.NewGuid())));Assert.Contains("prepare_"+kind+"_update",s.Model.Tools);}
 });
 [PostgreSqlFact]public Task Commercial_updates_reject_unread_stale_immutable_noop_and_invalid_pricing()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);foreach(var kind in new[]{"quotation","order"}){var s=await CommercialUpdateSetup(f,kind);foreach(var mode in new[]{"unread","guessed","caller-version"}){s.Model.Mode=mode;var c=await s.Agent.CreateAsync();await s.Agent.SendAsync(c,Guid.NewGuid(),"修改");Assert.Empty((await s.Agent.GetAsync(c)).Proposals);}s.Model.Mode="normal";
  object[] invalid=[new{},new{negotiatedGross=500.0100m},new{terms="原条款"},new{date=BusinessDate.Today},new{customerId=f.Customer},new{status="confirmed"},new{negotiatedGross=600},new{negotiatedGross=0},new{negotiatedGross=450.001m},new{discountReason=""},new{lines=Array.Empty<object>()},new{lines=new[]{new{id=(Guid?)Guid.NewGuid(),productId=f.Product,quantity=1,unitPrice=100,discountPercent=0,taxRate=13,deliveryDate=(DateOnly?)null}}},new{lines=new[]{new{id=(Guid?)s.Document.Lines[0].Id,productId=f.Product,quantity=0,unitPrice=100,discountPercent=0,taxRate=13,deliveryDate=(DateOnly?)null}}}];foreach(var change in invalid){s.Model.Changes=change;var c=await s.Agent.CreateAsync();await s.Agent.SendAsync(c,Guid.NewGuid(),"无效修改");var view=await s.Agent.GetAsync(c);AssertRejectedTurn(view,s.Model.Rejection);}Assert.Equal(s.Document.Version,(await CommercialGet(f,kind,s.Document.Id)).Version);}
 });
 [PostgreSqlFact]public Task Commercial_updates_explicit_line_replacement_and_customer_snapshot_are_preserved()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);foreach(var kind in new[]{"quotation","order"}){var s=await CommercialUpdateSetup(f,kind);var customer=await f.Workspace.CustomerAsync(f.Customer);customer.Name+="新";customer.Addresses[0].Line="新主数据地址";await f.Workspace.SaveCustomerAsync(customer);s.Model.Mode="products";s.Model.Changes=new{negotiatedGross=(decimal?)null,lines=new[]{new{id=(Guid?)s.Document.Lines[0].Id,productId=f.Product,quantity=4,unitPrice=100,discountPercent=0,taxRate=13,deliveryDate=(DateOnly?)null},new{id=(Guid?)null,productId=f.Product,quantity=1,unitPrice=100,discountPercent=0,taxRate=6,deliveryDate=(DateOnly?)null}}};var c=await s.Agent.CreateAsync();await s.Agent.SendAsync(c,Guid.NewGuid(),"修改首行并替换第二行，取消整单优惠");var p=Assert.Single((await s.Agent.GetAsync(c)).Proposals);await s.Agent.ConfirmAsync(c,p.Id,p.Hash);var saved=await CommercialGet(f,kind,s.Document.Id);Assert.Equal(s.Document.CustomerName,saved.CustomerName);Assert.Equal(s.Document.ShippingAddress,saved.ShippingAddress);Assert.Equal(s.Document.Lines[0].Id,saved.Lines[0].Id);Assert.DoesNotContain(saved.Lines,l=>l.Id==s.Document.Lines[1].Id);Assert.Equal(new decimal[]{4,1},saved.Lines.Select(l=>l.Quantity));Assert.Null(saved.NegotiatedGross);Assert.Equal(558m,saved.Gross);Assert.Equal("原条款",saved.Terms);}
 });
 [PostgreSqlFact]public Task Commercial_updates_actual_scope_price_grants_and_revocation_are_enforced()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);foreach(var kind in new[]{"quotation","order"}){var s=await CommercialUpdateSetup(f,kind);var role=(await f.Workspace.RolesAsync()).Single(r=>r.Name=="commercial-"+kind);role.Grants.RemoveAll(g=>g.Permission is "product.price.read"||g.Permission==kind+".price.override");await f.Workspace.SaveRoleAsync(role);s.Model.Changes=new{terms="仅条款"};var c=await s.Agent.CreateAsync();await s.Agent.SendAsync(c,Guid.NewGuid(),"仅改条款");var p=Assert.Single((await s.Agent.GetAsync(c)).Proposals);await s.Agent.ConfirmAsync(c,p.Id,p.Hash);Assert.Equal("仅条款",(await CommercialGet(f,kind,s.Document.Id)).Terms);
  s.Model.Changes=new{negotiatedGross=450.03m};c=await s.Agent.CreateAsync();await s.Agent.SendAsync(c,Guid.NewGuid(),"改价");Assert.Empty((await s.Agent.GetAsync(c)).Proposals);
  s.Model.Changes=new{terms="下一版"};c=await s.Agent.CreateAsync();await s.Agent.SendAsync(c,Guid.NewGuid(),"改条款");p=Assert.Single((await s.Agent.GetAsync(c)).Proposals);role=(await f.Workspace.RolesAsync()).Single(r=>r.Id==role.Id);role.Grants.RemoveAll(g=>g.Permission==kind+".amount.read");await f.Workspace.SaveRoleAsync(role);await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(c,p.Id,p.Hash));Assert.All((await s.Agent.GetAsync(c)).Turns,t=>{Assert.True(t.ContentRestricted);Assert.Empty(t.Answer);});Assert.Empty((await s.Agent.GetAsync(c)).Events);Assert.Equal("仅条款",(await CommercialGet(f,kind,s.Document.Id)).Terms);}
 });
 [PostgreSqlFact]public Task Commercial_updates_conflicts_cancel_and_expiry_do_not_write()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);foreach(var kind in new[]{"quotation","order"}){var s=await CommercialUpdateSetup(f,kind);foreach(var mode in new[]{"cancel","expire","customer-conflict"}){var c=await s.Agent.CreateAsync();await s.Agent.SendAsync(c,Guid.NewGuid(),"准备修改");var p=Assert.Single((await s.Agent.GetAsync(c)).Proposals);if(mode=="cancel")await s.Agent.CancelProposalAsync(c,p.Id);else if(mode=="expire")await f.Sql.ExecuteAsync("UPDATE agent_proposals SET expires_at=now()-interval '1 second' WHERE id=@Id",p);else{var customer=await f.Workspace.CustomerAsync(f.Customer);customer.Name+="新";await f.Workspace.SaveCustomerAsync(customer);}await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(c,p.Id,p.Hash));Assert.Equal(s.Document.Version,(await CommercialGet(f,kind,s.Document.Id)).Version);}}
 });
 [PostgreSqlFact]public Task Commercial_updates_group_executor_and_quote_source_drafts_preserve_history()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await CommercialUpdateSetup(f,"quotation");var observer=await GroupUser(f,"commercial-observer",[new("quotation.view",DataScope.All),new("quotation.amount.read",DataScope.All),new("customer.view",DataScope.All),new("product.view",DataScope.All)]);var request=new AgentService(new FixedUser(observer.Id),f.Db,new ProposalRequestModel(s.Model));await s.Agent.SetPreferenceAsync("direct");var group=await request.CreateGroupAsync(new(Guid.NewGuid(),"共同核对报价",[s.User]));s.Model.Changes=new{terms="群聊确认条款"};await request.SendAsync(group,Guid.NewGuid(),"请销售更新条款",executorUserId:s.User);var p=Assert.Single((await request.GetAsync(group)).Proposals);await Assert.ThrowsAsync<RuleViolation>(()=>request.ConfirmAsync(group,p.Id,p.Hash));await s.Agent.ConfirmAsync(group,p.Id,p.Hash);var saved=await CommercialGet(f,"quotation",s.Document.Id);Assert.Equal(s.User,saved.OwnerId);Assert.Equal("群聊确认条款",saved.Terms);
  var sales=new SalesService(new FixedUser(f.User),f.Db);await sales.ActAsync(new(saved.Id,saved.Version,Guid.NewGuid(),"复核通过"),"review");saved=await sales.QuoteAsync(saved.Id);await sales.ActAsync(new(saved.Id,saved.Version,Guid.NewGuid()),"issue");saved=await sales.QuoteAsync(saved.Id);await sales.ActAsync(new(saved.Id,saved.Version,Guid.NewGuid(),"客户同意"),"accept");saved=await sales.QuoteAsync(saved.Id);var id=await sales.ConvertAsync(new(saved.Id,saved.Version,Guid.NewGuid(),BusinessDate.Today,BusinessDate.Today.AddDays(7)));var order=await sales.OrderAsync(id);var brain=new CommercialUpdateBrain(order,"order");var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var c=await agent.CreateAsync();await agent.SendAsync(c,Guid.NewGuid(),"修改成交金额");var update=Assert.Single((await agent.GetAsync(c)).Proposals);await agent.ConfirmAsync(c,update.Id,update.Hash);var changed=await sales.OrderAsync(id);Assert.Equal(450.03m,changed.Gross);Assert.Equal(order.SourceVersionId,changed.SourceVersionId);Assert.Equal(order.Lines.Select(l=>l.SourceLineId),changed.Lines.Select(l=>l.SourceLineId));Assert.Equal(saved.Gross,(await sales.QuoteAsync(saved.Id)).Gross);Assert.True(changed.NeedsReview);await sales.ReviewOrderAsync(new(id,changed.Version,Guid.NewGuid(),"复核修改金额"));changed=await sales.OrderAsync(id);await sales.ConfirmAsync(new(id,changed.Version,Guid.NewGuid()));c=await agent.CreateAsync();brain.Changes=new{terms="确认后不能修改"};await agent.SendAsync(c,Guid.NewGuid(),"改条款");Assert.Empty((await agent.GetAsync(c)).Proposals);
 });
 [PostgreSqlFact]public Task Draft_order_adjustment_fact_allows_line_expansion_and_order_source_shipment_keeps_free_lines()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await CommercialUpdateSetup(f,"order");
  // 草稿订单的事实必须直接说明可改成交内容，不能只给已确认订单的 lineChanges 限制。
  var fact=new OperationSequenceBrain(("search_orders",new{search=s.Document.Number,page=1}),("get_order",new{id=s.Document.Id}));
  var factAgent=new AgentService(new FixedUser(s.User),f.Db,new ProposalRequestModel(fact));var factChat=await factAgent.CreateAsync();await factAgent.SendAsync(factChat,Guid.NewGuid(),"核对草稿订单可修改范围");
  using(var receipt=JsonDocument.Parse(JsonDocument.Parse(fact.Feedback).RootElement.GetProperty("content").GetString()!)){var adjustment=receipt.RootElement.GetProperty("detail").GetProperty("adjustment");Assert.True(adjustment.GetProperty("allowed").GetBoolean());Assert.Equal("draft",adjustment.GetProperty("mode").GetString());Assert.Contains(adjustment.GetProperty("fields").EnumerateArray(),x=>x.GetString()=="lines");Assert.False(adjustment.GetProperty("reasonRequired").GetBoolean());}
  object Line(string description,string group,decimal price)=>new{id=(Guid?)null,productId=f.Product,quantity=1m,unitPrice=price,discountPercent=0m,taxRate=0m,deliveryDate=(DateOnly?)null,description,groupName=group};
  var lines=new[]{Line("主机","设备",65000m)}.Concat(Enumerable.Range(1,10).Select(i=>Line("随机配件 "+i,"随机配件",0m))).ToArray();
  s.Model.Mode="products";s.Model.Changes=new{negotiatedGross=(decimal?)null,discountReason="随机配件随主机免费提供",lines};
  var chat=await s.Agent.CreateAsync();await s.Agent.SendAsync(chat,Guid.NewGuid(),"按清单改成 1 台主机加 10 项免费配件，同一订单整批发货");
  var proposal=Assert.Single((await s.Agent.GetAsync(chat)).Proposals);var preview=JsonSerializer.Deserialize<CommercialUpdatePreview>(proposal.PreviewJson)!;
  Assert.Equal(11,preview.After.Lines.Count);Assert.Equal(65000m,preview.After.Totals.Gross);
  await s.Agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  var sales=new SalesService(new FixedUser(f.User),f.Db);var saved=await sales.OrderAsync(s.Document.Id);
  Assert.Equal(11,saved.Lines.Count);Assert.Equal(65000m,saved.Gross);Assert.Equal(10,saved.Lines.Count(l=>l.UnitPrice==0m));
  await sales.ReviewOrderAsync(new(saved.Id,saved.Version,Guid.NewGuid(),"核对扩容清单"));saved=await sales.OrderAsync(saved.Id);await sales.ConfirmAsync(new(saved.Id,saved.Version,Guid.NewGuid()));
  var shipUser=await GroupUser(f,"draft-expand-ship",[new("order.view",DataScope.Delivery),new("shipment.view",DataScope.Delivery),new("shipment.write",DataScope.Delivery)]);
  saved=await sales.OrderAsync(saved.Id);await new ShipmentService(new FixedUser(f.User),f.Db).AssignAsync(new(saved.Id,saved.Version,Guid.NewGuid(),[shipUser.Id],"安排整批交付"));saved=await sales.OrderAsync(saved.Id);
  var shipAgent=new AgentService(new FixedUser(shipUser.Id),f.Db,new ProposalRequestModel(new ExpandedShipmentBrain(saved)));chat=await shipAgent.CreateAsync();await shipAgent.SendAsync(chat,Guid.NewGuid(),"按订单 11 行准备整批发货");
  var shipProposal=Assert.Single((await shipAgent.GetAsync(chat)).Proposals);var shipPreview=JsonSerializer.Deserialize<AgentShipmentPreview>(shipProposal.PreviewJson)!;Assert.Equal(11,shipPreview.Lines.Count);Assert.All(shipPreview.Lines,l=>Assert.NotNull(l.OrderItemId));
  var shipmentId=await shipAgent.ConfirmAsync(chat,shipProposal.Id,shipProposal.Hash);var shipment=await new ShipmentService(new FixedUser(shipUser.Id),f.Db).GetAsync(shipmentId);
  Assert.Equal(11,shipment.Lines.Count);Assert.All(shipment.Lines,l=>Assert.NotNull(l.OrderItemId));
 });
 sealed class ExpandedShipmentBrain(SalesDocument order):IAgentModel
 {
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   if(RejectedReceiptStatus(messages) is not null)return Task.FromResult(new AgentModelReply("工具拒绝操作，未保存业务，请核对原因。"));
   if(PreparedReceipt(messages))return Task.FromResult(new AgentModelReply("已核对确认卡，尚未保存。"));
   var list=JsonSerializer.SerializeToElement(messages).EnumerateArray().ToArray();var start=Array.FindLastIndex(list,m=>m.GetProperty("role").GetString()=="user");var step=list.Skip(start+1).Count(m=>m.GetProperty("role").GetString()=="tool");
   AgentModelReply Call(string name,object args)=>new("",new("expand-ship-"+step,name,JsonSerializer.Serialize(args)));
   if(step==0)return Task.FromResult(Call("search_orders",new{search=order.Number,page=1}));
   if(step==1)return Task.FromResult(Call("get_order",new{id=order.Id}));
   return Task.FromResult(Call("prepare_shipment",new{orderId=order.Id,date=BusinessDate.Today,plannedDate=BusinessDate.Today.AddDays(1),lines=order.Lines.Select(l=>new{orderItemId=l.Id,quantity=1m}).ToArray()}));
  }
 }
 sealed class CommercialUpdateBrain(SalesDocument document,string kind):IAgentModel
 {
  public string? Rejection;public string? Reason;public string? Basis;public string Mode="normal";public string[] Tools=[];public object Changes=new{terms="新条款：款到安排交付",discountReason="客户议价",negotiatedGross=450.03m};
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   // 记录按需加载后每次请求中实际可用的定义。
   Tools=tools.Select(t=>t.Name).ToArray();
   Rejection=RejectedReceiptStatus(messages);if(Rejection is not null)return Task.FromResult(new AgentModelReply("工具拒绝操作，未保存业务，请核对原因。"));
   if(PreparedReceipt(messages))return Task.FromResult(new AgentModelReply("已核对工具结果，请确认卡片，尚未保存。"));
   var list=JsonSerializer.SerializeToElement(messages).EnumerateArray().ToArray();var start=Array.FindLastIndex(list,m=>m.GetProperty("role").GetString()=="user");var replies=list.Skip(start+1).Where(m=>m.GetProperty("role").GetString()=="tool").ToArray();var step=replies.Length;AgentModelReply Call(string name,object args)=>new("",new("commercial-"+step,name,JsonSerializer.Serialize(args)));if(step==0)return Task.FromResult(Call("search_"+(kind=="quotation"?"quotations":"orders"),new{search=document.Number,page=1}));if(step==1&&Mode!="unread")return Task.FromResult(Call("get_"+kind,new{id=document.Id}));if(step==2&&Mode=="products")return Task.FromResult(Call("search_products",new{search="AGENT-P"}));return Task.FromResult(Call("prepare_"+kind+"_update",Mode=="caller-version"?(object)new{documentId=document.Id,version=999,changes=Changes}:Basis is not null?new{documentId=document.Id,changes=Changes,reason=Reason,basis=Basis}:Reason is not null?new{documentId=document.Id,changes=Changes,reason=Reason}:(object)new{documentId=Mode=="guessed"?Guid.NewGuid():document.Id,changes=Changes}));
  }
 }
}
