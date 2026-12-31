-- Preserve the deployed baseline. Registered files get a durable grace deadline.
ALTER TABLE public.agent_proposals DROP CONSTRAINT agent_proposals_operation_check;
ALTER TABLE public.agent_proposals ADD CONSTRAINT agent_proposals_operation_check CHECK (
  operation IN ('create','update','action','attachment','batch','prices','parameters','specifications','link','unlink','convert','import','compose','return','close')
  OR (kind='product' AND operation='specification_delete')
  OR (kind='contract' AND operation='body_output')
  OR (kind='knowledge' AND operation IN ('visibility','publish','withdraw','artifact_import'))
  OR (kind='product_alias' AND operation IN ('submit','approve','reject','disable'))
  OR (kind='order' AND operation IN ('service_complete','service_reverse'))
);

ALTER TABLE public.stored_files ADD COLUMN cleanup_after timestamp with time zone;
CREATE INDEX stored_files_cleanup_after_idx ON public.stored_files(cleanup_after) WHERE cleanup_after IS NOT NULL;

-- Every reference removal restarts the grace period; reattachment cancels it.
-- Cleanup still checks ALL references before deleting, so removing one of several is safe.
CREATE FUNCTION public.track_stored_file_cleanup() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE column_name text; previous_id uuid; next_id uuid;
BEGIN
  FOREACH column_name IN ARRAY TG_ARGV LOOP
    previous_id := NULL; next_id := NULL;
    IF TG_OP <> 'INSERT' THEN previous_id := (to_jsonb(OLD)->>column_name)::uuid; END IF;
    IF TG_OP <> 'DELETE' THEN next_id := (to_jsonb(NEW)->>column_name)::uuid; END IF;
    IF previous_id IS DISTINCT FROM next_id THEN
      IF previous_id IS NOT NULL THEN
        UPDATE public.stored_files SET cleanup_after=clock_timestamp()+interval '24 hours' WHERE id=previous_id;
      END IF;
      IF next_id IS NOT NULL THEN
        UPDATE public.stored_files SET cleanup_after=NULL WHERE id=next_id;
      END IF;
    END IF;
  END LOOP;
  RETURN NULL;
END;
$$;
CREATE TRIGGER file_cleanup_reference AFTER INSERT OR UPDATE OR DELETE ON public.document_attachments FOR EACH ROW EXECUTE FUNCTION public.track_stored_file_cleanup('file_id');
CREATE TRIGGER file_cleanup_reference AFTER INSERT OR UPDATE OR DELETE ON public.knowledge_versions FOR EACH ROW EXECUTE FUNCTION public.track_stored_file_cleanup('file_id');
CREATE TRIGGER file_cleanup_reference AFTER INSERT OR UPDATE OR DELETE ON public.conversation_files FOR EACH ROW EXECUTE FUNCTION public.track_stored_file_cleanup('file_id');
CREATE TRIGGER file_cleanup_reference AFTER INSERT OR UPDATE OR DELETE ON public.print_template_revisions FOR EACH ROW EXECUTE FUNCTION public.track_stored_file_cleanup('file_id');
CREATE TRIGGER file_cleanup_reference AFTER INSERT OR UPDATE OR DELETE ON public.print_template_trial_files FOR EACH ROW EXECUTE FUNCTION public.track_stored_file_cleanup('file_id');
CREATE TRIGGER file_cleanup_reference AFTER INSERT OR UPDATE OR DELETE ON public.product_images FOR EACH ROW EXECUTE FUNCTION public.track_stored_file_cleanup('file_id');
CREATE TRIGGER file_cleanup_reference AFTER INSERT OR UPDATE OR DELETE ON public.agent_artifact_files FOR EACH ROW EXECUTE FUNCTION public.track_stored_file_cleanup('file_id');
CREATE TRIGGER file_cleanup_reference AFTER INSERT OR UPDATE OR DELETE ON public.document_outputs FOR EACH ROW EXECUTE FUNCTION public.track_stored_file_cleanup('office_file_id','pdf_file_id');
