-- Track contracts negotiated while the source order was still editable.
ALTER TABLE contract_versions ADD COLUMN draft_order_source boolean NOT NULL DEFAULT false;
