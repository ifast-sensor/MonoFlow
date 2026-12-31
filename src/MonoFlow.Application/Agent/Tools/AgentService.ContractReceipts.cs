using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class AgentService
{
 static async Task<(string Text,bool Prepared)> PrepareReceipt(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckOptional(args,["operation"],"orderId","contractId","amount","receivedDate","method","payer","referenceNo","note","attachmentId","reversalOf");
  var target=await ResolveSettlement(db,executor,audience,guard,args);
  var input=args.Deserialize<ContractReceiptInput>(BusinessAgentQueries.Json)! with{
   OrderId=target.OrderId,ContractId=target.ContractId,Version=target.Version
  };
  var order=input.OrderId.HasValue;
  if(input.AttachmentId is Guid file&&!guard.Attachments.ContainsKey(file))throw new ToolArgumentsException("$.attachmentId");
  foreach(var viewer in audience)await ReadReceipt(db,viewer,input);
  await AddModuleProposal(db,requester,executor,conversation,running,order?"order":"contract","receipt",input,await ReceiptPreview(db,executor,input));
  return(order?"已准备订单回款提案，尚未保存。":"已准备合同回款提案，尚未保存。",true);
 }
 static async Task ReadReceipt(IWorkspace db,Actor a,ContractReceiptInput input)
 {
  if(a.IsCustomer)throw new RuleViolation("客户账号不可查阅回款。");
  var target=await SettlementTarget.Load(db,a,input.ContractId,input.OrderId);
  target.Access.Require(a,target.Kind+".amount.read");
  if(input.AttachmentId.HasValue)target.Access.Require(a,target.Kind+".attachment.read");
 }
 static async Task<AgentMaintenancePreview> ReceiptPreview(IWorkspace db,Actor a,ContractReceiptInput input)
 {
  var change=await ContractReceiptService.PreviewWithin(db,a,input);
  // 旧确认卡的哈希包含操作名称，展示时再转换成用户熟悉的说法。
  static string SnapshotAction(string kind)=>kind=="opening"?"核实期初":ContractReceiptCalculator.ActionName(kind);
  var action=SnapshotAction(input.Operation);
  var fields=new Dictionary<string,object?>{
   ["操作"]=action,["客户"]=change.Customer,["生效版本"]=change.Revision,[input.OrderId.HasValue?"订单总额":"合同总额"]=change.Gross
  };
  if(input.Operation=="settle"){
   fields["未收"]=change.Before;
   fields["结清状态"]="待复核 → 已结清";
  }else{
   fields["金额"]=change.Amount;
   fields["原未收"]=change.Before?.ToString("N2")??"待核实";
   fields["剩余未收"]=change.After?.ToString("N2")??"待核实";
   if(change.Original is {} original){
    fields["原记录类型"]=SnapshotAction(original.Kind);
    fields["原到账日"]=original.ReceivedDate;
    fields["原收款方式"]=original.Method;
    fields["原付款方"]=original.Payer;
    fields["原流水号"]=original.ReferenceNo;
    fields["原备注"]=original.Note;
    fields["原登记人"]=original.CreatedByName;
    fields["原记录"]=original.Id;
   }else if(input.Operation=="record"){
    fields["到账日"]=input.ReceivedDate;
    fields["方式"]=input.Method;
    fields["付款方"]=string.IsNullOrWhiteSpace(input.Payer)?change.Customer:input.Payer;
    fields["流水号"]=input.ReferenceNo;
   }
   if(change.Evidence!=null)fields["凭证"]=change.Evidence;
   if(input.Note.Length>0)fields[input.Operation=="reverse"?"冲销原因":"备注"]=input.Note;
   if(change.SettlementReviewRequired)fields["结清状态"]="结清待复核";
  }
  if(input.OrderId.HasValue)fields.Remove("生效版本");
  return new(input.OrderId.HasValue?"order":"contract","receipt",input.OrderId??input.ContractId,input.Version,change.Title,Snapshot(new{}),Snapshot(fields)){Number=change.Number};
 }
 static ContractReceiptInput ReceiptInput(AgentProposal p)=>JsonSerializer.Deserialize<ContractReceiptInput>(p.PayloadJson)!;
 static async Task<Guid> ConfirmReceipt(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var input=ReceiptInput(p);
  var preview=await ReceiptPreview(db,a,input);
  if(!await ModulePreviewMatches(db,a,p,preview,record))return Guid.Empty;
  var id=await ContractReceiptService.SaveWithin(db,a,input,p.Id);
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id,preview.Name);
  return id;
 }
}
