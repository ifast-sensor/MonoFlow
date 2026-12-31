ALTER TABLE contracts ADD COLUMN receipts_verified boolean NOT NULL DEFAULT true,
 ADD COLUMN settled_by uuid REFERENCES users(id), ADD COLUMN settled_at timestamptz;
UPDATE contracts c SET receipts_verified=false WHERE EXISTS (
 SELECT 1 FROM contract_versions v WHERE v.company_id=c.company_id AND v.contract_id=c.id AND v.status IN ('signed','archived','terminated'));

CREATE TABLE contract_receipts (
 id uuid PRIMARY KEY, company_id uuid NOT NULL, contract_id uuid NOT NULL,
 kind text NOT NULL CHECK(kind IN ('record','opening','reverse')),
 amount numeric(24,2) NOT NULL CHECK(amount>=0 AND (amount>0 OR kind<>'record')),
 received_date date, method text NOT NULL, payer text NOT NULL, reference_no text NOT NULL,
 attachment_id uuid, reversal_of uuid UNIQUE, note text NOT NULL,
 created_by uuid NOT NULL REFERENCES users(id), created_at timestamptz NOT NULL DEFAULT now(),
 UNIQUE(company_id,contract_id,id),
 FOREIGN KEY(company_id,contract_id) REFERENCES contracts(company_id,id),
 FOREIGN KEY(company_id,contract_id,reversal_of) REFERENCES contract_receipts(company_id,contract_id,id),
 FOREIGN KEY(company_id,attachment_id) REFERENCES document_attachments(company_id,id),
 CHECK((kind='reverse')=(reversal_of IS NOT NULL)), CHECK((kind='record')=(received_date IS NOT NULL))
);
CREATE INDEX contract_receipts_attachment ON contract_receipts(attachment_id) WHERE attachment_id IS NOT NULL;

-- A draft revision leaves the preceding signed revision in force. Allocate in plan order, not date order.
CREATE FUNCTION contract_receivable(co uuid, doc uuid, today date)
RETURNS TABLE(revision integer, gross numeric, received numeric, outstanding numeric, due numeric, overdue numeric)
LANGUAGE sql STABLE AS $$
 WITH effective AS (
   SELECT v.id,v.revision,v.amount,c.receipts_verified FROM contracts c JOIN contract_versions v ON v.company_id=c.company_id AND v.contract_id=c.id
   WHERE c.company_id=co AND c.id=doc AND v.status IN ('signed','archived','terminated')
   ORDER BY v.revision DESC LIMIT 1
 ), balance AS (
   SELECT e.*, CASE WHEN receipts_verified AND amount IS NOT NULL THEN
     coalesce((SELECT sum(CASE WHEN r.kind='reverse' THEN -r.amount ELSE r.amount END)
       FROM contract_receipts r WHERE r.company_id=co AND r.contract_id=doc),0) END paid
   FROM effective e
 )
 SELECT b.revision::integer,b.amount,b.paid,b.amount-b.paid,
   CASE WHEN b.paid IS NOT NULL THEN coalesce(p.due,0) END,
   CASE WHEN b.paid IS NOT NULL THEN coalesce(p.overdue,0) END
 FROM balance b LEFT JOIN LATERAL (
   SELECT sum(rem) FILTER(WHERE due_date<=today) due,sum(rem) FILTER(WHERE due_date<today) overdue
   FROM (SELECT due_date,least(amount,greatest(0,sum(amount) OVER(ORDER BY position)-b.paid)) rem
     FROM contract_payments WHERE company_id=co AND version_id=b.id) nodes
 ) p ON true
$$;
INSERT INTO permissions VALUES ('contract.receipt.write','登记合同回款与期初核实',true),
 ('contract.receipt.reverse','冲销合同回款',true) ON CONFLICT(code) DO NOTHING;
DO $$ DECLARE predicate text; BEGIN
 SELECT pg_get_expr(conbin,conrelid) INTO STRICT predicate FROM pg_constraint WHERE conrelid='agent_proposals'::regclass AND conname='agent_proposals_operation_check';
 ALTER TABLE agent_proposals DROP CONSTRAINT agent_proposals_operation_check;
 EXECUTE format('ALTER TABLE agent_proposals ADD CONSTRAINT agent_proposals_operation_check CHECK ((%s) OR (kind=''contract'' AND operation=''receipt''))',predicate);
END $$;
