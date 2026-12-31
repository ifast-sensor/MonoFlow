-- 仅已归档到删除审计的换单记录可随原订单清理；其他履约凭证仍不可修改或删除。
CREATE OR REPLACE FUNCTION public.protect_fulfillment_record() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
 IF TG_OP='DELETE' AND OLD.kind='replacement'
    AND NOT EXISTS(SELECT 1 FROM public.orders WHERE company_id=OLD.company_id AND id=OLD.order_id)
    AND EXISTS(SELECT 1 FROM public.audit_log WHERE company_id=OLD.company_id AND resource_id=OLD.order_id
        AND action='order.delete' AND details::jsonb->'replacementHistory' @> jsonb_build_array(to_jsonb(OLD))) THEN
    RETURN OLD;
 END IF;
 RAISE EXCEPTION 'Business evidence is immutable';
END;
$$;
DROP TRIGGER IF EXISTS immutable_fulfillment_record ON public.fulfillment_records;
CREATE TRIGGER immutable_fulfillment_record BEFORE DELETE OR UPDATE ON public.fulfillment_records
 FOR EACH ROW EXECUTE FUNCTION public.protect_fulfillment_record();
ALTER TABLE public.fulfillment_records DROP CONSTRAINT fulfillment_records_company_id_order_id_fkey;
ALTER TABLE public.fulfillment_records ADD CONSTRAINT fulfillment_records_company_id_order_id_fkey
 FOREIGN KEY(company_id,order_id) REFERENCES public.orders(company_id,id) ON DELETE CASCADE;
