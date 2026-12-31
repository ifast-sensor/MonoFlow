using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
    public async Task<OrderEndChecks> OrderEndChecksAsync(Guid company,Guid order)=> (await One<OrderEndChecks>("""
        SELECT
        (EXISTS(SELECT FROM contract_receipts r WHERE r.company_id=@company AND r.order_id=@order AND r.reversal_of IS NULL AND NOT EXISTS(SELECT FROM contract_receipts x WHERE x.reversal_of=r.id))
         OR EXISTS(SELECT FROM contract_invoices i WHERE i.company_id=@company AND i.order_id=@order AND i.reversal_of IS NULL AND NOT EXISTS(SELECT FROM contract_invoices x WHERE x.reversal_of=i.id))) AS has_settlement_records,
        (SELECT count(*) FROM work_items w WHERE w.company_id=@company AND w.status='open' AND (w.order_id=@order OR w.contract_id IN (SELECT id FROM contracts WHERE company_id=@company AND order_id=@order))) AS open_work_items,
        (SELECT count(*) FROM shipments s WHERE company_id=@company AND status='draft' AND (order_id=@order OR EXISTS(SELECT 1 FROM shipment_source_orders so WHERE so.company_id=s.company_id AND so.shipment_id=s.id AND so.order_id=@order))) AS draft_shipments,
        (SELECT count(*) FROM shipments s WHERE s.company_id=@company AND s.status='posted' AND EXISTS(
            SELECT 1 FROM shipment_items i WHERE i.company_id=s.company_id AND i.shipment_id=s.id AND i.order_id=@order AND i.quantity>coalesce((SELECT sum(ci.quantity) FROM shipment_correction_items ci WHERE ci.company_id=i.company_id AND ci.shipment_item_id=i.id),0))) AS unreceived_shipments,
        EXISTS(SELECT 1 FROM shipment_items i JOIN shipments s ON s.company_id=i.company_id AND s.id=i.shipment_id
            WHERE i.company_id=@company AND i.order_id=@order AND i.order_item_id IS NULL AND s.status IN ('posted','received')
              AND i.quantity>coalesce((SELECT sum(ci.quantity) FROM shipment_correction_items ci WHERE ci.company_id=i.company_id AND ci.shipment_item_id=i.id),0)) AS has_effective_supplement,
        (SELECT count(*) FROM contracts c JOIN contract_versions v ON v.company_id=c.company_id AND v.contract_id=c.id AND v.revision=c.current_revision WHERE c.company_id=@company AND c.order_id=@order AND v.status NOT IN('cancelled','terminated')) AS active_contracts,
        (SELECT count(*) FROM contracts c JOIN contract_versions v ON v.company_id=c.company_id AND v.contract_id=c.id AND v.revision=c.current_revision WHERE c.company_id=@company AND c.order_id=@order AND v.status IN ('draft','approved')) AS pending_contracts,
        EXISTS(SELECT 1 FROM contract_versions WHERE company_id=@company AND order_id=@order AND (status IN ('signed','archived') OR signed_file_id IS NOT NULL OR signed_date IS NOT NULL)) AS has_signed_contract
        """,new{company,order}))!;
    public async Task EndOrderAsync(Actor a,SalesDocument o,OrderEndCommand cmd,string status)
    {
        Changed(await Execute("UPDATE orders SET status=@status,ended_at=now(),ended_by=@by,end_reason=@Reason,completion_checked=@CompletionChecked,version=version+1,updated_by=@by,updated_at=now() WHERE company_id=@company AND id=@Id AND version=@Version",new{company=a.CompanyId,by=a.Id,cmd.Id,cmd.Version,cmd.Reason,cmd.CompletionChecked,status}));
        await Audit(a,status=="closed"?"order.close":"order.cancel",o.Id,System.Text.Json.JsonSerializer.Serialize(new{before=o.Status,after=status,reasonRecorded=true,cmd.CompletionChecked,version=o.Version+1}));
        await Event(a,status=="closed"?"order.close":"order.cancel",o.Id,o.Id);
    }
    public async Task CancelContractAsync(Actor a,Contract c,string reason)
    {
        await BumpContract(a,c);
        Changed(await Execute("UPDATE contract_versions SET status='cancelled',cancelled_at=now(),cancelled_by=@by,cancel_reason=@reason WHERE company_id=@CompanyId AND id=@VersionId",new{c.CompanyId,c.VersionId,by=a.Id,reason}));
        await Audit(a,"contract.cancel",c.Id,System.Text.Json.JsonSerializer.Serialize(new{before=c.Status,after="cancelled",reasonRecorded=true,revision=c.Revision,version=c.Version+1}));
        await Event(a,"contract.cancel",c.Id,c.OrderId);
    }
}
