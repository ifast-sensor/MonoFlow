using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
    private sealed record DeletedAccess(Guid CompanyId, Guid OwnerId, Guid[] BusinessUsers, Guid[] DeliveryUsers)
    {
        public DeletedAccess[]? AdditionalSources {get;init;}
        public ResourceAccess ToAccess() => new(CompanyId, OwnerId, BusinessUsers.ToHashSet(), DeliveryUsers.ToHashSet()){AdditionalSources=AdditionalSources?.Select(s=>s.ToAccess()).ToArray()};
        public static DeletedAccess From(ResourceAccess a)=>new(a.CompanyId,a.OwnerId,a.BusinessUsers?.ToArray()??[],a.DeliveryUsers?.ToArray()??[]){AdditionalSources=a.AdditionalSources?.Select(From).ToArray()};
    }
    // 删除审计保留最小授权元数据，历史回执仍须通过当前权限校验。
    public async Task<ResourceAccess?> DeletedDocumentAccessAsync(Guid company, string kind, Guid id)
    {
        if (kind is not ("quotation" or "order" or "contract")) return null;
        var json = await One<string>("SELECT details::jsonb->>'access' FROM audit_log WHERE company_id=@company AND resource_id=@id AND action=@action AND action IN ('quotation.delete','order.delete','contract.delete') ORDER BY id DESC LIMIT 1", new { company, id, action=kind+".delete" });
        return json is null ? null : JsonSerializer.Deserialize<DeletedAccess>(json)?.ToAccess();
    }
    private static string DeleteTable(string kind) => kind switch
    {
        "customer" => "customers", "product" => "products", "quotation" => "quotations",
        "order" => "orders", "contract" => "contracts", "shipment" => "shipments", "loan" => "loans",
        "knowledge" => "knowledge_documents", "customer_activity" => "customer_activities",
        _ => throw new RuleViolation("不支持删除此类记录。")
    };
    public async Task<IReadOnlyList<DeletePreview>> PreviewDeleteAsync(Actor a, string kind, IReadOnlyList<DeleteItem> items, bool allowSpecialDelete=false)
    {
        DeleteKinds.Validate(kind, items); a.Require(DeleteKinds.ViewPermission(kind)); DeleteKinds.RequireRemove(a, kind, allowSpecialDelete);
        var result = new List<DeletePreview>();
        var canUseSpecial = allowSpecialDelete && DeleteKinds.SupportsSpecialDelete(kind) && a.Has(DeleteKinds.SpecialDeletePermission);
        foreach (var item in items)
        {
            var preview = kind == "knowledge" ? await CheckKnowledgeRemoval(a, item) : await CheckDelete(a, kind, item, false);
            if (!preview.Allowed && canUseSpecial)
            {
                preview = await CheckDelete(a, kind, item, true);
                if (preview.Allowed) preview = preview with { Action = "admin_delete" };
            }
            result.Add(preview);
        }
        return result;
    }
    private async Task<DeletePreview> CheckDelete(Actor a, string kind, DeleteItem item, bool special)
    {
        if (kind == "customer_activity")
        {
            if (a.IsCustomer) throw new RuleViolation("客户沟通记录仅供内部人员使用。", "access_denied");
            var activity = await CustomerActivityAsync(a.CompanyId, item.Id);
            var customer = activity is null ? null : await CustomerAsync(a.CompanyId, activity.CustomerId);
            if (activity is null || customer is null || !ResourceAuthorization.For("customer",customer.Access).Can(a,"customer.view")) return new(item.Id, "记录不可访问", "记录不存在或已无查看权限，请刷新列表。");
            var reason = !ResourceAuthorization.For("customer",customer.Access).Can(a,"customer.write") || activity.CreatedBy != a.Id ? "只能清理本人记录，且需具备当前客户的维护权限。" : activity.Version != item.Version ? "记录已变化，请刷新列表后重新选择。" : "";
            return new(item.Id, activity.Title, reason);
        }
        ResourceAccess? access = null; ResourceAuthorization? authorization = null; string label = "", status = ""; long version = 0; int revision = 1; bool converted = false; bool returns = false;
        switch (kind)
        {
            case "customer":
                var c = await CustomerAsync(a.CompanyId, item.Id);
                if (c is not null) { access = c.Access; label = c.Code + " · " + c.Name; version = c.Version; } break;
            case "product":
                var p = await ProductAsync(a.CompanyId, item.Id, false);
                if (p is not null) { access = new(a.CompanyId, a.Id); label = p.Code + " · " + p.Name; version = p.Version; } break;
            case "quotation": case "order":
                var d = kind == "order" ? await OrderAsync(a.CompanyId, item.Id, false) : await QuoteAsync(a.CompanyId, item.Id, null, false);
                if (d is not null) { access = d.Access; authorization=ResourceAuthorization.For(kind,access); label = d.Number; version = d.Version; status = d.Status; revision = d.Revision; converted = kind == "order" && d.SourceQuotationId is not null; } break;
            case "contract":
                var ct = await ContractAsync(a.CompanyId, item.Id, amounts: false);
                if (ct is not null) { access = ct.Access; authorization=ResourceAuthorization.For(ct); label = ct.Number; version = ct.Version; status = ct.Status; revision = ct.Revision; } break;
            case "shipment":
                var sh = await ShipmentAsync(a.CompanyId, item.Id);
                if (sh is not null) { access = sh.Access; authorization=ResourceAuthorization.For(sh); label = sh.Number; version = sh.Version; status = sh.Status; } break;
            case "loan":
                var ln = await LoanAsync(a.CompanyId, item.Id);
                if (ln is not null) { access = ln.Access; label = ln.Number; version = ln.Version; status = ln.Status; returns = ln.Returns.Count > 0; } break;
        }
        if (access is null || !(authorization?.Can(a,kind + ".view") ?? a.Can(kind + ".view", access)))
            return new(item.Id, "记录不可访问", "记录不存在或已无查看权限，请刷新列表。");
        var deletionPermission=authorization?.Check(a,kind+".delete");
        var normalDelete = deletionPermission?.Allowed ?? a.Can(kind + ".delete", access);
        if (!normalDelete && !special)
        {
            var scopes=string.Join("、",a.Grants.Where(g=>g.Permission==kind+".delete").Select(g=>RoleAuthorization.ScopeLabel(g.Scope)).Distinct());
            return new(item.Id, label, deletionPermission is not null ? $"{deletionPermission.Reason}删除范围：{scopes}。" : "你可以查看此记录，但没有删除权限。")
            {ReasonCode=deletionPermission?.Code??"access_denied"};
        }
        if (version != item.Version) return new(item.Id, label, "记录已变化，请刷新列表后重新选择。"){Status=status};
        // 特殊删除仅改变业务限制，不能绕过公司、查看范围、版本和确认时的权限复核。
        // 取消草稿、签收有效发货行都需要能读取来源订单，合并发货的每个来源也一样。
        if (!special && kind=="order" && await One<bool>("SELECT EXISTS(SELECT FROM contract_receipts WHERE company_id=@company AND order_id=@id UNION ALL SELECT FROM contract_invoices WHERE company_id=@company AND order_id=@id)", new{company=a.CompanyId,id=item.Id}))
            return new(item.Id,label,"订单有结算流水或冲销历史，须保留审计记录。"){Status=status};
        if (special && kind == "order")
        {
            var checks = await OrderEndChecksAsync(a.CompanyId, item.Id);
            if (checks.DraftShipments > 0 || checks.UnreceivedShipments > 0)
                return new(item.Id, label, "仍有关联发货单待发货或待签收，请先处理发货单再删除订单。"){Status=status};
        }
        if (special) return new(item.Id,label,""){Status=status};
        var cancelled = status == "cancelled" && kind is "order" or "contract" or "shipment";
        if (kind == "loan")
        {
            if (status != LoanStatuses.Open)
                return new(item.Id, label, "已归还或已结束的租借记录须保留。"){Status=status};
            if (await HasLoanShipmentsAsync(a.CompanyId,item.Id)) return new(item.Id,label,"已有发货记录，不能删除租借来源。"){Status=status};
            if (returns) return new(item.Id, label, "已有归还记录，不能删除；归还历史须保留。"){Status=status};
        }
        else if (kind is ("quotation" or "order" or "contract" or "shipment") && !cancelled && (status != "draft" || revision > 1 || converted))
        {
            var reason = kind switch
            {
                "order" when status == "confirmed" => "已确认订单不能直接删除；请先取消订单，再重新准备删除。",
                "order" when status == "closed" => "已关闭订单须保留，不能删除。",
                "contract" when status is "draft" or "approved" => "合同不能直接删除；请先取消合同，再重新准备删除。",
                "contract" => "已签署、已归档或已终止的合同须保留，不能删除。",
                "shipment" => "已确认或已签收的发货单须保留履约记录，不能删除。",
                "quotation" => "仅可删除初始草稿；已发出或已处理的报价须保留历史，不能删除。",
                _ => "仅可删除初始草稿；已流转单据请按业务流程处理后再删除。"
            };
            return new(item.Id, label, reason){Status=status};
        }
        var args = new { company = a.CompanyId, id = item.Id, kind };
        if (kind == "contract" && await One<bool>("SELECT EXISTS(SELECT 1 FROM contract_invoices WHERE company_id=@company AND contract_id=@id)", args))
            return new(item.Id, label, "已有开票记录，合同须保留。"){Status=status};
        if (kind == "contract" && await One<bool>("SELECT EXISTS(SELECT 1 FROM contract_receipts WHERE company_id=@company AND contract_id=@id)", args))
            return new(item.Id, label, "已登记回款或确认过历史已收金额，请保留合同。"){Status=status};
        if (kind == "contract" && await One<bool>("SELECT EXISTS(SELECT 1 FROM contract_termination_evidence WHERE company_id=@company AND contract_id=@id)", args))
            return new(item.Id, label, "已有合同解除依据，合同须保留。"){Status=status};
        if (kind == "contract" && await One<bool>("""
            SELECT EXISTS(SELECT 1 FROM contract_versions WHERE company_id=@company AND contract_id=@id
                AND (status IN ('signed','archived','terminated') OR signed_by IS NOT NULL OR signed_date IS NOT NULL OR signed_file_id IS NOT NULL OR archived_at IS NOT NULL))
            """, args))
        {
            return new(item.Id, label, "已有签署、归档或终止记录，合同须保留。"){Status=status};
        }
        if (kind == "order" && await One<Guid?>("SELECT id FROM contracts WHERE company_id=@company AND order_id=@id", args) is Guid contractId)
        {
            var contract = await ContractAsync(a.CompanyId, contractId, amounts: false);
            // 只为有查看权限的关联单据提供入口，删除不会连带清理合同。
            return new(item.Id, label, "仍有关联合同；已取消的合同也需先单独删除，再删除订单。")
            { RelatedUrl = contract is not null && ResourceAuthorization.For("contract",contract.Access).Can(a,"contract.view") ? $"/contracts/{contractId}" : null, Status=status };
        }
        if (kind is "quotation" or "order" && await CommercialCopyBlocker(a, kind, item.Id) is { } copy)
            return copy with { Label=label, Status=status };
        if (kind == "order" && await OrderDeletionBlocker(a, item.Id) is { } related)
            return new(item.Id, label, related.Reason) { RelatedUrl=related.RelatedUrl, Status=status };
        string linked = kind switch
        {
            "customer" => "SELECT 1 FROM shipments WHERE company_id=@company AND customer_id=@id UNION ALL SELECT 1 FROM customer_activities WHERE company_id=@company AND customer_id=@id UNION ALL SELECT 1 FROM quotations WHERE company_id=@company AND customer_id=@id UNION ALL SELECT 1 FROM orders WHERE company_id=@company AND customer_id=@id UNION ALL SELECT 1 FROM loans WHERE company_id=@company AND customer_id=@id UNION ALL SELECT 1 FROM users WHERE company_id=@company AND customer_id=@id",
            "product" => "SELECT 1 FROM shipment_items WHERE company_id=@company AND product_id=@id UNION ALL SELECT 1 FROM quotation_items WHERE company_id=@company AND product_id=@id UNION ALL SELECT 1 FROM order_items WHERE company_id=@company AND product_id=@id UNION ALL SELECT 1 FROM contract_version_items WHERE company_id=@company AND product_id=@id UNION ALL SELECT 1 FROM loan_items WHERE company_id=@company AND product_id=@id UNION ALL SELECT 1 FROM product_images_read WHERE company_id=@company AND product_id=@id UNION ALL SELECT 1 FROM product_alias_submissions WHERE company_id=@company AND product_id=@id UNION ALL SELECT 1 FROM knowledge_products WHERE company_id=@company AND product_id=@id",
            "contract" => "SELECT 1 FROM loans WHERE company_id=@company AND contract_id=@id",
            "quotation" => "SELECT 1 FROM orders WHERE company_id=@company AND source_quotation_id=@id",
            _ => "SELECT 1 WHERE false"
        };
        if (await One<bool>($"SELECT EXISTS({linked})", args))
        {
            if(kind is not ("customer" or "product"))return new(item.Id,label,"已有关联业务记录，不能删除。"){Status=status};
            if(!a.Can(kind+".write",access))return new(item.Id,label,"已有引用，转为停用还需要本记录的编辑权限。"){Status=status};
            return new(item.Id,label,""){Action="deactivate",Explanation="已有引用，将改为停用；原资料、历史单据和既有履约保留。",Status=status};
        }
        if (kind is "quotation" or "order" or "contract" or "shipment")
        {
            if (!cancelled && kind != "shipment" && await One<bool>("SELECT EXISTS(SELECT 1 FROM document_flow_events e JOIN document_flow_instances i ON i.company_id=e.company_id AND i.id=e.instance_id WHERE i.company_id=@company AND i.kind=@kind AND i.document_id=@id AND e.action<>'initialize')",args))
            {
                return new(item.Id,label,"已有审核或阶段办理记录，不能删除；请使用取消或作废。"){Status=status};
            }
            // 历史回执和自有资料不构成业务依赖；所有可删除单据复用相同检查与清理。
            var blocker = await DocumentCleanupBlocker(a.CompanyId, kind, item.Id);
            return new(item.Id, label, blocker ?? "")
            { Status=status, Explanation = blocker is null ? await DocumentCleanupExplanation(a.CompanyId, kind, item.Id) : "" };
        }
        return new(item.Id, label, ""){Status=status};
    }
    public async Task DeleteAsync(Actor a, string kind, IReadOnlyList<DeleteItem> items,IReadOnlyDictionary<Guid,string>? expectedActions=null, string? reason=null, bool allowSpecialDelete=false)
    {
        DeleteKinds.Validate(kind, items); a.Require(DeleteKinds.ViewPermission(kind)); DeleteKinds.RequireRemove(a, kind, allowSpecialDelete);
        var table = DeleteTable(kind);
        // Deterministic row locks plus the enclosing serializable transaction protect state/ref changes.
        var ids = items.Select(x => x.Id).Order().ToArray();
        foreach (var id in ids)
            await One<Guid?>($"SELECT id FROM {table} WHERE company_id=@company AND id=@id FOR UPDATE", new { company = a.CompanyId, id });
        var preview = await PreviewDeleteAsync(a, kind, items, allowSpecialDelete);
        if (preview.Any(x => !x.Allowed)) throw new RuleViolation("所选记录中有不可删除项；本次未删除任何记录，请重新检查。");
        if(expectedActions is not null&&preview.Any(p=>!expectedActions.TryGetValue(p.Id,out var action)||action!=p.Action))throw new RuleViolation("引用状态已变化，请重新预览处理方式后确认。");
        // Preview and execution share this transaction, so the explanation requirement follows the rechecked action.
        var deletionReason = preview.Any(p=>p.AdminDelete) ? Rules.Required(reason, "删除说明", 500) : null;
        // Knowledge removal is a soft removal per document: it cancels pending jobs, records the reason and keeps
        // the original file, versions and citations, so it must not fall through to the hard delete below.
        if (kind == "knowledge")
        {
            foreach (var item in items.OrderBy(x => x.Id)) await RemoveKnowledgeAsync(a, item, reason ?? "");
            return;
        }
        foreach (var item in items)
        {
            var itemPreview = preview.Single(p => p.Id == item.Id);
            var adminDelete = itemPreview.AdminDelete;
            var args = new { company = a.CompanyId, id = item.Id, version = item.Version, kind };
            if (kind == "customer_activity")
            {
                Changed(await Execute("DELETE FROM customer_activities WHERE company_id=@company AND id=@id AND version=@version", args));
                await Audit(a, "customer.activity.delete", item.Id, JsonSerializer.Serialize(new { item.Version, batchCount = items.Count }));
                continue;
            }
            if(itemPreview.Action=="deactivate")
            {
                Changed(await Execute($"UPDATE {table} SET active=false,version=version+1,updated_by=@by,updated_at=clock_timestamp() WHERE company_id=@company AND id=@id AND version=@version",new{company=a.CompanyId,id=item.Id,version=item.Version,by=a.Id}));
                await Audit(a,kind+".deactivate",item.Id,JsonSerializer.Serialize(new{item.Version,batchCount=items.Count,trigger="delete_referenced"}));
                continue;
            }
            var deletedQuotation = kind == "quotation" ? await QuoteAsync(a.CompanyId, item.Id, null, false) : null;
            var deletedOrder = kind == "order" ? await OrderAsync(a.CompanyId, item.Id, false) : null;
            var deletedContract = kind == "contract" ? await ContractAsync(a.CompanyId, item.Id, amounts: false) : null;
            var deletedShipment = kind == "shipment" ? await ShipmentAsync(a.CompanyId, item.Id) : null;
            var deletedLoan = kind == "loan" ? await LoanAsync(a.CompanyId, item.Id) : null;
            var deletedStatus = deletedQuotation?.Status ?? deletedOrder?.Status ?? deletedContract?.Status ?? deletedShipment?.Status ?? deletedLoan?.Status;
            var deletedAccess = deletedQuotation?.Access ?? deletedOrder?.Access ?? deletedContract?.Access ?? deletedShipment?.Access;
            IReadOnlyList<DeletedSourceRef> deletedSources = [];
            // 所有证据均在清理附件、冲正和业务行之前留存，与审计和删除同一事务提交。
            var keepSource = adminDelete && await NeedsRetainedSource(a.CompanyId,kind,item.Id);
            await RetainDeletionEvidence(a,kind,item.Id,adminDelete);
            if (deletedShipment is not null) await Event(a,"shipment.delete",item.Id,deletedShipment.OrderId);
            var replacementHistory=JsonSerializer.SerializeToElement(Array.Empty<object>());
            if (kind is "quotation" or "order" or "contract" or "shipment")
            {
                deletedSources = await DocumentCleanupSources(a.CompanyId, kind, item.Id);
                await CleanupDocument(a.CompanyId, kind, item.Id);
            }
            if (kind == "order")
            {
                replacementHistory=await DetachReplacementOrders(a,item.Id,ids);
                // 保留报价已转单的事实，避免删除订单后同一报价再次成交。
                await Execute("UPDATE quotations q SET deleted_order_id=o.id,version=q.version+1,updated_by=@by,updated_at=clock_timestamp() FROM orders o WHERE o.company_id=@company AND o.id=@id AND q.company_id=o.company_id AND q.id=o.source_quotation_id", new { company=a.CompanyId, id=item.Id, by=a.Id });
            }
            var childSql = kind switch
            {
                "customer" => "DELETE FROM customer_contacts WHERE company_id=@company AND customer_id=@id; DELETE FROM customer_addresses WHERE company_id=@company AND customer_id=@id; DELETE FROM customer_collaborators WHERE company_id=@company AND customer_id=@id;",
                "product" => "DELETE FROM sku_price_versions WHERE company_id=@company AND product_id=@id; DELETE FROM product_specifications WHERE company_id=@company AND product_id=@id; DELETE FROM product_aliases WHERE company_id=@company AND product_id=@id; DELETE FROM product_parameter_values WHERE company_id=@company AND product_id=@id;",
                "quotation" => "DELETE FROM quotation_items WHERE company_id=@company AND version_id IN (SELECT id FROM quotation_versions WHERE company_id=@company AND quotation_id=@id); DELETE FROM quotation_versions WHERE company_id=@company AND quotation_id=@id;",
                "order" => "DELETE FROM order_items WHERE company_id=@company AND order_id=@id; DELETE FROM order_delivery_users WHERE company_id=@company AND order_id=@id;",
                "contract" => "DELETE FROM contract_version_items WHERE company_id=@company AND version_id IN (SELECT id FROM contract_versions WHERE company_id=@company AND contract_id=@id); DELETE FROM contract_payments WHERE company_id=@company AND version_id IN (SELECT id FROM contract_versions WHERE company_id=@company AND contract_id=@id); DELETE FROM contract_versions WHERE company_id=@company AND contract_id=@id;",
                "shipment" => "DELETE FROM shipment_items WHERE company_id=@company AND shipment_id=@id;",
                "loan" => "DELETE FROM loan_item_serials WHERE company_id=@company AND loan_id=@id; DELETE FROM loan_items WHERE company_id=@company AND loan_id=@id;",
                _ => throw new RuleViolation("不支持删除此类记录。")
            };
            if (!keepSource) await Execute(childSql, args);
            if(kind is "quotation" or "order" or "contract" or "shipment")
            {
                await Execute("DELETE FROM document_flow_events WHERE company_id=@company AND instance_id IN(SELECT id FROM document_flow_instances WHERE company_id=@company AND kind=@kind AND document_id=@id); DELETE FROM document_flow_instances WHERE company_id=@company AND kind=@kind AND document_id=@id",args);
            }
            if (!keepSource && kind is ("quotation" or "order" or "contract")) await Execute("DELETE FROM document_participants WHERE company_id=@company AND kind=@kind AND document_id=@id", args);
            // Number allocations and command receipts are deliberately retained; never recycle a number.
            var details = new Dictionary<string, object?>
            {
                ["Version"] = item.Version, ["batchCount"] = items.Count, ["label"] = itemPreview.Label, ["status"] = deletedStatus, ["sourceKind"] = deletedShipment?.SourceKind,
                ["access"] = deletedAccess is null ? null : DeletedAccess.From(deletedAccess),
                ["sources"] = deletedSources, ["replacementHistory"] = replacementHistory
            };
            if (keepSource) details["retainedSource"] = true;
            if (adminDelete) { details["admin"] = true; details["reason"] = deletionReason; }
            await Audit(a, kind + ".delete", item.Id, JsonSerializer.Serialize(details));
            var remove = keepSource
                ? $"UPDATE {table} SET deleted_at=clock_timestamp(),version=version+1 WHERE deleted_at IS NULL AND"
                : $"DELETE FROM {table} WHERE";
            Changed(await Execute(remove+" company_id=@company AND id=@id AND version=@version", args));
        }
    }
}
