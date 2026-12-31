using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class AgentService
{
 // Only stored plans can carry these old names. Do not expose duplicate tools to the model.
 static string CurrentToolName(string name)=>name switch{
  "prepare_contract_receipt" or "prepare_order_receipt"=>"prepare_receipt",
  "prepare_contract_invoice" or "prepare_order_invoice"=>"prepare_invoice",
  _=>name
 };

 static bool SettlementVisible(string tool,Actor executor,IReadOnlyList<Actor> audience)
 {
  if(tool is not ("prepare_receipt" or "prepare_invoice"))return true;
  var ledger=tool=="prepare_receipt"?"receipt":"invoice";
  bool Available(string kind){
   bool CanRead(Actor a)=>!a.IsCustomer&&a.Has(kind+".view")&&a.Has(kind+".amount.read");
   return CanRead(executor)&&audience.All(CanRead)&&(executor.Has($"{kind}.{ledger}.write")
    ||executor.Has($"{kind}.{ledger}.reverse")||kind=="contract"&&ledger=="receipt"&&executor.Has("contract.archive"));
  }
  return Available("order")||Available("contract");
 }

 static void AddSettlementTools(Actor a,List<AgentTool> tools)
 {
  const string target="先用 get_order 或 get_contract 核对结算记录与可用操作。只传一个对应的 orderId 或 contractId。无合同直接按订单登记，无需补建合同；订单已有生效主合同时自动使用合同账目与权限。待核实时先确认以前的总额，不含本次。金额不明时询问用户，不能默认填 0。通过 commit_proposal 请求确认。";
  if(SettlementVisible("prepare_receipt",a,[]))
   tools.Add(new("prepare_receipt","登记收款、订单回款、合同回款与分次到账，确认历史已收金额、冲销或复核归档合同结清。"+target+"付款计划、签署、发货和开票不能证明到账。",ToolSchema("""
    {"type":"object","additionalProperties":false,"required":["operation"],"properties":{
     "orderId":{"type":"string","format":"uuid","description":"get_order 返回的销售订单 id，与 contractId 二选一"},
     "contractId":{"type":"string","format":"uuid","description":"get_contract 或组合前项返回的合同 id，与 orderId 二选一"},
     "operation":{"type":"string","enum":["record","opening","reverse","settle"],"description":"record 登记本次到账，填写金额、到账日和方式。opening 确认历史已收金额。可问“这笔到账之前，一共收了多少钱？”只有确认此前没收过款才填 0。reverse 全额冲销，指定原记录和原因，归档后还需归档权。settle 仅用于归档合同待复核且未收为零，用户明确确认结清后选择。"},
     "amount":{"type":"number","minimum":0,"description":"元，最多两位小数。实际到账须大于零。"},
     "receivedDate":{"type":"string","format":"date"},"method":{"type":"string","enum":["银行转账","现金","其他"]},
     "payer":{"type":"string","maxLength":160,"description":"付款方，省略为单据客户"},"referenceNo":{"type":"string","maxLength":100,"description":"交易流水号"},
     "note":{"type":"string","maxLength":1000,"description":"备注或冲销原因"},
     "attachmentId":{"type":"string","format":"uuid","description":"实际结算单据已有的回款凭证附件 id"},
     "reversalOf":{"type":"string","format":"uuid","description":"receipts.records 中待冲销的记录 id"}
    }}
    """)));
  if(SettlementVisible("prepare_invoice",a,[]))
   tools.Add(new("prepare_invoice","登记开票、订单开票和合同开票，支持分次开票、确认历史已开票金额或冲销误录。"+target+"只记录实际开票，不开具或作废税务发票。回款、发货和归档不能证明开票。",ToolSchema("""
    {"type":"object","additionalProperties":false,"required":["operation"],"properties":{
     "orderId":{"type":"string","format":"uuid","description":"get_order 返回的销售订单 id，与 contractId 二选一"},
     "contractId":{"type":"string","format":"uuid","description":"get_contract 或组合前项返回的合同 id，与 orderId 二选一"},
     "operation":{"type":"string","enum":["record","opening","reverse"],"description":"record 登记本次开票，填写实际金额和开票日期。opening 确认历史已开票金额。可问“这次开票之前，已经开了多少钱的发票？”只有确认此前没开过票才填 0。reverse 全额冲销误录，指定原记录和原因，不传金额、号码或日期。"},
     "amount":{"type":"number","minimum":0,"description":"含税金额，单位元，最多两位小数"},
     "issuedDate":{"type":"string","format":"date","description":"实际开票日期，不晚于今天"},
     "invoiceNumber":{"type":"string","maxLength":100,"description":"发票号码，保留前导零，未知时省略"},
     "note":{"type":"string","maxLength":1000,"description":"备注或冲销原因"},
     "attachmentId":{"type":"string","format":"uuid","description":"实际结算单据已有的开票凭证附件 id"},
     "reversalOf":{"type":"string","format":"uuid","description":"invoices.records 中待冲销的记录 id"}
    }}
    """)));
 }

 // Only an authorized get_order can bind an order to the observed contract. Never redirect a stale standalone request.
 static string LinkedSettlementKey(Guid order,Guid contract)=>$"settlement/{order}/{contract}";
 static async Task<(Guid? OrderId,Guid ContractId,long Version)> ResolveSettlement(
  IWorkspace db,Actor executor,IReadOnlyList<Actor> audience,AgentGuard guard,JsonElement args)
 {
  var byOrder=args.TryGetProperty("orderId",out var order);
  if(byOrder==args.TryGetProperty("contractId",out var contract))
   throw new ToolArgumentsException("$",expected:"orderId 与 contractId 必须且只能提供一个",actual:byOrder?"同时提供":"均未提供");
  if(!byOrder){
   var id=ReadReference(contract,"$.contractId");
   if(!guard.ContractEdits.TryGetValue(id,out var version))
    throw new RuleViolation("请先用 get_contract 核对合同。若已读取订单，请只传 orderId，无需补建合同。");
   return(null,id,version);
  }
  var source=ReadReference(order,"$.orderId");
  if(!guard.CommercialEdits.TryGetValue("order/"+source,out var observed))
   throw new RuleViolation("请先用 get_order 核对订单结算记录和金额权限。");
  var d=await SalesService.Load(db,executor,source,true,includeAmounts:false);
  ResourceAuthorization.For("order",d.Access).RequireAll(audience.Append(executor),"order.amount.read");
  BusinessExecutor.Version(d.Version,observed);
  var summary=await db.OrderSettlementAsync(executor.CompanyId,source);
  if(summary?.ContractId is not Guid linked)return(source,Guid.Empty,observed);
  if(!guard.MasterEdits.TryGetValue(LinkedSettlementKey(source,linked),out var linkedVersion))
   throw new RuleViolation("订单结算归属已变化或合同金额不可见，请重新用 get_order 核对。","state_conflict");
  // A preceding step in a reviewed batch can have advanced the same contract.
  return(null,linked,Math.Max(linkedVersion,guard.ContractEdits.GetValueOrDefault(linked)));
 }

 static object SettlementActions(Actor executor,ResourceAuthorization access,ContractBalance? balance,InvoiceBalance? invoices)
 {
  var kind=access.Kind;
  bool Can(string code)=>access.Can(executor,kind+".amount.read",kind+"."+code);
  var receipt=Can("receipt.write");
  var invoice=Can("invoice.write");
  var archive=kind=="contract"&&Can("archive");
  var reverseReceipt=Can("receipt.reverse")&&(balance?.Archived!=true||archive);
  var reverseInvoice=Can("invoice.reverse");
  return new{
   kind,
   receipts=new{tool=receipt||reverseReceipt||archive?"prepare_receipt":null,canWrite=receipt,canReverse=reverseReceipt,
    requiresOpening=balance is {Gross:not null,Received:null},canSettle=archive&&balance is {Archived:true,SettlementReviewRequired:true,Outstanding:0}},
   invoices=new{tool=invoice||reverseInvoice?"prepare_invoice":null,canWrite=invoice,canReverse=reverseInvoice,
    requiresOpening=invoices is {Gross:not null,Remaining:null}}
  };
 }

 static async Task<object?> OrderSettlementDetails(IWorkspace db,Actor a,Actor executor,IReadOnlyList<Actor> audience,
  AgentGuard guard,SalesDocument d,bool files)
 {
  if(!d.Gross.HasValue||d.Status is not ("confirmed" or "closed")||audience.Any(x=>x.IsCustomer)||a.IsCustomer)return null;
  var summary=await db.OrderSettlementAsync(a.CompanyId,d.Id);
  if(summary?.ContractId is Guid id){
   var c=await db.ContractAsync(a.CompanyId,id,amounts:false);
   if(c is null||!ResourceAuthorization.For(c).CanAll(audience.Append(a).Append(executor),"contract.amount.read"))return null;
   Remember(guard,"contract",id,c.Number,true);
   guard.MasterEdits[LinkedSettlementKey(d.Id,id)]=c.Version;
   var balance=await db.ContractBalanceAsync(a.CompanyId,id);
   return new{orderId=d.Id,contractId=id,c.Number,balance,summary.Invoices,details="get_contract",
    actions=SettlementActions(executor,ResourceAuthorization.For(c),balance,summary.Invoices)};
  }
  if(summary is null)return null;
  var target=new SettlementTarget(a.CompanyId,d.Id,d.Version,d.Number,d.Title,d.CustomerName,ResourceAuthorization.For("order",d.Access),summary);
  return new{orderId=d.Id,receipts=await ContractReceiptService.OrderLedger(db,target,files),
   invoices=await ContractInvoiceService.OrderLedger(db,target,files),
   actions=SettlementActions(executor,target.Access,summary.Balance,summary.Invoices)};
 }
}
