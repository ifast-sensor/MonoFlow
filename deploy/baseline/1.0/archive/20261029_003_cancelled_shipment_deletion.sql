UPDATE permissions SET label='删除发货草稿或已取消发货单' WHERE code='shipment.delete';

-- Deleted shipment metadata is used only to authorize historical references, never downloads.
CREATE INDEX IF NOT EXISTS audit_deleted_shipment_sources ON audit_log USING gin ((details::jsonb) jsonb_path_ops)
    WHERE action='shipment.delete';
CREATE INDEX IF NOT EXISTS audit_deleted_shipments ON audit_log(company_id,resource_id,id DESC)
    WHERE action='shipment.delete';
