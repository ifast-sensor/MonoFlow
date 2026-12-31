-- Excel 沿用 Office 文件提案和清理引用，不新增业务表。
DO $$ DECLARE predicate text; BEGIN
 SELECT pg_get_expr(conbin,conrelid) INTO predicate FROM pg_constraint
 WHERE conrelid='public.agent_proposals'::regclass AND conname='agent_proposals_kind_check';
 ALTER TABLE public.agent_proposals DROP CONSTRAINT agent_proposals_kind_check;
 EXECUTE format('ALTER TABLE public.agent_proposals ADD CONSTRAINT agent_proposals_kind_check CHECK ((%s) OR kind=''excel'')',predicate);
END $$;
CREATE OR REPLACE FUNCTION public.release_file_edit_preview() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF NEW.state<>'pending' OR NEW.kind NOT IN ('pdf','word','excel') OR NEW.payload_json IS DISTINCT FROM OLD.payload_json THEN NEW.prepared_file_id:=NULL; END IF;
 RETURN NEW;
END $$;
