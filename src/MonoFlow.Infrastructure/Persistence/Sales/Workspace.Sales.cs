using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
    public Task LockSalesAsync(Guid company) => Execute("SELECT pg_advisory_xact_lock(hashtextextended(@company::text,43))",new{company});
    public async Task<Guid?> SalesResultAsync(Guid actor,string action,Guid key,string hash)
    {
        var row=await One<CommandResult>("SELECT hash,result FROM sales_commands WHERE actor_id=@actor AND action=@action AND key=@key",new{actor,action,key});
        if(row is not null && row.Hash!=hash)throw new RuleViolation("重复请求的内容已变化，请重新提交。");
        return row?.Result;
    }
    private sealed class CommandResult {public string Hash{get;set;}="";public Guid Result{get;set;}}
    public Task RecordSalesResultAsync(Guid actor,string action,Guid key,string hash,Guid result)=>Execute("INSERT INTO sales_commands(actor_id,action,key,hash,result) VALUES(@actor,@action,@key,@hash,@result)",new{actor,action,key,hash,result});
    private static readonly string[] MoneyColumns=["negotiated_gross","original_gross","net","tax","gross","terms","discount_reason"];
    private static readonly string[] LineMoneyColumns=["unit_price","gross_unit_price","discount_percent","tax_rate","original_net","original_tax","original_gross","allocated_discount","net","tax","gross","price_revision","tier_minimum","price_source"];
    private static string Financial(string alias,IEnumerable<string> columns,string allowed)=>string.Join(',',columns.Select(c=>$"CASE WHEN {allowed} THEN {alias}.{c} END AS {c}"));
    private static string QuoteSelect(string allowed)=>$"q.id,q.company_id,q.owner_id,u.name AS owner_name,q.customer_id,q.number,q.numbering_date,v.title,v.price_basis,q.version,v.id AS version_id,v.revision,v.status,v.quote_date AS date,v.valid_until,v.currency,v.customer_code,v.customer_name,v.contact_id,v.contact_name,v.contact_phone,v.contact_email,v.handler_name,v.handler_phone,v.handler_email,CASE WHEN {allowed} THEN v.billing_snapshot::text END AS billing_json,v.recipient,v.phone,v.shipping_address,{Financial("v",MoneyColumns,allowed)},CASE WHEN {allowed} THEN v.needs_review ELSE false END AS needs_review,{Financial("v",["reviewed_by","review_note","acceptance_note","accepted_at"],allowed)},coalesce(o.id,q.deleted_order_id) AS order_id,(o.id IS NULL AND q.deleted_order_id IS NOT NULL) AS order_deleted";
    private const string QuoteFrom="FROM quotations q JOIN quotation_versions v ON q.deleted_at IS NULL AND v.quotation_id=q.id AND v.company_id=q.company_id JOIN users u ON u.id=q.owner_id LEFT JOIN orders o ON o.deleted_at IS NULL AND o.source_quotation_id=q.id";
    private const string OrderDeliveryStatusSql="CASE WHEN NOT EXISTS(SELECT 1 FROM order_items ki WHERE ki.company_id=q.company_id AND ki.order_id=q.id AND ki.kind='goods') THEN 'not_required' WHEN NOT EXISTS(SELECT 1 FROM order_delivery_progress dp WHERE dp.company_id=q.company_id AND dp.order_id=q.id AND dp.kind='goods' AND dp.remaining_quantity>0) THEN CASE WHEN EXISTS(SELECT 1 FROM order_delivery_progress dp WHERE dp.company_id=q.company_id AND dp.order_id=q.id AND dp.kind='goods' AND dp.terminated_quantity>0) THEN 'delivery_ended' ELSE 'fulfilled' END WHEN EXISTS(SELECT 1 FROM order_delivery_progress dp WHERE dp.company_id=q.company_id AND dp.order_id=q.id AND dp.kind='goods' AND dp.shipped_quantity>0) THEN 'partial' ELSE 'unshipped' END";
    private const string EffectiveOrderShipment="EXISTS(SELECT 1 FROM shipment_items ri WHERE ri.company_id=rs.company_id AND ri.shipment_id=rs.id AND ri.order_id=q.id AND ri.quantity>coalesce((SELECT sum(rc.quantity) FROM shipment_correction_items rc WHERE rc.company_id=ri.company_id AND rc.shipment_item_id=ri.id),0))";
    private const string OrderReceiptStatusSql="CASE WHEN EXISTS(SELECT 1 FROM shipments rs WHERE rs.company_id=q.company_id AND rs.status='posted' AND "+EffectiveOrderShipment+") THEN 'pending' WHEN EXISTS(SELECT 1 FROM shipments rs WHERE rs.company_id=q.company_id AND rs.status='received' AND "+EffectiveOrderShipment+") THEN 'received' ELSE 'unshipped' END";
    private static string OrderSelect(string allowed)=>$"q.id,q.company_id,q.owner_id,u.name AS owner_name,q.customer_id,q.number,q.numbering_date,q.title,q.price_basis,q.version,q.status,q.order_date AS date,q.currency,q.customer_code,q.customer_name,q.contact_id,q.contact_name,q.contact_phone,q.contact_email,q.recipient_contact_id,q.shipping_address_id,q.recipient,q.phone,q.shipping_address,q.customer_po,CASE WHEN {allowed} THEN q.customer_po_date END AS customer_po_date,CASE WHEN {allowed} THEN q.billing_snapshot::text END AS billing_json,q.delivery_instructions,q.source_quotation_id,q.source_version_id,q.ended_at,{Financial("q",["end_reason"],allowed)},{Financial("q",MoneyColumns,allowed)},CASE WHEN {allowed} THEN q.needs_review ELSE false END AS needs_review,{Financial("q",["reviewed_by","review_note"],allowed)},{OrderDeliveryStatusSql} AS delivery_status,{OrderReceiptStatusSql} AS receipt_status";
    private async Task<List<SalesLine>> Lines(Guid company,Guid parent,bool orders,bool amounts)=> (await Query<SalesLine>($"SELECT id,product_id,source_line_id,position,product_code,product_name,brand,manufacturer,kind,description,group_name,unit,parameter_snapshot::text,specification_json::text,quantity,delivery_date,{Financial("i",LineMoneyColumns,"@amounts")}{(orders?",coalesce((SELECT shipped_quantity FROM order_delivery_progress dp WHERE dp.company_id=i.company_id AND dp.order_id=i.order_id AND dp.order_item_id=i.id),0) AS shipped_quantity,coalesce((SELECT service_completed_quantity FROM order_delivery_progress dp WHERE dp.company_id=i.company_id AND dp.order_item_id=i.id),0) AS service_completed_quantity,coalesce((SELECT p.terminated_quantity FROM order_delivery_progress p WHERE p.company_id=i.company_id AND p.order_item_id=i.id),0) AS terminated_quantity":"")} FROM {(orders?"order_items":"quotation_items")} i WHERE company_id=@company AND {(orders?"order_id":"version_id")}=@parent ORDER BY position",new{company,parent,amounts})).ToList();
    public async Task<SalesDocument?> QuoteAsync(Guid company,Guid id,int? revision=null,bool amounts=true)
    {
        var d=await One<SalesDocument>($"SELECT {QuoteSelect("@amounts")} {QuoteFrom} WHERE q.company_id=@company AND q.id=@id AND v.revision=COALESCE(@revision,q.current_revision)",new{company,id,revision,amounts});
        if(d is not null){d.Lines=await Lines(company,d.VersionId,false,amounts);d.BusinessUsers=await BusinessUsersAsync(company,"quotation",id);}return d;
    }
    public async Task<SalesDocument?> OrderAsync(Guid company,Guid id,bool amounts=true)
    {
        var d=await One<SalesDocument>($"SELECT {OrderSelect("@amounts")} FROM orders q JOIN users u ON q.deleted_at IS NULL AND u.id=q.owner_id WHERE q.company_id=@company AND q.id=@id",new{company,id,amounts});
        if(d is not null){d.BusinessUsers=await BusinessUsersAsync(company,"order",id);d.Lines=await Lines(company,id,true,amounts);d.DeliveryUsers=(await Query<Guid>("SELECT user_id FROM order_delivery_users WHERE company_id=@company AND order_id=@id",new{company,id})).ToHashSet();}return d;
    }
    public async Task<PageResult<SalesDocument>> SalesPageAsync(Actor actor,SalesQuery query,bool orders)
    {
        var module=orders?"order":"quotation";var view=actor.Grants.Where(g=>g.Permission==module+".view").ToArray();var amount=actor.Grants.Where(g=>g.Permission==module+".amount.read").ToArray();
        var allowed=AccessSql(actor,module+".amount.read","q",orders);
        var where="q.company_id=@CompanyId AND (@CustomerId::uuid IS NULL OR q.customer_id=@CustomerId) AND "+AccessSql(actor,module+".view","q",orders)+(orders?"":" AND v.revision=q.current_revision")+$" AND (@Status='all' OR {(orders?"q":"v")}.status=@Status)";
        if(orders&&(query.CollectionStatus!="all"||query.InvoiceStatus!="all"))
        {
            actor.Require("order.amount.read");
            where+=SettlementFilter(actor,query);
        }
        if(orders&&query.DeliveryProgress!="all")
        {
            // Match the displayed progress: fully received orders have their own bucket.
            where+=query.DeliveryProgress switch
            {
                "received"=>$" AND ({OrderDeliveryStatusSql})='fulfilled' AND ({OrderReceiptStatusSql})='received'",
                "fulfilled"=>$" AND ({OrderDeliveryStatusSql})='fulfilled' AND ({OrderReceiptStatusSql})<>'received'",
                _=>$" AND ({OrderDeliveryStatusSql})=@DeliveryProgress"
            };
        }
        var date=orders?"q.order_date":"v.quote_date";var gross=orders?"q.gross":"v.gross";
        where+=$" AND (@DateFrom::date IS NULL OR {date}>=@DateFrom) AND (@DateTo::date IS NULL OR {date}<=@DateTo)";
        if(query.MinGross is not null||query.MaxGross is not null)
        {
            actor.Require(module+".amount.read");where+=" AND "+allowed;
            foreach(var viewer in query.BusinessSearch?.Audience??[]){viewer.Require(module+".amount.read");where+=" AND "+AccessSql(viewer,module+".amount.read","q",orders).Replace("@Id","'"+viewer.Id+"'::uuid");}
            where+=$" AND (@MinGross::numeric IS NULL OR {gross}>=@MinGross) AND (@MaxGross::numeric IS NULL OR {gross}<=@MaxGross)";
        }
        var priority=query.ActiveFirst?(orders?"CASE WHEN q.status='confirmed' THEN 0 WHEN q.status='draft' THEN 1 ELSE 2 END,":"CASE WHEN v.status='issued' THEN 0 WHEN v.status='draft' THEN 1 ELSE 2 END,"):"";
        var page=await BusinessPageAsync<SalesDocument>(orders?OrderSelect(allowed):QuoteSelect(allowed),orders?"FROM orders q JOIN users u ON q.deleted_at IS NULL AND u.id=q.owner_id":QuoteFrom,where,priority+"q.updated_at DESC,q.id",new{actor.CompanyId,actor.Id,all=view.Any(g=>g.Scope==DataScope.All),own=view.Any(g=>g.Scope is DataScope.Owner or DataScope.Business),moneyAll=amount.Any(g=>g.Scope==DataScope.All),moneyOwn=amount.Any(g=>g.Scope is DataScope.Owner or DataScope.Business),query.CustomerId,query.Status,query.DeliveryProgress,receiptDate=BusinessDate.Today,query.Search,query.DateFrom,query.DateTo,query.MinGross,query.MaxGross,pattern=Pattern(query.Search)},query,module,"q",$"q.number ILIKE @pattern ESCAPE '!' OR {(orders?"q":"v")}.customer_name ILIKE @pattern ESCAPE '!' OR {(orders?"q":"v")}.title ILIKE @pattern ESCAPE '!'","lower(q.number)=lower(@searchExact)",allowed);
        {
            var missing=page.Items.Where(d=>string.IsNullOrWhiteSpace(d.Title)).ToArray();
            if(missing.Length>0)
            {
                // Fetch only names from the already-authorized page, once; no price or live catalog dependency.
                var lines=(await Query<OrderTitleLine>(orders?"SELECT order_id,product_name,kind,position FROM order_items WHERE company_id=@CompanyId AND order_id=ANY(@ids) ORDER BY position":"SELECT v.quotation_id AS order_id,i.product_name,i.kind,i.position FROM quotation_items i JOIN quotation_versions v ON v.id=i.version_id AND v.company_id=i.company_id WHERE i.company_id=@CompanyId AND i.version_id=ANY(@versions) ORDER BY i.position",new{actor.CompanyId,ids=missing.Select(d=>d.Id).ToArray(),versions=missing.Select(d=>d.VersionId).ToArray()})).ToLookup(l=>l.OrderId);
                foreach(var document in missing)document.SuggestedTitle=SalesTitles.Create(document.CustomerName,lines[document.Id].Select(l=>new SalesLine{ProductName=l.ProductName,Kind=l.Kind,Position=l.Position}));
            }
        }
        if(orders&&page.Items.Count>0)
        {
            await PopulateSettlements(actor,query,page.Items);
            var quantities = (await Query<OrderQuantityLine>("""
                SELECT i.order_id, i.product_name, i.unit, sum(i.quantity) AS ordered,
                       sum(dp.shipped_quantity) AS shipped, sum(dp.remaining_quantity) AS remaining,
                       sum(dp.terminated_quantity) AS terminated
                FROM order_items i
                JOIN order_delivery_progress dp ON dp.company_id=i.company_id AND dp.order_item_id=i.id
                WHERE i.company_id=@CompanyId AND i.order_id=ANY(@ids) AND i.kind='goods'
                GROUP BY i.order_id, i.product_id, i.product_name, i.unit
                ORDER BY i.order_id, min(i.position), i.product_id, i.unit, i.product_name
                """,new{actor.CompanyId,ids=page.Items.Select(d=>d.Id).ToArray()})).ToLookup(l=>l.OrderId);
            foreach(var document in page.Items)
                document.DeliveryQuantities=quantities[document.Id].Select(l=>
                    new DeliveryQuantity(l.ProductName,l.Unit,l.Ordered,l.Shipped,l.Remaining,l.Terminated)).ToArray();
        }
        return page;
    }
    private sealed class OrderQuantityLine
    {
        public string ProductName{get;set;}="";
        public Guid OrderId{get;set;}public string Unit{get;set;}="";public decimal Ordered{get;set;}public decimal Shipped{get;set;}public decimal Remaining{get;set;}public decimal Terminated{get;set;}
    }
    private sealed class OrderTitleLine
    {
        public Guid OrderId{get;set;}
        public string ProductName{get;set;}="";
        public string Kind{get;set;}="";
        public int Position{get;set;}
    }
    public Task<IReadOnlyList<QuoteRevision>> QuoteRevisionsAsync(Guid company,Guid id)=>Query<QuoteRevision>("SELECT id,revision,status,quote_date AS date,valid_until FROM quotation_versions WHERE company_id=@company AND quotation_id=@id ORDER BY revision DESC",new{company,id});
    private const string LineColumns="id,company_id,source_line_id,position,product_id,product_code,product_name,brand,manufacturer,kind,description,group_name,unit,parameter_snapshot,specification_json,quantity,delivery_date,unit_price,gross_unit_price,discount_percent,tax_rate,original_net,original_tax,original_gross,allocated_discount,net,tax,gross,price_revision,tier_minimum,price_source";
    private async Task InsertLines(Guid company,Guid parent,IEnumerable<SalesLine> lines,bool orders,bool contract=false)
    {
        foreach(var l in lines){var args=new DynamicParameters(l);args.Add("company",company);args.Add("parent",parent);
            await Execute($"INSERT INTO {(contract?"contract_version_items":orders?"order_items":"quotation_items")}({(orders?"order_id":"version_id")},{LineColumns}{(orders?",source_version_id":"")}) VALUES(@parent,@Id,@company,@SourceLineId,@Position,@ProductId,@ProductCode,@ProductName,@Brand,@Manufacturer,@Kind,@Description,@GroupName,@Unit,@ParameterSnapshot::jsonb,@SpecificationJson::jsonb,@Quantity,@DeliveryDate,@UnitPrice,@GrossUnitPrice,@DiscountPercent,@TaxRate,@OriginalNet,@OriginalTax,@OriginalGross,@AllocatedDiscount,@Net,@Tax,@Gross,@PriceRevision,@TierMinimum,@PriceSource{(orders?",(SELECT source_version_id FROM orders WHERE company_id=@company AND id=@parent AND @SourceLineId IS NOT NULL)":"")})",args);}
    }
    private Task InsertVersion(SalesDocument d)=>Execute("""
        INSERT INTO quotation_versions(id,company_id,quotation_id,revision,quote_date,valid_until,title,price_basis,customer_code,customer_name,recipient,phone,shipping_address,contact_id,contact_name,contact_phone,contact_email,handler_name,handler_phone,handler_email,terms,discount_reason,negotiated_gross,original_gross,net,tax,gross,needs_review)
        VALUES(@VersionId,@CompanyId,@Id,@Revision,@Date,@ValidUntil,@Title,@PriceBasis,@CustomerCode,@CustomerName,@Recipient,@Phone,@ShippingAddress,@ContactId,@ContactName,@ContactPhone,@ContactEmail,@HandlerName,@HandlerPhone,@HandlerEmail,@Terms,@DiscountReason,@NegotiatedGross,@OriginalGross,@Net,@Tax,@Gross,@NeedsReview)
        """,d);
    public async Task SaveQuoteAsync(Actor a,QuoteDraft input,Customer customer,List<SalesLine> lines,PricingTotals totals,bool needsReview,SalesDocument? previous)
    {
        var address=customer.Addresses.FirstOrDefault(x=>x.Active&&x.DefaultShipping);var contact=customer.Contacts.FirstOrDefault(x=>x.Active&&x.Primary);
        var ownerId=previous?.OwnerId??input.OwnerId??a.Id;
        var d=new SalesDocument{Id=input.Id,CompanyId=a.CompanyId,CustomerId=customer.Id,Title=previous is null?SalesTitles.Resolve(input.Title,customer.Name,lines):input.Title,PriceBasis=input.PriceBasis,BusinessContact=DocumentContacts.Resolve(customer,input.Contact,previous?.BusinessContact),VersionId=previous?.VersionId??Guid.NewGuid(),Revision=previous?.Revision??1,Date=input.Date,ValidUntil=input.ValidUntil,CustomerCode=previous?.CustomerCode??customer.Code,CustomerName=previous?.CustomerName??customer.Name,Recipient=previous?.Recipient??address?.Recipient??contact?.Name??"",Phone=previous?.Phone??address?.Phone??contact?.Phone??"",ShippingAddress=previous?.ShippingAddress??address?.Line??"",Terms=input.Terms,DiscountReason=input.DiscountReason,NegotiatedGross=input.NegotiatedGross,OriginalGross=totals.OriginalGross,Net=totals.Net,Tax=totals.Tax,Gross=totals.Gross,NeedsReview=needsReview};
        if(previous is null){var numberingDate=input.Date;var number=await Number(a,input.Id,"QT",numberingDate);await Execute("INSERT INTO quotations(id,company_id,owner_id,customer_id,number,numbering_date,created_by,updated_by) VALUES(@Id,@company,@ownerId,@CustomerId,@number,@date,@actor,@actor)",new{input.Id,company=a.CompanyId,actor=a.Id,ownerId,input.CustomerId,number,date=numberingDate});}
        else{await BumpQuote(a,previous);await Execute("UPDATE quotations SET customer_id=@CustomerId WHERE id=@Id AND company_id=@CompanyId",d);await Execute("DELETE FROM quotation_items WHERE company_id=@CompanyId AND version_id=@VersionId; DELETE FROM quotation_versions WHERE company_id=@CompanyId AND id=@VersionId",d);}
        (d.HandlerName,d.HandlerPhone,d.HandlerEmail)=await HandlerSnapshotAsync(a.CompanyId,ownerId);
        await InsertVersion(d);await InsertLines(a.CompanyId,d.VersionId,lines,false);await Event(a,"quotation.save",d.Id,Guid.Empty);await Audit(a,"quotation.save",d.Id,$"草稿 R{d.Revision}；{lines.Count} 行；版本 {input.Version+1}");
    }
    private async Task BumpQuote(Actor a,SalesDocument q)=>Changed(await Execute("UPDATE quotations SET version=version+1,updated_by=@actor,updated_at=now() WHERE company_id=@CompanyId AND id=@Id AND version=@Version",new{q.CompanyId,q.Id,q.Version,actor=a.Id}));
    public async Task QuoteActionAsync(Actor a,SalesDocument q,string action,string note)
    {
        await BumpQuote(a,q);
        var sql=action switch{
            "review"=>"reviewed_by=@actor,review_note=@note",
            "issue"=>"status='issued',issued_at=now()",
            "accept"=>"status='accepted',accepted_at=now(),acceptance_note=@note",
            "decline"=>"status='declined',acceptance_note=@note",
            "void"=>"status='void',acceptance_note=@note",
            _=>throw new RuleViolation("未知报价操作。")};
        await Execute($"UPDATE quotation_versions SET {sql} WHERE company_id=@CompanyId AND id=@VersionId",new{q.CompanyId,q.VersionId,actor=a.Id,note});
        await Event(a,"quotation."+action,q.Id,Guid.Empty);await Audit(a,"quotation."+action,q.Id,$"R{q.Revision}；版本 {q.Version+1}");
    }
    public async Task<Guid> ReviseQuoteAsync(Actor a,SalesDocument q)
    {
        await BumpQuote(a,q);q.VersionId=Guid.NewGuid();q.Revision++;q.ValidUntil=BusinessDate.Today.AddDays(30);q.Date=BusinessDate.Today;
        await Execute("UPDATE quotations SET current_revision=@Revision WHERE id=@Id AND company_id=@CompanyId",q);
        (q.HandlerName,q.HandlerPhone,q.HandlerEmail)=await HandlerSnapshotAsync(a.CompanyId,q.OwnerId);
        await InsertVersion(q);await SaveBillingAsync("quotation_versions",a.CompanyId,q.VersionId,q.Billing);await InsertLines(a.CompanyId,q.VersionId,q.Lines,false);await Audit(a,"quotation.revise",q.Id,$"创建 R{q.Revision}");return q.Id;
    }
    public async Task<Guid> ConvertQuoteAsync(Actor a,SalesDocument q,ConvertQuote cmd,QuotationOrderIdentity? identity=null)
    {
        var id=identity?.Id??Guid.NewGuid();var numberingDate=cmd.OrderDate;var number=await Number(a,id,"SO",numberingDate);var args=new DynamicParameters(q);args.Add("orderId",id);args.Add("by",a.Id);args.Add("owner",q.OwnerId);args.Add("orderNumber",number);args.Add("numberDate",numberingDate);args.Add("orderDate",cmd.OrderDate);
        args.Add("Title",SalesTitles.Resolve(q.Title,q.CustomerName,q.Lines));
        await Execute("""
            INSERT INTO orders(id,company_id,owner_id,customer_id,number,numbering_date,order_date,source_quotation_id,source_version_id,title,price_basis,customer_code,customer_name,recipient,phone,shipping_address,contact_id,contact_name,contact_phone,contact_email,terms,discount_reason,negotiated_gross,original_gross,net,tax,gross,created_by,updated_by)
            VALUES(@orderId,@CompanyId,@owner,@CustomerId,@orderNumber,@numberDate,@orderDate,@Id,@VersionId,@Title,@PriceBasis,@CustomerCode,@CustomerName,@Recipient,@Phone,@ShippingAddress,@ContactId,@ContactName,@ContactPhone,@ContactEmail,@Terms,@DiscountReason,@NegotiatedGross,@OriginalGross,@Net,@Tax,@Gross,@by,@by)
            """,args);
        foreach(var l in q.Lines){l.SourceLineId=l.Id;l.Id=identity?.Lines[l.Id]??Guid.NewGuid();l.DeliveryDate??=cmd.DeliveryDate;}
        await InsertLines(a.CompanyId,id,q.Lines,true);await SaveBillingAsync("orders",a.CompanyId,id,q.Billing);await BumpQuote(a,q);await Audit(a,"quotation.convert",q.Id,$"R{q.Revision} → 订单 {number}");await Audit(a,"order.create",id,$"来自报价 {q.Number} R{q.Revision}");return id;
    }
    public async Task SaveOrderDeliveryAsync(Actor a,SalesDocument o,OrderDeliveryPlan cmd)
    {
        Changed(await Execute("UPDATE orders SET recipient=@Recipient,phone=@Phone,shipping_address=@ShippingAddress,customer_po=@CustomerPo,delivery_instructions=@Instructions,updated_by=@by,updated_at=now(),version=version+1 WHERE company_id=@company AND id=@Id AND version=@Version",new{cmd.Recipient,cmd.Phone,cmd.ShippingAddress,cmd.CustomerPo,cmd.Instructions,by=a.Id,company=a.CompanyId,cmd.Id,cmd.Version}));
        foreach(var d in cmd.Dates)Changed(await Execute("UPDATE order_items SET delivery_date=@date WHERE company_id=@CompanyId AND order_id=@Id AND id=@line",new{a.CompanyId,cmd.Id,line=d.Key,date=d.Value}));
        await SaveBusinessContactAsync("orders",a.CompanyId,o.Id,cmd.Contact??o.BusinessContact);
        await Execute("UPDATE orders SET recipient_contact_id=@RecipientContactId,shipping_address_id=@ShippingAddressId WHERE company_id=@company AND id=@Id",new{company=a.CompanyId,cmd.Id,cmd.RecipientContactId,cmd.ShippingAddressId});
        await Event(a,"order.delivery",o.Id,o.Id);await Audit(a,"order.delivery",o.Id,System.Text.Json.JsonSerializer.Serialize(new{
            before=new{o.BusinessContact,o.RecipientContactId,o.ShippingAddressId,o.Recipient,o.Phone,o.ShippingAddress,o.CustomerPo,o.DeliveryInstructions,Dates=o.Lines.ToDictionary(l=>l.Id,l=>l.DeliveryDate)},
            after=new{cmd.Contact,cmd.RecipientContactId,cmd.ShippingAddressId,cmd.Recipient,cmd.Phone,cmd.ShippingAddress,cmd.CustomerPo,cmd.Instructions,cmd.Dates},cmd.ChangeReason,version=cmd.Version+1}));
    }
    public async Task ConfirmOrderAsync(Actor a,SalesDocument o)
    {
        Changed(await Execute("UPDATE orders SET status='confirmed',confirmed_at=now(),updated_by=@actor,updated_at=now(),version=version+1 WHERE company_id=@CompanyId AND id=@Id AND version=@Version",new{o.CompanyId,o.Id,o.Version,actor=a.Id}));
        o.Status="confirmed";o.Version++;await CaptureOrderSnapshotAsync(a,o,"confirmation");
        await Event(a,"order.confirm",o.Id,o.Id);await Audit(a,"order.confirm",o.Id,$"订单确认；版本 {o.Version}");
    }
}
