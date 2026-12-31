using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class AgentService
{
 static async Task<(string Text,bool Prepared)> PrepareInvoice(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckOptional(args,["operation"],"orderId","contractId","amount","issuedDate","invoiceNumber","note","attachmentId","reversalOf");
  var target=await ResolveSettlement(db,executor,audience,guard,args);
  var input=args.Deserialize<ContractInvoiceInput>(BusinessAgentQueries.Json)! with{
   OrderId=target.OrderId,ContractId=target.ContractId,Version=target.Version
  };
  var order=input.OrderId.HasValue;
  if(input.AttachmentId is Guid file&&!guard.Attachments.ContainsKey(file))throw new ToolArgumentsException("$.attachmentId");
  foreach(var viewer in audience)await ReadInvoice(db,viewer,input);
  await AddModuleProposal(db,requester,executor,conversation,running,order?"order":"contract","invoice",input,await InvoicePreview(db,executor,input));
  return(order?"已准备订单开票提案，尚未保存。":"已准备合同开票提案，尚未保存。",true);
 }
 static async Task ReadInvoice(IWorkspace db,Actor a,ContractInvoiceInput input)
 {
  var target=await SettlementTarget.Load(db,a,input.ContractId,input.OrderId);
  target.Access.Require(a,target.Kind+".amount.read");
  if(input.AttachmentId.HasValue)target.Access.Require(a,target.Kind+".attachment.read");
 }
 static async Task<AgentMaintenancePreview> InvoicePreview(IWorkspace db,Actor a,ContractInvoiceInput input)
 {
  var change=await ContractInvoiceService.PreviewWithin(db,a,input);
  var fields=new Dictionary<string,object?>{
   ["操作"]=input.Operation=="opening"?"核实期初开票":input.Operation=="record"?"登记开票":"冲销开票",["客户"]=change.Customer,["生效版本"]=change.Revision,
   [input.OrderId.HasValue?"订单总额":"合同总额"]=change.Gross,["金额"]=change.Amount,["开票日期"]=input.IssuedDate??change.Original?.IssuedDate,
   ["发票号码"]=change.InvoiceNumber,["原已开票"]=change.Before,["变更后已开票"]=change.After,["剩余可开"]=change.Gross-change.After
  };
  if(input.Operation=="opening")fields["原已开票"]="待核实";
  if(change.Original?.Opening==true){fields["变更后已开票"]="待核实";fields["剩余可开"]="待核实";}
  if(change.Original is {} original){
   fields["原记录"]=original.Id;fields["原登记人"]=original.CreatedByName;fields["原备注"]=original.Note;
  }
  if(change.Evidence!=null)fields["凭证"]=change.Evidence;
  if(input.Note.Length>0)fields[input.Operation=="reverse"?"冲销原因":"备注"]=input.Note;
  if(input.OrderId.HasValue)fields.Remove("生效版本");
  return new(input.OrderId.HasValue?"order":"contract","invoice",input.OrderId??input.ContractId,input.Version,change.Title,Snapshot(new{}),Snapshot(fields)){Number=change.Number};
 }
 static ContractInvoiceInput InvoiceInput(AgentProposal p)=>JsonSerializer.Deserialize<ContractInvoiceInput>(p.PayloadJson)!;
 static async Task<Guid> ConfirmInvoice(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var input=InvoiceInput(p);
  var preview=await InvoicePreview(db,a,input);
  if(!await ModulePreviewMatches(db,a,p,preview,record))return Guid.Empty;
  var id=await ContractInvoiceService.SaveWithin(db,a,input,p.Id);
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id,preview.Name);
  return id;
 }
}
