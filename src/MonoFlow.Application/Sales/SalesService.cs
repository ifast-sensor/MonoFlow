using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

// The same application boundary is used by interactive pages and future Agent tools.
public sealed partial class SalesService(ICurrentUser current,IUnitOfWork database,IKnowledgeEmbedding? embedding=null)
{
    private readonly BusinessExecutor run=new(current,database);
    private Task<T> Read<T>(Func<IWorkspace,Actor,Task<T>> action)=>run.Query(action);
    private Task<T> Write<T>(Func<IWorkspace,Actor,Task<T>> action,[System.Runtime.CompilerServices.CallerMemberName]string operation="sales")=>run.Write(action,operation);
    private static Task<Guid> Once(IWorkspace db,Actor a,string action,Guid key,object input,Func<Task<Guid>> work)=>BusinessExecutor.Once(db,a,action,key,input,work);
    internal static async Task<SalesDocument> Load(IWorkspace db,Actor a,Guid id,bool order,int? revision=null,bool includeAmounts=true)
    {
        var d=(order?await db.OrderAsync(a.CompanyId,id,false):await db.QuoteAsync(a.CompanyId,id,revision,false))??throw new RuleViolation("单据不存在或不可访问。");
        var prefix=order?"order":"quotation";ResourceAuthorization.For(prefix,d.Access).Require(a,prefix+".view");
        if(includeAmounts&&ResourceAuthorization.For(prefix,d.Access).Can(a,prefix+".amount.read"))d=(order?await db.OrderAsync(a.CompanyId,id):await db.QuoteAsync(a.CompanyId,id,revision))!;
        return d;
    }
    public Task<SalesDocument> QuoteAsync(Guid id,int? revision=null)=>Read((db,a)=>Load(db,a,id,false,revision));
    public Task<SalesDocument> OrderAsync(Guid id)=>Read((db,a)=>Load(db,a,id,true));
    public async Task<PageResult<SalesDocument>> PageAsync(SalesQuery q,bool orders=false){var actor=await Read((db,a)=>{a.Require(orders?"order.view":"quotation.view");return Task.FromResult(a);});using var user=DocumentWorkContext.Use(actor.CompanyId,actor.Id);await BusinessSearchService.PrepareAsync(q,embedding);return await Read((db,a)=>{a.Require(orders?"order.view":"quotation.view");q.Validate();return db.SalesPageAsync(a,q,orders);});}
    public Task<IReadOnlyList<QuoteRevision>> RevisionsAsync(Guid id)=>Read(async(db,a)=>{await Load(db,a,id,false);return await db.QuoteRevisionsAsync(a.CompanyId,id);});
    public Task<PriceSuggestion> SuggestAsync(Guid id,decimal quantity)=>Read<PriceSuggestion>(async(db,a)=>
    {
        a.Require("product.view");a.Require("product.price.read");var p=await db.ProductAsync(a.CompanyId,id,true)??throw new RuleViolation("型号不存在。");
        if(!p.Active)throw new RuleViolation("型号已停用。");var tiers=p.DefaultSkuPrices??[];var price=TierPricing.Match(tiers,quantity);var tier=TierPricing.Find(tiers,quantity)!;
        return new(p.Id,p.Code,p.Name,p.Unit,quantity,price,p.DefaultSkuPriceVersion,tier.Minimum){GrossUnitPrice=tier.GrossUnitPrice,TaxRate=tier.TaxRate};
    });
    public Task<Guid> SaveQuoteAsync(QuoteDraft input,Guid key)=>Write((db,a)=>SaveQuoteWithinAsync(db,a,input,key));
    internal static async Task<Guid> SaveQuoteWithinAsync(IWorkspace db,Actor a,QuoteDraft input,Guid key)
    {
        var old=await db.QuoteAsync(a.CompanyId,input.Id);var access=old?.Access??DocumentOwners.Access(a,input.OwnerId);
        if(old is null)input.OwnerId=(await DocumentOwners.ResolveAsync(db,a,input.OwnerId)).Id;
        else{DocumentOwners.EnsureUnchanged(input.OwnerId,old.OwnerId);input.OwnerId??=old.OwnerId;}
        ResourceAuthorization.For("quotation",access).Require(a,"quotation.view","quotation.write","quotation.amount.read");
        return await Once(db,a,"quotation.save",key,input,async()=>
        {
            if(old is not null)await DocumentFlowService.EnsureEditableWithinAsync(db,a,new("quotation",old.Id,old.VersionId));
            ValidateCommercialDraft(input,old,"quotation");
            var (customer,lines,totals,review)=await BuildCommercial(db,a,input,old,access,"quotation");
            await db.SaveQuoteAsync(a,input,customer,lines,totals,review,old);await DocumentFlowService.InitializeWithinAsync(db,a,new("quotation",input.Id));var saved=(await db.QuoteAsync(a.CompanyId,input.Id))!;await db.SaveBillingAsync("quotation_versions",a.CompanyId,saved.VersionId,BillingSnapshot.Resolve(customer,input.Billing,old?.Billing));return input.Id;
        });
    }
    private static async Task<(Customer Customer,List<SalesLine> Lines,PricingTotals Totals,bool Review)> BuildCommercial(IWorkspace db,Actor a,CommercialDraft input,SalesDocument? old,ResourceAccess access,string module)
    {
            if(old is not null)DocumentOwners.EnsureUnchanged(input.OwnerId,old.OwnerId);
            if(!PricingCalculator.ValidBasis(input.PriceBasis))throw new RuleViolation("价格口径无效。");
            var problems=new List<string>();Rules.Length(input.Terms,4000,problems,"条款");Rules.Length(input.DiscountReason,1000,problems,"价格调整说明");
            var customer=await db.CustomerAsync(a.CompanyId,input.CustomerId)??throw new RuleViolation("请选择客户。");ResourceAuthorization.For("customer",customer.Access).Require(a,"customer.view");if(!customer.Active)throw new RuleViolation("客户已停用。");
            DocumentContacts.Resolve(customer,input.Contact,old?.BusinessContact);
            if(input.Lines.Count is <1 or >100)throw new RuleViolation("单据明细应为 1～100 行。");
            if(input.Lines.Select(l=>l.Id).Distinct().Count()!=input.Lines.Count)throw new RuleViolation("明细标识不能重复。");
            var lines=new List<SalesLine>();var position=0;var earlyDates=new List<int>();
            foreach(var x in input.Lines)
            {
                var unitPrice=x.GrossUnitPrice is {} gross?PricingCalculator.NetUnitPrice(gross,x.TaxRate):x.UnitPrice;
                if(x.Id==Guid.Empty)throw new RuleViolation("明细标识无效。");a.Require("product.view");
                var p=await db.ProductAsync(a.CompanyId,x.ProductId,true)??throw new RuleViolation("型号不存在。");if(!p.Active)throw new RuleViolation("不能选择已停用的型号。");
                var prev=old?.Lines.SingleOrDefault(l=>l.Id==x.Id && l.ProductId==x.ProductId);
                var specification=await ResolveSpecification(db,a,p,x,prev);
                bool same=prev is not null && JsonSerializer.Serialize(LineSpecification.Read(prev.SpecificationJson))==JsonSerializer.Serialize(LineSpecification.Read(specification.Snapshot)) && prev.Quantity==x.Quantity && prev.UnitPrice==unitPrice && prev.GrossUnitPrice==x.GrossUnitPrice && prev.TaxRate==x.TaxRate && prev.DiscountPercent==x.DiscountPercent;
                bool standard=specification.Price is {} standardPrice && standardPrice==unitPrice && x.DiscountPercent==0
                    && (specification.Tier?.TaxRate is null||specification.Tier.TaxRate==x.TaxRate)
                    && (specification.Tier?.GrossUnitPrice is {} standardGross?x.GrossUnitPrice==standardGross
                        :x.GrossUnitPrice is null||x.GrossUnitPrice==PricingCalculator.Price(standardPrice*(1+x.TaxRate!.Value/100)));
                if(!same){a.Require("product.price.read");if(!standard)a.Require(module+".price.override",access);}
                if(x.DeliveryDate is not null && x.DeliveryDate<input.Date)earlyDates.Add(position+1);
                var definitions=await db.ParameterDefinitionsAsync(a.CompanyId,p.CategoryId);var values=await db.ParameterValuesAsync(a.CompanyId,p.Id);
                var snapshot=SerializeParameterSnapshot(definitions,values);
                x.GroupName=x.GroupName.Trim();Rules.Length(x.GroupName,80);x.Description=x.Description.Trim();Rules.Length(x.Description,2000);
                lines.Add(new(){Kind=prev?.Kind??p.Kind,Description=x.Description,GroupName=x.GroupName,Id=x.Id,SourceLineId=prev?.SourceLineId,ProductId=p.Id,Position=++position,ProductCode=prev?.ProductCode??p.Code,ProductName=prev?.ProductName??p.Name,Brand=prev?.Brand??(specification.Sku?.Brand is {Length:>0} skuBrand?skuBrand:p.Brand),Manufacturer=prev?.Manufacturer??"",Unit=prev?.Unit??p.Unit,ParameterSnapshot=prev?.ParameterSnapshot??snapshot,SpecificationJson=specification.Snapshot,Quantity=x.Quantity,DeliveryDate=x.DeliveryDate,UnitPrice=unitPrice,GrossUnitPrice=x.GrossUnitPrice,DiscountPercent=x.DiscountPercent,TaxRate=x.TaxRate,PriceRevision=same?prev!.PriceRevision:specification.Revision,TierMinimum=same?prev!.TierMinimum:specification.Minimum,PriceSource=same?prev!.PriceSource:standard?specification.Source:"manual"});
            }
            if(earlyDates.Count>0)Rules.Fail(problems,$"第 {string.Join("、",earlyDates)} 行交期不能早于单据日期。");
            if(input.NegotiatedGross!=old?.NegotiatedGross)a.Require(module+".price.override",access);
            var totals=PricingCalculator.Calculate(lines,input.NegotiatedGross);var review=lines.Any(l=>l.PriceSource=="manual"||l.DiscountPercent>0)||totals.Gross<totals.OriginalGross;
            if(review)Rules.Required(input.DiscountReason,"价格调整说明",1000,problems);
            if(Rules.Violation(problems) is {} invalid)throw invalid;
            return (customer,lines,totals,review);
    }
    internal static string SerializeParameterSnapshot(IEnumerable<ParameterDefinition> definitions,IEnumerable<ParameterValue> values)=>JsonSerializer.Serialize(definitions.Where(d=>d.Active).Select(d=>new{d.Id,d.Key,d.Label,d.Kind,d.Unit,d.Required,Value=values.SingleOrDefault(v=>v.DefinitionId==d.Id)}));
    private static void Version(SalesDocument d,long expected)=>BusinessExecutor.Version(d.Version,expected);
    private static void State(SalesDocument d,params string[] allowed)=>BusinessExecutor.State(d.Status,allowed);
    private static async Task CheckProducts(IWorkspace db,Actor a,SalesDocument d,bool fulfillment)
    {
        foreach(var line in d.Lines)
        {
            var p=await db.ProductAsync(a.CompanyId,line.ProductId,false)??throw new RuleViolation("型号不存在。");
            if(!p.Active || (fulfillment&&p.FulfillmentBlocked))throw new RuleViolation($"型号 {line.ProductCode} 已停用或暂停履约。");
            // Validate the frozen parameter values, not today's changed definitions or values.
            // SKU availability controls new selection, not fulfillment of saved snapshots.
            var snapshot=JsonSerializer.Deserialize<List<ParameterSnapshot>>(line.ParameterSnapshot)??[];
            ProductParameters.Validate(snapshot.Select(s=>new ParameterDefinition{Id=s.Id,Label=s.Label,Kind=s.Kind,Required=s.Required,Active=true}).ToArray(),snapshot.Where(s=>s.Value is not null).Select(s=>s.Value!).ToArray());
        }
    }
    private sealed class ParameterSnapshot{public Guid Id{get;set;}public string Label{get;set;}="";public string Kind{get;set;}="";public bool Required{get;set;}public ParameterValue? Value{get;set;}}
    public Task<Guid> ActAsync(SalesAction cmd,string action)=>Write((db,a)=>ActWithinAsync(db,a,cmd,action));
 internal static async Task<Guid> ActWithinAsync(IWorkspace db,Actor a,SalesAction cmd,string action)
    {
        var q=await Load(db,a,cmd.Id,false);var permission=action switch{"review"=>"quotation.discount.approve","issue" or "void"=>"quotation.issue","accept" or "decline"=>"quotation.accept","revise"=>"quotation.write",_=>throw new RuleViolation("未知操作。")};
        ResourceAuthorization.For("quotation",q.Access).Require(a,permission,"quotation.amount.read");
        return await Once(db,a,"quotation."+action,cmd.Key,cmd,async()=>
        {
            Version(q,cmd.Version);var flow=await DocumentFlowService.ValidateActionWithinAsync(db,a,new("quotation",q.Id,q.VersionId),action,cmd.FlowTransition);var note=cmd.Note;Rules.Length(note,1000);
            switch(action)
            {
                case "review":State(q,"draft");if(!q.NeedsReview)throw new RuleViolation("当前报价无需优惠复核。");note=Rules.Required(note,"复核说明",1000);break;
                case "issue":State(q,"draft");if(q.ValidUntil<BusinessDate.Today)throw new RuleViolation("报价已过期，请修改有效期。");if(q.NeedsReview&&q.ReviewedBy is null)throw new RuleViolation("价格调整须先完成优惠复核。");var c=await db.CustomerAsync(a.CompanyId,q.CustomerId);if(c?.Active!=true)throw new RuleViolation("客户已停用。");await CheckProducts(db,a,q,false);break;
                case "accept":State(q,"issued");if(q.ValidUntil<BusinessDate.Today)throw new RuleViolation("报价已过期，请新建修订版。");note=Rules.Required(note,"客户接受凭据或说明",1000);break;
                case "decline":State(q,"issued");note=Rules.Required(note,"客户拒绝说明",1000);break;
                case "void":State(q,"draft","issued");note=Rules.Required(note,"作废说明",1000);break;
                case "revise":State(q,"issued","accepted","declined","void");var revised=await db.ReviseQuoteAsync(a,q);await DocumentFlowService.InitializeWithinAsync(db,a,new("quotation",revised));return revised;
            }
            await db.QuoteActionAsync(a,q,action,note);await DocumentFlowService.CompleteActionWithinAsync(db,a,flow,note);return q.Id;
        });
    }
    public Task<Guid> ConvertAsync(ConvertQuote cmd)=>Write((db,a)=>ConvertWithinAsync(db,a,cmd));
    internal static async Task<Guid> ConvertWithinAsync(IWorkspace db,Actor a,ConvertQuote cmd,QuotationOrderIdentity? identity=null)
    {
        var q=await Load(db,a,cmd.Id,false);RequireConversion(a,q);
        if(identity is not null&&(identity.Id==Guid.Empty||identity.Lines.Count!=q.Lines.Count||!identity.Lines.Keys.ToHashSet().SetEquals(q.Lines.Select(l=>l.Id))||identity.Lines.Values.Any(id=>id==Guid.Empty)||identity.Lines.Values.Distinct().Count()!=identity.Lines.Count))throw new RuleViolation("转换目标标识无效，请重新准备。");
        return await Once(db,a,"quotation.convert",cmd.Key,identity is null?(object)cmd:new{Command=cmd,Identity=identity},async()=>
        {
            Version(q,cmd.Version);State(q,"accepted");await DocumentFlowService.EnsureTerminalWithinAsync(db,a,new("quotation",q.Id,q.VersionId));EnsureQuoteNotConverted(q);
            ValidateConversion(q,cmd.OrderDate,cmd.DeliveryDate);
            await CheckProducts(db,a,q,false);var converted=await db.ConvertQuoteAsync(a,q,cmd,identity);await DocumentFlowService.InitializeWithinAsync(db,a,new("order",converted));return converted;
        });
    }
    // 页面和小易共用转单校验，删除订单也不重置报价的成交历史。
    internal static void EnsureQuoteNotConverted(SalesDocument q)
    {
        if(q.OrderId is not null)throw new RuleViolation(q.OrderDeleted?"原订单已删除；如需重新成交，请复制为新报价。":"这张报价已生成订单，请查看原订单。");
    }
    internal static void RequireConversion(Actor a,SalesDocument q)
    {
        ResourceAuthorization.For("quotation",q.Access).Require(a,"quotation.convert","quotation.amount.read");
        var target=DocumentOwners.Access(a,q.OwnerId);a.Require("order.write",target);a.Require("order.view",target);a.Require("order.amount.read",target);
    }
    private static void ValidateConversion(SalesDocument q,DateOnly orderDate,DateOnly? deliveryDate)
    {
        BusinessExecutor.NumberingDate(orderDate);
        if(deliveryDate<orderDate || q.Lines.Any(l=>l.DeliveryDate<orderDate))throw new RuleViolation("交期不能早于订单日期。");
    }
    public Task<Guid> AcceptAndConvertAsync(AcceptAndConvertQuote cmd)=>Write(async(db,a)=>
    {
        var q=await Load(db,a,cmd.Id,false);RequireConversion(a,q);ResourceAuthorization.For("quotation",q.Access).Require(a,"quotation.accept");
        return await Once(db,a,"quotation.accept.convert",cmd.Key,cmd,async()=>
        {
            Version(q,cmd.Version);State(q,"issued");var flow=await DocumentFlowService.ValidateActionWithinAsync(db,a,new("quotation",q.Id,q.VersionId),"accept");
            EnsureQuoteNotConverted(q);
            if(q.ValidUntil<BusinessDate.Today)throw new RuleViolation("报价已过期，请新建修订版。");
            var note=Rules.Required(cmd.AcceptanceNote,"客户接受凭据或说明",1000);
            ValidateConversion(q,cmd.OrderDate,cmd.DeliveryDate);
            if((await db.CustomerAsync(a.CompanyId,q.CustomerId))?.Active!=true)throw new RuleViolation("客户已停用。");
            await CheckProducts(db,a,q,false);
            await db.QuoteActionAsync(a,q,"accept",note);await DocumentFlowService.CompleteActionWithinAsync(db,a,flow,note);q.Version++;await DocumentFlowService.EnsureTerminalWithinAsync(db,a,new("quotation",q.Id,q.VersionId));
            var converted=await db.ConvertQuoteAsync(a,q,new(q.Id,q.Version,cmd.Key,cmd.OrderDate,cmd.DeliveryDate));await DocumentFlowService.InitializeWithinAsync(db,a,new("order",converted));return converted;
        });
    });
    public Task<Guid> SaveDeliveryAsync(OrderDelivery cmd)=>Write((db,a)=>SaveDeliveryPlanWithinAsync(db,a,
        new(cmd.Id,cmd.Version,cmd.Key,cmd.Recipient,cmd.Phone,cmd.ShippingAddress,cmd.CustomerPo,cmd.Instructions,cmd.Dates.ToDictionary(x=>x.Key,x=>(DateOnly?)x.Value)){Contact=cmd.Contact,RecipientContactId=cmd.RecipientContactId,ShippingAddressId=cmd.ShippingAddressId},
        "order.delivery",cmd with{Dates=cmd.Dates.OrderBy(x=>x.Key).ToDictionary()}));
    public Task<Guid> SaveDeliveryPlanAsync(OrderDeliveryPlan cmd)=>Write((db,a)=>SaveDeliveryPlanWithinAsync(db,a,cmd,"order.delivery.plan",cmd with{Dates=cmd.Dates.OrderBy(x=>x.Key).ToDictionary()}));
    // Shared transaction boundary for the page and confirmed agent proposals.
    internal static async Task<Guid> SaveDeliveryPlanWithinAsync(IWorkspace db,Actor a,OrderDeliveryPlan cmd,string action,object input)
    {
        var o=await Load(db,a,cmd.Id,true);ResourceAuthorization.For("order",o.Access).Require(a,"order.write");
        return await Once(db,a,action,cmd.Key,input,async()=>
        {
            Version(o,cmd.Version);State(o,"draft","confirmed");if(o.Status=="draft")await DocumentFlowService.EnsureEditableWithinAsync(db,a,new("order",o.Id));Rules.Length(cmd.Recipient,80);Rules.Length(cmd.Phone,50);Rules.Length(cmd.ShippingAddress,500);Rules.Length(cmd.CustomerPo,100);Rules.Length(cmd.Instructions,1000);Rules.Length(cmd.ChangeReason,1000);
            if(o.Status=="confirmed")Rules.Required(cmd.ChangeReason,"交付资料变更原因",1000);
            if(!cmd.Dates.Keys.ToHashSet().SetEquals(o.Lines.Select(l=>l.Id))||cmd.Dates.Values.Any(d=>d<o.Date))throw new RuleViolation("交期须不早于订单日期，未约定时可以留空。");
            if(o.Status=="confirmed")await db.CaptureOrderSnapshotAsync(a,o,"existing");
            var contact=await DocumentContactService.Resolve(db,a,o.CustomerId,cmd.Contact,o.BusinessContact);
            await DocumentContactService.ValidateShipping(db,a,o.CustomerId,cmd.RecipientContactId,cmd.ShippingAddressId,o.RecipientContactId,o.ShippingAddressId);
            await db.SaveOrderDeliveryAsync(a,o,cmd with{Contact=contact});return o.Id;
        });
    }
    public Task<Guid> ConfirmAsync(SalesAction cmd)=>Write((db,a)=>ConfirmWithinAsync(db,a,cmd));
 internal static async Task<Guid> ConfirmWithinAsync(IWorkspace db,Actor a,SalesAction cmd)
    {
        var o=await Load(db,a,cmd.Id,true);ResourceAuthorization.For("order",o.Access).Require(a,"order.confirm","order.amount.read");
        return await Once(db,a,"order.confirm",cmd.Key,cmd,async()=>
        {
            Version(o,cmd.Version);State(o,"draft");var flow=await DocumentFlowService.ValidateActionWithinAsync(db,a,new("order",o.Id),"confirm",cmd.FlowTransition);
            if(o.NeedsReview&&o.ReviewedBy is null)throw new RuleViolation("价格调整须先完成优惠复核。");
            if((await db.CustomerAsync(a.CompanyId,o.CustomerId))?.Active!=true)throw new RuleViolation("客户已停用。");
            if(o.Lines.Any(l=>l.DeliveryDate<o.Date))throw new RuleViolation("交期不能早于订单日期。");await CheckProducts(db,a,o,true);await db.ConfirmOrderAsync(a,o);await DocumentFlowService.CompleteActionWithinAsync(db,a,flow,cmd.Note);return o.Id;
        });
    }
}
