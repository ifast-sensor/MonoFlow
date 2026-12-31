-- Word 沿用文件提案、存储引用和清理，不新增业务表。
DO $$ DECLARE predicate text; BEGIN
 SELECT pg_get_expr(conbin,conrelid) INTO predicate FROM pg_constraint
 WHERE conrelid='public.agent_proposals'::regclass AND conname='agent_proposals_kind_check';
 ALTER TABLE public.agent_proposals DROP CONSTRAINT agent_proposals_kind_check;
 EXECUTE format('ALTER TABLE public.agent_proposals ADD CONSTRAINT agent_proposals_kind_check CHECK ((%s) OR kind=''word'')',predicate);
END $$;
DROP TRIGGER release_pdf_preview ON public.agent_proposals;
DROP FUNCTION public.release_pdf_preview();
CREATE FUNCTION public.release_file_edit_preview() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF NEW.state<>'pending' OR NEW.kind NOT IN ('pdf','word') OR NEW.payload_json IS DISTINCT FROM OLD.payload_json THEN NEW.prepared_file_id:=NULL; END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER release_file_edit_preview BEFORE UPDATE OF state,kind,payload_json ON public.agent_proposals
 FOR EACH ROW EXECUTE FUNCTION public.release_file_edit_preview();
