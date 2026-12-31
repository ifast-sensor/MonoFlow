-- Independent drafts and original archives both have no order, but only drafts enter the normal workflow.
ALTER TABLE contracts ADD COLUMN independent_draft boolean NOT NULL DEFAULT false;
ALTER TABLE contracts ADD CONSTRAINT contracts_independent_draft_check CHECK(NOT independent_draft OR (order_id IS NULL AND business_kind='rental'));
ALTER TABLE contract_versions ADD COLUMN independent_draft boolean NOT NULL DEFAULT false;
ALTER TABLE contract_version_items ALTER COLUMN source_order_id DROP NOT NULL;
ALTER TABLE contract_versions DROP CONSTRAINT contract_versions_source_check;
ALTER TABLE contract_versions ADD CONSTRAINT contract_versions_source_check CHECK (
 (order_id IS NOT NULL AND NOT independent_draft AND amount IS NOT NULL AND source_order_version>0)
 OR (order_id IS NULL AND independent_draft AND source_order_version=0)
 OR (order_id IS NULL AND NOT independent_draft AND status='archived' AND source_order_version=0
     AND approved_by IS NULL AND approved_at IS NULL AND signed_by IS NULL
     AND signed_date IS NULL AND signed_file_id IS NULL AND archived_at IS NOT NULL));
