-- Keep the source-product invariant while updating an order and its draft shipments atomically.
ALTER TABLE shipment_items ALTER CONSTRAINT shipment_items_order_product_fk DEFERRABLE INITIALLY IMMEDIATE;
