-- Archived originals may contain only some of the commercial terms. Source order lines remain fully priced.
ALTER TABLE contract_version_items
    ALTER COLUMN unit_price DROP NOT NULL,
    ALTER COLUMN discount_percent DROP NOT NULL,
    ALTER COLUMN tax_rate DROP NOT NULL,
    ALTER COLUMN original_net DROP NOT NULL,
    ALTER COLUMN original_tax DROP NOT NULL,
    ALTER COLUMN original_gross DROP NOT NULL,
    ALTER COLUMN allocated_discount DROP NOT NULL,
    ALTER COLUMN net DROP NOT NULL,
    ALTER COLUMN tax DROP NOT NULL,
    ALTER COLUMN gross DROP NOT NULL,
    ADD CONSTRAINT contract_order_line_prices_complete CHECK (source_line_id IS NULL OR
        num_nonnulls(unit_price, discount_percent, tax_rate, original_net, original_tax, original_gross, allocated_discount, net, tax, gross) = 10);

-- Only the explicit legacy marker identifies placeholder zeroes. Preserve documented zero prices.
UPDATE contract_version_items SET
    unit_price=NULL, discount_percent=NULL, tax_rate=NULL, original_net=NULL, original_tax=NULL,
    original_gross=NULL, allocated_discount=NULL, net=NULL, tax=NULL, gross=NULL
WHERE price_source='unrecorded' AND source_line_id IS NULL;
