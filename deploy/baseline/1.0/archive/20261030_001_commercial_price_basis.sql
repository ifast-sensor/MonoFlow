-- Existing records and historical payloads retain the original tax-exclusive interpretation.
ALTER TABLE quotation_versions ADD COLUMN price_basis text NOT NULL DEFAULT 'exclusive' CHECK (price_basis IN ('inclusive','exclusive'));
ALTER TABLE orders ADD COLUMN price_basis text NOT NULL DEFAULT 'exclusive' CHECK (price_basis IN ('inclusive','exclusive'));
ALTER TABLE quotation_items ADD COLUMN gross_unit_price numeric(18,6) CHECK (gross_unit_price>=0);
ALTER TABLE order_items ADD COLUMN gross_unit_price numeric(18,6) CHECK (gross_unit_price>=0);
ALTER TABLE contract_version_items ADD COLUMN gross_unit_price numeric(18,6) CHECK (gross_unit_price>=0);
