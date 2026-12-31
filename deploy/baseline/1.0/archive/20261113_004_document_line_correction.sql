-- Correct linked product identities atomically without replacing source or fulfillment rows.
ALTER TABLE shipment_items ALTER CONSTRAINT shipment_items_loan_product_fk DEFERRABLE INITIALLY IMMEDIATE;
-- Loan shipments may retain a reviewed SKU snapshot; source identity still uses the loan row.
ALTER TABLE shipment_items DROP CONSTRAINT shipment_items_source_check;
ALTER TABLE shipment_items ADD CONSTRAINT shipment_items_source_check CHECK (
 (source_kind='order' AND order_id IS NOT NULL AND order_item_id IS NOT NULL AND loan_id IS NULL AND loan_item_id IS NULL) OR
 (source_kind='loan' AND loan_id IS NOT NULL AND loan_item_id IS NOT NULL AND order_id IS NULL AND order_item_id IS NULL) OR
 (source_kind='direct' AND order_id IS NULL AND order_item_id IS NULL AND loan_id IS NULL AND loan_item_id IS NULL AND specification_id IS NOT NULL));
