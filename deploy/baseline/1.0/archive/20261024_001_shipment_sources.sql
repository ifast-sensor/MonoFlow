-- 发货可关联订单、借用记录，或直接面向客户；历史发货全部保留为订单来源。
ALTER TABLE shipments ADD COLUMN IF NOT EXISTS source_kind text NOT NULL DEFAULT 'order';
ALTER TABLE shipments ADD COLUMN IF NOT EXISTS loan_id uuid;
ALTER TABLE shipments ADD COLUMN IF NOT EXISTS loan_number text NOT NULL DEFAULT '';
ALTER TABLE shipments ADD COLUMN IF NOT EXISTS purpose text NOT NULL DEFAULT 'sale';
ALTER TABLE shipments ADD COLUMN IF NOT EXISTS owner_id uuid;
UPDATE shipments s SET owner_id=o.owner_id FROM orders o WHERE s.company_id=o.company_id AND s.order_id=o.id AND s.owner_id IS NULL;
ALTER TABLE shipments ALTER COLUMN owner_id SET NOT NULL;
ALTER TABLE shipments ALTER COLUMN order_id DROP NOT NULL;
ALTER TABLE shipment_items ADD COLUMN IF NOT EXISTS source_kind text NOT NULL DEFAULT 'order';
ALTER TABLE shipment_items ADD COLUMN IF NOT EXISTS loan_id uuid;
ALTER TABLE shipment_items ADD COLUMN IF NOT EXISTS loan_item_id uuid;
ALTER TABLE shipment_items ADD COLUMN IF NOT EXISTS product_id uuid;
ALTER TABLE shipment_items ADD COLUMN IF NOT EXISTS specification_id uuid;
UPDATE shipment_items s SET product_id=o.product_id FROM order_items o WHERE s.company_id=o.company_id AND s.order_item_id=o.id AND s.product_id IS NULL;
-- 旧快照可能来自已移除的规格；不重写历史快照，仅补仍存在的 SKU 引用。
UPDATE shipment_items i SET specification_id=p.id FROM product_specifications p
 WHERE i.specification_id IS NULL AND p.company_id=i.company_id AND p.product_id=i.product_id
 AND p.id::text=coalesce(i.specification_json->>'SpecificationId',i.specification_json->>'specificationId');
ALTER TABLE shipment_items ALTER COLUMN product_id SET NOT NULL;
ALTER TABLE shipment_items ALTER COLUMN order_id DROP NOT NULL;
ALTER TABLE shipment_items ALTER COLUMN order_item_id DROP NOT NULL;
ALTER TABLE fulfillment_records ALTER COLUMN order_id DROP NOT NULL;
DO $$ BEGIN
 IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conname='shipments_source_check') THEN
  ALTER TABLE shipments ADD CONSTRAINT shipments_source_check CHECK (
   (source_kind='order' AND order_id IS NOT NULL AND loan_id IS NULL AND purpose='sale') OR
   (source_kind='loan' AND loan_id IS NOT NULL AND order_id IS NULL AND purpose='loan') OR
   (source_kind='direct' AND order_id IS NULL AND loan_id IS NULL AND purpose IN ('sale','sample','gift','repair','other')));
  ALTER TABLE shipments ADD CONSTRAINT shipments_company_source_key UNIQUE(company_id,id,source_kind);
  ALTER TABLE shipments ADD CONSTRAINT shipments_company_loan_key UNIQUE(company_id,id,loan_id);
  ALTER TABLE loans ADD CONSTRAINT loans_company_customer_key UNIQUE(company_id,id,customer_id);
  ALTER TABLE shipments ADD CONSTRAINT shipments_loan_customer_fk FOREIGN KEY(company_id,loan_id,customer_id) REFERENCES loans(company_id,id,customer_id);
  ALTER TABLE shipments ADD CONSTRAINT shipments_customer_fk FOREIGN KEY(company_id,customer_id) REFERENCES customers(company_id,id);
  ALTER TABLE shipments ADD CONSTRAINT shipments_owner_fk FOREIGN KEY(company_id,owner_id) REFERENCES users(company_id,id);
  ALTER TABLE shipment_items ADD CONSTRAINT shipment_items_source_fk FOREIGN KEY(company_id,shipment_id,source_kind) REFERENCES shipments(company_id,id,source_kind);
  ALTER TABLE shipment_items ADD CONSTRAINT shipment_items_loan_source_fk FOREIGN KEY(company_id,shipment_id,loan_id) REFERENCES shipments(company_id,id,loan_id);
  ALTER TABLE shipment_items ADD CONSTRAINT shipment_items_source_check CHECK (
   (source_kind='order' AND order_id IS NOT NULL AND order_item_id IS NOT NULL AND loan_id IS NULL AND loan_item_id IS NULL) OR
   (source_kind='loan' AND loan_id IS NOT NULL AND loan_item_id IS NOT NULL AND order_id IS NULL AND order_item_id IS NULL AND specification_id IS NULL) OR
   (source_kind='direct' AND order_id IS NULL AND order_item_id IS NULL AND loan_id IS NULL AND loan_item_id IS NULL AND specification_id IS NOT NULL));
  ALTER TABLE loan_items ADD CONSTRAINT loan_items_product_key UNIQUE(company_id,loan_id,id,product_id);
  ALTER TABLE order_items ADD CONSTRAINT order_items_product_key UNIQUE(company_id,order_id,id,product_id);
  ALTER TABLE product_specifications ADD CONSTRAINT product_specifications_product_key UNIQUE(company_id,product_id,id);
  ALTER TABLE shipment_items ADD CONSTRAINT shipment_items_order_product_fk FOREIGN KEY(company_id,order_id,order_item_id,product_id) REFERENCES order_items(company_id,order_id,id,product_id);
  ALTER TABLE shipment_items ADD CONSTRAINT shipment_items_loan_product_fk FOREIGN KEY(company_id,loan_id,loan_item_id,product_id) REFERENCES loan_items(company_id,loan_id,id,product_id);
  ALTER TABLE shipment_items ADD CONSTRAINT shipment_items_product_fk FOREIGN KEY(company_id,product_id) REFERENCES products(company_id,id);
  ALTER TABLE shipment_items ADD CONSTRAINT shipment_items_sku_fk FOREIGN KEY(company_id,product_id,specification_id) REFERENCES product_specifications(company_id,product_id,id);
  ALTER TABLE shipment_items ADD CONSTRAINT shipment_items_loan_unique UNIQUE(shipment_id,loan_item_id);
 END IF;
END $$;
CREATE INDEX IF NOT EXISTS shipments_loan_idx ON shipments(company_id,loan_id) WHERE loan_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS shipments_customer_idx ON shipments(company_id,customer_id);
