-- 历史订单标识不设外键：订单删除后仍阻止原报价重复转单。
ALTER TABLE quotations ADD COLUMN IF NOT EXISTS deleted_order_id uuid;

CREATE INDEX IF NOT EXISTS audit_deleted_documents ON public.audit_log (company_id, resource_id, action, id DESC) WHERE action IN ('order.delete', 'contract.delete');

-- 快照仅随订单一起删除，存续订单的快照仍不能单独删改。
CREATE OR REPLACE FUNCTION public.protect_order_confirmation_snapshot() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN
 IF TG_OP = 'DELETE' AND NOT EXISTS (
     SELECT 1 FROM public.orders WHERE company_id=OLD.company_id AND id=OLD.order_id
 ) THEN
     RETURN OLD;
 END IF;
 RAISE EXCEPTION 'Order confirmation snapshots are immutable';
END;
$$;

ALTER TABLE order_confirmation_snapshots DROP CONSTRAINT order_confirmation_snapshots_company_id_order_id_fkey;
ALTER TABLE order_confirmation_snapshots ADD CONSTRAINT order_confirmation_snapshots_company_id_order_id_fkey
    FOREIGN KEY (company_id, order_id) REFERENCES orders(company_id, id) ON DELETE CASCADE;

-- 通用删除工具已有提案处理器，补齐数据库允许的类型与操作。
DO $$ DECLARE predicate text; BEGIN
 SELECT pg_get_expr(conbin,conrelid) INTO predicate FROM pg_constraint
 WHERE conrelid='public.agent_proposals'::regclass AND conname='agent_proposals_kind_check';
 ALTER TABLE public.agent_proposals DROP CONSTRAINT agent_proposals_kind_check;
 EXECUTE format('ALTER TABLE public.agent_proposals ADD CONSTRAINT agent_proposals_kind_check CHECK ((%s) OR kind=''deletion'')',predicate);
 SELECT pg_get_expr(conbin,conrelid) INTO predicate FROM pg_constraint
 WHERE conrelid='public.agent_proposals'::regclass AND conname='agent_proposals_operation_check';
 ALTER TABLE public.agent_proposals DROP CONSTRAINT agent_proposals_operation_check;
 EXECUTE format('ALTER TABLE public.agent_proposals ADD CONSTRAINT agent_proposals_operation_check CHECK ((%s) OR (kind=''deletion'' AND operation=''records''))',predicate);
END $$;
