using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed record OrderExceptionCommand(Guid Id,long Version,Guid Key,string Reason,bool Checked=false,Guid? EvidenceId=null){public string? FlowTransition{get;init;}}
public sealed record QuantityTermination(Guid OrderId,long Version,Guid Key,string Reason,Dictionary<Guid,decimal> Quantities){public string? FlowTransition{get;init;}}
public sealed record ActualReturn(Guid ShipmentId,long Version,Guid Key,DateOnly Date,string Reason,Dictionary<Guid,decimal> Quantities){public string? FlowTransition{get;init;}}
public sealed class FulfillmentRecord{public Guid Id{get;set;}public string Kind{get;set;}="";public string Reason{get;set;}="";public DateTimeOffset CreatedAt{get;set;}public string Actor{get;set;}="";public string Details{get;set;}="";}
public partial interface IWorkspace
{
 Task<IReadOnlyList<FulfillmentRecord>> FulfillmentRecordsAsync(Guid company,Guid order);
 Task<Guid?> ReplacementOrderAsync(Guid company,Guid order);
 Task RecordReplacementAsync(Actor actor,Guid oldOrder,Guid newOrder,string reason);
 Task TerminateQuantityAsync(Actor actor,SalesDocument order,QuantityTermination command);
 Task ReopenOrderAsync(Actor actor,SalesDocument order,OrderExceptionCommand command);
 Task TerminateContractAsync(Actor actor,Contract contract,OrderExceptionCommand command);
 Task<Dictionary<Guid,decimal>> ReturnedQuantitiesAsync(Guid company,Guid shipment);
 Task ReturnShipmentAsync(Actor actor,Shipment shipment,ActualReturn command);
}
public sealed class FulfillmentExceptionService(ICurrentUser current,IUnitOfWork database)
{
 readonly BusinessExecutor run=new(current,database);
 public Task<Dictionary<Guid,decimal>> ReturnAvailableAsync(Guid shipment)=>run.Query(async(db,a)=>{var s=await ShipmentService.Load(db,a,shipment);ResourceAuthorization.For(s).Require(a,"shipment.return");var returned=await db.ReturnedQuantitiesAsync(a.CompanyId,s.Id);return s.Lines.ToDictionary(l=>l.Id,l=>l.Effective-returned.GetValueOrDefault(l.Id));});
 public Task<IReadOnlyList<FulfillmentRecord>> HistoryAsync(Guid order)=>run.Query(async(db,a)=>{var o=await SalesService.Load(db,a,order,true);ResourceAuthorization.For("order",o.Access).Require(a,"order.amount.read");return await db.FulfillmentRecordsAsync(a.CompanyId,order);});
 public Task<Guid> ReplaceAsync(OrderExceptionCommand c)=>run.Write((db,a)=>ReplaceWithinAsync(db,a,c));
 internal static async Task<Guid> ReplaceWithinAsync(IWorkspace db,Actor a,OrderExceptionCommand c)
 {
  await db.LockOrderAsync(a.CompanyId,c.Id);var o=await SalesService.Load(db,a,c.Id,true);ResourceAuthorization.For("order",o.Access).Require(a,"order.replace","order.amount.read");
  return await BusinessExecutor.Once(db,a,"order.replace",c.Key,c,async()=>{
   BusinessExecutor.Version(o.Version,c.Version);BusinessExecutor.State(o.Status,"confirmed","cancelled");var flow=await DocumentFlowService.ValidateActionWithinAsync(db,a,new("order",o.Id),"replace",c.FlowTransition);var reason=Rules.Required(c.Reason,"替代原因",1000);if(await db.ReplacementOrderAsync(a.CompanyId,o.Id) is not null)throw new RuleViolation("该订单已有替代订单。");
   if(o.Status=="confirmed"){ResourceAuthorization.For("order",o.Access).Require(a,"order.cancel");var blockers=(await db.OrderEndChecksAsync(a.CompanyId,o.Id)).Blockers(o,"cancel");if(blockers.Count>0)throw new RuleViolation(string.Join(" ",blockers));await db.EndOrderAsync(a,o,new(o.Id,o.Version,c.Key,reason),"cancelled");}
   var draft=(OrderDraft)SalesService.Draft(o,"order");draft.Id=Guid.NewGuid();draft.Version=0;draft.Date=BusinessDate.Today;draft.Lines.ForEach(l=>l.Id=Guid.NewGuid());
   var id=await SalesService.SaveOrderWithinAsync(db,a,draft,c.Key);await db.RecordReplacementAsync(a,o.Id,id,reason);await DocumentFlowService.CompleteActionWithinAsync(db,a,flow,reason);return id;
  });
 }
 public Task<Guid> TerminateAsync(QuantityTermination c)=>run.Write((db,a)=>TerminateWithinAsync(db,a,c));
 internal static async Task<Guid> TerminateWithinAsync(IWorkspace db,Actor a,QuantityTermination c)
 {
  await db.LockOrderAsync(a.CompanyId,c.OrderId);var o=await SalesService.Load(db,a,c.OrderId,true);ResourceAuthorization.For("order",o.Access).Require(a,"order.terminate","order.amount.read");
  return await BusinessExecutor.Once(db,a,"order.terminate",c.Key,new{c.OrderId,c.Version,c.Reason,Quantities=c.Quantities.OrderBy(x=>x.Key)},async()=>{
   BusinessExecutor.Version(o.Version,c.Version);BusinessExecutor.State(o.Status,"confirmed");var flow=await DocumentFlowService.ValidateActionWithinAsync(db,a,new("order",o.Id),"terminate",c.FlowTransition);Rules.Required(c.Reason,"终止原因",1000);var checks=await db.OrderEndChecksAsync(a.CompanyId,o.Id);
   if(checks.DraftShipments>0||checks.ActiveContracts>0)throw new RuleViolation("请先处理待发货单和有效合同，再终止剩余交付。");
   Validate(c.Quantities,o.Lines.ToDictionary(l=>l.Id,l=>l.RemainingQuantity),o.Lines.ToDictionary(l=>l.Id,l=>l.Unit));await db.TerminateQuantityAsync(a,o,c);await DocumentFlowService.CompleteActionWithinAsync(db,a,flow,c.Reason);await DocumentFlowService.SynchronizeOrderWithinAsync(db,a,o.Id);return o.Id;
  });
 }
 public Task<Guid> ReopenAsync(OrderExceptionCommand c)=>run.Write((db,a)=>ReopenWithinAsync(db,a,c));
 internal static async Task<Guid> ReopenWithinAsync(IWorkspace db,Actor a,OrderExceptionCommand c)
 {
  await db.LockOrderAsync(a.CompanyId,c.Id);var o=await SalesService.Load(db,a,c.Id,true);ResourceAuthorization.For("order",o.Access).Require(a,"order.reopen","order.amount.read");
  return await BusinessExecutor.Once(db,a,"order.reopen",c.Key,c,async()=>{BusinessExecutor.Version(o.Version,c.Version);BusinessExecutor.State(o.Status,"closed");var flow=await DocumentFlowService.ValidateActionWithinAsync(db,a,new("order",o.Id),"reopen",c.FlowTransition);Rules.Required(c.Reason,"纠错原因",1000);if(!c.Checked)throw new RuleViolation("请核对关闭后纠错对合同、签收与线下事项的影响。");await db.ReopenOrderAsync(a,o,c);await DocumentFlowService.CompleteActionWithinAsync(db,a,flow,c.Reason);return o.Id;});
 }
 public Task<Guid> TerminateContractAsync(OrderExceptionCommand c)=>run.Write((db,a)=>TerminateContractWithinAsync(db,a,c));
 internal static async Task<Guid> TerminateContractWithinAsync(IWorkspace db,Actor a,OrderExceptionCommand c)
 {
  var initial=await ContractService.Load(db,a,c.Id);await db.LockOrderAsync(a.CompanyId,ContractService.SourceOrder(initial));var contract=await ContractService.Load(db,a,c.Id);ResourceAuthorization.For("contract",contract.Access).Require(a,"contract.terminate","contract.amount.read","contract.attachment.read");
  return await BusinessExecutor.Once(db,a,"contract.terminate",c.Key,c,async()=>{BusinessExecutor.Version(contract.Version,c.Version);BusinessExecutor.State(contract.Status,"signed","archived");var flow=await DocumentFlowService.ValidateActionWithinAsync(db,a,new("contract",contract.Id,contract.VersionId),"terminate",c.FlowTransition);if(contract.OrderStatus!="confirmed")throw new RuleViolation("请先办理订单关闭后纠错，再登记合同解除。");Rules.Required(c.Reason,"解除原因及依据",1000);if(!c.Checked)throw new RuleViolation("请确认已核对解除依据及线下约定。");var evidence=c.EvidenceId is Guid evidenceId?await db.AttachmentAsync(a.CompanyId,evidenceId):null;if(evidence is null||evidence.RemovedAt is not null||evidence.Target.Kind!="contract"||evidence.Target.Id!=contract.Id||evidence.Target.VersionId!=contract.VersionId||evidence.Id==contract.SignedFileId)throw new RuleViolation("请选择当前合同版本的解除依据附件，不能使用原签署件替代。");await db.TerminateContractAsync(a,contract,c);await DocumentFlowService.CompleteActionWithinAsync(db,a,flow,c.Reason);return contract.Id;});
 }
 public Task<Guid> ReturnAsync(ActualReturn c)=>run.Write((db,a)=>ReturnWithinAsync(db,a,c));
 internal static async Task<Guid> ReturnWithinAsync(IWorkspace db,Actor a,ActualReturn c)
 {
  var first=await ShipmentService.Load(db,a,c.ShipmentId);await ShipmentService.LockShipmentSourcesAsync(db,a.CompanyId,first);var s=await ShipmentService.Load(db,a,c.ShipmentId);ResourceAuthorization.For(s).Require(a,"shipment.return");
  return await BusinessExecutor.Once(db,a,"shipment.return",c.Key,new{c.ShipmentId,c.Version,c.Date,c.Reason,Quantities=c.Quantities.OrderBy(x=>x.Key)},async()=>{
   BusinessExecutor.Version(s.Version,c.Version);BusinessExecutor.State(s.Status,"posted","received");var flow=await DocumentFlowService.ValidateActionWithinAsync(db,a,new("shipment",s.Id),"return",c.FlowTransition);if(s.LoanId is not null)throw new RuleViolation("租借发货请在来源租借记录中登记归还。");foreach(var oid in s.Lines.Where(l=>c.Quantities.ContainsKey(l.Id)).Select(l=>l.OrderId).OfType<Guid>().Distinct()){var o=await db.OrderAsync(a.CompanyId,oid,false)??throw new RuleViolation("订单不存在。");BusinessExecutor.State(o.Status,"confirmed");}Rules.Required(c.Reason,"实际退货原因",1000);if(c.Date<s.ShippedDate||c.Date>BusinessDate.Today)throw new RuleViolation("实际退回日期须在发货日期与今天之间。");
   var returned=await db.ReturnedQuantitiesAsync(a.CompanyId,s.Id);Validate(c.Quantities,s.Lines.ToDictionary(l=>l.Id,l=>l.Effective-returned.GetValueOrDefault(l.Id)));await db.ReturnShipmentAsync(a,s,c);await DocumentFlowService.CompleteActionWithinAsync(db,a,flow,c.Reason);foreach(var orderId in s.Lines.Where(l=>c.Quantities.ContainsKey(l.Id)).Select(l=>l.OrderId).OfType<Guid>().Distinct())await DocumentFlowService.SynchronizeOrderWithinAsync(db,a,orderId);return s.Id;
  });
 }
 static void Validate(Dictionary<Guid,decimal> values,Dictionary<Guid,decimal> available,Dictionary<Guid,string>? units=null){if(values.Count is <1 or >100||values.Any(x=>!QuantityRules.Valid(x.Value,units?.GetValueOrDefault(x.Key)??"台")||!available.TryGetValue(x.Key,out var remaining)||x.Value>remaining))throw new RuleViolation("数量须符合单位精度，来源行须匹配，且不能超过剩余可办理数量。");}
}
