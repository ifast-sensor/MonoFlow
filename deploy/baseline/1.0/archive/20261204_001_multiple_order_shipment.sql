-- 来源类型与订单行外键继续约束每一行，订单号和履约进度直接从明细取得。
ALTER TABLE public.shipment_items DROP CONSTRAINT shipment_items_company_id_shipment_id_order_id_fkey;
CREATE VIEW public.shipment_source_orders AS
 SELECT DISTINCT company_id,shipment_id,order_id FROM public.shipment_items WHERE order_id IS NOT NULL;
CREATE INDEX shipment_source_orders_by_order ON public.shipment_items(company_id,order_id,shipment_id) WHERE order_id IS NOT NULL;
CREATE FUNCTION public.check_shipment_order_customer() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF NEW.order_id IS NOT NULL AND NOT EXISTS (
   SELECT 1 FROM public.orders o JOIN public.shipments s ON s.company_id=o.company_id AND s.customer_id=o.customer_id
   WHERE o.company_id=NEW.company_id AND o.id=NEW.order_id AND s.id=NEW.shipment_id
 ) THEN RAISE EXCEPTION 'Shipment and order customers must match' USING ERRCODE='23514'; END IF;
 RETURN NEW;
END;
$$;
CREATE TRIGGER shipment_order_customer BEFORE INSERT OR UPDATE OF order_id,shipment_id ON public.shipment_items
 FOR EACH ROW EXECUTE FUNCTION public.check_shipment_order_customer();
