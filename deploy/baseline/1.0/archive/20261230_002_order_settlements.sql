-- One owner at a time. Signing reassigns existing rows, including reversals, in the signing transaction.
ALTER TABLE orders ADD COLUMN receipts_verified boolean NOT NULL DEFAULT true,
 ADD COLUMN invoices_verified boolean NOT NULL DEFAULT true;
ALTER TABLE contracts ADD COLUMN invoices_verified boolean NOT NULL DEFAULT true;
UPDATE orders o SET receipts_verified=false,invoices_verified=false
 WHERE o.status IN ('confirmed','closed') AND o.deleted_at IS NULL AND NOT EXISTS (
  SELECT 1 FROM contract_versions v WHERE v.company_id=o.company_id AND v.order_id=o.id
  AND v.status IN ('signed','archived','terminated'));

ALTER TABLE contract_receipts ALTER COLUMN contract_id DROP NOT NULL, ADD COLUMN order_id uuid,
 ADD CHECK(num_nonnulls(order_id,contract_id)=1),
 ADD UNIQUE(company_id,order_id,id),
 ADD FOREIGN KEY(company_id,order_id) REFERENCES orders(company_id,id),
 ADD FOREIGN KEY(company_id,order_id,reversal_of) REFERENCES contract_receipts(company_id,order_id,id);

-- Existing invoice entries always have a positive amount and an issue date. Opening balances may be zero.
ALTER TABLE contract_invoices ALTER COLUMN contract_id DROP NOT NULL, ADD COLUMN order_id uuid,
 ADD CHECK(num_nonnulls(order_id,contract_id)=1),
 ADD UNIQUE(company_id,order_id,id),
 ADD FOREIGN KEY(company_id,order_id) REFERENCES orders(company_id,id),
 ADD FOREIGN KEY(company_id,order_id,reversal_of) REFERENCES contract_invoices(company_id,order_id,id),
 ADD COLUMN opening boolean NOT NULL DEFAULT false,
 DROP CONSTRAINT contract_invoices_amount_check, DROP CONSTRAINT contract_invoices_check,
 ADD CHECK(amount>0 OR (amount=0 AND (opening OR reversal_of IS NOT NULL))),
 ADD CHECK((reversal_of IS NULL AND NOT opening)=(issued_date IS NOT NULL)),
 ADD CHECK(NOT opening OR (reversal_of IS NULL AND invoice_number=''));

CREATE OR REPLACE FUNCTION contract_invoicing(co uuid,doc uuid)
RETURNS TABLE(revision integer,gross numeric,invoiced numeric,remaining numeric)
LANGUAGE sql STABLE AS $$
 WITH effective AS (
  SELECT v.revision,v.amount,c.invoices_verified FROM contract_versions v
  JOIN contracts c ON c.company_id=v.company_id AND c.id=v.contract_id
  WHERE v.company_id=co AND v.contract_id=doc AND v.status IN ('signed','archived','terminated')
  ORDER BY v.revision DESC LIMIT 1
 ), ledger AS (
  SELECT coalesce(sum(CASE WHEN reversal_of IS NULL THEN amount ELSE -amount END),0) total
  FROM contract_invoices WHERE company_id=co AND contract_id=doc
 )
 SELECT e.revision::integer,e.amount,l.total,CASE WHEN e.invoices_verified THEN e.amount-l.total END FROM effective e CROSS JOIN ledger l
$$;

-- The latest effective revision remains in force while a revision is in draft.
CREATE FUNCTION order_settlement(co uuid,doc uuid,as_of date)
RETURNS TABLE(contract_id uuid,revision integer,gross numeric,received numeric,outstanding numeric,
 due numeric,overdue numeric,settlement_review_required boolean,invoiced numeric,remaining numeric)
LANGUAGE sql STABLE AS $$
 WITH effective AS (
  SELECT c.id,b.*,c.settlement_review_required,i.invoiced,i.remaining
  FROM contracts c CROSS JOIN LATERAL contract_receivable(co,c.id,as_of) b
  CROSS JOIN LATERAL contract_invoicing(co,c.id) i WHERE c.company_id=co AND c.order_id=doc
 ), standalone AS (
  SELECT o.gross,CASE WHEN o.receipts_verified THEN coalesce((
   SELECT sum(CASE WHEN kind='reverse' THEN -amount ELSE amount END)
   FROM contract_receipts WHERE company_id=co AND order_id=doc),0) END paid,
   coalesce((SELECT sum(CASE WHEN reversal_of IS NULL THEN amount ELSE -amount END)
   FROM contract_invoices WHERE company_id=co AND order_id=doc),0) billed,o.invoices_verified
  FROM orders o WHERE o.company_id=co AND o.id=doc AND o.deleted_at IS NULL
    AND o.status IN ('confirmed','closed') AND NOT EXISTS(SELECT FROM effective)
 )
 SELECT * FROM effective
 UNION ALL
 SELECT NULL,0,s.gross,s.paid,s.gross-s.paid,NULL,NULL,false,s.billed,
        CASE WHEN s.invoices_verified THEN s.gross-s.billed END FROM standalone s
$$;

INSERT INTO permissions VALUES
 ('order.receipt.write','登记订单回款与期初核实',true),('order.receipt.reverse','冲销订单回款',true),
 ('order.invoice.write','登记订单开票与期初核实',true),('order.invoice.reverse','冲销订单开票',true)
 ON CONFLICT(code) DO NOTHING;
DO $$ DECLARE predicate text; BEGIN
 SELECT pg_get_expr(conbin,conrelid) INTO STRICT predicate FROM pg_constraint WHERE conrelid='agent_proposals'::regclass AND conname='agent_proposals_operation_check';
 ALTER TABLE agent_proposals DROP CONSTRAINT agent_proposals_operation_check;
 EXECUTE format('ALTER TABLE agent_proposals ADD CONSTRAINT agent_proposals_operation_check CHECK ((%s) OR (kind=''order'' AND operation IN (''invoice'',''receipt'')))',predicate);
END $$;
