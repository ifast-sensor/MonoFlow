using MonoFlow.Domain;

namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
    // Called only after the immutable snapshot, before attachment cleanup, in the deletion transaction.
    private async Task ArchiveSettlementAsync(Actor actor, string kind, Guid id)
    {
        var args = new { company = actor.CompanyId, kind, id, by = actor.Id };
        var owner = kind == "contract" ? "contract_id" : "order_id";
        await Execute($"""
            INSERT INTO document_deletion_files(company_id,document_id,evidence_kind,attachment_id,file_id)
            SELECT @company,@id,@kind,id,file_id FROM document_attachments
            WHERE company_id=@company AND {owner}=@id;
            UPDATE contract_receipts r SET attachment_id=NULL FROM document_attachments f
            WHERE f.company_id=@company AND f.{owner}=@id AND r.company_id=f.company_id AND r.attachment_id=f.id;
            UPDATE contract_invoices i SET attachment_id=NULL FROM document_attachments f
            WHERE f.company_id=@company AND f.{owner}=@id AND i.company_id=f.company_id AND i.attachment_id=f.id;
            """, args);

        // Only an effective contract owns the shared ledger. An unsigned draft must not reset order openings.
        if (kind == "contract")
        {
            var order = await One<Guid?>("""
                UPDATE orders o SET receipts_verified=c.receipts_verified,invoices_verified=c.invoices_verified,
                    version=o.version+1,updated_by=@by,updated_at=clock_timestamp()
                FROM contracts c WHERE c.company_id=@company AND c.id=@id
                  AND o.company_id=c.company_id AND o.id=c.order_id AND o.deleted_at IS NULL
                  AND o.status IN ('confirmed','closed')
                  AND EXISTS(SELECT FROM contract_versions v WHERE v.company_id=c.company_id
                      AND v.contract_id=c.id AND v.status IN ('signed','archived','terminated'))
                RETURNING o.id
                """, args);
            if (order.HasValue)
            {
                await Execute("""
                    UPDATE contract_receipts SET order_id=@order,contract_id=NULL WHERE company_id=@company AND contract_id=@id;
                    UPDATE contract_invoices SET order_id=@order,contract_id=NULL WHERE company_id=@company AND contract_id=@id;
                    """, new { args.company, id, order });
                await Audit(actor,"order.settlement.restore",order.Value,System.Text.Json.JsonSerializer.Serialize(new { contractId=id }));
                return;
            }
        }

        // The last owner is gone. The snapshot includes all entries, reversals and original attachment IDs.
        await Execute($"""
            DELETE FROM contract_invoices WHERE company_id=@company AND {owner}=@id;
            DELETE FROM contract_receipts WHERE company_id=@company AND {owner}=@id;
            """, args);
    }
}
