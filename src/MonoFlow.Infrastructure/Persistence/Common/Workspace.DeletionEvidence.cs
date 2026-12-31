using MonoFlow.Domain;

namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
    // 单独删除来源时不级联删除下游单据，也不改变其原始授权范围。
    private Task<bool> NeedsRetainedSource(Guid company,string kind,Guid id)
    {
        var sql=kind switch
        {
            "quotation"=>"""
                SELECT 1 FROM orders WHERE company_id=@company AND source_quotation_id=@id
                UNION ALL SELECT 1 FROM commercial_copy_sources WHERE company_id=@company AND source_quotation_id=@id
                """,
            "order"=>"""
                SELECT 1 FROM contracts WHERE company_id=@company AND order_id=@id
                UNION ALL SELECT 1 FROM shipments WHERE company_id=@company AND order_id=@id
                UNION ALL SELECT 1 FROM shipment_source_orders WHERE company_id=@company AND order_id=@id
                UNION ALL SELECT 1 FROM commercial_copy_sources WHERE company_id=@company AND source_order_id=@id
                UNION ALL SELECT 1 FROM fulfillment_records WHERE company_id=@company AND order_id=@id AND kind<>'replacement'
                """,
            "loan"=>"SELECT 1 FROM shipments WHERE company_id=@company AND loan_id=@id",
            _=>null
        };
        return sql is null ? Task.FromResult(false) : One<bool>($"SELECT EXISTS({sql})",new{company,id});
    }

    private async Task RetainDeletionEvidence(Actor actor, string kind, Guid id, bool special)
    {
        var args=new { company=actor.CompanyId, kind, id, by=actor.Id };
        if (kind is "order" or "quotation")
            await Execute("""
                INSERT INTO document_deletion_evidence
                SELECT company_id,target_id,'copy',jsonb_build_object('commercial_copy_sources',jsonb_build_array(to_jsonb(c)))
                FROM commercial_copy_sources c WHERE company_id=@company AND kind=@kind AND target_id=@id;
                DELETE FROM commercial_copy_sources WHERE company_id=@company AND kind=@kind AND target_id=@id;
                """,args);
        if (!special) return;
        if (kind=="quotation")
            await Execute("""
                INSERT INTO document_deletion_evidence
                SELECT @company,@id,'quotation',jsonb_build_object('quotation',to_jsonb(q),
                    'versions',(SELECT jsonb_agg(to_jsonb(v)) FROM quotation_versions v WHERE v.company_id=@company AND v.quotation_id=@id))
                FROM quotations q WHERE q.company_id=@company AND q.id=@id;
                """,args);
        if (kind=="order")
            await Execute("""
                INSERT INTO document_deletion_evidence
                SELECT @company,@id,'order',jsonb_build_object('order',to_jsonb(o),
                    'lines',(SELECT jsonb_agg(to_jsonb(i)) FROM order_items i WHERE i.company_id=@company AND i.order_id=@id),
                    'attachments',(SELECT jsonb_agg(to_jsonb(f)) FROM document_attachments_read f WHERE f.company_id=@company AND f.order_id=@id),
                    'invoices',(SELECT jsonb_agg(to_jsonb(i)) FROM contract_invoices i WHERE i.company_id=@company AND i.order_id=@id),
                    'receipts',(SELECT jsonb_agg(to_jsonb(r)) FROM contract_receipts r WHERE r.company_id=@company AND r.order_id=@id),
                    'evidenceLinks',(SELECT jsonb_agg(link) FROM (
                        SELECT r.id,r.attachment_id,'receipt' AS ledger FROM contract_receipts r
                        JOIN document_attachments f ON f.company_id=r.company_id AND f.id=r.attachment_id
                        WHERE f.company_id=@company AND f.order_id=@id AND r.contract_id IS NOT NULL
                        UNION ALL SELECT i.id,i.attachment_id,'invoice' FROM contract_invoices i
                        JOIN document_attachments f ON f.company_id=i.company_id AND f.id=i.attachment_id
                        WHERE f.company_id=@company AND f.order_id=@id AND i.contract_id IS NOT NULL
                    ) link),
                    'confirmations',(SELECT jsonb_agg(to_jsonb(c)) FROM order_confirmation_snapshots c WHERE c.company_id=@company AND c.order_id=@id),
                    'fulfillment',(SELECT jsonb_agg(to_jsonb(r)) FROM fulfillment_records r WHERE r.company_id=@company AND r.order_id=@id))
                FROM orders o WHERE o.company_id=@company AND o.id=@id;
                INSERT INTO document_deletion_evidence
                SELECT @company,@id,'service',jsonb_build_object('service_completions',jsonb_agg(to_jsonb(c)),
                    'service_completion_reversals',coalesce(jsonb_agg(to_jsonb(r)) FILTER(WHERE r.id IS NOT NULL),'[]'::jsonb),
                    'lines',jsonb_agg(to_jsonb(i)))
                FROM service_completions c LEFT JOIN service_completion_reversals r ON r.company_id=c.company_id AND r.completion_id=c.id
                JOIN order_items i ON i.company_id=c.company_id AND i.id=c.order_item_id
                WHERE c.company_id=@company AND c.order_id=@id HAVING count(*)>0;
                DELETE FROM service_completion_reversals r USING service_completions c
                WHERE r.company_id=c.company_id AND r.completion_id=c.id AND c.company_id=@company AND c.order_id=@id;
                DELETE FROM service_completions WHERE company_id=@company AND order_id=@id;
                """,args);
        if (kind=="shipment")
            await Execute("""
                INSERT INTO document_deletion_evidence
                SELECT @company,@id,'shipment',jsonb_build_object('shipment',to_jsonb(s),
                    'lines',(SELECT jsonb_agg(to_jsonb(i)) FROM shipment_items i WHERE i.company_id=s.company_id AND i.shipment_id=s.id),
                    'serials',(SELECT jsonb_agg(to_jsonb(n)) FROM shipment_item_serials n JOIN shipment_items i ON i.company_id=n.company_id AND i.id=n.shipment_item_id WHERE i.company_id=s.company_id AND i.shipment_id=s.id),
                    'corrections',(SELECT jsonb_agg(to_jsonb(c)) FROM shipment_corrections c WHERE c.company_id=s.company_id AND c.shipment_id=s.id),
                    'correctionItems',(SELECT jsonb_agg(to_jsonb(c)) FROM shipment_correction_items c WHERE c.company_id=s.company_id AND c.shipment_id=s.id),
                    'shipment_returns',(SELECT jsonb_agg(to_jsonb(r)) FROM shipment_returns r WHERE r.company_id=@company AND r.shipment_id=@id),
                    'fulfillment',(SELECT jsonb_agg(to_jsonb(r)) FROM fulfillment_records r WHERE r.company_id=@company AND r.resource_id=@id),
                    'receipts',(SELECT jsonb_agg(to_jsonb(r)) FROM shipment_receipt_files r WHERE r.company_id=@company AND r.shipment_id=@id),
                    'attachments',(SELECT jsonb_agg(to_jsonb(f)) FROM document_attachments_read f WHERE f.company_id=@company AND f.shipment_id=@id))
                FROM shipments s WHERE s.company_id=@company AND s.id=@id;
                DELETE FROM shipment_receipt_files WHERE company_id=@company AND shipment_id=@id;
                DELETE FROM shipment_returns WHERE company_id=@company AND shipment_id=@id;
                DELETE FROM shipment_correction_items WHERE company_id=@company AND shipment_id=@id;
                DELETE FROM shipment_corrections WHERE company_id=@company AND shipment_id=@id;
                """,args);
        if (kind=="contract")
            await Execute("""
                INSERT INTO document_deletion_evidence
                SELECT @company,@id,'contract',jsonb_build_object('contract',to_jsonb(c),
                    'versions',(SELECT jsonb_agg(to_jsonb(v)) FROM contract_versions v WHERE v.company_id=@company AND v.contract_id=@id),
                    'contract_termination_evidence',(SELECT jsonb_agg(to_jsonb(t)) FROM contract_termination_evidence t WHERE t.company_id=@company AND t.contract_id=@id),
                    'invoices',(SELECT jsonb_agg(to_jsonb(r)) FROM contract_invoices r WHERE r.company_id=@company AND r.contract_id=@id),
                    'receipts',(SELECT jsonb_agg(to_jsonb(r)) FROM contract_receipts r WHERE r.company_id=@company AND r.contract_id=@id),
                    'attachments',(SELECT jsonb_agg(to_jsonb(f)) FROM document_attachments_read f WHERE f.company_id=@company AND f.contract_id=@id),
                    'loans',(SELECT jsonb_agg(l.id) FROM loans l WHERE l.company_id=@company AND l.contract_id=@id))
                FROM contracts c WHERE c.company_id=@company AND c.id=@id;
                DELETE FROM contract_termination_evidence WHERE company_id=@company AND contract_id=@id;
                UPDATE loans SET contract_id=NULL,version=version+1,updated_by=@by,updated_at=clock_timestamp()
                WHERE company_id=@company AND contract_id=@id;
                """,args);
        if (kind is "order" or "contract") await ArchiveSettlementAsync(actor,kind,id);
        if (kind=="loan")
            await Execute("""
                INSERT INTO document_deletion_evidence
                SELECT @company,@id,'loan',jsonb_build_object('loan',to_jsonb(l),
                    'lines',(SELECT jsonb_agg(to_jsonb(i)) FROM loan_items i WHERE i.company_id=@company AND i.loan_id=@id),
                    'serials',(SELECT jsonb_agg(to_jsonb(n)) FROM loan_item_serials n WHERE n.company_id=@company AND n.loan_id=@id),
                    'loan_returns',(SELECT jsonb_agg(to_jsonb(r)) FROM loan_returns r WHERE r.company_id=@company AND r.loan_id=@id))
                FROM loans l WHERE l.company_id=@company AND l.id=@id;
                DELETE FROM loan_returns WHERE company_id=@company AND loan_id=@id;
                """,args);
    }
}
