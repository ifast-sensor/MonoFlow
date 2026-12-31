using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
    public Task<IReadOnlyList<Guid>> OrderAdjustmentProtectedLineIdsAsync(Guid company,Guid order,Guid[] lineIds)=>Query<Guid>("""
        SELECT i.order_item_id FROM shipment_items i JOIN shipments s ON s.company_id=i.company_id AND s.id=i.shipment_id
        WHERE i.company_id=@company AND i.order_id=@order AND i.order_item_id=ANY(@lineIds) AND (s.status<>'draft' OR s.posted_at IS NOT NULL)
        UNION SELECT order_item_id FROM service_completions WHERE company_id=@company AND order_id=@order AND order_item_id=ANY(@lineIds)
        """,new{company,order,lineIds});
    public Task<IReadOnlyList<Guid>> OrderAdjustmentShipmentIdsAsync(Guid company,Guid order,Guid[] lineIds)=>Query<Guid>("SELECT s.id FROM shipments s WHERE s.company_id=@company AND s.status='draft' AND EXISTS(SELECT 1 FROM shipment_items i WHERE i.company_id=s.company_id AND i.shipment_id=s.id AND i.order_id=@order AND i.order_item_id=ANY(@lineIds)) ORDER BY s.id",new{company,order,lineIds});
    public Task<IReadOnlyList<OrderAdjustmentContract>> OrderAdjustmentContractsAsync(Guid company,Guid order,Guid[] lineIds)=>Query<OrderAdjustmentContract>("""
        SELECT c.id,c.number,c.version,v.id AS version_id,i.source_line_id AS order_item_id,i.specification_json::text
        FROM contracts c JOIN contract_versions v ON v.company_id=c.company_id AND v.contract_id=c.id
        JOIN contract_version_items i ON i.company_id=v.company_id AND i.version_id=v.id
        WHERE c.company_id=@company AND c.order_id=@order AND i.source_line_id=ANY(@lineIds)
          AND ((v.revision=c.current_revision AND v.status NOT IN ('cancelled','terminated')) OR v.status IN ('signed','archived') OR v.signed_file_id IS NOT NULL OR v.signed_date IS NOT NULL)
        ORDER BY c.id,v.id,i.source_line_id
        """,new{company,order,lineIds});
    public async Task SaveOrderAdjustmentAsync(Actor a,SalesDocument before,OrderDraft input,ContactSnapshot contact,IReadOnlyList<SalesLine> lines,IReadOnlyList<OrderAdjustmentShipment> shipments)
    {
        if(lines.Any(l=>l.ProductId!=before.Lines.Single(b=>b.Id==l.Id).ProductId))await Execute("SET CONSTRAINTS shipment_items_order_product_fk DEFERRED");
        Changed(await Execute("UPDATE orders SET title=@Title,version=version+1,updated_by=@actor,updated_at=now() WHERE company_id=@CompanyId AND id=@Id AND version=@Version AND status='confirmed'",new{a.CompanyId,input.Id,input.Version,input.Title,actor=a.Id}));
        if(contact!=before.BusinessContact)await SaveBusinessContactAsync("orders",a.CompanyId,input.Id,contact);
        // Reserve a separate position range while reordering; never delete rows with fulfillment links.
        await Execute("UPDATE order_items SET position=position+1000000 WHERE company_id=@CompanyId AND order_id=@Id",new{a.CompanyId,input.Id});
        foreach(var l in lines)Changed(await Execute("UPDATE order_items SET position=@Position,description=@Description,group_name=@GroupName,product_id=@ProductId,product_code=@ProductCode,product_name=@ProductName,brand=@Brand,manufacturer=@Manufacturer,parameter_snapshot=@ParameterSnapshot::jsonb,specification_json=@SpecificationJson::jsonb WHERE company_id=@company AND order_id=@order AND id=@Id",new{company=a.CompanyId,order=input.Id,l.Id,l.Position,l.Description,l.GroupName,l.ProductId,l.ProductCode,l.ProductName,l.Brand,l.Manufacturer,l.ParameterSnapshot,l.SpecificationJson}));
        static object Content(string title,ContactSnapshot contact,IEnumerable<SalesLine> rows)=>new{title,contact,lines=rows.Select(l=>new{l.Id,l.Position,l.ProductId,l.ProductCode,l.ProductName,l.Brand,l.Manufacturer,l.ParameterSnapshot,l.Description,l.GroupName,specification=LineSpecification.Read(l.SpecificationJson)})};
        await Audit(a,"order.adjust",input.Id,System.Text.Json.JsonSerializer.Serialize(new{reason=input.AdjustmentReason,basis=input.AdjustmentBasis,shipments=shipments.Select(s=>new{s.Id,s.Version}),before=Content(before.Title,before.BusinessContact,before.Lines),after=Content(input.Title,contact,lines),version=input.Version+1}));
        foreach(var shipment in shipments)
        {
            Changed(await Execute("UPDATE shipments SET version=version+1,updated_by=@actor,updated_at=now() WHERE company_id=@company AND id=@Id AND version=@Version AND status='draft'",new{company=a.CompanyId,shipment.Id,shipment.Version,actor=a.Id}));
            foreach(var line in shipment.Lines)
            {
                var updated=lines.Single(l=>l.Id==line.OrderItemId);var sku=LineSpecification.Read(updated.SpecificationJson);
                Changed(await Execute("UPDATE shipment_items SET product_id=@ProductId,product_code=@ProductCode,product_name=@ProductName,brand=@Brand,manufacturer=@Manufacturer,parameter_snapshot=@ParameterSnapshot::jsonb,specification_id=@SpecificationId,specification_json=@AfterSpecificationJson::jsonb WHERE company_id=@company AND shipment_id=@shipment AND id=@Id AND order_item_id=@OrderItemId",new{company=a.CompanyId,shipment=shipment.Id,line.Id,line.OrderItemId,line.AfterSpecificationJson,updated.ProductId,updated.ProductCode,updated.ProductName,updated.Brand,updated.Manufacturer,updated.ParameterSnapshot,sku.SpecificationId}));
            }
            await Audit(a,"shipment.customization_sync",shipment.Id,System.Text.Json.JsonSerializer.Serialize(new{orderId=input.Id,reason=input.AdjustmentReason,lines=shipment.Lines,version=shipment.Version+1}));
            await Event(a,"shipment.save",shipment.Id,input.Id);
        }
        await Event(a,"order.save",input.Id,input.Id);
    }
    public async Task SaveDirectOrderAsync(Actor a,OrderDraft input,Customer customer,List<SalesLine> lines,PricingTotals totals,bool needsReview,SalesDocument? previous)
    {
        var address=customer.Addresses.FirstOrDefault(x=>x.Active&&x.DefaultShipping);var contact=customer.Contacts.FirstOrDefault(x=>x.Active&&x.Primary);
        var args=new DynamicParameters(input);args.Add("company",a.CompanyId);args.Add("actor",a.Id);args.Add("ownerId",input.OwnerId??a.Id);
        if(previous is null)args.Add("Title",SalesTitles.Resolve(input.Title,customer.Name,lines));
        args.Add("customerCode",customer.Code);args.Add("customerName",customer.Name);
        args.Add("recipient",address?.Recipient??contact?.Name??"");args.Add("phone",address?.Phone??contact?.Phone??"");args.Add("address",address?.Line??"");
        args.Add("needsReview",needsReview);args.Add("originalGross",totals.OriginalGross);args.Add("net",totals.Net);args.Add("tax",totals.Tax);args.Add("gross",totals.Gross);
        if(previous is null)
        {
            args.Add("number",await Number(a,input.Id,"SO",input.Date));
            await Execute("""
                INSERT INTO orders(id,company_id,owner_id,customer_id,number,numbering_date,order_date,title,price_basis,customer_code,customer_name,recipient,phone,shipping_address,terms,discount_reason,negotiated_gross,original_gross,net,tax,gross,needs_review,created_by,updated_by)
                VALUES(@Id,@company,@ownerId,@CustomerId,@number,@Date,@Date,@Title,@PriceBasis,@customerCode,@customerName,@recipient,@phone,@address,@Terms,@DiscountReason,@NegotiatedGross,@originalGross,@net,@tax,@gross,@needsReview,@actor,@actor)
                """,args);
        }
        else
        {
            Changed(await Execute("""
                UPDATE orders SET title=@Title,price_basis=@PriceBasis,terms=@Terms,discount_reason=@DiscountReason,negotiated_gross=@NegotiatedGross,original_gross=@originalGross,net=@net,tax=@tax,gross=@gross,needs_review=@needsReview,reviewed_by=NULL,review_note=NULL,version=version+1,updated_by=@actor,updated_at=now()
                WHERE company_id=@company AND id=@Id AND version=@Version AND status='draft'
                """,args));
            await Execute("DELETE FROM order_items WHERE company_id=@company AND order_id=@Id",args);
        }
        await SaveBusinessContactAsync("orders",a.CompanyId,input.Id,DocumentContacts.Resolve(customer,input.Contact,previous?.BusinessContact));
        await InsertLines(a.CompanyId,input.Id,lines,true);
        await Event(a,"order.save",input.Id,input.Id);await Audit(a,"order.save",input.Id,System.Text.Json.JsonSerializer.Serialize(new{
            sourceQuotationId=previous?.SourceQuotationId,sourceVersionId=previous?.SourceVersionId,
            before=previous is null?null:new{previous.Terms,previous.DiscountReason,previous.NegotiatedGross,previous.Gross,previous.Lines},
            after=new{input.Terms,input.DiscountReason,input.NegotiatedGross,totals.Gross,Lines=lines},version=input.Version+1}));
    }
    public async Task ReviewOrderAsync(Actor a,SalesDocument order,string note)
    {
        Changed(await Execute("UPDATE orders SET reviewed_by=@actor,review_note=@note,updated_by=@actor,updated_at=now(),version=version+1 WHERE company_id=@CompanyId AND id=@Id AND version=@Version",new{order.CompanyId,order.Id,order.Version,actor=a.Id,note}));
        await Audit(a,"order.review",order.Id,$"优惠复核；版本 {order.Version+1}");
    }
}
