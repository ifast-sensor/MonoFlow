using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;

namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
    // 换单只解除存续订单的外键；原单号、替代单号和完整换单记录随删除审计保留。
    private async Task<JsonElement> DetachReplacementOrders(Actor actor, Guid id, Guid[] deleting)
    {
        var args = new { company=actor.CompanyId, id, by=actor.Id, deleting };
        var json = await One<string>("""
            SELECT coalesce(jsonb_agg(to_jsonb(r) || jsonb_build_object('old_number',o.number,'new_number',coalesce(n.number,a.number))),'[]'::jsonb)::text
            FROM fulfillment_records r JOIN orders o ON o.company_id=r.company_id AND o.id=r.order_id
            LEFT JOIN orders n ON n.company_id=r.company_id AND n.id=r.resource_id
            LEFT JOIN document_number_allocations a ON a.company_id=r.company_id AND a.document_id=r.resource_id
            WHERE r.company_id=@company AND r.order_id=@id AND r.kind='replacement'
            """,args);
        // 同批次的换单已锁定并复核，解除外键不能使其待删除版本失效。
        await Execute("""
            UPDATE orders SET replaces_order_id=NULL,version=version+CASE WHEN id=ANY(@deleting) THEN 0 ELSE 1 END,
                updated_by=@by,updated_at=clock_timestamp()
            WHERE company_id=@company AND replaces_order_id=@id
            """,args);
        return JsonSerializer.Deserialize<JsonElement>(json!);
    }
    private sealed record DeletedSourceRef(string Kind, Guid Id, bool ContainsPrices);
    private sealed record DeletedSourceRow(string Kind, Guid Id, string Access, string? SourceKind, bool ContainsPrices);

    public async Task<DeletedDocumentSource?> DeletedDocumentSourceAsync(Guid company, string sourceKind, Guid sourceId)
    {
        if (sourceKind is not ("attachment" or "output" or "work-item" or "comment" or "document")) return null;
        var source = JsonSerializer.Serialize(new { sources = new[] { new { Kind=sourceKind, Id=sourceId } } });
        var row = await One<DeletedSourceRow>("""
            WITH source_audit AS MATERIALIZED (
                SELECT * FROM audit_log WHERE company_id=@company
                    AND (action IN ('quotation.delete','order.delete','contract.delete','shipment.delete','quotation.output.cleanup','contract.output.cleanup','shipment.output.cleanup')
                        OR action IN ('quotation.attachment.remove','order.attachment.remove','contract.attachment.remove','shipment.attachment.remove','contract.attachment.cleanup','shipment.attachment.cleanup'))
                    AND (action LIKE '%.delete' OR @sourceKind='output' AND action LIKE '%.output.cleanup' OR @sourceKind='attachment' AND action LIKE '%.attachment.%')
            )
            SELECT split_part(action,'.',1) AS kind,resource_id AS id,details::jsonb->>'access' AS access,
                details::jsonb->>'sourceKind' AS source_kind,
                coalesce((SELECT (s->>'ContainsPrices')::boolean FROM jsonb_array_elements(details::jsonb->'sources') s
                    WHERE s->>'Kind'=@sourceKind AND s->>'Id'=@sourceId::text LIMIT 1),false) AS contains_prices
            FROM source_audit WHERE ((@sourceKind='document' AND resource_id=@sourceId) OR (@sourceKind<>'document' AND details::jsonb @> @source::jsonb)) ORDER BY id DESC LIMIT 1
            """, new { company, source, sourceKind, sourceId });
        var access = row is null ? null : JsonSerializer.Deserialize<DeletedAccess>(row.Access)?.ToAccess();
        return row is null || access is null ? null : new(row.Kind, row.Id, access){SourceKind=row.SourceKind,ContainsPrices=row.ContainsPrices};
    }

    // 普通删除不得直接清理履约凭证、未结束任务或跨单据引用。
    private async Task<string?> DocumentCleanupBlocker(Guid company, string kind, Guid id)
    {
        var args = new { company, kind, id };
        if (await One<bool>("""
            SELECT EXISTS(SELECT 1 FROM work_items WHERE company_id=@company AND kind=@kind AND document_id=@id AND status='open'
                UNION ALL SELECT 1 FROM delivery_work_items WHERE company_id=@company AND @kind='order' AND order_id=@id AND state='open')
            """, args)) return "仍有未结束的待办，请先完成或取消待办。";
        if (kind=="shipment" && await One<bool>("""
            SELECT EXISTS(SELECT 1 FROM shipments WHERE company_id=@company AND id=@id AND (posted_at IS NOT NULL OR shipped_date IS NOT NULL OR received_date IS NOT NULL)
                UNION ALL SELECT 1 FROM shipment_corrections WHERE company_id=@company AND shipment_id=@id
                UNION ALL SELECT 1 FROM shipment_returns WHERE company_id=@company AND shipment_id=@id
                UNION ALL SELECT 1 FROM shipment_receipt_files WHERE company_id=@company AND shipment_id=@id
                UNION ALL SELECT 1 FROM fulfillment_records WHERE company_id=@company AND resource_id=@id
                UNION ALL SELECT 1 FROM document_attachments WHERE company_id=@company AND shipment_id=@id AND category='签字回单')
            """,args)) return "已有实际发货、签收、冲正或退货凭证，发货单须保留。";
        if (kind is "quotation" or "contract" or "shipment" && await One<bool>($"SELECT EXISTS(SELECT 1 FROM document_outputs WHERE company_id=@company AND {kind}_id=@id AND state='running' AND deadline>now())",args)) return "单据文件仍在生成，请完成后重新检查。";
        if (kind == "contract" && await One<bool>("SELECT EXISTS(SELECT 1 FROM document_attachments WHERE company_id=@company AND contract_id=@id AND category IN ('签署件','补充协议'))", args))
            return "存在签署件或补充协议，合同须保留。";
        if (await One<bool>($"""
            SELECT EXISTS(SELECT 1 FROM contract_versions v JOIN document_outputs o ON o.company_id=v.company_id AND o.id=v.body_output_id
                WHERE v.company_id=@company AND CASE WHEN @kind='quotation' THEN o.quotation_id WHEN @kind='contract' THEN o.contract_id WHEN @kind='shipment' THEN o.shipment_id END=@id AND v.contract_id<>@id
                UNION ALL SELECT 1 FROM contract_versions v JOIN document_attachments f ON f.company_id=v.company_id AND f.id=v.approved_body_file_id
                WHERE v.company_id=@company AND f.{kind}_id=@id AND v.contract_id<>@id)
            """, args)) return "合同资料仍被其他单据引用，不能删除。";
        return null;
    }

    private Task<IReadOnlyList<DeletedSourceRef>> DocumentCleanupSources(Guid company, string kind, Guid id) => Query<DeletedSourceRef>($"""
        SELECT 'attachment' AS kind,id,contains_prices FROM document_attachments WHERE company_id=@company AND {kind}_id=@id
        UNION ALL SELECT 'output',id,false FROM document_outputs WHERE company_id=@company AND CASE WHEN @kind='quotation' THEN quotation_id WHEN @kind='contract' THEN contract_id WHEN @kind='shipment' THEN shipment_id END=@id
        UNION ALL SELECT 'work-item',id,false FROM work_items WHERE company_id=@company AND kind=@kind AND document_id=@id
        UNION ALL SELECT 'work-item',id,false FROM delivery_work_items WHERE company_id=@company AND @kind='order' AND order_id=@id
        UNION ALL SELECT 'comment',id,false FROM document_comments WHERE company_id=@company AND kind=@kind AND resource_id=@id
        """, new { company, kind, id });

    private async Task<string> DocumentCleanupExplanation(Guid company, string kind, Guid id)
    {
        var sources = await DocumentCleanupSources(company, kind, id);
        var counts = new[] { ("attachment", "附件"), ("output", "生成文件"), ("work-item", "已结束待办") }
            .Select(x => (Label: x.Item2, Count: sources.Count(s => s.Kind == x.Item1))).Where(x => x.Count > 0)
            .Select(x => $"{x.Label} {x.Count} 项");
        var details = string.Join("、", counts.Append("备注及协作记录"));
        var replacement = kind=="order" && await One<bool>("SELECT EXISTS(SELECT 1 FROM fulfillment_records WHERE company_id=@company AND order_id=@id AND kind='replacement')",new{company,id});
        return $"将一并清理{details}；编号、审计及小易历史回执保留。" + (replacement?"换单记录转入删除审计，新订单仍可查看原单号；新订单内容和履约不变。":"");
    }

    // 只移除单据拥有的引用，原文件交给现有留存清理机制，共用文件不受影响。
    private async Task CleanupDocument(Guid company, string kind, Guid id)
    {
        var args = new { company, kind, id };
        if (kind == "contract") await Execute("""
            UPDATE contract_versions SET body_output_id=NULL,approved_body_file_id=NULL,approved_body_pdf_file_id=NULL,signed_file_id=NULL
                WHERE company_id=@company AND contract_id=@id;
            DELETE FROM document_outputs WHERE company_id=@company AND contract_id=@id;
            """, args);
        if(kind is "quotation" or "shipment")await Execute($"DELETE FROM document_outputs WHERE company_id=@company AND {kind}_id=@id",args);
        await Execute($"""
            DELETE FROM document_attachments WHERE company_id=@company AND {kind}_id=@id;
            DELETE FROM document_comments WHERE company_id=@company AND kind=@kind AND resource_id=@id;
            DELETE FROM document_handoffs WHERE company_id=@company AND kind=@kind AND document_id=@id;
            DELETE FROM conversation_associations WHERE company_id=@company AND kind=@kind AND resource_id=@id;
            DELETE FROM work_items WHERE company_id=@company AND kind=@kind AND document_id=@id;
            DELETE FROM delivery_work_items WHERE company_id=@company AND @kind='order' AND order_id=@id;
            """, args);
    }
}
