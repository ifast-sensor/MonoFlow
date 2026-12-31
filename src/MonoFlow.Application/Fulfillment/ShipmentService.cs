using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class ShipmentService(ICurrentUser current,IUnitOfWork database)
{
 public static ShipmentDraft Draft(Shipment s)=>new(){OverageReason=s.OverageReason,Title=string.IsNullOrEmpty(s.Title)?null:s.Title,SourceKind=s.SourceKind,LoanId=s.LoanId,CustomerId=s.CustomerId,OwnerId=s.OwnerId,Purpose=s.Purpose,RecipientContactId=s.RecipientContactId,ShippingAddressId=s.ShippingAddressId,Id=s.Id,OrderId=s.OrderId,Version=s.Version,Date=s.Date,PlannedDate=s.PlannedDate,Recipient=s.Recipient,Phone=s.Phone,Address=s.Address,AddressReason=s.AddressReason,Carrier=s.Carrier,TrackingNo=s.TrackingNo,Lines=s.Lines.Select(l=>new ShipmentLineDraft{Id=l.Id,OrderId=l.OrderId,OrderItemId=l.OrderItemId,LoanItemId=l.LoanItemId,ProductId=l.ProductId,SpecificationId=l.SpecificationId,CustomSpecifications=s.SourceKind=="direct"?LineSpecification.Read(l.SpecificationJson).CustomSpecifications:null,Quantity=l.Quantity,Serials=l.Serials.Select(x=>x.Serial).ToList()}).ToList()};

 internal Task<ShipmentDraft> EditableDraftAsync(Guid id)=>run.Query(async(db,actor)=>
 {
  var record=await Load(db,actor,id);
  RequireAccess(actor,record,"shipment.write");
  return Draft(record);
 });
 private readonly BusinessExecutor run=new(current,database);
 private static async Task<SalesDocument> Order(IWorkspace db,Actor a,Guid id,string? permission=null)
 {var o=await db.OrderAsync(a.CompanyId,id,false)??throw new RuleViolation("订单不存在或不可访问。");ResourceAuthorization.For("order",o.Access).Require(a,"order.view");if(permission is not null)ResourceAuthorization.For("order",o.Access).Require(a,permission);return o;}
 internal static async Task<Shipment> Load(IWorkspace db,Actor a,Guid id)
 {var s=await db.ShipmentAsync(a.CompanyId,id)??throw new RuleViolation("发货单不存在或不可访问。");RequireAccess(a,s);return s;}
 public Task<PageResult<SalesDocument>> SourcesAsync(ListQuery q,Guid? customer=null)=>run.Query((db,a)=>{a.Require("order.view");a.Require("shipment.write");a.Require("shipment.view");q.Validate();return db.DeliverySourcesAsync(a,q,customer);});
 public Task<SalesDocument> SourceAsync(Guid id)=>run.Query(async(db,a)=>{var o=await Order(db,a,id);ResourceAuthorization.ForShipmentSource("order",o.Access).Require(a,"shipment.write");return o;});
 public Task<SalesDocument> ProgressAsync(Guid id)=>run.Query((db,a)=>Order(db,a,id));
 public Task<Shipment> GetAsync(Guid id)=>run.Query(async(db,a)=>
 {
  var s=await Load(db,a,id);
  // Resolve display-only fallback on the detail read, not on every fulfillment validation.
  var title=!string.IsNullOrWhiteSpace(s.Title)?s.Title:s.OrderId is {} order?await db.ShipmentSourceTitleAsync(a.CompanyId,"order",order)
   :s.LoanId is {} loan?await db.ShipmentSourceTitleAsync(a.CompanyId,"loan",loan)
   :SalesTitles.Create(s.CustomerName,s.Lines.Where(l=>l.Effective>0).Select(l=>new SalesLine{ProductName=l.ProductName,Position=l.Position,Kind=ProductKinds.Goods}));
  s.BusinessTitle=s.FormatBusinessTitle(title);return s;
 });
 public Task<PageResult<Shipment>> PageAsync(ShipmentQuery q)=>run.Query((db,a)=>{a.Require("shipment.view");q.Validate();return db.ShipmentPageAsync([a],q);});
 public Task<IReadOnlyList<ShipmentCorrection>> CorrectionsAsync(Guid id)=>run.Query(async(db,a)=>{await Load(db,a,id);return await db.ShipmentCorrectionsAsync(a.CompanyId,id);});
 public Task<(bool Required,bool Signed)> ReleaseAsync(Guid? order)=>run.Query(async(db,a)=>{if(order is Guid id)await Order(db,a,id);else a.Require("shipment.view");return ((await db.FulfillmentPolicyAsync(a.CompanyId)).RequireSignedContract,order is Guid oid&&await db.HasEffectiveSignedContractAsync(a.CompanyId,oid));});
 internal static async Task<bool> AllOrdersSigned(IWorkspace db,Guid company,Guid[] orders)
 {
  foreach(var order in orders)if(!await db.HasEffectiveSignedContractAsync(company,order))return false;
  return orders.Length>0;
 }
 public Task<Guid> SaveAsync(ShipmentDraft input,Guid key)=>run.Write((db,a)=>SaveWithinAsync(db,a,input,key));
 internal static async Task<Guid> SaveWithinAsync(IWorkspace db,Actor a,ShipmentDraft input,Guid key)
 {
  a.Require("shipment.write");var initial=await db.ShipmentAsync(a.CompanyId,input.Id);if(initial is not null)RequireAccess(a,initial,"shipment.write");
  await LockShipmentSourcesAsync(db,a.CompanyId,initial,input);
  var old=await db.ShipmentAsync(a.CompanyId,input.Id);
  return await BusinessExecutor.Once(db,a,"shipment.save",key,input,async()=>
  {
   if(old is not null){RequireAccess(a,old,"shipment.write");await DocumentFlowService.EnsureEditableWithinAsync(db,a,new("shipment",old.Id));}
   var source=await ResolveSourceAsync(db,a,input,old);ValidateDraft(input,source,old);
   await ResolveLinesAsync(db,a,input,source,old);await ValidateContactSources(db,a,input,source,old);
   await db.SaveShipmentAsync(a,input,source.Shipment,old);await DocumentFlowService.InitializeWithinAsync(db,a,new("shipment",input.Id));return input.Id;
  });
 }
 private static Task ValidateContactSources(IWorkspace db,Actor a,ShipmentDraft input,Source source,Shipment? old)=>DocumentContactService.ValidateShipping(db,a,source.Shipment.CustomerId,input.RecipientContactId,input.ShippingAddressId,old?.RecipientContactId??source.Order?.RecipientContactId,old?.ShippingAddressId??source.Order?.ShippingAddressId);
 private static void ValidateDraft(ShipmentDraft input,Source source,Shipment? old)
 {
  if(input.Title is not null){Rules.Length(input.Title,120,label:"业务标题");if(input.Title.Any(char.IsControl))throw new RuleViolation("标题不能包含换行或控制字符。");}
  if(input.Id==Guid.Empty)throw new RuleViolation("单据标识无效。");
  if(old is null){if(input.Version!=0)throw new RuleViolation("发货单不存在。");BusinessExecutor.NumberingDate(input.Date);}
  else{BusinessExecutor.Version(old.Version,input.Version);BusinessExecutor.State(old.Status,"draft");if(input.Date!=old.Date)throw new RuleViolation("已保存的单据日期不能修改。");}
  var problems=new List<string>();Rules.Required(input.Recipient,"收货人",80,problems);Rules.Required(input.Address,"收货地址",500,problems);Rules.Length(input.Phone,50,problems);Rules.Length(input.Carrier,100,problems);Rules.Length(input.TrackingNo,100,problems);Rules.Length(input.AddressReason,1000,problems);Rules.Length(input.OverageReason,1000,problems);
  static bool Adjusted(string? baseline,string? value)=>!string.IsNullOrWhiteSpace(baseline)&&baseline!=value;
  var moved=old is not null&&(Adjusted(old.Recipient,input.Recipient)||Adjusted(old.Phone,input.Phone)||Adjusted(old.Address,input.Address)||input.RecipientContactId!=old.RecipientContactId||input.ShippingAddressId!=old.ShippingAddressId);
  var priorOrders=old?.OrderIds()??[];
  moved|=source.Orders?.Values.Any(o=>!priorOrders.Contains(o.Id)&&(Adjusted(o.Recipient,input.Recipient)||Adjusted(o.Phone,input.Phone)||Adjusted(o.ShippingAddress,input.Address)))==true;
  if(moved)Rules.Required(input.AddressReason,"收货资料调整原因",1000,problems);
  if(input.PlannedDate<input.Date)problems.Add("计划发货日期不能早于单据日期。");
  if(problems.Count>0)throw new RuleViolation(string.Join("",problems));
 }
 private static void ValidateQuantities(IReadOnlyDictionary<Guid,decimal> input,IReadOnlyDictionary<Guid,decimal> available)
 {
  if(input.Count is <1 or >100)throw new RuleViolation("请填写 1～100 行本次数量。");foreach(var x in input){if(!available.TryGetValue(x.Key,out var left)||x.Value<=0||x.Value!=decimal.Truncate(x.Value)||x.Value>left)throw new RuleViolation("本次数量须为正整数且不能超过最新剩余数量，请刷新后核对。");}
 }
 public Task<Guid> ActAsync(ShipmentAction cmd,string action)=>run.Write((db,a)=>ActWithinAsync(db,a,cmd,action));
 internal static async Task<Guid> ActWithinAsync(IWorkspace db,Actor a,ShipmentAction cmd,string action)
 {
  var initial=await Load(db,a,cmd.Id);await LockShipmentSourcesAsync(db,a.CompanyId,initial);var s=await Load(db,a,cmd.Id);var permission=action switch{"post"=>"shipment.confirm","receive"=>"shipment.receive","cancel"=>"shipment.write",_=>throw new RuleViolation("未知操作。")};ResourceAuthorization.For(s).Require(a,permission);
  return await BusinessExecutor.Once(db,a,"shipment."+action,cmd.Key,cmd,async()=>
  {
   BusinessExecutor.Version(s.Version,cmd.Version);
   var flow=await DocumentFlowService.ValidateActionWithinAsync(db,a,new("shipment",s.Id),action,cmd.FlowTransition);
   // 已全部冲正的来源不参与签收，状态校验与流程同步使用同一组订单。
   var affected=action=="receive"
    ?s.Lines.Where(l=>l.Effective>0).Select(l=>l.OrderId).OfType<Guid>().Distinct().Order().ToArray()
    :s.OrderIds();
   if(action is "receive" or "cancel")
    foreach(var id in affected)BusinessExecutor.State((await Order(db,a,id)).Status,"confirmed");
   IReadOnlyList<ShipmentOverageLine> overages=[];
   switch(action)
   {
    case "post":
     BusinessExecutor.State(s.Status,"draft");if(cmd.Date>BusinessDate.Today||cmd.Date<s.Date)throw new RuleViolation("实际发货日期须在单据日期与今天之间。");
     if((await db.FulfillmentPolicyAsync(a.CompanyId)).RequireSignedContract&&s.Purpose=="sale"&&!s.AdvanceApproved&&!await AllOrdersSigned(db,a.CompanyId,s.OrderIds()))throw new RuleViolation("当前策略要求合同签署后才能确认发货。");
     var source=await ResolveSourceAsync(db,a,Draft(s),s,null);await ResolveLinesAsync(db,a,Draft(s),source,s);
     if(source.Orders is not null){overages=OverageLines(s,source.Orders);if(!OverageCovered(s,overages))throw new RuleViolation("本批超过订单剩余量或含随货附加行，请先按最新数量批准超发。");}
     foreach(var l in s.Lines){var p=await db.ProductAsync(a.CompanyId,l.ProductId,false);if(p is null||p.FulfillmentBlocked)throw new RuleViolation($"型号 {l.ProductCode} 已停止履约。");}break;
    case "receive":BusinessExecutor.State(s.Status,"posted");if(s.Lines.Sum(l=>l.Effective)<=0)throw new RuleViolation("该发货单已全部冲正，不能签收。");if(cmd.Date>BusinessDate.Today||cmd.Date<s.ShippedDate)throw new RuleViolation("签收日期须在发货日期与今天之间。");Rules.Required(cmd.Note,"签收人",80);if(cmd.AttachmentId is Guid receipt)await AttachmentService.ReceiptFile(db,a,s,receipt);break;
    case "cancel":BusinessExecutor.State(s.Status,"draft");Rules.Required(cmd.Note,"取消原因",1000);break;
   }
   await db.ShipmentActionAsync(a,s,action,cmd,overages);
   await DocumentFlowService.CompleteActionWithinAsync(db,a,flow,cmd.Note);
   foreach(var orderId in affected)await DocumentFlowService.SynchronizeOrderWithinAsync(db,a,orderId);
   return s.Id;
  });
 }
 public Task<Guid> CorrectAsync(ShipmentCorrectionInput cmd)=>run.Write((db,a)=>CorrectWithinAsync(db,a,cmd));
 internal static async Task<Guid> CorrectWithinAsync(IWorkspace db,Actor a,ShipmentCorrectionInput cmd)
 {
  var initial=await Load(db,a,cmd.Id);await LockShipmentSourcesAsync(db,a.CompanyId,initial);var s=await Load(db,a,cmd.Id);ResourceAuthorization.For(s).Require(a,"shipment.correct");
  return await BusinessExecutor.Once(db,a,"shipment.correct",cmd.Key,new{cmd.Id,cmd.Version,cmd.Reason,cmd.NotActuallyShipped,Quantities=cmd.Quantities.OrderBy(x=>x.Key)},async()=>
  {
   BusinessExecutor.Version(s.Version,cmd.Version);BusinessExecutor.State(s.Status,"posted");var flow=await DocumentFlowService.ValidateActionWithinAsync(db,a,new("shipment",s.Id),"correct",cmd.FlowTransition);var affected=s.Lines.Where(l=>cmd.Quantities.ContainsKey(l.Id)).Select(l=>l.OrderId).OfType<Guid>().Distinct().ToArray();foreach(var id in affected)BusinessExecutor.State((await Order(db,a,id)).Status,"confirmed");if(!cmd.NotActuallyShipped)throw new RuleViolation("冲正仅用于未实际发出的误确认，请确认事实。");Rules.Required(cmd.Reason,"冲正原因",1000);var returned=await db.ReturnedQuantitiesAsync(a.CompanyId,s.Id);ValidateQuantities(cmd.Quantities,s.Lines.ToDictionary(l=>l.Id,l=>l.Effective-returned.GetValueOrDefault(l.Id)));await db.CorrectShipmentAsync(a,s,cmd);await DocumentFlowService.CompleteActionWithinAsync(db,a,flow,cmd.Reason);foreach(var orderId in affected)await DocumentFlowService.SynchronizeOrderWithinAsync(db,a,orderId);return s.Id;
  });
 }
 public Task<Guid> AssignAsync(DeliveryAssignment cmd)=>run.Write((db,a)=>AssignWithinAsync(db,a,cmd));
 internal static async Task<Guid> AssignWithinAsync(IWorkspace db,Actor a,DeliveryAssignment cmd)
 {
  await db.LockOrderAsync(a.CompanyId,cmd.OrderId);var o=await Order(db,a,cmd.OrderId);ResourceAuthorization.For("order",o.Access).Require(a,"document.share");
  return await BusinessExecutor.Once(db,a,"order.delivery.assign",cmd.Key,new{cmd.OrderId,cmd.Version,Users=cmd.Users.Order(),cmd.Reason},async()=>
  {
   BusinessExecutor.Version(o.Version,cmd.Version);BusinessExecutor.State(o.Status,"draft","confirmed");Rules.Required(cmd.Reason,"指派说明",1000);if(cmd.Users.Length>50||cmd.Users.Distinct().Count()!=cmd.Users.Length)throw new RuleViolation("交付经办人不能重复且最多 50 人。");var people=await db.PeopleAsync(a.CompanyId,cmd.Users);if(people.Count!=cmd.Users.Length||people.Any(p=>!p.Active))throw new RuleViolation("交付经办人须为本公司启用账号。");await db.AssignDeliveryAsync(a,o,cmd);return o.Id;
  });
 }
 public Task<IReadOnlyList<PersonOption>> AssignedPeopleAsync(Guid order)=>run.Query(async(db,a)=>{var o=await Order(db,a,order);ResourceAuthorization.For("order",o.Access).Require(a,"document.share");return await db.PeopleAsync(a.CompanyId,o.DeliveryUsers.ToArray());});
 public Task<PageResult<PersonOption>> PeopleAsync(Guid order,ListQuery q)=>run.Query(async(db,a)=>{var o=await Order(db,a,order);ResourceAuthorization.For("order",o.Access).Require(a,"document.share");q.Validate();return await db.PeoplePageAsync(a.CompanyId,q);});
 public Task<FulfillmentPolicy> PolicyAsync()=>run.Query((db,a)=>{a.Require("system.delivery");return db.FulfillmentPolicyAsync(a.CompanyId);});
 public Task<Guid> SavePolicyAsync(FulfillmentPolicy policy,Guid key)=>run.Write((db,a)=>{a.Require("system.delivery");return BusinessExecutor.Once(db,a,"system.delivery",key,policy,async()=>{await db.SaveFulfillmentPolicyAsync(a,policy);return a.CompanyId;});});
}
