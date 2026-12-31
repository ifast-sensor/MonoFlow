-- Direct archives preserve an original without inventing an order, approval or signature.
ALTER TABLE contracts ALTER COLUMN order_id DROP NOT NULL;
ALTER TABLE contract_versions ALTER COLUMN order_id DROP NOT NULL;
ALTER TABLE contract_versions ALTER COLUMN amount DROP NOT NULL;
ALTER TABLE contract_versions ADD CONSTRAINT contract_versions_parent_fkey
 FOREIGN KEY(company_id,contract_id) REFERENCES contracts(company_id,id);
ALTER TABLE contract_versions ADD CONSTRAINT contract_versions_source_check CHECK (
 (order_id IS NOT NULL AND amount IS NOT NULL AND source_order_version>0)
 OR (order_id IS NULL AND status='archived' AND source_order_version=0
     AND approved_by IS NULL AND approved_at IS NULL AND signed_by IS NULL
     AND signed_date IS NULL AND signed_file_id IS NULL AND archived_at IS NOT NULL));

DO $$ DECLARE predicate text; BEGIN
 SELECT pg_get_expr(conbin,conrelid) INTO predicate FROM pg_constraint
 WHERE conrelid='agent_proposals'::regclass AND conname='agent_proposals_operation_check';
 ALTER TABLE agent_proposals DROP CONSTRAINT agent_proposals_operation_check;
 EXECUTE format('ALTER TABLE agent_proposals ADD CONSTRAINT agent_proposals_operation_check CHECK ((%s) OR (kind=''contract'' AND operation=''archive_import''))',predicate);
END $$;
