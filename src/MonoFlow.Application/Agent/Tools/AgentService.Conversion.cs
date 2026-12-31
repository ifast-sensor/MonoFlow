using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed record AgentQuoteConversion(Guid Id,long Version,DateOnly OrderDate,DateOnly? DeliveryDate){public QuotationOrderIdentity? Identity{get;init;}}
public sealed record AgentQuoteConversionPreview(Guid Id,long Version,string Number,string CustomerName,DateOnly OrderDate,DateOnly? DeliveryDate,decimal? Gross,int LineCount);
public sealed partial class AgentService
{
 static void AddConversionTool(Actor a,List<AgentTool> tools)
 {
  if(!a.Has("quotation.view")||!a.Has("quotation.amount.read")||!a.Has("quotation.convert")||!a.Has("order.view")||!a.Has("order.write")||!a.Has("order.amount.read"))return;
  tools.Add(new("prepare_quotation_conversion","准备已接受报价转订单核对卡，保留来源报价和来源行。先 get_quotation 获取当前详情；尚未接受时须独立 prepare_business_action/accept，不能把保存草稿视为客户接受。转出仍为订单草稿，可继续调整成交条款，之后复核确认。orderDate 明确业务日期，deliveryDate 可省略或为 null，未约定时沿用来源行交期（原为空则仍为空），无需为留空追问；不重新录入或丢失报价来源。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"id":{"type":"string","format":"uuid"},"orderDate":{"type":"string","format":"date"},"deliveryDate":{"type":["string","null"]}},"required":["id","orderDate"]}""")));
 }
 static async Task<AgentQuoteConversionPreview> ConversionPreview(IWorkspace db,Actor a,AgentQuoteConversion input,bool write=true)
 {
  var q=await SalesService.Load(db,a,input.Id,false);ResourceAuthorization.For("quotation",q.Access).Require(a,"quotation.amount.read");BusinessExecutor.Version(q.Version,input.Version);BusinessExecutor.State(q.Status,"accepted");SalesService.EnsureQuoteNotConverted(q);
  if(write)SalesService.RequireConversion(a,q);
  BusinessExecutor.NumberingDate(input.OrderDate);if(input.DeliveryDate<input.OrderDate||q.Lines.Any(l=>l.DeliveryDate<input.OrderDate))throw new RuleViolation("交期不能早于订单日期。");
  return new(q.Id,q.Version,q.Number,q.CustomerName,input.OrderDate,input.DeliveryDate,q.Gross,q.Lines.Count);
 }
 static async Task<(string Text,bool Prepared)> PrepareConversion(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn turn,JsonElement args,AgentGuard guard)
 {
  CheckOptional(args,["id","orderDate"],"deliveryDate");var id=ReadReference(args.GetProperty("id"),"$.id");var input=new AgentQuoteConversion(id,ObservedVersion(guard,"quotation",id),ReadDate(args.GetProperty("orderDate"),"$.orderDate"),args.TryGetProperty("deliveryDate",out var deliveryDate)?ReadOptionalDate(deliveryDate,"$.deliveryDate"):null);var source=await SalesService.Load(db,executor,input.Id,false);input=input with{Identity=new(Guid.NewGuid(),source.Lines.ToDictionary(l=>l.Id,l=>Guid.NewGuid()))};var preview=await ConversionPreview(db,executor,input);
  ResourceAuthorization.For("quotation",source.Access).RequireAll(audience,"quotation.amount.read");
  ResourceAuthorization.For("order",DocumentOwners.Access(executor,source.OwnerId)).RequireAll(audience,"order.amount.read");
  await AddModuleProposal(db,requester,executor,conversation,turn,"quotation","convert",input,preview);return("报价转订单已准备，提交后建立保留报价来源的订单草稿。",true);
 }
 static async Task<Guid> ConfirmConversion(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var input=JsonSerializer.Deserialize<AgentQuoteConversion>(p.PayloadJson)!;var preview=await ConversionPreview(db,a,input);if(!await ModulePreviewMatches(db,a,p,preview,record))return Guid.Empty;var id=await SalesService.ConvertWithinAsync(db,a,new(input.Id,input.Version,p.Id,input.OrderDate,input.DeliveryDate),input.Identity);var order=(await db.OrderAsync(a.CompanyId,id))!;if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id,order.Number);return id;
 }
}
