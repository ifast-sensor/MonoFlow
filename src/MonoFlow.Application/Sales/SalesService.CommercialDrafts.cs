using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class SalesService
{
    // Shared business commands. Approval messages and tool transports belong to their callers.
    public static Task<Guid> SaveCommercialWithinAsync(IWorkspace db,Actor actor,CommercialDraft draft,Guid key)=>draft switch
    {
        QuoteDraft quote => SaveQuoteWithinAsync(db,actor,quote,key),
        OrderDraft order => SaveOrderWithinAsync(db,actor,order,key),
        _ => throw new RuleViolation("无效的销售单据类型。")
    };
 private static void ValidateCommercialDraft(CommercialDraft input,SalesDocument? old,string kind)
 {
  if(kind is not("quotation" or "order")||input.Id==Guid.Empty||old is null&&input.Version!=0)throw new RuleViolation("单据标识或版本无效。");
  if(old is not null){Version(old,input.Version);State(old,"draft");if(input.CustomerId!=old.CustomerId)throw new RuleViolation("已有单据不能更换客户，请新建单据。");if(kind=="order"&&input.Date!=old.Date)throw new RuleViolation("首次保存后订单日期不可修改。");}
  else BusinessExecutor.NumberingDate(input.Date);
  if(input is QuoteDraft q&&q.ValidUntil<input.Date)throw new RuleViolation("有效期不能早于报价日期。");
  // 标题可选；有值时只做长度和控制字符约束，避免自由文本把单据列表撑破。
  input.Title=(input.Title??"").Trim();Rules.Length(input.Title,120,label:"标题");if(input.Title.Any(char.IsControl))throw new RuleViolation("标题不能包含换行或控制字符。");
 }
 internal static bool OnlyContact(CommercialDraft input,SalesDocument old)=>input.PriceBasis==old.PriceBasis&&input.Contact is not null&&(input.Billing is null||input.Billing==old.Billing)&&input.CustomerPoDate==old.CustomerPoDate&&input.Date==old.Date&&input.CustomerId==old.CustomerId&&input.Title==old.Title&&input.Terms==(old.Terms??"")&&input.DiscountReason==(old.DiscountReason??"")&&input.NegotiatedGross==old.NegotiatedGross&&input.Lines.Count==old.Lines.Count&&input.Lines.Zip(old.Lines).All(x=>QuoteLineInput.Same(x.First,QuoteLineInput.From(x.Second)));
 internal Task<CommercialDraft> EditableDraftAsync(Guid id,bool order)=>Read(async(db,a)=>{var kind=order?"order":"quotation";var d=await Load(db,a,id,order);ResourceAuthorization.For(kind,d.Access).Require(a,kind+".write",kind+".amount.read");return Draft(d,kind);});
 internal static CommercialDraft Draft(SalesDocument d,string kind)
 {
  CommercialDraft input=kind=="quotation"?new QuoteDraft{ValidUntil=d.ValidUntil!.Value}:new OrderDraft();input.OwnerId=d.OwnerId;input.Contact=d.BusinessContact;input.Billing=d.Billing;input.CustomerPoDate=d.CustomerPoDate;input.Id=d.Id;input.Version=d.Version;input.CustomerId=d.CustomerId;input.Date=d.Date;input.Title=d.Title;input.PriceBasis=d.PriceBasis;input.Terms=d.Terms??"";input.DiscountReason=d.DiscountReason??"";input.NegotiatedGross=d.NegotiatedGross;input.Lines=d.Lines.Select(l=>QuoteLineInput.From(l)).ToList();return input;
 }
}
