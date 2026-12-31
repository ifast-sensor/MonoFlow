-- Replacement history survives attachment cleanup. File IDs and hashes are audit snapshots.
CREATE TABLE attachment_replacements (
 company_id uuid NOT NULL REFERENCES companies(id),
 old_attachment_id uuid NOT NULL,
 new_attachment_id uuid NOT NULL,
 old_name text NOT NULL,
 new_name text NOT NULL,
 old_sha256 text NOT NULL,
 new_sha256 text NOT NULL,
 reason text NOT NULL,
 replaced_by uuid NOT NULL REFERENCES users(id),
 replaced_at timestamptz NOT NULL DEFAULT now(),
 PRIMARY KEY(company_id,old_attachment_id),
 CHECK(old_attachment_id<>new_attachment_id)
);
CREATE INDEX attachment_replacements_new ON attachment_replacements(company_id,new_attachment_id);

DO $$
DECLARE predicate text;
BEGIN
 SELECT pg_get_expr(conbin,conrelid) INTO predicate
 FROM pg_constraint
 WHERE conrelid='public.agent_proposals'::regclass AND conname='agent_proposals_operation_check';
 ALTER TABLE public.agent_proposals DROP CONSTRAINT agent_proposals_operation_check;
 EXECUTE format('ALTER TABLE public.agent_proposals ADD CONSTRAINT agent_proposals_operation_check CHECK ((%s) OR (kind IN (''contract'',''shipment'') AND operation IN (''attachment_replace'',''attachment_cleanup'')))',predicate);
END $$;
