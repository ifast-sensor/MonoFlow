ALTER TABLE shipments ADD COLUMN overage_reason text NOT NULL DEFAULT '',
 ADD COLUMN overage_approved_version bigint;
ALTER TABLE shipment_items ADD COLUMN approved_overage numeric NOT NULL DEFAULT 0 CHECK(approved_overage>=0);
ALTER TABLE shipment_items ADD FOREIGN KEY(company_id,order_id) REFERENCES orders(company_id,id);
ALTER TABLE shipment_items DROP CONSTRAINT shipment_items_source_check;
ALTER TABLE shipment_items ADD CONSTRAINT shipment_items_source_check CHECK (
 (source_kind='order' AND order_id IS NOT NULL AND (order_item_id IS NOT NULL OR specification_id IS NOT NULL) AND loan_id IS NULL AND loan_item_id IS NULL) OR
 (source_kind='loan' AND loan_id IS NOT NULL AND loan_item_id IS NOT NULL AND order_id IS NULL AND order_item_id IS NULL) OR
 (source_kind='direct' AND order_id IS NULL AND order_item_id IS NULL AND loan_id IS NULL AND loan_item_id IS NULL AND specification_id IS NOT NULL));
CREATE OR REPLACE VIEW public.order_delivery_progress AS
 SELECT i.company_id,
    i.order_id,
    i.id AS order_item_id,
    i.quantity,
    COALESCE(d.shipped, (0)::numeric) AS shipped_quantity,
    greatest(0, i.quantity - coalesce(d.shipped,0) - coalesce(t.terminated,0) - coalesce(c.completed,0)) AS remaining_quantity,
    COALESCE(t.terminated, (0)::numeric) AS terminated_quantity,
    COALESCE(c.completed, (0)::numeric) AS service_completed_quantity,
    i.kind
   FROM (((public.order_items i
     LEFT JOIN LATERAL ( SELECT sum((si.quantity - COALESCE(( SELECT sum(ci.quantity) AS sum
                   FROM public.shipment_correction_items ci
                  WHERE ((ci.company_id = si.company_id) AND (ci.shipment_item_id = si.id))), (0)::numeric))) AS shipped
           FROM (public.shipment_items si
             JOIN public.shipments s ON (((s.id = si.shipment_id) AND (s.company_id = si.company_id))))
          WHERE ((si.company_id = i.company_id) AND (si.order_id = i.order_id) AND (si.order_item_id = i.id) AND (s.status = ANY (ARRAY['posted'::text, 'received'::text])))) d ON (true))
     LEFT JOIN LATERAL ( SELECT sum(order_quantity_terminations.quantity) AS terminated
           FROM public.order_quantity_terminations
          WHERE ((order_quantity_terminations.company_id = i.company_id) AND (order_quantity_terminations.order_id = i.order_id) AND (order_quantity_terminations.order_item_id = i.id))) t ON (true))
     LEFT JOIN LATERAL ( SELECT sum(c_1.quantity) AS completed
           FROM public.service_completions c_1
          WHERE ((c_1.company_id = i.company_id) AND (c_1.order_item_id = i.id) AND (NOT (EXISTS ( SELECT 1
                   FROM public.service_completion_reversals r
                  WHERE ((r.company_id = c_1.company_id) AND (r.completion_id = c_1.id))))))) c ON (true));

INSERT INTO public.permissions VALUES ('shipment.overage.release','批准订单超发及随货附加行',true) ON CONFLICT(code) DO NOTHING;
DO $$ DECLARE predicate text; BEGIN
 SELECT pg_get_expr(conbin,conrelid) INTO STRICT predicate FROM pg_constraint WHERE conrelid='agent_proposals'::regclass AND conname='agent_proposals_operation_check';
 ALTER TABLE agent_proposals DROP CONSTRAINT agent_proposals_operation_check;
 EXECUTE format('ALTER TABLE agent_proposals ADD CONSTRAINT agent_proposals_operation_check CHECK ((%s) OR (kind=''shipment'' AND operation=''overage_release''))',predicate);
END $$;
