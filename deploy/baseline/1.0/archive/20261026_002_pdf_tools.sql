-- 预览文件由提案持有，确认后复用会话文件及其现有清理机制。
ALTER TABLE public.agent_proposals ADD COLUMN IF NOT EXISTS prepared_file_id uuid;
ALTER TABLE public.agent_proposals ADD CONSTRAINT agent_proposals_prepared_file_fkey
 FOREIGN KEY(company_id,prepared_file_id) REFERENCES public.stored_files(company_id,id);
ALTER TABLE public.conversation_files ADD COLUMN IF NOT EXISTS origin_json jsonb NOT NULL DEFAULT '{}'::jsonb;
DO $$ DECLARE predicate text; BEGIN
 SELECT pg_get_expr(conbin,conrelid) INTO predicate FROM pg_constraint
 WHERE conrelid='public.agent_proposals'::regclass AND conname='agent_proposals_kind_check';
 ALTER TABLE public.agent_proposals DROP CONSTRAINT agent_proposals_kind_check;
 EXECUTE format('ALTER TABLE public.agent_proposals ADD CONSTRAINT agent_proposals_kind_check CHECK ((%s) OR kind=''pdf'')',predicate);
 SELECT pg_get_expr(conbin,conrelid) INTO predicate FROM pg_constraint
 WHERE conrelid='public.agent_proposals'::regclass AND conname='agent_proposals_operation_check';
 ALTER TABLE public.agent_proposals DROP CONSTRAINT agent_proposals_operation_check;
 EXECUTE format('ALTER TABLE public.agent_proposals ADD CONSTRAINT agent_proposals_operation_check CHECK ((%s) OR (kind=''knowledge'' AND operation=''version''))',predicate);
END $$;
CREATE OR REPLACE VIEW public.conversation_files_read AS
 SELECT b.id,b.company_id,b.conversation_id,b.sequence,b.created_by,b.created_at,b.extraction_json,b.extraction_error,
 b.file_id,b.removed_at,f.name,f.content_type,f.size,f.sha256,b.origin_json
 FROM public.conversation_files b JOIN public.stored_files f ON f.company_id=b.company_id AND f.id=b.file_id;
CREATE TRIGGER file_cleanup_reference AFTER INSERT OR UPDATE OR DELETE ON public.agent_proposals
 FOR EACH ROW EXECUTE FUNCTION public.track_stored_file_cleanup('prepared_file_id');
CREATE FUNCTION public.release_pdf_preview() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
 IF NEW.state<>'pending' OR NEW.kind<>'pdf' OR NEW.payload_json IS DISTINCT FROM OLD.payload_json THEN NEW.prepared_file_id:=NULL; END IF;
 RETURN NEW;
END $$;
CREATE TRIGGER release_pdf_preview BEFORE UPDATE OF state,kind,payload_json ON public.agent_proposals
 FOR EACH ROW EXECUTE FUNCTION public.release_pdf_preview();
