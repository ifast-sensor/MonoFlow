using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed record AgentContractArchiveInput(ContractArchiveInput Contract,Guid FileId,string Sha256);
public sealed partial class AgentService
{
 static void AddContractArchiveTool(Actor a,List<AgentTool> tools)
 {
  if(!a.Has("customer.view")||!ContractService.ArchivePermissions.All(p=>a.Can(p,new(a.CompanyId,a.Id))))return;
  var schema=System.Text.Json.Nodes.JsonNode.Parse("""{"type":"object","additionalProperties":false,"properties":{"businessKind":{"type":"string","enum":["sale","rental","other"],"description":"合同业务类型，省略为 other；租赁填 rental"},"effectiveFrom":{"type":["string","null"],"format":"date"},"effectiveTo":{"type":["string","null"],"format":"date"},"signingPartyId":{"type":"string","format":"uuid","description":"已核对的我方签约主体，来自 list_signing_parties；未知省略"},"customerId":{"type":"string","format":"uuid"},"fileId":{"type":"string","format":"uuid"},"title":{"type":"string","minLength":1,"maxLength":160},"date":{"type":"string","format":"date","description":"原件上明确的合同单据日期；签署日不能代替，缺失或有歧义先询问；只有用户明确要求按今天登记才填今天"},"openingReceived":{"type":"number","minimum":0,"description":"归档时已确认的历史已收金额。已收齐填合同总额，确认没收过款填 0，不清楚就省略。须有登记回款权限。"},"externalNumber":{"type":"string","maxLength":100,"description":"已知的对方合同编号；未知省略或空字符串"},"amount":{"type":["number","null"],"exclusiveMinimum":0,"description":"已核对的合同含税总额；未知省略或 null，不为录入强行提取"},"note":{"type":"string","maxLength":1000,"description":"可选备注，不需抄录全文"}},"required":["customerId","fileId","title","date"]}""")!;
  schema["properties"]!["ownerId"]=OwnerField("没有明确人选时才省略，由当前执行人担任。");
  tools.Add(new("prepare_contract_archive","历史合同归档。仅在用户明确要求历史备查、不管理履约时使用；单说“归档”“旧合同”、文件日期早、双方已签、已经发货、查不到订单，都不足以判定。默认优先销售合同：已有主合同就用附件工具补原件，只有订单就基于该订单用 prepare_contract 准备合同，两者都没有就先准备订单草稿。若指向系统内已有合同，按用户要求补充原件或将这份合同归档。创建独立归档合同并关联当前会话文件，状态为已归档；不创建订单、不补造付款计划、不登记批准或签署事实。保存后可按原件补录标的：数量必填，价格未知可留空并显示“未记录”，单价、税率和减免可按原件逐项补录，未知项留空；归档金额与付款计划独立保存，补录明细不按明细重算总额，可删除最后一行。按用户目标核对原件关键资料，无需通读长文档。customerId 用已查询客户或组合前项创建客户的结果，fileId 用会话文件清单；先核对客户与文件身份，并用 search_contracts 的 fileSha256 检查是否已有记录，已有合同优先 prepare_file_attachment。title 为用户指定或有依据的简洁标题；date 必须是原件上明确的合同单据日期，签署日期不能代替，缺失或有歧义先询问，只有用户明确要求按今天登记才填今天。金额未知填 null，不填零。可选 businessKind 区分销售、租赁或其他合同；effectiveFrom/effectiveTo 是原件约定期限。签约主体 signingPartyId 先 list_signing_parties 核对，不默认猜测主体；contact 对应客户一方的商务联系人，对方签署人另有字段。按用户要求及原件中可核实的信息填写。原件按合同及附件权限保存。只准备确认提案，commit_proposal 保存后状态为已归档。",JsonSerializer.SerializeToElement(schema)));
 }
 static async Task<(string Text,bool Prepared)> PrepareContractArchive(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckOptional(args,["customerId","fileId","title","date"],"externalNumber","amount","openingReceived","note","businessKind","effectiveFrom","effectiveTo","signingPartyId","contact","counterpartySigner","counterpartySignerTitle","ownerId");
  var customer=ReadReference(args.GetProperty("customerId"),"$.customerId");var fileId=ReadReference(args.GetProperty("fileId"),"$.fileId");
  if(!guard.Customers.Contains(customer)||!guard.Files.Contains(fileId))throw new RuleViolation("请先核对已查询客户及当前会话文件清单。");
  var file=await ConversationDocumentAccess.ReadAsync(db,executor,conversation,fileId,audience.Select(v=>v.Id).ToArray(),data:false);
  var input=new AgentContractArchiveInput(new(){OwnerId=ReadOwner(args,guard),BusinessKind=args.TryGetProperty("businessKind",out var kind)?ReadText(kind,"$.businessKind"):"other",EffectiveFrom=args.TryGetProperty("effectiveFrom",out var from)?ReadOptionalDate(from,"$.effectiveFrom"):null,EffectiveTo=args.TryGetProperty("effectiveTo",out var to)?ReadOptionalDate(to,"$.effectiveTo"):null,Contact=ReadContact(args)??ContactSnapshot.Empty,SigningPartyId=args.TryGetProperty("signingPartyId",out var party)?await ReadContractParty(db,executor,[executor],party,guard,"$.signingPartyId"):null,CounterpartySigner=OptionalArchiveText(args,"counterpartySigner"),CounterpartySignerTitle=OptionalArchiveText(args,"counterpartySignerTitle"),CustomerId=customer,Title=ReadText(args.GetProperty("title"),"$.title"),Date=ReadDate(args.GetProperty("date"),"$.date"),ExternalNumber=args.TryGetProperty("externalNumber",out var number)?ReadText(number,"$.externalNumber"):"",OpeningReceived=args.TryGetProperty("openingReceived",out var paid)?ReadNumber(paid,"$.openingReceived"):null,Amount=args.TryGetProperty("amount",out var amount)&&amount.ValueKind!=JsonValueKind.Null?ReadNumber(amount,"$.amount"):null,Note=args.TryGetProperty("note",out var note)?ReadText(note,"$.note"):""},fileId,file.Sha256);
  foreach(var viewer in audience)await ReadContractArchiveSource(db,viewer,conversation,input,executor.Id);
  var preview=await ContractArchivePreview(db,executor,conversation,input);
  await AddModuleProposal(db,requester,executor,conversation,running,"contract","archive_import",input,preview);
  return("已准备历史合同归档，尚未保存。保存后可按原件补录标的；不建立订单及发货关系，不登记批准或签署。",true);
 }
 static string OptionalArchiveText(JsonElement args,string key)=>args.TryGetProperty(key,out var value)&&value.ValueKind!=JsonValueKind.Null?ReadText(value,"$."+key):"";
 static async Task ReadContractArchiveSource(IWorkspace db,Actor a,Guid conversation,AgentContractArchiveInput input,Guid owner)
 {
  ResourceAuthorization.For("contract",new(a.CompanyId,input.Contract.OwnerId??owner)).Require(a,"contract.view","contract.amount.read","contract.attachment.read");
  var customer=await db.CustomerAsync(a.CompanyId,input.Contract.CustomerId)??throw new RuleViolation("客户不存在或不可访问。");ResourceAuthorization.For("customer",customer.Access).Require(a,"customer.view");
  await ConversationDocumentAccess.ReadAsync(db,a,conversation,input.FileId,[],data:false);
 }
 static async Task<AgentMaintenancePreview> ContractArchivePreview(IWorkspace db,Actor a,Guid conversation,AgentContractArchiveInput input)
 {
  var customer=await ContractService.ValidateArchiveAsync(db,a,input.Contract);
  var file=await ConversationDocumentAccess.ReadAsync(db,a,conversation,input.FileId,[],data:false);
  if(Path.GetExtension(file.Name).ToLowerInvariant() is not(".pdf" or ".docx" or ".xlsx" or ".png" or ".jpg" or ".jpeg"))throw new RuleViolation("合同原件支持 PDF、DOCX、XLSX、PNG 和 JPEG，请选择相应原件。","unsupported_file");
  if(file.Sha256!=input.Sha256)throw new RuleViolation("合同原件已变化，请重新核对。","document_integrity_failed");
  if(await db.HasContractArchiveFileAsync(a.CompanyId,customer.Id,file.Sha256))throw new RuleViolation("该客户已有相同原件的合同记录，请核对后关联，勿重复录入。","duplicate_attachment");
  var details=await ContractService.ArchiveDetailsAsync(db,a,input.Contract);var owner=await DocumentOwners.ResolveAsync(db,a,input.Contract.OwnerId);
  return new("contract","archive_import",input.Contract.Id,0,input.Contract.Title,Snapshot(new{}),Snapshot(new{businessKind=ContractKinds.Label(input.Contract.BusinessKind),effectiveFrom=input.Contract.EffectiveFrom,effectiveTo=input.Contract.EffectiveTo,signingParty=details.Party,owner=new{id=owner.Id,name=owner.Name},contact=details.Contact,counterpartySigner=input.Contract.CounterpartySigner,counterpartySignerTitle=input.Contract.CounterpartySignerTitle,customer=customer.Name,title=input.Contract.Title,date=input.Contract.Date,externalNumber=input.Contract.ExternalNumber,amount=input.Contract.Amount,期初已收=input.Contract.OpeningReceived?.ToString("N2")??"待核实",note=input.Contract.Note,file=file.Name,sha256=file.Sha256,source="历史合同",status="已归档",meaning="历史备查，可按原件补录标的；不建立订单及发货关系，不登记批准或签署事实"}));
 }
 static async Task ReadContractArchive(IWorkspace db,Actor a,AgentProposal p)
 {
  if(p.ResultId is Guid result){var c=await ContractService.Load(db,a,result,includeAmounts:false);ResourceAuthorization.For(c).Require(a,"contract.amount.read","contract.attachment.read");return;}
  await ReadContractArchiveSource(db,a,p.ConversationId,JsonSerializer.Deserialize<AgentContractArchiveInput>(p.PayloadJson)!,p.ExecutorUserId!.Value);
 }
 static async Task<Guid> ConfirmContractArchive(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var input=JsonSerializer.Deserialize<AgentContractArchiveInput>(p.PayloadJson)!;
  if(!await ModulePreviewMatches(db,a,p,await ContractArchivePreview(db,a,p.ConversationId,input),record))return Guid.Empty;
  var file=await ConversationDocumentAccess.ReadAsync(db,a,p.ConversationId,input.FileId,[]);
  var id=await ContractService.ArchiveWithinAsync(db,a,input.Contract,new(){Id=Guid.NewGuid(),Name=file.Name,ContentType=file.ContentType,Size=file.Size,Sha256=file.Sha256,Data=file.Data},p.Id);
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id,(await db.ContractAsync(a.CompanyId,id))!.Number);return id;
 }
}
