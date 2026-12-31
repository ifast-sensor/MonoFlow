-- 销售先行发货：保留原始来源，放行绑定单据版本；后补订单复用现有履约关联。
ALTER TABLE shipments ADD COLUMN IF NOT EXISTS original_source_kind text NOT NULL DEFAULT 'order';
ALTER TABLE shipments ADD COLUMN IF NOT EXISTS advance_reason text NOT NULL DEFAULT '';
ALTER TABLE shipments ADD COLUMN IF NOT EXISTS advance_approved_by uuid;
ALTER TABLE shipments ADD COLUMN IF NOT EXISTS advance_approved_at timestamptz;
ALTER TABLE shipments ADD COLUMN IF NOT EXISTS advance_approved_version bigint;
UPDATE shipments SET original_source_kind=source_kind WHERE original_source_kind='order' AND source_kind<>'order';
ALTER TABLE shipment_items ALTER CONSTRAINT shipment_items_source_fk DEFERRABLE INITIALLY IMMEDIATE;
ALTER TABLE shipment_items ALTER CONSTRAINT shipment_items_company_id_shipment_id_order_id_fkey DEFERRABLE INITIALLY IMMEDIATE;
DO $$ DECLARE predicate text; BEGIN
 IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conname='shipments_advance_actor_fk') THEN
  ALTER TABLE shipments ADD CONSTRAINT shipments_advance_actor_fk FOREIGN KEY(company_id,advance_approved_by) REFERENCES users(company_id,id);
 END IF;
 SELECT pg_get_expr(conbin,conrelid) INTO predicate FROM pg_constraint WHERE conrelid='agent_proposals'::regclass AND conname='agent_proposals_operation_check';
 ALTER TABLE agent_proposals DROP CONSTRAINT agent_proposals_operation_check;
 EXECUTE format('ALTER TABLE agent_proposals ADD CONSTRAINT agent_proposals_operation_check CHECK ((%s) OR (kind=''shipment'' AND operation IN (''advance_release'',''order_link'')))',predicate);
 SELECT pg_get_expr(conbin,conrelid) INTO predicate FROM pg_constraint WHERE conrelid='fulfillment_records'::regclass AND conname='fulfillment_records_kind_check';
 ALTER TABLE fulfillment_records DROP CONSTRAINT fulfillment_records_kind_check;
 EXECUTE format('ALTER TABLE fulfillment_records ADD CONSTRAINT fulfillment_records_kind_check CHECK ((%s) OR kind=''shipment_link'')',predicate);
END $$;

INSERT INTO public.permissions VALUES ('shipment.release', '批准销售先行发货', true) ON CONFLICT (code) DO NOTHING;
