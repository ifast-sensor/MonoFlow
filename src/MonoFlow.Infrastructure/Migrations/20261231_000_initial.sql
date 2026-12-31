-- MonoFlow 1.0 | PostgreSQL 18 + pgvector | 2026-12-31
-- Fresh databases only. DbUp manages the journal and runs this script in one transaction.
-- Built-in permissions and the read counter only. No users, tenants, secrets or business data.
SET LOCAL check_function_bodies = false;
SET LOCAL search_path = public;
CREATE EXTENSION IF NOT EXISTS vector WITH SCHEMA public;

CREATE FUNCTION public.agent_read_revision() RETURNS text
    LANGUAGE sql STABLE SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'public'
    AS $$
 SELECT (revision+(SELECT count(*) FROM public.agent_read_revision_changes))::text FROM public.agent_read_revision_base WHERE id
$$;

CREATE FUNCTION public.bump_agent_read_revision() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO 'pg_catalog', 'public'
    AS $$
BEGIN
 IF current_setting('monoflow.agent_revision_logged',true)='1' THEN RETURN NULL; END IF;
 INSERT INTO public.agent_read_revision_changes DEFAULT VALUES;
 PERFORM set_config('monoflow.agent_revision_logged','1',true);
 RETURN NULL;
END;
$$;

CREATE FUNCTION public.check_shipment_order_customer() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN
 IF NEW.order_id IS NOT NULL AND NOT EXISTS (
   SELECT 1 FROM public.orders o JOIN public.shipments s ON s.company_id=o.company_id AND s.customer_id=o.customer_id
   WHERE o.company_id=NEW.company_id AND o.id=NEW.order_id AND s.id=NEW.shipment_id
 ) THEN RAISE EXCEPTION 'Shipment and order customers must match' USING ERRCODE='23514'; END IF;
 RETURN NEW;
END;
$$;

CREATE FUNCTION public.compact_agent_read_revision() RETURNS bigint
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'public'
    AS $$
DECLARE removed bigint;
BEGIN
 PERFORM 1 FROM public.agent_read_revision_base WHERE id FOR UPDATE;
 WITH deleted AS (
  DELETE FROM public.agent_read_revision_changes WHERE ctid IN (SELECT ctid FROM public.agent_read_revision_changes LIMIT 10000) RETURNING 1
 ) SELECT count(*) INTO removed FROM deleted;
 IF removed>0 THEN UPDATE public.agent_read_revision_base SET revision=revision+removed WHERE id; END IF;
 RETURN removed;
END;
$$;

CREATE FUNCTION public.contract_invoicing(co uuid, doc uuid) RETURNS TABLE(revision integer, gross numeric, invoiced numeric, remaining numeric)
    LANGUAGE sql STABLE
    AS $$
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

CREATE FUNCTION public.contract_receivable(co uuid, doc uuid, today date) RETURNS TABLE(revision integer, gross numeric, received numeric, outstanding numeric, due numeric, overdue numeric)
    LANGUAGE sql STABLE
    AS $$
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

CREATE FUNCTION public.ensure_agent_read_revision_triggers() RETURNS void
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'public'
    AS $$
DECLARE target record;
BEGIN
 FOR target IN SELECT c.oid,c.relkind,c.oid::regclass AS relation
  FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
  WHERE n.nspname='public' AND c.relkind IN ('r','p')
   AND c.relname NOT IN ('agent_read_revision_base','agent_read_revision_changes')
 LOOP
  IF target.relkind='r' AND NOT EXISTS(SELECT 1 FROM pg_trigger WHERE tgrelid=target.oid AND tgname='agent_read_revision_changed' AND NOT tgisinternal) THEN
   EXECUTE format('CREATE TRIGGER agent_read_revision_changed AFTER INSERT OR UPDATE OR DELETE ON %s FOR EACH ROW EXECUTE FUNCTION public.bump_agent_read_revision()',target.relation);
  END IF;
  IF NOT EXISTS(SELECT 1 FROM pg_trigger WHERE tgrelid=target.oid AND tgname='agent_read_revision_truncated' AND NOT tgisinternal) THEN
   EXECUTE format('CREATE TRIGGER agent_read_revision_truncated AFTER TRUNCATE ON %s FOR EACH STATEMENT EXECUTE FUNCTION public.bump_agent_read_revision()',target.relation);
  END IF;
 END LOOP;
END;
$$;

CREATE FUNCTION public.mark_business_search() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE row_data jsonb; target uuid; old_target uuid;
BEGIN
 row_data=CASE WHEN TG_OP='DELETE' THEN to_jsonb(OLD) ELSE to_jsonb(NEW) END;
 IF TG_ARGV[1]='quotation_version' THEN
  SELECT quotation_id INTO target FROM quotation_versions WHERE id=(row_data->>'version_id')::uuid;
 ELSE target=(row_data->>TG_ARGV[1])::uuid; END IF;
 IF target IS NOT NULL THEN PERFORM queue_business_search((row_data->>'company_id')::uuid,TG_ARGV[0],target); END IF;
 IF TG_OP='UPDATE' AND TG_ARGV[1]<>'quotation_version' THEN
  old_target=(to_jsonb(OLD)->>TG_ARGV[1])::uuid;
  IF old_target IS DISTINCT FROM target AND old_target IS NOT NULL THEN PERFORM queue_business_search(OLD.company_id,TG_ARGV[0],old_target); END IF;
 END IF;
 RETURN NULL;
END $$;

CREATE FUNCTION public.mark_product_search_category() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE p record; category uuid; row_data jsonb; old_category uuid;
BEGIN
 row_data=CASE WHEN TG_OP='DELETE' THEN to_jsonb(OLD) ELSE to_jsonb(NEW) END;
 category=(row_data->>CASE WHEN TG_TABLE_NAME='product_categories' THEN 'id' ELSE 'category_id' END)::uuid;
 IF TG_OP='UPDATE' THEN old_category=(to_jsonb(OLD)->>CASE WHEN TG_TABLE_NAME='product_categories' THEN 'id' ELSE 'category_id' END)::uuid; END IF;
 FOR p IN SELECT company_id,id FROM products WHERE company_id=(row_data->>'company_id')::uuid AND (category_id=category OR category_id=old_category) LOOP PERFORM queue_business_search(p.company_id,'product',p.id); END LOOP;
 RETURN NULL;
END $$;

CREATE FUNCTION public.order_settlement(co uuid, doc uuid, as_of date) RETURNS TABLE(contract_id uuid, revision integer, gross numeric, received numeric, outstanding numeric, due numeric, overdue numeric, settlement_review_required boolean, invoiced numeric, remaining numeric)
    LANGUAGE sql STABLE
    AS $$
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

CREATE FUNCTION public.protect_archived_document_evidence() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN
    IF TG_OP='DELETE' AND EXISTS (
        SELECT 1 FROM public.document_deletion_evidence e
        CROSS JOIN LATERAL jsonb_array_elements(e.records->TG_TABLE_NAME) r
        WHERE e.company_id=OLD.company_id AND e.document_id=(to_jsonb(OLD)->>TG_ARGV[1])::uuid
          AND e.evidence_kind=TG_ARGV[0] AND r.value=to_jsonb(OLD)
    ) THEN RETURN OLD; END IF;
    RAISE EXCEPTION 'Business evidence is append-only';
END;
$$;

CREATE FUNCTION public.protect_business_evidence() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN RAISE EXCEPTION 'Business evidence is append-only'; END;
$$;

CREATE FUNCTION public.protect_document_comment_revision() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN
 IF TG_OP='DELETE' AND NOT EXISTS (
     SELECT 1 FROM public.document_comments WHERE company_id=OLD.company_id AND id=OLD.comment_id
 ) THEN
     RETURN OLD;
 END IF;
 RAISE EXCEPTION 'Business evidence is immutable';
END;
$$;

CREATE FUNCTION public.protect_fulfillment_record() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN
 IF TG_OP='DELETE' AND OLD.kind='replacement'
    AND NOT EXISTS(SELECT 1 FROM public.orders WHERE company_id=OLD.company_id AND id=OLD.order_id)
    AND EXISTS(SELECT 1 FROM public.audit_log WHERE company_id=OLD.company_id AND resource_id=OLD.order_id
        AND action='order.delete' AND details::jsonb->'replacementHistory' @> jsonb_build_array(to_jsonb(OLD))) THEN
    RETURN OLD;
 END IF;
 RAISE EXCEPTION 'Business evidence is immutable';
END;
$$;

CREATE FUNCTION public.protect_order_confirmation_snapshot() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
BEGIN
 IF TG_OP = 'DELETE' AND NOT EXISTS (
     SELECT 1 FROM public.orders WHERE company_id=OLD.company_id AND id=OLD.order_id
 ) THEN
     RETURN OLD;
 END IF;
 RAISE EXCEPTION 'Order confirmation snapshots are immutable';
END;
$$;

CREATE FUNCTION public.protect_retained_document_record() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
DECLARE
    doc uuid;
BEGIN
    IF TG_OP='DELETE' THEN
        IF TG_TABLE_NAME='commercial_copy_sources' THEN doc=OLD.target_id;
        ELSIF TG_TABLE_NAME='service_completions' THEN doc=OLD.order_id;
        ELSE SELECT order_id INTO doc FROM public.service_completions WHERE company_id=OLD.company_id AND id=OLD.completion_id;
        END IF;
        IF EXISTS (SELECT 1 FROM public.document_deletion_evidence e,
                   LATERAL jsonb_array_elements(e.records->TG_TABLE_NAME) r
                   WHERE e.company_id=OLD.company_id AND e.document_id=doc AND e.evidence_kind=TG_ARGV[0]
                     AND r.value=to_jsonb(OLD)) THEN RETURN OLD;
        END IF;
    END IF;
    RAISE EXCEPTION 'Business evidence is append-only';
END;
$$;

CREATE FUNCTION public.queue_business_search(c uuid, k text, e uuid) RETURNS void
    LANGUAGE sql
    AS $$
 INSERT INTO business_search_jobs(company_id,kind,entity_id) VALUES(c,k,e)
 ON CONFLICT(company_id,kind,entity_id) DO UPDATE SET revision=business_search_jobs.revision+1,state='queued',attempts=0,lease=NULL,lease_until=NULL,error_code='',updated_at=clock_timestamp();
$$;

CREATE FUNCTION public.track_stored_file_cleanup() RETURNS trigger
    LANGUAGE plpgsql
    AS $$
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

SET default_table_access_method = heap;

CREATE TABLE public.agent_access_uploads (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    user_id uuid NOT NULL,
    file_id uuid NOT NULL,
    expires_at timestamp with time zone DEFAULT (now() + '1 day'::interval) NOT NULL,
    CONSTRAINT agent_access_uploads_pkey PRIMARY KEY (id)
);

CREATE TABLE public.agent_artifact_files (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    artifact_id uuid NOT NULL,
    conversation_id uuid NOT NULL,
    format text NOT NULL,
    file_id uuid NOT NULL,
    content_hash text NOT NULL,
    size bigint NOT NULL,
    created_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT clock_timestamp() NOT NULL,
    CONSTRAINT agent_artifact_files_content_hash_check CHECK ((length(content_hash) = 64)),
    CONSTRAINT agent_artifact_files_format_check CHECK ((format = ANY (ARRAY['html'::text, 'docx'::text, 'xlsx'::text, 'pdf'::text]))),
    CONSTRAINT agent_artifact_files_size_check CHECK (((size >= 1) AND (size <= 20971520))),
    CONSTRAINT agent_artifact_files_company_id_artifact_id_format_key UNIQUE (company_id, artifact_id, format),
    CONSTRAINT agent_artifact_files_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT agent_artifact_files_pkey PRIMARY KEY (id)
);

CREATE TABLE public.agent_artifacts (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    conversation_id uuid NOT NULL,
    turn_id uuid NOT NULL,
    title text NOT NULL,
    content text NOT NULL,
    content_hash text NOT NULL,
    layout text DEFAULT 'report'::text NOT NULL,
    source_json text DEFAULT '[]'::text NOT NULL,
    created_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT clock_timestamp() NOT NULL,
    CONSTRAINT agent_artifacts_content_hash_check CHECK ((length(content_hash) = 64)),
    CONSTRAINT agent_artifacts_layout_check CHECK ((layout = ANY (ARRAY['report'::text, 'checklist'::text, 'summary'::text]))),
    CONSTRAINT agent_artifacts_title_check CHECK (((length(title) >= 1) AND (length(title) <= 180))),
    CONSTRAINT agent_artifacts_company_id_conversation_id_id_key UNIQUE (company_id, conversation_id, id),
    CONSTRAINT agent_artifacts_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT agent_artifacts_pkey PRIMARY KEY (id)
);

CREATE TABLE public.agent_conversations (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    owner_id uuid NOT NULL,
    title text NOT NULL,
    security_stamp text NOT NULL,
    guard_json text DEFAULT '{}'::text NOT NULL,
    created_at timestamp with time zone DEFAULT clock_timestamp() NOT NULL,
    kind text DEFAULT 'private'::text NOT NULL,
    closed boolean DEFAULT false NOT NULL,
    context_revision bigint DEFAULT 1 NOT NULL,
    message_sequence bigint DEFAULT 0 NOT NULL,
    archived boolean DEFAULT false NOT NULL,
    title_source text DEFAULT 'default'::text NOT NULL,
    title_turn_id uuid,
    last_activity_at timestamp with time zone DEFAULT clock_timestamp() NOT NULL,
    maf_state_json text DEFAULT ''::text NOT NULL,
    maf_state_scope text DEFAULT ''::text NOT NULL,
    confirmation_mode text DEFAULT 'manual'::text NOT NULL,
    origin text DEFAULT 'manual'::text NOT NULL,
    template_id uuid,
    temporary_chat boolean DEFAULT false NOT NULL,
    CONSTRAINT agent_confirmation_private_only CHECK (((kind = 'private'::text) OR (confirmation_mode = 'manual'::text))),
    CONSTRAINT agent_conversations_confirmation_mode_check CHECK ((confirmation_mode = ANY (ARRAY['manual'::text, 'automatic'::text]))),
    CONSTRAINT agent_conversations_kind_check CHECK ((kind = ANY (ARRAY['private'::text, 'group'::text]))),
    CONSTRAINT agent_conversations_origin_check CHECK ((origin = ANY (ARRAY['manual'::text, 'scheduled'::text]))),
    CONSTRAINT agent_conversations_title_source_check CHECK ((title_source = ANY (ARRAY['default'::text, 'fallback'::text, 'generated'::text, 'manual'::text]))),
    CONSTRAINT personal_archive_only CHECK (((NOT archived) OR (kind = 'private'::text))),
    CONSTRAINT agent_conversations_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT agent_conversations_pkey PRIMARY KEY (id)
);

CREATE TABLE public.agent_memories (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    user_id uuid,
    content text NOT NULL,
    category text NOT NULL,
    source text NOT NULL,
    source_turn_id uuid,
    pending text DEFAULT ''::text NOT NULL,
    target_id uuid,
    target_revision bigint,
    revision bigint DEFAULT 1 NOT NULL,
    created_at timestamp with time zone DEFAULT clock_timestamp() NOT NULL,
    updated_at timestamp with time zone DEFAULT clock_timestamp() NOT NULL,
    CONSTRAINT agent_memories_category_check CHECK ((category = ANY (ARRAY['preference'::text, 'context'::text, 'alias'::text, 'convention'::text]))),
    CONSTRAINT agent_memories_check CHECK (((user_id IS NOT NULL) OR ((source = 'manual'::text) AND (source_turn_id IS NULL) AND (pending = ''::text)))),
    CONSTRAINT agent_memories_check1 CHECK (((pending = ANY (ARRAY['update'::text, 'forget'::text])) = ((target_id IS NOT NULL) AND (target_revision IS NOT NULL)))),
    CONSTRAINT agent_memories_check2 CHECK (((pending = ''::text) OR (source_turn_id IS NOT NULL))),
    CONSTRAINT agent_memories_content_check CHECK (((char_length(content) >= 1) AND (char_length(content) <= 300))),
    CONSTRAINT agent_memories_pending_check CHECK ((pending = ANY (ARRAY[''::text, 'save'::text, 'update'::text, 'forget'::text]))),
    CONSTRAINT agent_memories_source_check CHECK ((source = ANY (ARRAY['manual'::text, 'explicit'::text, 'learned'::text]))),
    CONSTRAINT agent_memories_pkey PRIMARY KEY (id),
    CONSTRAINT agent_memories_target_id_fkey FOREIGN KEY (target_id) REFERENCES public.agent_memories(id) ON DELETE CASCADE
);

CREATE TABLE public.agent_native_tool_results (
    company_id uuid NOT NULL,
    turn_id uuid NOT NULL,
    round integer NOT NULL,
    provider_item_id text NOT NULL,
    tool text NOT NULL,
    status text NOT NULL,
    evidence text NOT NULL,
    sources_json text NOT NULL,
    observed_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT agent_native_tool_results_pkey PRIMARY KEY (company_id, turn_id, round, provider_item_id)
);

CREATE TABLE public.agent_proposals (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    conversation_id uuid NOT NULL,
    turn_id uuid NOT NULL,
    kind text NOT NULL,
    payload_json text NOT NULL,
    preview_json text NOT NULL,
    hash text NOT NULL,
    state text NOT NULL,
    result_id uuid,
    result_number text DEFAULT ''::text NOT NULL,
    created_at timestamp with time zone DEFAULT clock_timestamp() NOT NULL,
    expires_at timestamp with time zone NOT NULL,
    requested_by uuid,
    executor_user_id uuid,
    context_revision bigint DEFAULT 1 NOT NULL,
    audience_stamp text DEFAULT ''::text NOT NULL,
    operation text DEFAULT 'create'::text NOT NULL,
    maf_approval_json text DEFAULT ''::text NOT NULL,
    confirmation_source text DEFAULT ''::text NOT NULL,
    CONSTRAINT agent_proposals_check CHECK ((((state = 'confirmed'::text) AND (result_id IS NOT NULL)) OR ((state <> 'confirmed'::text) AND (result_id IS NULL)))),
    CONSTRAINT agent_proposals_confirmation_source_check CHECK ((confirmation_source = ANY (ARRAY[''::text, 'manual'::text, 'automatic'::text, 'direct'::text]))),
    CONSTRAINT agent_proposals_kind_check CHECK (((kind = ANY (ARRAY['file'::text, 'delivery'::text, 'workitem'::text, 'parameter'::text, 'quotation'::text, 'order'::text, 'contract'::text, 'shipment'::text, 'operations'::text, 'customer'::text, 'product'::text, 'knowledge'::text, 'category'::text, 'signing_party'::text, 'product_alias'::text, 'automation'::text, 'artifact'::text, 'product_brand'::text, 'template'::text, 'customer_activity'::text, 'loan'::text, 'pdf'::text, 'word'::text, 'excel'::text, 'deletion'::text])) OR (kind = 'pdf'::text) OR (kind = 'word'::text) OR (kind = 'excel'::text) OR (kind = 'file'::text) OR (kind = 'deletion'::text) OR (kind = ANY (ARRAY['delivery'::text, 'workitem'::text, 'parameter'::text])))),
    CONSTRAINT agent_proposals_operation_check CHECK (((operation = ANY (ARRAY['create'::text, 'update'::text, 'action'::text, 'attachment'::text, 'batch'::text, 'prices'::text, 'parameters'::text, 'specifications'::text, 'link'::text, 'unlink'::text, 'convert'::text, 'import'::text, 'compose'::text, 'return'::text, 'close'::text])) OR ((kind = 'product'::text) AND (operation = 'specification_delete'::text)) OR ((kind = 'contract'::text) AND (operation = 'body_output'::text)) OR ((kind = 'knowledge'::text) AND (operation = ANY (ARRAY['visibility'::text, 'publish'::text, 'withdraw'::text, 'artifact_import'::text]))) OR ((kind = 'product_alias'::text) AND (operation = ANY (ARRAY['submit'::text, 'approve'::text, 'reject'::text, 'disable'::text]))) OR ((kind = 'order'::text) AND (operation = ANY (ARRAY['service_complete'::text, 'service_reverse'::text]))) OR ((kind = 'product'::text) AND (operation = 'image'::text)) OR ((kind = 'knowledge'::text) AND (operation = 'version'::text)) OR ((kind = 'knowledge'::text) AND (operation = 'remove'::text)) OR ((kind = 'file'::text) AND (operation = 'rename'::text)) OR ((kind = 'deletion'::text) AND (operation = 'records'::text)) OR (operation = ANY (ARRAY['attachment_remove'::text, 'attachment_receipt'::text])) OR ((kind = 'shipment'::text) AND (operation = ANY (ARRAY['advance_release'::text, 'order_link'::text]))) OR (((kind = ANY (ARRAY['quotation'::text, 'order'::text, 'contract'::text])) AND (operation = ANY (ARRAY['comment'::text, 'share'::text]))) OR ((kind = 'customer'::text) AND (operation = 'share'::text)) OR ((kind = ANY (ARRAY['quotation'::text, 'order'::text])) AND (operation = 'copy'::text)) OR ((kind = 'order'::text) AND (operation = 'delivery'::text)) OR ((kind = 'delivery'::text) AND (operation = ANY (ARRAY['assign_members'::text, 'create_work'::text, 'complete_work'::text]))) OR ((kind = 'workitem'::text) AND (operation = ANY (ARRAY['create'::text, 'complete'::text, 'cancel'::text]))) OR ((kind = 'knowledge'::text) AND (operation = ANY (ARRAY['scope'::text, 'retry'::text, 'index_retry'::text, 'cancel'::text, 'remove'::text, 'correction_save'::text, 'correction_submit'::text, 'artifact_import'::text])))) OR ((kind = 'contract'::text) AND (operation = 'archive_import'::text)) OR ((kind = ANY (ARRAY['contract'::text, 'shipment'::text])) AND (operation = ANY (ARRAY['attachment_replace'::text, 'attachment_cleanup'::text]))) OR ((kind = 'shipment'::text) AND (operation = 'overage_release'::text)) OR ((kind = 'contract'::text) AND (operation = 'receipt'::text)) OR ((kind = 'contract'::text) AND (operation = 'invoice'::text)) OR ((kind = 'order'::text) AND (operation = ANY (ARRAY['invoice'::text, 'receipt'::text]))))),
    CONSTRAINT agent_proposals_state_check CHECK ((state = ANY (ARRAY['pending'::text, 'confirmed'::text, 'cancelled'::text, 'superseded'::text]))),
    CONSTRAINT agent_proposals_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT agent_proposals_pkey PRIMARY KEY (id)
);

CREATE TABLE public.agent_read_revision_base (
    id boolean DEFAULT true NOT NULL,
    revision bigint NOT NULL,
    CONSTRAINT agent_read_revision_base_id_check CHECK (id),
    CONSTRAINT agent_read_revision_base_pkey PRIMARY KEY (id)
);

CREATE TABLE public.agent_read_revision_changes (
    changed boolean DEFAULT true NOT NULL,
    CONSTRAINT agent_read_revision_changes_changed_check CHECK (changed)
);

CREATE TABLE public.agent_runtime_policies (
    company_id uuid NOT NULL,
    revision integer NOT NULL,
    maximum_rounds integer NOT NULL,
    timeout_seconds integer NOT NULL,
    instructions text NOT NULL,
    created_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    enable_state_actions boolean DEFAULT false NOT NULL,
    enable_artifacts boolean DEFAULT false NOT NULL,
    CONSTRAINT agent_iteration_limit CHECK (((maximum_rounds >= 2) AND (maximum_rounds <= 60))),
    CONSTRAINT agent_runtime_policies_timeout_seconds_check CHECK (((timeout_seconds >= 10) AND (timeout_seconds <= 600))),
    CONSTRAINT agent_runtime_policies_pkey PRIMARY KEY (company_id, revision)
);

CREATE TABLE public.agent_scheduled_runs (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    owner_id uuid NOT NULL,
    task_id uuid NOT NULL,
    task_version bigint NOT NULL,
    trigger text NOT NULL,
    occurrence_key text NOT NULL,
    scheduled_for timestamp with time zone NOT NULL,
    conversation_id uuid,
    turn_id uuid,
    state text NOT NULL,
    name text NOT NULL,
    prompt text NOT NULL,
    context_snapshot text DEFAULT ''::text NOT NULL,
    confirmation_mode text NOT NULL,
    notification_policy text NOT NULL,
    authorized_revision bigint NOT NULL,
    summary text DEFAULT ''::text NOT NULL,
    started_at timestamp with time zone,
    finished_at timestamp with time zone,
    read_at timestamp with time zone,
    dismissed_at timestamp with time zone,
    lease_owner uuid,
    lease_until timestamp with time zone,
    attempts integer DEFAULT 0 NOT NULL,
    CONSTRAINT agent_scheduled_runs_state_check CHECK ((state = ANY (ARRAY['queued'::text, 'running'::text, 'succeeded'::text, 'awaiting_confirmation'::text, 'failed'::text, 'cancelled'::text, 'missed'::text, 'skipped'::text]))),
    CONSTRAINT agent_scheduled_runs_trigger_check CHECK ((trigger = ANY (ARRAY['scheduled'::text, 'manual'::text, 'trial'::text]))),
    CONSTRAINT agent_scheduled_runs_company_id_conversation_id_key UNIQUE (company_id, conversation_id),
    CONSTRAINT agent_scheduled_runs_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT agent_scheduled_runs_company_id_task_id_occurrence_key_key UNIQUE (company_id, task_id, occurrence_key),
    CONSTRAINT agent_scheduled_runs_pkey PRIMARY KEY (id),
    CONSTRAINT agent_scheduled_runs_company_id_conversation_id_fkey FOREIGN KEY (company_id, conversation_id) REFERENCES public.agent_conversations(company_id, id)
);

CREATE TABLE public.agent_scheduled_tasks (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    owner_id uuid NOT NULL,
    version bigint DEFAULT 1 NOT NULL,
    name text NOT NULL,
    prompt text NOT NULL,
    original_input text DEFAULT ''::text NOT NULL,
    schedule_json text NOT NULL,
    enabled boolean DEFAULT true NOT NULL,
    next_run_at timestamp with time zone,
    confirmation_mode text NOT NULL,
    notification_policy text NOT NULL,
    source_conversation_id uuid,
    context_snapshot text DEFAULT ''::text NOT NULL,
    authorized_revision bigint DEFAULT 1 NOT NULL,
    deleted_at timestamp with time zone,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    updated_at timestamp with time zone DEFAULT now() NOT NULL,
    notify_weixin_success boolean DEFAULT false NOT NULL,
    CONSTRAINT agent_scheduled_tasks_confirmation_mode_check CHECK ((confirmation_mode = ANY (ARRAY['manual'::text, 'automatic'::text]))),
    CONSTRAINT agent_scheduled_tasks_notification_policy_check CHECK ((notification_policy = ANY (ARRAY['all'::text, 'attention'::text]))),
    CONSTRAINT agent_scheduled_tasks_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT agent_scheduled_tasks_pkey PRIMARY KEY (id),
    CONSTRAINT agent_scheduled_tasks_company_id_source_conversation_id_fkey FOREIGN KEY (company_id, source_conversation_id) REFERENCES public.agent_conversations(company_id, id)
);

CREATE TABLE public.agent_tool_results (
    company_id uuid NOT NULL,
    turn_id uuid NOT NULL,
    round integer NOT NULL,
    tool text NOT NULL,
    arguments text NOT NULL,
    result text NOT NULL,
    outline_json text NOT NULL,
    observed_at timestamp with time zone DEFAULT clock_timestamp() NOT NULL,
    CONSTRAINT agent_tool_results_round_check CHECK ((round > 0)),
    CONSTRAINT agent_tool_results_pkey PRIMARY KEY (turn_id, round)
);

CREATE TABLE public.agent_turn_events (
    company_id uuid NOT NULL,
    turn_id uuid NOT NULL,
    sequence integer NOT NULL,
    data text NOT NULL,
    created_at timestamp with time zone DEFAULT clock_timestamp() NOT NULL,
    CONSTRAINT agent_turn_events_sequence_check CHECK ((sequence > 0)),
    CONSTRAINT agent_turn_events_pkey PRIMARY KEY (company_id, turn_id, sequence)
);

CREATE TABLE public.agent_turn_files (
    company_id uuid NOT NULL,
    conversation_id uuid NOT NULL,
    turn_id uuid NOT NULL,
    file_id uuid NOT NULL,
    "position" integer NOT NULL,
    CONSTRAINT agent_turn_files_position_check CHECK ((("position" >= 1) AND ("position" <= 20))),
    CONSTRAINT agent_turn_files_pkey PRIMARY KEY (turn_id, file_id),
    CONSTRAINT agent_turn_files_turn_id_position_key UNIQUE (turn_id, "position")
);

CREATE TABLE public.agent_turns (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    conversation_id uuid NOT NULL,
    input text NOT NULL,
    answer text DEFAULT ''::text NOT NULL,
    state text NOT NULL,
    error text DEFAULT ''::text NOT NULL,
    model_version_id uuid,
    policy_json text NOT NULL,
    created_at timestamp with time zone DEFAULT clock_timestamp() NOT NULL,
    deadline timestamp with time zone NOT NULL,
    author_id uuid,
    executor_user_id uuid,
    sequence bigint DEFAULT 0 NOT NULL,
    context_revision bigint DEFAULT 1 NOT NULL,
    audience_stamp text DEFAULT ''::text NOT NULL,
    guard_json text DEFAULT '{}'::text NOT NULL,
    invoke_agent boolean DEFAULT true NOT NULL,
    continuation_proposal_id uuid,
    deleted_at timestamp with time zone,
    maf_messages_json text DEFAULT ''::text NOT NULL,
    CONSTRAINT agent_turns_state_check CHECK ((state = ANY (ARRAY['running'::text, 'ready'::text, 'failed'::text]))),
    CONSTRAINT agent_turns_company_id_conversation_id_id_key UNIQUE (company_id, conversation_id, id),
    CONSTRAINT agent_turns_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT agent_turns_pkey PRIMARY KEY (id),
    CONSTRAINT agent_continuation_proposal_fk FOREIGN KEY (company_id, continuation_proposal_id) REFERENCES public.agent_proposals(company_id, id),
    CONSTRAINT agent_turns_company_id_conversation_id_fkey FOREIGN KEY (company_id, conversation_id) REFERENCES public.agent_conversations(company_id, id)
);

CREATE TABLE public.attachment_replacements (
    company_id uuid NOT NULL,
    old_attachment_id uuid NOT NULL,
    new_attachment_id uuid NOT NULL,
    old_name text NOT NULL,
    new_name text NOT NULL,
    old_sha256 text NOT NULL,
    new_sha256 text NOT NULL,
    reason text NOT NULL,
    replaced_by uuid NOT NULL,
    replaced_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT attachment_replacements_check CHECK ((old_attachment_id <> new_attachment_id)),
    CONSTRAINT attachment_replacements_pkey PRIMARY KEY (company_id, old_attachment_id)
);

CREATE TABLE public.audit_log (
    id bigint GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.audit_log_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
) NOT NULL,
    company_id uuid NOT NULL,
    actor_id uuid NOT NULL,
    at timestamp with time zone DEFAULT now() NOT NULL,
    action text NOT NULL,
    resource_id uuid,
    details text NOT NULL,
    safe_details text,
    CONSTRAINT audit_log_safe_details_check CHECK (((safe_details IS NULL) OR (length(safe_details) <= 16000))),
    CONSTRAINT audit_log_pkey PRIMARY KEY (id)
);

CREATE TABLE public.automatic_work_items (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    kind text NOT NULL,
    resource_id uuid NOT NULL,
    code text NOT NULL,
    delivery boolean NOT NULL,
    assignee_id uuid,
    cycle bigint DEFAULT 1 NOT NULL,
    status text NOT NULL,
    source_version bigint NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    updated_at timestamp with time zone DEFAULT now() NOT NULL,
    title text DEFAULT ''::text NOT NULL,
    CONSTRAINT automatic_work_items_kind_check CHECK ((kind = ANY (ARRAY['quotation'::text, 'order'::text, 'contract'::text, 'shipment'::text]))),
    CONSTRAINT automatic_work_items_status_check CHECK ((status = ANY (ARRAY['open'::text, 'completed'::text, 'cancelled'::text]))),
    CONSTRAINT automatic_work_items_company_id_kind_resource_id_code_key UNIQUE (company_id, kind, resource_id, code),
    CONSTRAINT automatic_work_items_pkey PRIMARY KEY (id)
);

CREATE TABLE public.backup_sets (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    created_by uuid NOT NULL,
    bundle text DEFAULT ''::text NOT NULL,
    state text NOT NULL,
    error_code text DEFAULT ''::text NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    completed_at timestamp with time zone,
    CONSTRAINT backup_sets_state_check CHECK ((state = ANY (ARRAY['running'::text, 'ready'::text, 'failed'::text]))),
    CONSTRAINT backup_sets_pkey PRIMARY KEY (id)
);

CREATE TABLE public.business_event_deliveries (
    event_id uuid NOT NULL,
    consumer text NOT NULL,
    completed_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT business_event_deliveries_pkey PRIMARY KEY (event_id, consumer)
);

CREATE TABLE public.business_notifications (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    event_id uuid NOT NULL,
    user_id uuid NOT NULL,
    kind text NOT NULL,
    resource_id uuid NOT NULL,
    code text NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    read_at timestamp with time zone,
    dismissed_at timestamp with time zone,
    CONSTRAINT business_notifications_kind_check CHECK ((kind = ANY (ARRAY['quotation'::text, 'order'::text, 'contract'::text, 'shipment'::text]))),
    CONSTRAINT business_notifications_event_id_user_id_key UNIQUE (event_id, user_id),
    CONSTRAINT business_notifications_pkey PRIMARY KEY (id)
);

CREATE TABLE public.business_outbox (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    event_type text NOT NULL,
    resource_id uuid NOT NULL,
    payload jsonb NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    processed_at timestamp with time zone,
    attempts integer DEFAULT 0 NOT NULL,
    next_attempt_at timestamp with time zone DEFAULT now() NOT NULL,
    error_code text DEFAULT ''::text NOT NULL,
    CONSTRAINT business_outbox_pkey PRIMARY KEY (id)
);

CREATE TABLE public.business_search_chunks (
    company_id uuid NOT NULL,
    kind text NOT NULL,
    entity_id uuid NOT NULL,
    revision bigint NOT NULL,
    ordinal integer NOT NULL,
    commercial boolean NOT NULL,
    body text NOT NULL,
    profile_id text NOT NULL,
    embedding public.vector(512),
    CONSTRAINT business_search_chunks_pkey PRIMARY KEY (company_id, kind, entity_id, ordinal)
);

CREATE TABLE public.business_search_jobs (
    company_id uuid NOT NULL,
    kind text NOT NULL,
    entity_id uuid NOT NULL,
    revision bigint DEFAULT 1 NOT NULL,
    profile_id text DEFAULT ''::text NOT NULL,
    state text DEFAULT 'queued'::text NOT NULL,
    attempts integer DEFAULT 0 NOT NULL,
    lease uuid,
    lease_until timestamp with time zone,
    error_code text DEFAULT ''::text NOT NULL,
    updated_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT business_search_jobs_kind_check CHECK ((kind = ANY (ARRAY['customer'::text, 'product'::text, 'quotation'::text, 'order'::text, 'customer_activity'::text]))),
    CONSTRAINT business_search_jobs_state_check CHECK ((state = ANY (ARRAY['queued'::text, 'running'::text, 'ready'::text, 'failed'::text]))),
    CONSTRAINT business_search_jobs_pkey PRIMARY KEY (company_id, kind, entity_id)
);

CREATE TABLE public.commercial_copy_sources (
    company_id uuid NOT NULL,
    kind text NOT NULL,
    target_id uuid NOT NULL,
    source_id uuid NOT NULL,
    quotation_id uuid,
    source_quotation_id uuid,
    order_id uuid,
    source_order_id uuid,
    source_version bigint NOT NULL,
    created_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT commercial_copy_sources_check CHECK ((target_id <> source_id)),
    CONSTRAINT commercial_copy_sources_check1 CHECK ((((kind = 'quotation'::text) AND (quotation_id = target_id) AND (source_quotation_id = source_id) AND (quotation_id IS NOT NULL) AND (source_quotation_id IS NOT NULL) AND (order_id IS NULL) AND (source_order_id IS NULL)) OR ((kind = 'order'::text) AND (order_id = target_id) AND (source_order_id = source_id) AND (order_id IS NOT NULL) AND (source_order_id IS NOT NULL) AND (quotation_id IS NULL) AND (source_quotation_id IS NULL)))),
    CONSTRAINT commercial_copy_sources_kind_check CHECK ((kind = ANY (ARRAY['quotation'::text, 'order'::text]))),
    CONSTRAINT commercial_copy_sources_source_version_check CHECK ((source_version > 0)),
    CONSTRAINT commercial_copy_sources_pkey PRIMARY KEY (target_id)
);

CREATE TABLE public.companies (
    id uuid NOT NULL,
    name text NOT NULL,
    CONSTRAINT companies_pkey PRIMARY KEY (id)
);

CREATE TABLE public.contract_invoices (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    contract_id uuid,
    revision integer NOT NULL,
    amount numeric(24,2) NOT NULL,
    issued_date date,
    invoice_number text NOT NULL,
    note text NOT NULL,
    attachment_id uuid,
    reversal_of uuid,
    created_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    order_id uuid,
    opening boolean DEFAULT false NOT NULL,
    CONSTRAINT contract_invoices_check CHECK ((num_nonnulls(order_id, contract_id) = 1)),
    CONSTRAINT contract_invoices_check1 CHECK (((reversal_of IS NULL) OR ((reversal_of <> id) AND (length(TRIM(BOTH FROM note)) > 0)))),
    CONSTRAINT contract_invoices_check2 CHECK (((amount > (0)::numeric) OR ((amount = (0)::numeric) AND (opening OR (reversal_of IS NOT NULL))))),
    CONSTRAINT contract_invoices_check3 CHECK ((((reversal_of IS NULL) AND (NOT opening)) = (issued_date IS NOT NULL))),
    CONSTRAINT contract_invoices_check4 CHECK (((NOT opening) OR ((reversal_of IS NULL) AND (invoice_number = ''::text)))),
    CONSTRAINT contract_invoices_company_id_contract_id_id_key UNIQUE (company_id, contract_id, id),
    CONSTRAINT contract_invoices_company_id_order_id_id_key UNIQUE (company_id, order_id, id),
    CONSTRAINT contract_invoices_pkey PRIMARY KEY (id),
    CONSTRAINT contract_invoices_reversal_of_key UNIQUE (reversal_of),
    CONSTRAINT contract_invoices_company_id_contract_id_reversal_of_fkey FOREIGN KEY (company_id, contract_id, reversal_of) REFERENCES public.contract_invoices(company_id, contract_id, id),
    CONSTRAINT contract_invoices_company_id_order_id_reversal_of_fkey FOREIGN KEY (company_id, order_id, reversal_of) REFERENCES public.contract_invoices(company_id, order_id, id)
);

CREATE TABLE public.contract_payments (
    company_id uuid NOT NULL,
    version_id uuid NOT NULL,
    "position" integer NOT NULL,
    label text NOT NULL,
    trigger text NOT NULL,
    due_date date,
    amount numeric(24,2) NOT NULL,
    percentage numeric(9,6),
    CONSTRAINT contract_payments_amount_check CHECK ((amount > (0)::numeric)),
    CONSTRAINT contract_payments_percentage_check CHECK (((percentage > (0)::numeric) AND (percentage <= (100)::numeric))),
    CONSTRAINT contract_payments_pkey PRIMARY KEY (company_id, version_id, "position")
);

CREATE TABLE public.contract_receipts (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    contract_id uuid,
    kind text NOT NULL,
    amount numeric(24,2) NOT NULL,
    received_date date,
    method text NOT NULL,
    payer text NOT NULL,
    reference_no text NOT NULL,
    attachment_id uuid,
    reversal_of uuid,
    note text NOT NULL,
    created_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    order_id uuid,
    CONSTRAINT contract_receipts_check CHECK (((amount >= (0)::numeric) AND ((amount > (0)::numeric) OR (kind <> 'record'::text)))),
    CONSTRAINT contract_receipts_check1 CHECK (((kind = 'reverse'::text) = (reversal_of IS NOT NULL))),
    CONSTRAINT contract_receipts_check2 CHECK (((kind = 'record'::text) = (received_date IS NOT NULL))),
    CONSTRAINT contract_receipts_check3 CHECK ((num_nonnulls(order_id, contract_id) = 1)),
    CONSTRAINT contract_receipts_kind_check CHECK ((kind = ANY (ARRAY['record'::text, 'opening'::text, 'reverse'::text]))),
    CONSTRAINT contract_receipts_company_id_contract_id_id_key UNIQUE (company_id, contract_id, id),
    CONSTRAINT contract_receipts_company_id_order_id_id_key UNIQUE (company_id, order_id, id),
    CONSTRAINT contract_receipts_pkey PRIMARY KEY (id),
    CONSTRAINT contract_receipts_reversal_of_key UNIQUE (reversal_of),
    CONSTRAINT contract_receipts_company_id_contract_id_reversal_of_fkey FOREIGN KEY (company_id, contract_id, reversal_of) REFERENCES public.contract_receipts(company_id, contract_id, id),
    CONSTRAINT contract_receipts_company_id_order_id_reversal_of_fkey FOREIGN KEY (company_id, order_id, reversal_of) REFERENCES public.contract_receipts(company_id, order_id, id)
);

CREATE TABLE public.contract_termination_evidence (
    company_id uuid NOT NULL,
    contract_id uuid NOT NULL,
    version_id uuid NOT NULL,
    file_id uuid NOT NULL,
    CONSTRAINT contract_termination_evidence_pkey PRIMARY KEY (company_id, version_id)
);

CREATE TABLE public.contract_version_items (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    version_id uuid NOT NULL,
    source_line_id uuid,
    "position" integer NOT NULL,
    product_id uuid NOT NULL,
    product_code text NOT NULL,
    product_name text NOT NULL,
    unit text NOT NULL,
    parameter_snapshot jsonb NOT NULL,
    quantity numeric(20,2) NOT NULL,
    delivery_date date,
    unit_price numeric(18,6),
    discount_percent numeric(5,2),
    tax_rate numeric(5,2),
    original_net numeric(24,2),
    original_tax numeric(24,2),
    original_gross numeric(24,2),
    allocated_discount numeric(24,2),
    net numeric(24,2),
    tax numeric(24,2),
    gross numeric(24,2),
    price_revision bigint NOT NULL,
    tier_minimum numeric(20,2) NOT NULL,
    price_source text NOT NULL,
    source_order_id uuid,
    specification_json jsonb DEFAULT '{}'::jsonb NOT NULL,
    group_name character varying(80) DEFAULT ''::character varying NOT NULL,
    brand character varying(360) DEFAULT ''::character varying NOT NULL,
    manufacturer character varying(200) DEFAULT ''::character varying NOT NULL,
    kind text DEFAULT 'goods'::text NOT NULL,
    description text DEFAULT ''::text NOT NULL,
    gross_unit_price numeric(18,6),
    CONSTRAINT contract_order_line_prices_complete CHECK (((source_line_id IS NULL) OR (num_nonnulls(unit_price, discount_percent, tax_rate, original_net, original_tax, original_gross, allocated_discount, net, tax, gross) = 10))),
    CONSTRAINT contract_version_items_check CHECK (((gross = (net + tax)) AND (gross >= (0)::numeric))),
    CONSTRAINT contract_version_items_gross_unit_price_check CHECK ((gross_unit_price >= (0)::numeric)),
    CONSTRAINT contract_version_items_kind_check CHECK ((kind = ANY (ARRAY['goods'::text, 'service'::text]))),
    CONSTRAINT contract_version_items_quantity_check CHECK ((quantity > (0)::numeric)),
    CONSTRAINT contract_version_items_company_id_version_id_id_key UNIQUE (company_id, version_id, id),
    CONSTRAINT contract_version_items_pkey PRIMARY KEY (version_id, id),
    CONSTRAINT contract_version_items_version_id_position_key UNIQUE (version_id, "position")
);

CREATE TABLE public.contract_versions (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    contract_id uuid NOT NULL,
    order_id uuid,
    revision integer NOT NULL,
    source_order_version bigint NOT NULL,
    document_date date NOT NULL,
    title text NOT NULL,
    external_number text DEFAULT ''::text NOT NULL,
    status text DEFAULT 'draft'::text NOT NULL,
    currency text DEFAULT 'CNY'::text NOT NULL,
    amount numeric(24,2),
    effective_from date,
    effective_to date,
    terms text NOT NULL,
    approved_by uuid,
    approved_at timestamp with time zone,
    signed_by uuid,
    signed_date date,
    signed_file_id uuid,
    archived_at timestamp with time zone,
    cancelled_at timestamp with time zone,
    cancelled_by uuid,
    cancel_reason text,
    contact_id uuid,
    contact_name character varying(80) DEFAULT ''::character varying NOT NULL,
    contact_phone character varying(50) DEFAULT ''::character varying NOT NULL,
    contact_email character varying(160) DEFAULT ''::character varying NOT NULL,
    counterparty_signer character varying(80) DEFAULT ''::character varying NOT NULL,
    counterparty_signer_title character varying(100) DEFAULT ''::character varying NOT NULL,
    billing_snapshot jsonb,
    amount_reason text DEFAULT ''::text NOT NULL,
    signing_party_id uuid,
    signing_party_snapshot jsonb,
    body_output_id uuid,
    approved_body_file_id uuid,
    approved_body_pdf_file_id uuid,
    handler_name text DEFAULT ''::text NOT NULL,
    handler_phone text DEFAULT ''::text NOT NULL,
    handler_email text DEFAULT ''::text NOT NULL,
    independent_draft boolean DEFAULT false NOT NULL,
    draft_order_source boolean DEFAULT false NOT NULL,
    CONSTRAINT contract_versions_amount_check CHECK ((amount > (0)::numeric)),
    CONSTRAINT contract_versions_amount_reason_check CHECK ((length(amount_reason) <= 1000)),
    CONSTRAINT contract_versions_body_pdf_pinned_check CHECK (((approved_body_pdf_file_id IS NULL) OR (status <> 'draft'::text))),
    CONSTRAINT contract_versions_check CHECK (((effective_from IS NULL) OR (effective_to IS NULL) OR (effective_to >= effective_from))),
    CONSTRAINT contract_versions_check1 CHECK (((status = 'cancelled'::text) = ((cancelled_at IS NOT NULL) AND (cancelled_by IS NOT NULL) AND COALESCE((length(TRIM(BOTH FROM cancel_reason)) > 0), false)))),
    CONSTRAINT contract_versions_currency_check CHECK ((currency = 'CNY'::text)),
    CONSTRAINT contract_versions_source_check CHECK ((((order_id IS NOT NULL) AND (NOT independent_draft) AND (amount IS NOT NULL) AND (source_order_version > 0)) OR ((order_id IS NULL) AND independent_draft AND (source_order_version = 0)) OR ((order_id IS NULL) AND (NOT independent_draft) AND (status = 'archived'::text) AND (source_order_version = 0) AND (approved_by IS NULL) AND (approved_at IS NULL) AND (signed_by IS NULL) AND (signed_date IS NULL) AND (signed_file_id IS NULL) AND (archived_at IS NOT NULL)))),
    CONSTRAINT contract_versions_status_check CHECK ((status = ANY (ARRAY['draft'::text, 'approved'::text, 'signed'::text, 'archived'::text, 'cancelled'::text, 'terminated'::text]))),
    CONSTRAINT contract_versions_company_id_contract_id_id_key UNIQUE (company_id, contract_id, id),
    CONSTRAINT contract_versions_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT contract_versions_company_id_id_order_id_key UNIQUE (company_id, id, order_id),
    CONSTRAINT contract_versions_contract_id_revision_key UNIQUE (contract_id, revision),
    CONSTRAINT contract_versions_pkey PRIMARY KEY (id)
);

CREATE TABLE public.contracts (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    order_id uuid,
    customer_id uuid NOT NULL,
    owner_id uuid NOT NULL,
    number text NOT NULL,
    numbering_date date NOT NULL,
    current_revision integer DEFAULT 1 NOT NULL,
    version bigint DEFAULT 1 NOT NULL,
    created_by uuid NOT NULL,
    updated_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    updated_at timestamp with time zone DEFAULT now() NOT NULL,
    customer_name text NOT NULL,
    order_number text NOT NULL,
    business_kind text DEFAULT 'other'::text NOT NULL,
    independent_draft boolean DEFAULT false NOT NULL,
    receipts_verified boolean DEFAULT true NOT NULL,
    settled_by uuid,
    settled_at timestamp with time zone,
    settlement_review_required boolean DEFAULT false NOT NULL,
    invoices_verified boolean DEFAULT true NOT NULL,
    CONSTRAINT contracts_business_kind_check CHECK ((business_kind = ANY (ARRAY['sale'::text, 'rental'::text, 'other'::text]))),
    CONSTRAINT contracts_independent_draft_check CHECK (((NOT independent_draft) OR ((order_id IS NULL) AND (business_kind = 'rental'::text)))),
    CONSTRAINT contracts_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT contracts_company_id_id_order_id_key UNIQUE (company_id, id, order_id),
    CONSTRAINT contracts_company_id_number_key UNIQUE (company_id, number),
    CONSTRAINT contracts_company_id_order_id_key UNIQUE (company_id, order_id),
    CONSTRAINT contracts_pkey PRIMARY KEY (id)
);

CREATE TABLE public.conversation_associations (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    conversation_id uuid NOT NULL,
    sequence bigint NOT NULL,
    quotation_id uuid,
    order_id uuid,
    contract_id uuid,
    shipment_id uuid,
    kind text GENERATED ALWAYS AS (
CASE
    WHEN (quotation_id IS NOT NULL) THEN 'quotation'::text
    WHEN (order_id IS NOT NULL) THEN 'order'::text
    WHEN (contract_id IS NOT NULL) THEN 'contract'::text
    ELSE 'shipment'::text
END) STORED,
    resource_id uuid GENERATED ALWAYS AS (COALESCE(quotation_id, order_id, contract_id, shipment_id)) STORED,
    created_by uuid NOT NULL,
    CONSTRAINT conversation_associations_check CHECK ((num_nonnulls(quotation_id, order_id, contract_id, shipment_id) = 1)),
    CONSTRAINT conversation_associations_pkey PRIMARY KEY (id),
    CONSTRAINT conversation_associations_company_id_contract_id_fkey FOREIGN KEY (company_id, contract_id) REFERENCES public.contracts(company_id, id),
    CONSTRAINT conversation_associations_company_id_conversation_id_fkey FOREIGN KEY (company_id, conversation_id) REFERENCES public.agent_conversations(company_id, id)
);

CREATE TABLE public.conversation_events (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    conversation_id uuid NOT NULL,
    sequence bigint NOT NULL,
    kind text NOT NULL,
    actor_id uuid NOT NULL,
    subject_id uuid,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT conversation_events_kind_check CHECK (((kind = ANY (ARRAY['join'::text, 'invite'::text, 'leave'::text, 'transfer'::text, 'close'::text, 'file'::text])) OR (kind = 'file_rename'::text))),
    CONSTRAINT conversation_events_pkey PRIMARY KEY (id),
    CONSTRAINT conversation_events_company_id_conversation_id_fkey FOREIGN KEY (company_id, conversation_id) REFERENCES public.agent_conversations(company_id, id)
);

CREATE TABLE public.conversation_files (
    origin_json jsonb DEFAULT '{}'::jsonb NOT NULL,
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    conversation_id uuid NOT NULL,
    sequence bigint NOT NULL,
    created_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    extraction_json text,
    extraction_error text DEFAULT ''::text NOT NULL,
    file_id uuid NOT NULL,
    removed_at timestamp with time zone,
    display_name text,
    name_version bigint DEFAULT 1 NOT NULL,
    CONSTRAINT conversation_files_display_name_check CHECK (((length(display_name) >= 1) AND (length(display_name) <= 180))),
    CONSTRAINT conversation_files_company_id_conversation_id_id_key UNIQUE (company_id, conversation_id, id),
    CONSTRAINT conversation_files_pkey PRIMARY KEY (id),
    CONSTRAINT conversation_files_company_id_conversation_id_fkey FOREIGN KEY (company_id, conversation_id) REFERENCES public.agent_conversations(company_id, id)
);

CREATE TABLE public.stored_files (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    name text NOT NULL,
    content_type text NOT NULL,
    size bigint NOT NULL,
    sha256 text NOT NULL,
    created_by uuid,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    cleanup_after timestamp with time zone,
    CONSTRAINT stored_files_sha256_check CHECK ((length(sha256) = 64)),
    CONSTRAINT stored_files_size_check CHECK ((size > 0)),
    CONSTRAINT stored_files_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT stored_files_pkey PRIMARY KEY (id),
    CONSTRAINT stored_files_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id)
);

CREATE VIEW public.conversation_files_read AS
 SELECT b.id,
    b.company_id,
    b.conversation_id,
    b.sequence,
    b.created_by,
    b.created_at,
    b.extraction_json,
    b.extraction_error,
    b.file_id,
    b.removed_at,
    COALESCE(b.display_name, f.name) AS name,
    f.content_type,
    f.size,
    f.sha256,
    b.origin_json,
    b.name_version
   FROM (public.conversation_files b
     JOIN public.stored_files f ON (((f.company_id = b.company_id) AND (f.id = b.file_id))));

CREATE TABLE public.conversation_invitations (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    conversation_id uuid NOT NULL,
    invited_by uuid NOT NULL,
    user_id uuid NOT NULL,
    state text NOT NULL,
    expires_at timestamp with time zone NOT NULL,
    created_at timestamp with time zone DEFAULT clock_timestamp() NOT NULL,
    CONSTRAINT conversation_invitations_state_check CHECK ((state = ANY (ARRAY['pending'::text, 'accepted'::text, 'declined'::text, 'expired'::text, 'revoked'::text]))),
    CONSTRAINT conversation_invitations_pkey PRIMARY KEY (id),
    CONSTRAINT conversation_invitations_company_id_conversation_id_fkey FOREIGN KEY (company_id, conversation_id) REFERENCES public.agent_conversations(company_id, id)
);

CREATE TABLE public.conversation_members (
    company_id uuid NOT NULL,
    conversation_id uuid NOT NULL,
    user_id uuid NOT NULL,
    joined_after bigint NOT NULL,
    active boolean DEFAULT true NOT NULL,
    confirmation_mode text DEFAULT 'manual'::text NOT NULL,
    CONSTRAINT conversation_members_confirmation_mode_check CHECK ((confirmation_mode = ANY (ARRAY['manual'::text, 'automatic'::text]))),
    CONSTRAINT conversation_members_pkey PRIMARY KEY (company_id, conversation_id, user_id),
    CONSTRAINT conversation_members_company_id_conversation_id_fkey FOREIGN KEY (company_id, conversation_id) REFERENCES public.agent_conversations(company_id, id)
);

CREATE TABLE public.conversation_notices (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    user_id uuid NOT NULL,
    conversation_id uuid NOT NULL,
    kind text NOT NULL,
    created_at timestamp with time zone DEFAULT clock_timestamp() NOT NULL,
    read_at timestamp with time zone,
    dismissed_at timestamp with time zone,
    turn_id uuid,
    CONSTRAINT conversation_notices_pkey PRIMARY KEY (id),
    CONSTRAINT conversation_notices_company_id_conversation_id_fkey FOREIGN KEY (company_id, conversation_id) REFERENCES public.agent_conversations(company_id, id),
    CONSTRAINT conversation_notices_turn_fkey FOREIGN KEY (company_id, conversation_id, turn_id) REFERENCES public.agent_turns(company_id, conversation_id, id) ON DELETE CASCADE
);

CREATE TABLE public.conversation_preferences (
    company_id uuid NOT NULL,
    user_id uuid NOT NULL,
    mode text NOT NULL,
    CONSTRAINT conversation_preferences_mode_check CHECK ((mode = ANY (ARRAY['direct'::text, 'ask'::text, 'blocked'::text]))),
    CONSTRAINT conversation_preferences_pkey PRIMARY KEY (company_id, user_id)
);

CREATE TABLE public.customer_activities (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    customer_id uuid NOT NULL,
    occurred_on date NOT NULL,
    channel text NOT NULL,
    contact_name text DEFAULT ''::text NOT NULL,
    title text NOT NULL,
    body text NOT NULL,
    next_step text DEFAULT ''::text NOT NULL,
    follow_up_on date,
    created_by uuid NOT NULL,
    updated_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    updated_at timestamp with time zone DEFAULT now() NOT NULL,
    version bigint DEFAULT 1 NOT NULL,
    CONSTRAINT customer_activities_body_check CHECK (((length(TRIM(BOTH FROM body)) >= 1) AND (length(TRIM(BOTH FROM body)) <= 4000))),
    CONSTRAINT customer_activities_channel_check CHECK ((channel = ANY (ARRAY['phone'::text, 'wechat'::text, 'visit'::text, 'email'::text, 'other'::text]))),
    CONSTRAINT customer_activities_check CHECK ((follow_up_on >= occurred_on)),
    CONSTRAINT customer_activities_contact_name_check CHECK ((length(contact_name) <= 80)),
    CONSTRAINT customer_activities_next_step_check CHECK ((length(next_step) <= 1000)),
    CONSTRAINT customer_activities_occurred_on_check CHECK ((occurred_on >= '2000-01-01'::date)),
    CONSTRAINT customer_activities_title_check CHECK (((length(TRIM(BOTH FROM title)) >= 1) AND (length(TRIM(BOTH FROM title)) <= 100))),
    CONSTRAINT customer_activities_version_check CHECK ((version > 0)),
    CONSTRAINT customer_activities_pkey PRIMARY KEY (id)
);

CREATE TABLE public.customer_addresses (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    customer_id uuid NOT NULL,
    label text NOT NULL,
    line text NOT NULL,
    recipient text NOT NULL,
    phone text NOT NULL,
    default_shipping boolean NOT NULL,
    default_billing boolean NOT NULL,
    active boolean NOT NULL,
    removed_at timestamp with time zone,
    removed_by uuid,
    country text DEFAULT ''::text NOT NULL,
    province text DEFAULT ''::text NOT NULL,
    city text DEFAULT ''::text NOT NULL,
    district text DEFAULT ''::text NOT NULL,
    postal_code text DEFAULT ''::text NOT NULL,
    CONSTRAINT customer_addresses_check CHECK ((((removed_at IS NULL) AND (removed_by IS NULL)) OR ((removed_at IS NOT NULL) AND (removed_by IS NOT NULL) AND (NOT active) AND (NOT default_shipping) AND (NOT default_billing)))),
    CONSTRAINT customer_addresses_pkey PRIMARY KEY (id)
);

CREATE TABLE public.customer_code_counters (
    company_id uuid NOT NULL,
    year integer NOT NULL,
    last_value bigint NOT NULL,
    CONSTRAINT customer_code_counters_last_value_check CHECK ((last_value > 0)),
    CONSTRAINT customer_code_counters_year_check CHECK (((year >= 2000) AND (year <= 9999))),
    CONSTRAINT customer_code_counters_pkey PRIMARY KEY (company_id, year),
    CONSTRAINT customer_code_counters_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id)
);

CREATE TABLE public.customer_collaborators (
    company_id uuid NOT NULL,
    customer_id uuid NOT NULL,
    user_id uuid NOT NULL,
    CONSTRAINT customer_collaborators_pkey PRIMARY KEY (customer_id, user_id)
);

CREATE TABLE public.customer_contacts (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    customer_id uuid NOT NULL,
    name text NOT NULL,
    phone text NOT NULL,
    email text NOT NULL,
    is_primary boolean NOT NULL,
    active boolean NOT NULL,
    removed_at timestamp with time zone,
    removed_by uuid,
    job_title character varying(100) DEFAULT ''::character varying NOT NULL,
    CONSTRAINT customer_contacts_check CHECK ((((removed_at IS NULL) AND (removed_by IS NULL)) OR ((removed_at IS NOT NULL) AND (removed_by IS NOT NULL) AND (NOT active) AND (NOT is_primary)))),
    CONSTRAINT customer_contacts_pkey PRIMARY KEY (id)
);

CREATE TABLE public.customers (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    owner_id uuid NOT NULL,
    code text NOT NULL,
    name text NOT NULL,
    short_name text DEFAULT ''::text NOT NULL,
    customer_type text DEFAULT '企业'::text NOT NULL,
    tax_no text DEFAULT ''::text NOT NULL,
    payment_terms text DEFAULT ''::text NOT NULL,
    active boolean DEFAULT true NOT NULL,
    version bigint DEFAULT 1 NOT NULL,
    created_by uuid NOT NULL,
    updated_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    updated_at timestamp with time zone DEFAULT now() NOT NULL,
    account_name character varying(160) DEFAULT ''::character varying NOT NULL,
    bank_name character varying(160) DEFAULT ''::character varying NOT NULL,
    bank_account character varying(160) DEFAULT ''::character varying NOT NULL,
    bank_code character varying(40) DEFAULT ''::character varying NOT NULL,
    CONSTRAINT customers_code_check CHECK ((code = upper(code))),
    CONSTRAINT customers_company_id_code_key UNIQUE (company_id, code),
    CONSTRAINT customers_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT customers_pkey PRIMARY KEY (id),
    CONSTRAINT customers_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id)
);

CREATE TABLE public.delivery_work_items (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    order_id uuid NOT NULL,
    assignee_id uuid NOT NULL,
    title text NOT NULL,
    note text DEFAULT ''::text NOT NULL,
    due_date date,
    state text DEFAULT 'open'::text NOT NULL,
    version bigint DEFAULT 1 NOT NULL,
    completion_note text DEFAULT ''::text NOT NULL,
    created_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    updated_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT delivery_work_items_state_check CHECK ((state = ANY (ARRAY['open'::text, 'completed'::text, 'cancelled'::text]))),
    CONSTRAINT delivery_work_items_title_check CHECK (((length(title) >= 1) AND (length(title) <= 160))),
    CONSTRAINT delivery_work_items_pkey PRIMARY KEY (id)
);

CREATE TABLE public.document_attachments (
    id uuid CONSTRAINT contract_files_id_not_null NOT NULL,
    company_id uuid CONSTRAINT contract_files_company_id_not_null NOT NULL,
    contract_id uuid,
    version_id uuid,
    created_by uuid CONSTRAINT contract_files_created_by_not_null NOT NULL,
    created_at timestamp with time zone DEFAULT now() CONSTRAINT contract_files_created_at_not_null NOT NULL,
    shipment_id uuid,
    category text DEFAULT '合同正文'::text NOT NULL,
    description text DEFAULT ''::text NOT NULL,
    contains_prices boolean DEFAULT true NOT NULL,
    removed_at timestamp with time zone,
    removed_by uuid,
    removal_reason text,
    quotation_id uuid,
    quotation_version_id uuid,
    order_id uuid,
    file_id uuid NOT NULL,
    CONSTRAINT attachment_category CHECK ((((contract_id IS NOT NULL) AND (category = ANY (ARRAY['合同正文'::text, '签署件'::text, '补充协议'::text, '其他'::text]))) OR ((shipment_id IS NOT NULL) AND (category = ANY (ARRAY['签字回单'::text, '物流凭证'::text, '交付照片'::text, '其他'::text]))) OR ((quotation_id IS NOT NULL) AND (category = ANY (ARRAY['询价资料'::text, '报价确认'::text, '其他'::text]))) OR ((order_id IS NOT NULL) AND (category = ANY (ARRAY['客户采购单'::text, '订单确认函'::text, '其他'::text]))))),
    CONSTRAINT attachment_single_owner CHECK ((((contract_id IS NOT NULL) AND (version_id IS NOT NULL) AND (shipment_id IS NULL) AND (quotation_id IS NULL) AND (quotation_version_id IS NULL) AND (order_id IS NULL) AND contains_prices) OR ((shipment_id IS NOT NULL) AND (contract_id IS NULL) AND (version_id IS NULL) AND (quotation_id IS NULL) AND (quotation_version_id IS NULL) AND (order_id IS NULL)) OR ((quotation_id IS NOT NULL) AND (quotation_version_id IS NOT NULL) AND (contract_id IS NULL) AND (version_id IS NULL) AND (shipment_id IS NULL) AND (order_id IS NULL) AND contains_prices) OR ((order_id IS NOT NULL) AND (contract_id IS NULL) AND (version_id IS NULL) AND (shipment_id IS NULL) AND (quotation_id IS NULL) AND (quotation_version_id IS NULL) AND contains_prices))),
    CONSTRAINT document_attachments_check1 CHECK ((((removed_at IS NULL) AND (removed_by IS NULL) AND (removal_reason IS NULL)) OR ((removed_at IS NOT NULL) AND (removed_by IS NOT NULL) AND (length(TRIM(BOTH FROM removal_reason)) > 0)))),
    CONSTRAINT contract_files_company_id_version_id_id_key UNIQUE (company_id, version_id, id),
    CONSTRAINT contract_files_pkey PRIMARY KEY (id),
    CONSTRAINT document_attachments_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT document_attachments_company_id_shipment_id_id_key UNIQUE (company_id, shipment_id, id),
    CONSTRAINT contract_files_company_id_contract_id_version_id_fkey FOREIGN KEY (company_id, contract_id, version_id) REFERENCES public.contract_versions(company_id, contract_id, id),
    CONSTRAINT document_attachments_company_id_file_id_fkey FOREIGN KEY (company_id, file_id) REFERENCES public.stored_files(company_id, id)
);

CREATE VIEW public.document_attachments_read AS
 SELECT b.id,
    b.company_id,
    b.contract_id,
    b.version_id,
    b.created_by,
    b.created_at,
    b.shipment_id,
    b.category,
    b.description,
    b.contains_prices,
    b.removed_at,
    b.removed_by,
    b.removal_reason,
    b.quotation_id,
    b.quotation_version_id,
    b.order_id,
    b.file_id,
    f.name,
    f.content_type,
    f.size,
    f.sha256
   FROM (public.document_attachments b
     JOIN public.stored_files f ON (((f.company_id = b.company_id) AND (f.id = b.file_id))));

CREATE TABLE public.document_comment_revisions (
    company_id uuid NOT NULL,
    comment_id uuid NOT NULL,
    version bigint NOT NULL,
    body text NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT document_comment_revisions_pkey PRIMARY KEY (comment_id, version)
);

CREATE TABLE public.document_comments (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    quotation_id uuid,
    order_id uuid,
    contract_id uuid,
    kind text GENERATED ALWAYS AS (
CASE
    WHEN (quotation_id IS NOT NULL) THEN 'quotation'::text
    WHEN (order_id IS NOT NULL) THEN 'order'::text
    ELSE 'contract'::text
END) STORED,
    resource_id uuid GENERATED ALWAYS AS (COALESCE(quotation_id, order_id, contract_id)) STORED,
    author_id uuid NOT NULL,
    body text NOT NULL,
    version bigint DEFAULT 1 NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    updated_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT document_comments_body_check CHECK (((length(TRIM(BOTH FROM body)) >= 1) AND (length(TRIM(BOTH FROM body)) <= 2000))),
    CONSTRAINT document_comments_check CHECK ((num_nonnulls(quotation_id, order_id, contract_id) = 1)),
    CONSTRAINT document_comments_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT document_comments_pkey PRIMARY KEY (id),
    CONSTRAINT document_comments_company_id_contract_id_fkey FOREIGN KEY (company_id, contract_id) REFERENCES public.contracts(company_id, id)
);

CREATE TABLE public.document_deletion_evidence (
    company_id uuid NOT NULL,
    document_id uuid NOT NULL,
    evidence_kind text NOT NULL,
    records jsonb NOT NULL,
    CONSTRAINT document_deletion_evidence_evidence_kind_check CHECK ((evidence_kind = ANY (ARRAY['shipment'::text, 'service'::text, 'copy'::text, 'contract'::text, 'loan'::text, 'order'::text, 'quotation'::text]))),
    CONSTRAINT document_deletion_evidence_pkey PRIMARY KEY (company_id, document_id, evidence_kind),
    CONSTRAINT document_deletion_evidence_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id)
);

CREATE TABLE public.document_deletion_files (
    company_id uuid NOT NULL,
    document_id uuid NOT NULL,
    evidence_kind text NOT NULL,
    attachment_id uuid NOT NULL,
    file_id uuid NOT NULL,
    CONSTRAINT document_deletion_files_pkey PRIMARY KEY (company_id, document_id, evidence_kind, attachment_id),
    CONSTRAINT document_deletion_files_company_id_document_id_evidence_ki_fkey FOREIGN KEY (company_id, document_id, evidence_kind) REFERENCES public.document_deletion_evidence(company_id, document_id, evidence_kind),
    CONSTRAINT document_deletion_files_company_id_file_id_fkey FOREIGN KEY (company_id, file_id) REFERENCES public.stored_files(company_id, id)
);

CREATE TABLE public.document_flow_definitions (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    kind text NOT NULL,
    revision bigint DEFAULT 0 NOT NULL,
    version bigint DEFAULT 1 NOT NULL,
    state text NOT NULL,
    active boolean DEFAULT false NOT NULL,
    payload jsonb NOT NULL,
    updated_by uuid,
    updated_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT document_flow_definitions_check CHECK (((NOT active) OR (state = 'published'::text))),
    CONSTRAINT document_flow_definitions_kind_check CHECK ((kind = ANY (ARRAY['quotation'::text, 'order'::text, 'contract'::text, 'shipment'::text]))),
    CONSTRAINT document_flow_definitions_state_check CHECK ((state = ANY (ARRAY['draft'::text, 'published'::text]))),
    CONSTRAINT document_flow_definitions_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT document_flow_definitions_pkey PRIMARY KEY (id),
    CONSTRAINT document_flow_definitions_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id)
);

CREATE TABLE public.document_flow_events (
    id bigint GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.document_flow_events_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
) NOT NULL,
    company_id uuid NOT NULL,
    instance_id uuid NOT NULL,
    from_stage text NOT NULL,
    to_stage text NOT NULL,
    action text NOT NULL,
    label text NOT NULL,
    note text DEFAULT ''::text NOT NULL,
    actor_id uuid,
    at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT document_flow_events_pkey PRIMARY KEY (id)
);

CREATE TABLE public.document_flow_instances (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    kind text NOT NULL,
    document_id uuid NOT NULL,
    document_version_id uuid,
    definition_id uuid NOT NULL,
    stage text NOT NULL,
    version bigint DEFAULT 1 NOT NULL,
    updated_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT document_flow_instances_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT document_flow_instances_company_id_kind_document_id_documen_key UNIQUE NULLS NOT DISTINCT (company_id, kind, document_id, document_version_id),
    CONSTRAINT document_flow_instances_pkey PRIMARY KEY (id),
    CONSTRAINT document_flow_instances_company_id_definition_id_fkey FOREIGN KEY (company_id, definition_id) REFERENCES public.document_flow_definitions(company_id, id),
    CONSTRAINT document_flow_instances_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id)
);

CREATE TABLE public.document_handoffs (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    quotation_id uuid,
    order_id uuid,
    contract_id uuid,
    kind text GENERATED ALWAYS AS (
CASE
    WHEN (quotation_id IS NOT NULL) THEN 'quotation'::text
    WHEN (order_id IS NOT NULL) THEN 'order'::text
    ELSE 'contract'::text
END) STORED,
    document_id uuid GENERATED ALWAYS AS (COALESCE(quotation_id, order_id, contract_id)) STORED,
    changed_by uuid NOT NULL,
    reason text NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT document_handoffs_check CHECK ((num_nonnulls(quotation_id, order_id, contract_id) = 1)),
    CONSTRAINT document_handoffs_reason_check CHECK (((length(TRIM(BOTH FROM reason)) >= 1) AND (length(TRIM(BOTH FROM reason)) <= 500))),
    CONSTRAINT document_handoffs_pkey PRIMARY KEY (id),
    CONSTRAINT document_handoffs_company_id_contract_id_fkey FOREIGN KEY (company_id, contract_id) REFERENCES public.contracts(company_id, id)
);

CREATE TABLE public.document_number_allocations (
    company_id uuid NOT NULL,
    document_id uuid NOT NULL,
    kind text NOT NULL,
    number text NOT NULL,
    numbering_date date NOT NULL,
    sequence_value bigint NOT NULL,
    rule_revision bigint NOT NULL,
    CONSTRAINT document_number_allocations_number_check CHECK ((length(number) <= 128)),
    CONSTRAINT document_number_allocations_company_id_number_key UNIQUE (company_id, number),
    CONSTRAINT document_number_allocations_pkey PRIMARY KEY (company_id, document_id)
);

CREATE TABLE public.document_outputs (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    kind text NOT NULL,
    quotation_id uuid,
    quotation_version_id uuid,
    shipment_id uuid,
    revision integer,
    source_version bigint NOT NULL,
    publication_id uuid NOT NULL,
    template_name text NOT NULL,
    template_revision integer NOT NULL,
    format text NOT NULL,
    number text NOT NULL,
    source_status text NOT NULL,
    snapshot_json text NOT NULL,
    snapshot_hash text NOT NULL,
    engine text NOT NULL,
    converter text NOT NULL,
    state text NOT NULL,
    error text DEFAULT ''::text NOT NULL,
    office_hash text DEFAULT ''::text NOT NULL,
    pdf_hash text DEFAULT ''::text NOT NULL,
    created_at timestamp with time zone DEFAULT clock_timestamp() NOT NULL,
    deadline timestamp with time zone NOT NULL,
    finished_at timestamp with time zone,
    created_by uuid NOT NULL,
    office_file_id uuid,
    pdf_file_id uuid,
    contract_id uuid,
    contract_version_id uuid,
    CONSTRAINT document_outputs_check CHECK ((((kind = 'quotation'::text) AND (quotation_id IS NOT NULL) AND (quotation_version_id IS NOT NULL) AND (revision > 0) AND (shipment_id IS NULL) AND (contract_id IS NULL) AND (contract_version_id IS NULL)) OR ((kind = 'shipment'::text) AND (shipment_id IS NOT NULL) AND (quotation_id IS NULL) AND (quotation_version_id IS NULL) AND (revision IS NULL) AND (contract_id IS NULL) AND (contract_version_id IS NULL)) OR ((kind = 'contract'::text) AND (contract_id IS NOT NULL) AND (contract_version_id IS NOT NULL) AND (revision > 0) AND (quotation_id IS NULL) AND (quotation_version_id IS NULL) AND (shipment_id IS NULL)))),
    CONSTRAINT document_outputs_format_check CHECK ((format = ANY (ARRAY['docx'::text, 'xlsx'::text]))),
    CONSTRAINT document_outputs_kind_check CHECK ((kind = ANY (ARRAY['quotation'::text, 'shipment'::text, 'contract'::text]))),
    CONSTRAINT document_outputs_ready_files_check CHECK ((((state = 'ready'::text) AND (office_file_id IS NOT NULL)) OR ((state <> 'ready'::text) AND (office_file_id IS NULL) AND (pdf_file_id IS NULL)))),
    CONSTRAINT document_outputs_state_check CHECK ((state = ANY (ARRAY['running'::text, 'ready'::text, 'failed'::text, 'superseded'::text]))),
    CONSTRAINT document_outputs_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT document_outputs_pkey PRIMARY KEY (id),
    CONSTRAINT document_outputs_company_id_contract_id_contract_version_i_fkey FOREIGN KEY (company_id, contract_id, contract_version_id) REFERENCES public.contract_versions(company_id, contract_id, id),
    CONSTRAINT document_outputs_company_id_office_file_id_fkey FOREIGN KEY (company_id, office_file_id) REFERENCES public.stored_files(company_id, id),
    CONSTRAINT document_outputs_company_id_pdf_file_id_fkey FOREIGN KEY (company_id, pdf_file_id) REFERENCES public.stored_files(company_id, id)
);

CREATE TABLE public.document_participants (
    company_id uuid NOT NULL,
    quotation_id uuid,
    order_id uuid,
    contract_id uuid,
    kind text GENERATED ALWAYS AS (
CASE
    WHEN (quotation_id IS NOT NULL) THEN 'quotation'::text
    WHEN (order_id IS NOT NULL) THEN 'order'::text
    ELSE 'contract'::text
END) STORED NOT NULL,
    document_id uuid GENERATED ALWAYS AS (COALESCE(quotation_id, order_id, contract_id)) STORED NOT NULL,
    user_id uuid NOT NULL,
    CONSTRAINT document_participants_check CHECK ((num_nonnulls(quotation_id, order_id, contract_id) = 1)),
    CONSTRAINT document_participants_pkey PRIMARY KEY (company_id, kind, document_id, user_id),
    CONSTRAINT document_participants_company_id_contract_id_fkey FOREIGN KEY (company_id, contract_id) REFERENCES public.contracts(company_id, id)
);

CREATE TABLE public.embedding_profiles (
    id text NOT NULL,
    model_hash text NOT NULL,
    tokenizer_hash text NOT NULL,
    pipeline text NOT NULL,
    dimensions integer NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT embedding_profiles_dimensions_check CHECK ((dimensions = 512)),
    CONSTRAINT embedding_profiles_pkey PRIMARY KEY (id)
);

CREATE TABLE public.fulfillment_records (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    order_id uuid,
    kind text NOT NULL,
    resource_id uuid NOT NULL,
    reason text NOT NULL,
    details jsonb NOT NULL,
    created_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT fulfillment_records_kind_check CHECK (((kind = ANY (ARRAY['quantity_termination'::text, 'reopen'::text, 'contract_termination'::text, 'actual_return'::text, 'replacement'::text, 'shipment_link'::text])) OR (kind = 'shipment_link'::text))),
    CONSTRAINT fulfillment_records_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT fulfillment_records_pkey PRIMARY KEY (id)
);

CREATE TABLE public.fulfillment_settings (
    company_id uuid NOT NULL,
    require_signed_contract boolean DEFAULT false NOT NULL,
    version bigint DEFAULT 1 NOT NULL,
    CONSTRAINT fulfillment_settings_pkey PRIMARY KEY (company_id),
    CONSTRAINT fulfillment_settings_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id)
);

CREATE TABLE public.knowledge_chunks (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    version_id uuid NOT NULL,
    ordinal integer NOT NULL,
    location text NOT NULL,
    body text NOT NULL,
    sha256 text NOT NULL,
    rule text NOT NULL,
    token_count integer NOT NULL,
    CONSTRAINT knowledge_chunks_token_count_check CHECK (((token_count >= 1) AND (token_count <= 700))),
    CONSTRAINT knowledge_chunks_pkey PRIMARY KEY (id),
    CONSTRAINT knowledge_chunks_version_id_ordinal_key UNIQUE (version_id, ordinal)
);

CREATE TABLE public.knowledge_correction_revisions (
    correction_id uuid NOT NULL,
    revision bigint NOT NULL,
    sections_json jsonb NOT NULL,
    reason text NOT NULL,
    author_id uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT knowledge_correction_revisions_pkey PRIMARY KEY (correction_id, revision)
);

CREATE TABLE public.knowledge_corrections (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    document_id uuid NOT NULL,
    source_version_id uuid NOT NULL,
    revision bigint DEFAULT 1 NOT NULL,
    sections_json jsonb NOT NULL,
    reason text NOT NULL,
    created_by uuid NOT NULL,
    submitted_version_id uuid,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    updated_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT knowledge_corrections_company_id_document_id_source_version_key UNIQUE (company_id, document_id, source_version_id),
    CONSTRAINT knowledge_corrections_pkey PRIMARY KEY (id)
);

CREATE TABLE public.knowledge_documents (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    owner_id uuid NOT NULL,
    title text NOT NULL,
    visibility text DEFAULT 'private'::text NOT NULL,
    version bigint DEFAULT 1 NOT NULL,
    latest_version_id uuid NOT NULL,
    updated_at timestamp with time zone DEFAULT now() NOT NULL,
    removed_at timestamp with time zone,
    removal_reason text DEFAULT ''::text NOT NULL,
    active_version_id uuid,
    scope_kind text DEFAULT 'unassigned'::text NOT NULL,
    published_version_id uuid,
    CONSTRAINT knowledge_documents_scope_kind_check CHECK ((scope_kind = ANY (ARRAY['unassigned'::text, 'general'::text, 'products'::text]))),
    CONSTRAINT knowledge_documents_visibility_check CHECK ((visibility = ANY (ARRAY['private'::text, 'shared'::text, 'customer'::text]))),
    CONSTRAINT knowledge_published_visibility_check CHECK (((published_version_id IS NULL) OR (visibility = 'customer'::text))),
    CONSTRAINT knowledge_documents_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT knowledge_documents_pkey PRIMARY KEY (id),
    CONSTRAINT knowledge_documents_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id)
);

CREATE TABLE public.knowledge_embedding_jobs (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    chunk_id uuid NOT NULL,
    profile_id text NOT NULL,
    sha256 text NOT NULL,
    status text DEFAULT 'queued'::text NOT NULL,
    attempts integer DEFAULT 0 NOT NULL,
    lease uuid,
    lease_until timestamp with time zone,
    error_code text DEFAULT ''::text NOT NULL,
    updated_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT knowledge_embedding_jobs_status_check CHECK ((status = ANY (ARRAY['queued'::text, 'running'::text, 'ready'::text, 'failed'::text, 'cancelled'::text]))),
    CONSTRAINT knowledge_embedding_jobs_chunk_id_profile_id_key UNIQUE (chunk_id, profile_id),
    CONSTRAINT knowledge_embedding_jobs_pkey PRIMARY KEY (id),
    CONSTRAINT knowledge_embedding_jobs_chunk_id_fkey FOREIGN KEY (chunk_id) REFERENCES public.knowledge_chunks(id),
    CONSTRAINT knowledge_embedding_jobs_profile_id_fkey FOREIGN KEY (profile_id) REFERENCES public.embedding_profiles(id)
);

CREATE TABLE public.knowledge_embeddings (
    chunk_id uuid NOT NULL,
    profile_id text NOT NULL,
    sha256 text NOT NULL,
    embedding public.vector(512) NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT knowledge_embeddings_pkey PRIMARY KEY (chunk_id, profile_id),
    CONSTRAINT knowledge_embeddings_chunk_id_fkey FOREIGN KEY (chunk_id) REFERENCES public.knowledge_chunks(id),
    CONSTRAINT knowledge_embeddings_profile_id_fkey FOREIGN KEY (profile_id) REFERENCES public.embedding_profiles(id)
);

CREATE TABLE public.knowledge_extraction_pages (
    job_id uuid NOT NULL,
    generation bigint NOT NULL,
    page integer NOT NULL,
    total integer NOT NULL,
    sections_json jsonb NOT NULL,
    needs_review boolean NOT NULL,
    CONSTRAINT knowledge_extraction_pages_check CHECK (((total >= page) AND (total <= 100))),
    CONSTRAINT knowledge_extraction_pages_page_check CHECK (((page >= 1) AND (page <= 100))),
    CONSTRAINT knowledge_extraction_pages_pkey PRIMARY KEY (job_id, generation, page)
);

CREATE TABLE public.knowledge_index_jobs (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    version_id uuid NOT NULL,
    status text DEFAULT 'queued'::text NOT NULL,
    attempts integer DEFAULT 0 NOT NULL,
    lease uuid,
    lease_until timestamp with time zone,
    error_code text DEFAULT ''::text NOT NULL,
    updated_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT knowledge_index_jobs_status_check CHECK ((status = ANY (ARRAY['queued'::text, 'indexing'::text, 'ready'::text, 'failed'::text, 'cancelled'::text]))),
    CONSTRAINT knowledge_index_jobs_pkey PRIMARY KEY (id),
    CONSTRAINT knowledge_index_jobs_version_id_key UNIQUE (version_id)
);

CREATE TABLE public.knowledge_jobs (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    version_id uuid NOT NULL,
    status text DEFAULT 'queued'::text NOT NULL,
    attempts integer DEFAULT 0 NOT NULL,
    lease uuid,
    lease_until timestamp with time zone,
    error_code text DEFAULT ''::text NOT NULL,
    updated_at timestamp with time zone DEFAULT now() NOT NULL,
    progress_page integer DEFAULT 0 NOT NULL,
    progress_total integer DEFAULT 0 NOT NULL,
    requested_by uuid NOT NULL,
    enqueued_at timestamp with time zone DEFAULT clock_timestamp() NOT NULL,
    extraction_profile text DEFAULT ''::text NOT NULL,
    generation bigint DEFAULT 1 NOT NULL,
    CONSTRAINT knowledge_jobs_check CHECK ((progress_page <= progress_total)),
    CONSTRAINT knowledge_jobs_progress_page_check CHECK (((progress_page >= 0) AND (progress_page <= 100))),
    CONSTRAINT knowledge_jobs_progress_total_check CHECK (((progress_total >= 0) AND (progress_total <= 100))),
    CONSTRAINT knowledge_jobs_status_check CHECK ((status = ANY (ARRAY['queued'::text, 'extracting'::text, 'extracted'::text, 'failed'::text, 'cancelled'::text]))),
    CONSTRAINT knowledge_jobs_pkey PRIMARY KEY (id),
    CONSTRAINT knowledge_jobs_version_id_key UNIQUE (version_id)
);

CREATE TABLE public.knowledge_page_images (
    company_id uuid NOT NULL,
    version_id uuid NOT NULL,
    source_sha256 text NOT NULL,
    renderer text NOT NULL,
    page integer NOT NULL,
    data bytea NOT NULL,
    size bigint NOT NULL,
    sha256 text NOT NULL,
    last_used_at timestamp with time zone DEFAULT now() NOT NULL,
    hits bigint DEFAULT 0 NOT NULL,
    CONSTRAINT knowledge_page_images_check CHECK ((octet_length(data) = size)),
    CONSTRAINT knowledge_page_images_page_check CHECK (((page >= 1) AND (page <= 100))),
    CONSTRAINT knowledge_page_images_size_check CHECK (((size >= 1) AND (size <= 33554432))),
    CONSTRAINT knowledge_page_images_pkey PRIMARY KEY (company_id, version_id, renderer, page)
);

CREATE TABLE public.knowledge_products (
    company_id uuid NOT NULL,
    document_id uuid NOT NULL,
    product_id uuid NOT NULL,
    CONSTRAINT knowledge_products_pkey PRIMARY KEY (document_id, product_id),
    CONSTRAINT knowledge_products_company_id_document_id_fkey FOREIGN KEY (company_id, document_id) REFERENCES public.knowledge_documents(company_id, id)
);

CREATE SEQUENCE public.knowledge_schedule_turn
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1;

CREATE TABLE public.knowledge_user_turns (
    company_id uuid NOT NULL,
    user_id uuid NOT NULL,
    last_served bigint NOT NULL,
    CONSTRAINT knowledge_user_turns_pkey PRIMARY KEY (company_id, user_id)
);

CREATE TABLE public.knowledge_versions (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    document_id uuid NOT NULL,
    revision integer NOT NULL,
    status text DEFAULT 'queued'::text NOT NULL,
    sections_json jsonb DEFAULT '[]'::jsonb NOT NULL,
    extractor text DEFAULT ''::text NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    legacy_oversize boolean DEFAULT false NOT NULL,
    origin_json jsonb DEFAULT '{}'::jsonb NOT NULL,
    file_id uuid,
    display_name text,
    cleaned_at timestamp with time zone,
    cleaned_metadata jsonb,
    CONSTRAINT knowledge_cleaned_file_check CHECK ((((cleaned_at IS NULL) AND (file_id IS NOT NULL) AND (cleaned_metadata IS NULL)) OR ((cleaned_at IS NOT NULL) AND (file_id IS NULL) AND (cleaned_metadata IS NOT NULL)))),
    CONSTRAINT knowledge_versions_display_name_check CHECK (((length(display_name) >= 1) AND (length(display_name) <= 180))),
    CONSTRAINT knowledge_versions_revision_check CHECK ((revision > 0)),
    CONSTRAINT knowledge_versions_status_check CHECK ((status = ANY (ARRAY['queued'::text, 'extracting'::text, 'extracted'::text, 'failed'::text, 'cancelled'::text]))),
    CONSTRAINT knowledge_versions_company_id_document_id_id_key UNIQUE (company_id, document_id, id),
    CONSTRAINT knowledge_versions_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT knowledge_versions_document_id_revision_key UNIQUE (document_id, revision),
    CONSTRAINT knowledge_versions_pkey PRIMARY KEY (id),
    CONSTRAINT knowledge_versions_company_id_document_id_fkey FOREIGN KEY (company_id, document_id) REFERENCES public.knowledge_documents(company_id, id),
    CONSTRAINT knowledge_versions_company_id_file_id_fkey FOREIGN KEY (company_id, file_id) REFERENCES public.stored_files(company_id, id)
);

CREATE VIEW public.knowledge_versions_read AS
 SELECT b.id,
    b.company_id,
    b.document_id,
    b.revision,
    b.status,
    b.sections_json,
    b.extractor,
    b.created_at,
    b.legacy_oversize,
    b.origin_json,
    b.file_id,
    COALESCE(b.display_name, f.name, (b.cleaned_metadata ->> 'name'::text)) AS name,
    COALESCE(f.content_type, (b.cleaned_metadata ->> 'contentType'::text)) AS content_type,
    COALESCE(f.size, ((b.cleaned_metadata ->> 'size'::text))::bigint) AS size,
    COALESCE(f.sha256, (b.cleaned_metadata ->> 'sha256'::text)) AS sha256,
    b.cleaned_at
   FROM (public.knowledge_versions b
     LEFT JOIN public.stored_files f ON (((f.company_id = b.company_id) AND (f.id = b.file_id))));

CREATE TABLE public.loan_item_serials (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    loan_id uuid NOT NULL,
    loan_item_id uuid NOT NULL,
    "position" integer NOT NULL,
    serial text NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT loan_item_serials_position_check CHECK (("position" >= 1)),
    CONSTRAINT loan_item_serials_serial_check CHECK (((length(TRIM(BOTH FROM serial)) >= 1) AND (length(serial) <= 80))),
    CONSTRAINT loan_item_serials_company_id_loan_item_id_position_key UNIQUE (company_id, loan_item_id, "position"),
    CONSTRAINT loan_item_serials_pkey PRIMARY KEY (id)
);

CREATE TABLE public.loan_items (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    loan_id uuid NOT NULL,
    "position" integer NOT NULL,
    product_id uuid NOT NULL,
    product_code text NOT NULL,
    product_name text NOT NULL,
    unit text NOT NULL,
    quantity numeric(18,0) NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT loan_items_position_check CHECK (("position" >= 1)),
    CONSTRAINT loan_items_quantity_check CHECK ((quantity > (0)::numeric)),
    CONSTRAINT loan_items_company_id_loan_id_id_key UNIQUE (company_id, loan_id, id),
    CONSTRAINT loan_items_company_id_loan_id_position_key UNIQUE (company_id, loan_id, "position"),
    CONSTRAINT loan_items_pkey PRIMARY KEY (id),
    CONSTRAINT loan_items_product_key UNIQUE (company_id, loan_id, id, product_id)
);

CREATE TABLE public.loan_returns (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    loan_id uuid NOT NULL,
    loan_item_id uuid NOT NULL,
    quantity numeric(18,0) NOT NULL,
    returned_on date NOT NULL,
    note text DEFAULT ''::text NOT NULL,
    created_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT loan_returns_note_check CHECK ((length(note) <= 1000)),
    CONSTRAINT loan_returns_quantity_check CHECK ((quantity > (0)::numeric)),
    CONSTRAINT loan_returns_pkey PRIMARY KEY (id),
    CONSTRAINT loan_returns_company_id_loan_id_loan_item_id_fkey FOREIGN KEY (company_id, loan_id, loan_item_id) REFERENCES public.loan_items(company_id, loan_id, id)
);

CREATE TABLE public.loans (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    customer_id uuid NOT NULL,
    customer_name text NOT NULL,
    number text NOT NULL,
    numbering_date date NOT NULL,
    loan_date date NOT NULL,
    due_date date NOT NULL,
    borrower text DEFAULT ''::text NOT NULL,
    phone text DEFAULT ''::text NOT NULL,
    reason text NOT NULL,
    note text DEFAULT ''::text NOT NULL,
    status text DEFAULT 'open'::text NOT NULL,
    closed_date date,
    closed_reason text,
    handler_user_id uuid NOT NULL,
    version bigint DEFAULT 1 NOT NULL,
    created_by uuid NOT NULL,
    updated_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    updated_at timestamp with time zone DEFAULT now() NOT NULL,
    purpose text DEFAULT 'borrow'::text NOT NULL,
    contract_id uuid,
    deleted_at timestamp with time zone,
    CONSTRAINT loans_borrower_check CHECK ((length(borrower) <= 80)),
    CONSTRAINT loans_closed_check CHECK ((((status = 'closed'::text) AND (closed_date IS NOT NULL) AND (length(TRIM(BOTH FROM closed_reason)) >= 1) AND (length(closed_reason) <= 1000)) OR ((status <> 'closed'::text) AND (closed_date IS NULL) AND (closed_reason IS NULL)))),
    CONSTRAINT loans_due_date_check CHECK ((due_date >= loan_date)),
    CONSTRAINT loans_note_check CHECK ((length(note) <= 1000)),
    CONSTRAINT loans_phone_check CHECK ((length(phone) <= 50)),
    CONSTRAINT loans_purpose_check CHECK ((purpose = ANY (ARRAY['borrow'::text, 'rental'::text]))),
    CONSTRAINT loans_reason_check CHECK (((length(TRIM(BOTH FROM reason)) >= 1) AND (length(reason) <= 1000))),
    CONSTRAINT loans_status_check CHECK ((status = ANY (ARRAY['open'::text, 'returned'::text, 'closed'::text]))),
    CONSTRAINT loans_version_check CHECK ((version > 0)),
    CONSTRAINT loans_company_customer_key UNIQUE (company_id, id, customer_id),
    CONSTRAINT loans_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT loans_company_id_number_key UNIQUE (company_id, number),
    CONSTRAINT loans_pkey PRIMARY KEY (id),
    CONSTRAINT loans_company_id_customer_id_fkey FOREIGN KEY (company_id, customer_id) REFERENCES public.customers(company_id, id),
    CONSTRAINT loans_contract_company_fk FOREIGN KEY (company_id, contract_id) REFERENCES public.contracts(company_id, id)
);

CREATE TABLE public.login_sessions (
    id uuid NOT NULL,
    user_id uuid NOT NULL,
    security_version bigint NOT NULL,
    created_at timestamp with time zone DEFAULT clock_timestamp() NOT NULL,
    expires_at timestamp with time zone NOT NULL,
    revoked_at timestamp with time zone,
    CONSTRAINT login_sessions_pkey PRIMARY KEY (id)
);

CREATE TABLE public.maintenance_jobs (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    actor_id uuid NOT NULL,
    kind text NOT NULL,
    cutoff timestamp with time zone NOT NULL,
    rows bigint NOT NULL,
    bytes bigint NOT NULL,
    state text NOT NULL,
    removed bigint DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    completed_at timestamp with time zone,
    CONSTRAINT maintenance_jobs_kind_check CHECK ((kind = 'page_cache'::text)),
    CONSTRAINT maintenance_jobs_state_check CHECK ((state = ANY (ARRAY['estimated'::text, 'completed'::text]))),
    CONSTRAINT maintenance_jobs_pkey PRIMARY KEY (id),
    CONSTRAINT maintenance_jobs_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id)
);

CREATE TABLE public.maintenance_sql_jobs (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    actor_id uuid NOT NULL,
    state text NOT NULL,
    sql_text text NOT NULL,
    statement_count integer NOT NULL,
    preview_counts bigint[] NOT NULL,
    preview_rows bigint NOT NULL,
    affected_rows bigint,
    backup_set_id uuid,
    error_code text DEFAULT ''::text NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    expires_at timestamp with time zone NOT NULL,
    executed_at timestamp with time zone,
    CONSTRAINT maintenance_sql_jobs_state_check CHECK ((state = ANY (ARRAY['previewed'::text, 'committed'::text, 'failed'::text]))),
    CONSTRAINT maintenance_sql_jobs_pkey PRIMARY KEY (id),
    CONSTRAINT maintenance_sql_jobs_backup_set_id_fkey FOREIGN KEY (backup_set_id) REFERENCES public.backup_sets(id) ON DELETE SET NULL,
    CONSTRAINT maintenance_sql_jobs_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id)
);

CREATE TABLE public.model_call_leases (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    model_version_id uuid NOT NULL,
    deadline timestamp with time zone NOT NULL,
    CONSTRAINT model_call_leases_pkey PRIMARY KEY (id)
);

CREATE TABLE public.model_capability_tests (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    version_id uuid NOT NULL,
    text_passed boolean NOT NULL,
    tools_passed boolean,
    images_passed boolean,
    error_code text NOT NULL,
    duration_ms bigint NOT NULL,
    tested_at timestamp with time zone DEFAULT now() NOT NULL,
    tested_by uuid NOT NULL,
    web_search_passed boolean,
    web_read_passed boolean,
    CONSTRAINT model_capability_tests_duration_ms_check CHECK ((duration_ms >= 0)),
    CONSTRAINT model_capability_tests_pkey PRIMARY KEY (id)
);

CREATE TABLE public.model_endpoint_versions (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    endpoint_id uuid NOT NULL,
    revision integer NOT NULL,
    name text NOT NULL,
    base_url text NOT NULL,
    model text NOT NULL,
    context_window integer NOT NULL,
    tools boolean NOT NULL,
    images boolean NOT NULL,
    ciphertext text NOT NULL,
    created_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    api_format text DEFAULT 'chat_completions'::text NOT NULL,
    web_enabled boolean DEFAULT false NOT NULL,
    web_tools_json text DEFAULT ''::text NOT NULL,
    reasoning_effort text DEFAULT ''::text NOT NULL,
    CONSTRAINT model_endpoint_versions_api_format_check CHECK ((api_format = ANY (ARRAY['chat_completions'::text, 'responses'::text, 'messages'::text]))),
    CONSTRAINT model_endpoint_versions_check CHECK (((NOT web_enabled) OR (api_format <> 'chat_completions'::text))),
    CONSTRAINT model_endpoint_versions_context_window_check CHECK (((context_window >= 1024) AND (context_window <= 2000000))),
    CONSTRAINT model_endpoint_versions_reasoning_effort_check CHECK (((reasoning_effort = ANY (ARRAY[''::text, 'none'::text, 'minimal'::text, 'low'::text, 'medium'::text, 'high'::text, 'xhigh'::text, 'max'::text])) AND ((api_format <> 'messages'::text) OR (reasoning_effort <> 'minimal'::text)))),
    CONSTRAINT model_endpoint_versions_company_id_endpoint_id_id_key UNIQUE (company_id, endpoint_id, id),
    CONSTRAINT model_endpoint_versions_company_id_endpoint_id_revision_key UNIQUE (company_id, endpoint_id, revision),
    CONSTRAINT model_endpoint_versions_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT model_endpoint_versions_pkey PRIMARY KEY (id)
);

CREATE TABLE public.model_endpoints (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    version bigint DEFAULT 1 NOT NULL,
    current_revision integer NOT NULL,
    active_version_id uuid,
    created_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    deleted_at timestamp with time zone,
    CONSTRAINT deleted_model_inactive CHECK (((deleted_at IS NULL) OR (active_version_id IS NULL))),
    CONSTRAINT model_endpoints_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT model_endpoints_pkey PRIMARY KEY (id),
    CONSTRAINT model_endpoints_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id),
    CONSTRAINT model_endpoints_company_id_id_active_version_id_fkey FOREIGN KEY (company_id, id, active_version_id) REFERENCES public.model_endpoint_versions(company_id, endpoint_id, id)
);

CREATE TABLE public.model_observations (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    turn_id uuid NOT NULL,
    round integer NOT NULL,
    model_version_id uuid NOT NULL,
    provider_model text NOT NULL,
    response_id text NOT NULL,
    input_bytes bigint NOT NULL,
    duration_ms bigint NOT NULL,
    prompt_tokens bigint,
    completion_tokens bigint,
    tool_name text DEFAULT ''::text NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    finish_reason text DEFAULT ''::text NOT NULL,
    tool_call_count integer DEFAULT 0 NOT NULL,
    response_fields text DEFAULT ''::text NOT NULL,
    phase text DEFAULT 'response'::text NOT NULL,
    status text DEFAULT 'completed'::text NOT NULL,
    cached_tokens bigint,
    cache_write_tokens bigint,
    reasoning_tokens bigint,
    first_output_ms bigint,
    tool_error jsonb,
    user_id uuid NOT NULL,
    usage_day date GENERATED ALWAYS AS ((timezone('Asia/Shanghai'::text, created_at))::date) STORED,
    CONSTRAINT model_observations_cache_write_tokens_check CHECK ((cache_write_tokens >= 0)),
    CONSTRAINT model_observations_cached_tokens_check CHECK ((cached_tokens >= 0)),
    CONSTRAINT model_observations_first_output_ms_check CHECK ((first_output_ms >= 0)),
    CONSTRAINT model_observations_reasoning_tokens_check CHECK ((reasoning_tokens >= 0)),
    CONSTRAINT model_observations_tool_call_count_check CHECK ((tool_call_count >= 0)),
    CONSTRAINT model_observations_pkey PRIMARY KEY (id),
    CONSTRAINT model_observations_company_id_model_version_id_fkey FOREIGN KEY (company_id, model_version_id) REFERENCES public.model_endpoint_versions(company_id, id),
    CONSTRAINT model_observations_company_id_turn_id_fkey FOREIGN KEY (company_id, turn_id) REFERENCES public.agent_turns(company_id, id)
);

CREATE TABLE public.number_counters (
    company_id uuid NOT NULL,
    kind text NOT NULL,
    year integer NOT NULL,
    last_value bigint NOT NULL,
    CONSTRAINT number_counters_last_value_check CHECK ((last_value > 0)),
    CONSTRAINT number_counters_pkey PRIMARY KEY (company_id, kind, year)
);

CREATE TABLE public.number_rules (
    company_id uuid NOT NULL,
    kind text NOT NULL,
    year integer NOT NULL,
    prefix text NOT NULL,
    width integer DEFAULT 6 NOT NULL,
    revision bigint DEFAULT 1 NOT NULL,
    open boolean DEFAULT true NOT NULL,
    CONSTRAINT number_rules_kind_check CHECK ((kind = ANY (ARRAY['QT'::text, 'SO'::text, 'CT'::text, 'DN'::text, 'LO'::text]))),
    CONSTRAINT number_rules_width_check CHECK (((width >= 1) AND (width <= 12))),
    CONSTRAINT number_rules_company_id_prefix_year_key UNIQUE (company_id, prefix, year),
    CONSTRAINT number_rules_pkey PRIMARY KEY (company_id, kind, year),
    CONSTRAINT number_rules_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id)
);

CREATE TABLE public.order_confirmation_snapshots (
    company_id uuid NOT NULL,
    order_id uuid NOT NULL,
    order_version bigint NOT NULL,
    capture_kind text NOT NULL,
    schema_version integer DEFAULT 1 NOT NULL,
    captured_at timestamp with time zone DEFAULT now() NOT NULL,
    captured_by uuid NOT NULL,
    snapshot jsonb NOT NULL,
    CONSTRAINT order_confirmation_snapshots_capture_kind_check CHECK ((capture_kind = ANY (ARRAY['confirmation'::text, 'existing'::text]))),
    CONSTRAINT order_confirmation_snapshots_order_version_check CHECK ((order_version > 0)),
    CONSTRAINT order_confirmation_snapshots_schema_version_check CHECK ((schema_version = 1)),
    CONSTRAINT order_confirmation_snapshots_snapshot_check CHECK ((jsonb_typeof(snapshot) = 'object'::text)),
    CONSTRAINT order_confirmation_snapshots_pkey PRIMARY KEY (company_id, order_id)
);

CREATE TABLE public.order_items (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    order_id uuid NOT NULL,
    source_line_id uuid,
    "position" integer NOT NULL,
    product_id uuid NOT NULL,
    product_code text NOT NULL,
    product_name text NOT NULL,
    unit text NOT NULL,
    parameter_snapshot jsonb NOT NULL,
    quantity numeric(20,2) NOT NULL,
    delivery_date date,
    unit_price numeric(18,6) NOT NULL,
    discount_percent numeric(5,2) NOT NULL,
    tax_rate numeric(5,2) NOT NULL,
    original_net numeric(24,2) NOT NULL,
    original_tax numeric(24,2) NOT NULL,
    original_gross numeric(24,2) NOT NULL,
    allocated_discount numeric(24,2) NOT NULL,
    net numeric(24,2) NOT NULL,
    tax numeric(24,2) NOT NULL,
    gross numeric(24,2) NOT NULL,
    price_revision bigint NOT NULL,
    tier_minimum numeric(20,2) NOT NULL,
    price_source text NOT NULL,
    source_version_id uuid,
    specification_json jsonb DEFAULT '{}'::jsonb NOT NULL,
    group_name character varying(80) DEFAULT ''::character varying NOT NULL,
    brand character varying(360) DEFAULT ''::character varying NOT NULL,
    manufacturer character varying(200) DEFAULT ''::character varying NOT NULL,
    kind text DEFAULT 'goods'::text NOT NULL,
    description text DEFAULT ''::text NOT NULL,
    gross_unit_price numeric(18,6),
    CONSTRAINT order_items_check CHECK (((gross = (net + tax)) AND (gross >= (0)::numeric))),
    CONSTRAINT order_items_check1 CHECK (((source_line_id IS NULL) = (source_version_id IS NULL))),
    CONSTRAINT order_items_gross_unit_price_check CHECK ((gross_unit_price >= (0)::numeric)),
    CONSTRAINT order_items_kind_check CHECK ((kind = ANY (ARRAY['goods'::text, 'service'::text]))),
    CONSTRAINT order_items_quantity_check CHECK ((quantity > (0)::numeric)),
    CONSTRAINT order_items_company_id_order_id_id_key UNIQUE (company_id, order_id, id),
    CONSTRAINT order_items_order_id_position_key UNIQUE (order_id, "position"),
    CONSTRAINT order_items_order_id_source_line_id_key UNIQUE (order_id, source_line_id),
    CONSTRAINT order_items_pkey PRIMARY KEY (order_id, id),
    CONSTRAINT order_items_product_key UNIQUE (company_id, order_id, id, product_id)
);

CREATE TABLE public.order_quantity_terminations (
    company_id uuid NOT NULL,
    record_id uuid NOT NULL,
    order_id uuid NOT NULL,
    order_item_id uuid NOT NULL,
    quantity numeric(20,2) NOT NULL,
    CONSTRAINT order_quantity_terminations_quantity_check CHECK ((quantity > (0)::numeric)),
    CONSTRAINT order_quantity_terminations_pkey PRIMARY KEY (record_id, order_item_id),
    CONSTRAINT order_quantity_terminations_company_id_order_id_order_item_fkey FOREIGN KEY (company_id, order_id, order_item_id) REFERENCES public.order_items(company_id, order_id, id),
    CONSTRAINT order_quantity_terminations_company_id_record_id_fkey FOREIGN KEY (company_id, record_id) REFERENCES public.fulfillment_records(company_id, id)
);

CREATE TABLE public.service_completion_reversals (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    completion_id uuid NOT NULL,
    reason text NOT NULL,
    created_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT service_completion_reversals_company_id_completion_id_key UNIQUE (company_id, completion_id),
    CONSTRAINT service_completion_reversals_pkey PRIMARY KEY (id)
);

CREATE TABLE public.service_completions (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    order_id uuid NOT NULL,
    order_item_id uuid NOT NULL,
    quantity numeric(20,2) NOT NULL,
    completed_date date NOT NULL,
    note text NOT NULL,
    created_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT service_completions_quantity_check CHECK ((quantity > (0)::numeric)),
    CONSTRAINT service_completions_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT service_completions_pkey PRIMARY KEY (id),
    CONSTRAINT service_completions_company_id_order_id_order_item_id_fkey FOREIGN KEY (company_id, order_id, order_item_id) REFERENCES public.order_items(company_id, order_id, id)
);

CREATE TABLE public.shipment_correction_items (
    company_id uuid NOT NULL,
    correction_id uuid NOT NULL,
    shipment_id uuid NOT NULL,
    shipment_item_id uuid NOT NULL,
    quantity numeric(18,0) NOT NULL,
    CONSTRAINT shipment_correction_items_quantity_check CHECK ((quantity > (0)::numeric)),
    CONSTRAINT shipment_correction_items_pkey PRIMARY KEY (correction_id, shipment_item_id)
);

CREATE TABLE public.shipment_items (
    source_kind text DEFAULT 'order'::text NOT NULL,
    loan_id uuid,
    loan_item_id uuid,
    product_id uuid NOT NULL,
    specification_id uuid,
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    shipment_id uuid NOT NULL,
    order_id uuid,
    order_item_id uuid,
    "position" integer NOT NULL,
    quantity numeric(18,0) NOT NULL,
    product_code text NOT NULL,
    product_name text NOT NULL,
    unit text NOT NULL,
    parameter_snapshot jsonb NOT NULL,
    specification_json jsonb DEFAULT '{}'::jsonb NOT NULL,
    group_name character varying(80) DEFAULT ''::character varying NOT NULL,
    brand character varying(360) DEFAULT ''::character varying NOT NULL,
    manufacturer character varying(200) DEFAULT ''::character varying NOT NULL,
    approved_overage numeric DEFAULT 0 NOT NULL,
    CONSTRAINT shipment_items_approved_overage_check CHECK ((approved_overage >= (0)::numeric)),
    CONSTRAINT shipment_items_quantity_check CHECK ((quantity > (0)::numeric)),
    CONSTRAINT shipment_items_source_check CHECK ((((source_kind = 'order'::text) AND (order_id IS NOT NULL) AND ((order_item_id IS NOT NULL) OR (specification_id IS NOT NULL)) AND (loan_id IS NULL) AND (loan_item_id IS NULL)) OR ((source_kind = 'loan'::text) AND (loan_id IS NOT NULL) AND (loan_item_id IS NOT NULL) AND (order_id IS NULL) AND (order_item_id IS NULL)) OR ((source_kind = 'direct'::text) AND (order_id IS NULL) AND (order_item_id IS NULL) AND (loan_id IS NULL) AND (loan_item_id IS NULL) AND (specification_id IS NOT NULL)))),
    CONSTRAINT shipment_items_company_id_shipment_id_id_key UNIQUE (company_id, shipment_id, id),
    CONSTRAINT shipment_items_loan_unique UNIQUE (shipment_id, loan_item_id),
    CONSTRAINT shipment_items_pkey PRIMARY KEY (id),
    CONSTRAINT shipment_items_shipment_id_order_item_id_key UNIQUE (shipment_id, order_item_id),
    CONSTRAINT shipment_items_company_id_order_id_order_item_id_fkey FOREIGN KEY (company_id, order_id, order_item_id) REFERENCES public.order_items(company_id, order_id, id),
    CONSTRAINT shipment_items_loan_product_fk FOREIGN KEY (company_id, loan_id, loan_item_id, product_id) REFERENCES public.loan_items(company_id, loan_id, id, product_id) DEFERRABLE,
    CONSTRAINT shipment_items_order_product_fk FOREIGN KEY (company_id, order_id, order_item_id, product_id) REFERENCES public.order_items(company_id, order_id, id, product_id) DEFERRABLE
);

CREATE TABLE public.shipments (
    original_source_kind text DEFAULT 'order'::text NOT NULL,
    advance_reason text DEFAULT ''::text NOT NULL,
    advance_approved_by uuid,
    advance_approved_at timestamp with time zone,
    advance_approved_version bigint,
    source_kind text DEFAULT 'order'::text NOT NULL,
    loan_id uuid,
    loan_number text DEFAULT ''::text NOT NULL,
    purpose text DEFAULT 'sale'::text NOT NULL,
    owner_id uuid NOT NULL,
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    order_id uuid,
    customer_id uuid NOT NULL,
    number text NOT NULL,
    numbering_date date NOT NULL,
    document_date date NOT NULL,
    planned_date date,
    status text DEFAULT 'draft'::text NOT NULL,
    version bigint DEFAULT 1 NOT NULL,
    recipient text NOT NULL,
    phone text NOT NULL,
    address text NOT NULL,
    address_reason text NOT NULL,
    carrier text NOT NULL,
    tracking_no text NOT NULL,
    shipped_date date,
    posted_at timestamp with time zone,
    received_date date,
    received_by text DEFAULT ''::text NOT NULL,
    cancel_reason text,
    created_by uuid NOT NULL,
    updated_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    updated_at timestamp with time zone DEFAULT now() NOT NULL,
    recipient_contact_id uuid,
    shipping_address_id uuid,
    customer_name text NOT NULL,
    order_number text NOT NULL,
    title character varying(120) DEFAULT ''::character varying NOT NULL,
    overage_reason text DEFAULT ''::text NOT NULL,
    overage_approved_version bigint,
    CONSTRAINT shipments_source_check CHECK ((((source_kind = 'order'::text) AND (order_id IS NOT NULL) AND (loan_id IS NULL) AND (purpose = 'sale'::text)) OR ((source_kind = 'loan'::text) AND (loan_id IS NOT NULL) AND (order_id IS NULL) AND (purpose = 'loan'::text)) OR ((source_kind = 'direct'::text) AND (order_id IS NULL) AND (loan_id IS NULL) AND (purpose = ANY (ARRAY['sale'::text, 'sample'::text, 'gift'::text, 'repair'::text, 'other'::text]))))),
    CONSTRAINT shipments_status_check CHECK ((status = ANY (ARRAY['draft'::text, 'posted'::text, 'received'::text, 'cancelled'::text]))),
    CONSTRAINT shipments_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT shipments_company_id_id_order_id_key UNIQUE (company_id, id, order_id),
    CONSTRAINT shipments_company_id_number_key UNIQUE (company_id, number),
    CONSTRAINT shipments_company_loan_key UNIQUE (company_id, id, loan_id),
    CONSTRAINT shipments_company_source_key UNIQUE (company_id, id, source_kind),
    CONSTRAINT shipments_pkey PRIMARY KEY (id),
    CONSTRAINT shipments_customer_fk FOREIGN KEY (company_id, customer_id) REFERENCES public.customers(company_id, id),
    CONSTRAINT shipments_loan_customer_fk FOREIGN KEY (company_id, loan_id, customer_id) REFERENCES public.loans(company_id, id, customer_id)
);

CREATE VIEW public.order_delivery_progress AS
 SELECT i.company_id,
    i.order_id,
    i.id AS order_item_id,
    i.quantity,
    COALESCE(d.shipped, (0)::numeric) AS shipped_quantity,
    GREATEST((0)::numeric, (((i.quantity - COALESCE(d.shipped, (0)::numeric)) - COALESCE(t.terminated, (0)::numeric)) - COALESCE(c.completed, (0)::numeric))) AS remaining_quantity,
    COALESCE(t.terminated, (0)::numeric) AS terminated_quantity,
    COALESCE(c.completed, (0)::numeric) AS service_completed_quantity,
    i.kind
   FROM (((public.order_items i
     LEFT JOIN LATERAL ( SELECT sum((si.quantity - COALESCE(( SELECT sum(ci.quantity) AS sum
                   FROM public.shipment_correction_items ci
                  WHERE ((ci.company_id = si.company_id) AND (ci.shipment_item_id = si.id))), (0)::numeric))) AS shipped
           FROM (public.shipment_items si
             JOIN public.shipments s ON (((s.id = si.shipment_id) AND (s.company_id = si.company_id))))
          WHERE ((si.company_id = i.company_id) AND (si.order_id = i.order_id) AND (si.order_item_id = i.id) AND (s.status = ANY (ARRAY['posted'::text, 'received'::text])))) d ON (true))
     LEFT JOIN LATERAL ( SELECT sum(order_quantity_terminations.quantity) AS terminated
           FROM public.order_quantity_terminations
          WHERE ((order_quantity_terminations.company_id = i.company_id) AND (order_quantity_terminations.order_id = i.order_id) AND (order_quantity_terminations.order_item_id = i.id))) t ON (true))
     LEFT JOIN LATERAL ( SELECT sum(c_1.quantity) AS completed
           FROM public.service_completions c_1
          WHERE ((c_1.company_id = i.company_id) AND (c_1.order_item_id = i.id) AND (NOT (EXISTS ( SELECT 1
                   FROM public.service_completion_reversals r
                  WHERE ((r.company_id = c_1.company_id) AND (r.completion_id = c_1.id))))))) c ON (true));

CREATE TABLE public.order_delivery_users (
    company_id uuid NOT NULL,
    order_id uuid NOT NULL,
    user_id uuid NOT NULL,
    CONSTRAINT order_delivery_users_pkey PRIMARY KEY (company_id, order_id, user_id)
);

CREATE TABLE public.orders (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    owner_id uuid NOT NULL,
    customer_id uuid NOT NULL,
    number text NOT NULL,
    numbering_date date NOT NULL,
    order_date date NOT NULL,
    status text DEFAULT 'draft'::text NOT NULL,
    version bigint DEFAULT 1 NOT NULL,
    source_quotation_id uuid,
    source_version_id uuid,
    currency text DEFAULT 'CNY'::text NOT NULL,
    customer_code text NOT NULL,
    customer_name text NOT NULL,
    recipient text NOT NULL,
    phone text NOT NULL,
    shipping_address text NOT NULL,
    customer_po text DEFAULT ''::text NOT NULL,
    delivery_instructions text DEFAULT ''::text NOT NULL,
    terms text NOT NULL,
    discount_reason text NOT NULL,
    negotiated_gross numeric(24,2),
    original_gross numeric(24,2) NOT NULL,
    net numeric(24,2) NOT NULL,
    tax numeric(24,2) NOT NULL,
    gross numeric(24,2) NOT NULL,
    created_by uuid NOT NULL,
    updated_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    updated_at timestamp with time zone DEFAULT now() NOT NULL,
    confirmed_at timestamp with time zone,
    needs_review boolean DEFAULT false NOT NULL,
    reviewed_by uuid,
    review_note text,
    ended_at timestamp with time zone,
    ended_by uuid,
    end_reason text,
    completion_checked boolean DEFAULT false NOT NULL,
    contact_id uuid,
    contact_name character varying(80) DEFAULT ''::character varying NOT NULL,
    contact_phone character varying(50) DEFAULT ''::character varying NOT NULL,
    contact_email character varying(160) DEFAULT ''::character varying NOT NULL,
    recipient_contact_id uuid,
    shipping_address_id uuid,
    billing_snapshot jsonb,
    customer_po_date date,
    replaces_order_id uuid,
    title text DEFAULT ''::text NOT NULL,
    price_basis text DEFAULT 'exclusive'::text NOT NULL,
    deleted_at timestamp with time zone,
    receipts_verified boolean DEFAULT true NOT NULL,
    invoices_verified boolean DEFAULT true NOT NULL,
    CONSTRAINT orders_check CHECK (((gross = (net + tax)) AND (gross > (0)::numeric))),
    CONSTRAINT orders_check1 CHECK (((source_quotation_id IS NULL) = (source_version_id IS NULL))),
    CONSTRAINT orders_check2 CHECK (((status = ANY (ARRAY['cancelled'::text, 'closed'::text])) = ((ended_at IS NOT NULL) AND (ended_by IS NOT NULL) AND COALESCE((length(TRIM(BOTH FROM end_reason)) > 0), false)))),
    CONSTRAINT orders_check3 CHECK (((status <> 'closed'::text) OR completion_checked)),
    CONSTRAINT orders_check4 CHECK (((replaces_order_id IS NULL) OR (replaces_order_id <> id))),
    CONSTRAINT orders_price_basis_check CHECK ((price_basis = ANY (ARRAY['inclusive'::text, 'exclusive'::text]))),
    CONSTRAINT orders_status_check CHECK ((status = ANY (ARRAY['draft'::text, 'confirmed'::text, 'cancelled'::text, 'closed'::text]))),
    CONSTRAINT one_replacement_per_order UNIQUE (company_id, replaces_order_id),
    CONSTRAINT orders_company_id_id_customer_id_key UNIQUE (company_id, id, customer_id),
    CONSTRAINT orders_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT orders_company_id_id_source_version_id_key UNIQUE (company_id, id, source_version_id),
    CONSTRAINT orders_company_id_number_key UNIQUE (company_id, number),
    CONSTRAINT orders_pkey PRIMARY KEY (id),
    CONSTRAINT orders_source_quotation_id_key UNIQUE (source_quotation_id),
    CONSTRAINT order_replacement_source FOREIGN KEY (company_id, replaces_order_id) REFERENCES public.orders(company_id, id),
    CONSTRAINT orders_company_id_customer_id_fkey FOREIGN KEY (company_id, customer_id) REFERENCES public.customers(company_id, id),
    CONSTRAINT orders_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id)
);

CREATE TABLE public.permissions (
    code text NOT NULL,
    label text NOT NULL,
    scoped boolean NOT NULL,
    CONSTRAINT permissions_pkey PRIMARY KEY (code)
);

CREATE TABLE public.personal_api_tokens (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    user_id uuid NOT NULL,
    name text NOT NULL,
    digest text NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    last_used_at timestamp with time zone,
    revoked_at timestamp with time zone,
    CONSTRAINT personal_api_tokens_digest_key UNIQUE (digest),
    CONSTRAINT personal_api_tokens_pkey PRIMARY KEY (id),
    CONSTRAINT personal_api_tokens_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id)
);

CREATE TABLE public.print_template_analysis_jobs (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    template_id uuid NOT NULL,
    revision_id uuid NOT NULL,
    model_version_id uuid NOT NULL,
    policy_revision integer NOT NULL,
    policy_json text NOT NULL,
    status text NOT NULL,
    error_code text DEFAULT ''::text NOT NULL,
    deadline timestamp with time zone NOT NULL,
    created_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    finished_at timestamp with time zone,
    CONSTRAINT print_template_analysis_jobs_status_check CHECK ((status = ANY (ARRAY['running'::text, 'succeeded'::text, 'failed'::text, 'superseded'::text]))),
    CONSTRAINT print_template_analysis_jobs_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT print_template_analysis_jobs_pkey PRIMARY KEY (id),
    CONSTRAINT print_template_analysis_jobs_company_id_model_version_id_fkey FOREIGN KEY (company_id, model_version_id) REFERENCES public.model_endpoint_versions(company_id, id)
);

CREATE TABLE public.print_template_mappings (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    revision_id uuid NOT NULL,
    mapping_json text NOT NULL,
    complete boolean NOT NULL,
    source text NOT NULL,
    created_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT clock_timestamp() NOT NULL,
    CONSTRAINT print_template_mappings_source_check CHECK ((source = ANY (ARRAY['agent'::text, 'manual'::text]))),
    CONSTRAINT print_template_mappings_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT print_template_mappings_pkey PRIMARY KEY (id)
);

CREATE TABLE public.print_template_publications (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    template_id uuid NOT NULL,
    trial_id uuid NOT NULL,
    layout_checked boolean NOT NULL,
    fields_checked boolean NOT NULL,
    samples_cleared boolean NOT NULL,
    created_at timestamp with time zone DEFAULT clock_timestamp() NOT NULL,
    created_by uuid NOT NULL,
    CONSTRAINT print_template_publications_fields_checked_check CHECK (fields_checked),
    CONSTRAINT print_template_publications_layout_checked_check CHECK (layout_checked),
    CONSTRAINT print_template_publications_samples_cleared_check CHECK (samples_cleared),
    CONSTRAINT print_template_publications_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT print_template_publications_company_id_template_id_trial_id_key UNIQUE (company_id, template_id, trial_id),
    CONSTRAINT print_template_publications_pkey PRIMARY KEY (id)
);

CREATE TABLE public.print_template_revisions (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    template_id uuid NOT NULL,
    revision integer NOT NULL,
    format text NOT NULL,
    structure_json text NOT NULL,
    created_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    file_id uuid NOT NULL,
    CONSTRAINT print_template_revisions_format_check CHECK ((format = ANY (ARRAY['docx'::text, 'xlsx'::text]))),
    CONSTRAINT print_template_revisions_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT print_template_revisions_company_id_template_id_revision_key UNIQUE (company_id, template_id, revision),
    CONSTRAINT print_template_revisions_pkey PRIMARY KEY (id),
    CONSTRAINT print_template_revisions_company_id_file_id_fkey FOREIGN KEY (company_id, file_id) REFERENCES public.stored_files(company_id, id)
);

CREATE VIEW public.print_template_revisions_read AS
 SELECT b.id,
    b.company_id,
    b.template_id,
    b.revision,
    b.format,
    b.structure_json,
    b.created_by,
    b.created_at,
    b.file_id,
    f.name AS filename,
    f.size,
    f.sha256
   FROM (public.print_template_revisions b
     JOIN public.stored_files f ON (((f.company_id = b.company_id) AND (f.id = b.file_id))));

CREATE TABLE public.print_template_trial_files (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    trial_id uuid NOT NULL,
    scenario text NOT NULL,
    format text NOT NULL,
    file_id uuid NOT NULL,
    CONSTRAINT print_template_trial_files_format_check CHECK ((format = ANY (ARRAY['docx'::text, 'xlsx'::text, 'pdf'::text]))),
    CONSTRAINT print_template_trial_files_scenario_check CHECK ((scenario = ANY (ARRAY['single'::text, 'multiple'::text, 'long'::text]))),
    CONSTRAINT print_template_trial_files_company_id_trial_id_scenario_for_key UNIQUE (company_id, trial_id, scenario, format),
    CONSTRAINT print_template_trial_files_pkey PRIMARY KEY (id),
    CONSTRAINT print_template_trial_files_company_id_file_id_fkey FOREIGN KEY (company_id, file_id) REFERENCES public.stored_files(company_id, id)
);

CREATE VIEW public.print_template_trial_files_read AS
 SELECT b.id,
    b.company_id,
    b.trial_id,
    b.scenario,
    b.format,
    b.file_id,
    f.size,
    f.sha256
   FROM (public.print_template_trial_files b
     JOIN public.stored_files f ON (((f.company_id = b.company_id) AND (f.id = b.file_id))));

CREATE TABLE public.print_template_trials (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    template_id uuid NOT NULL,
    revision_id uuid NOT NULL,
    mapping_id uuid NOT NULL,
    source_hash text NOT NULL,
    engine text NOT NULL,
    converter text NOT NULL,
    status text NOT NULL,
    error text DEFAULT ''::text NOT NULL,
    deadline timestamp with time zone NOT NULL,
    created_at timestamp with time zone DEFAULT clock_timestamp() NOT NULL,
    finished_at timestamp with time zone,
    created_by uuid NOT NULL,
    CONSTRAINT print_template_trials_status_check CHECK ((status = ANY (ARRAY['running'::text, 'ready'::text, 'failed'::text]))),
    CONSTRAINT print_template_trials_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT print_template_trials_pkey PRIMARY KEY (id),
    CONSTRAINT print_template_trials_company_id_mapping_id_fkey FOREIGN KEY (company_id, mapping_id) REFERENCES public.print_template_mappings(company_id, id),
    CONSTRAINT print_template_trials_company_id_revision_id_fkey FOREIGN KEY (company_id, revision_id) REFERENCES public.print_template_revisions(company_id, id)
);

CREATE TABLE public.print_templates (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    name text NOT NULL,
    kind text NOT NULL,
    version bigint DEFAULT 1 NOT NULL,
    current_revision integer NOT NULL,
    state text DEFAULT 'uploaded'::text NOT NULL,
    job_id uuid,
    created_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    published_id uuid,
    deleted_at timestamp with time zone,
    CONSTRAINT print_templates_kind_check CHECK ((kind = ANY (ARRAY['quotation'::text, 'shipment'::text, 'contract'::text]))),
    CONSTRAINT print_templates_state_check CHECK ((state = ANY (ARRAY['uploaded'::text, 'analyzing'::text, 'needs_review'::text, 'reviewed'::text, 'failed'::text]))),
    CONSTRAINT print_templates_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT print_templates_pkey PRIMARY KEY (id),
    CONSTRAINT print_templates_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id),
    CONSTRAINT print_templates_company_id_job_id_fkey FOREIGN KEY (company_id, job_id) REFERENCES public.print_template_analysis_jobs(company_id, id),
    CONSTRAINT print_templates_company_id_published_id_fkey FOREIGN KEY (company_id, published_id) REFERENCES public.print_template_publications(company_id, id)
);

CREATE TABLE public.product_alias_submissions (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    product_id uuid,
    term text NOT NULL,
    source text NOT NULL,
    status text DEFAULT 'pending'::text NOT NULL,
    submitted_by uuid NOT NULL,
    reviewed_by uuid,
    reason text DEFAULT ''::text NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    reviewed_at timestamp with time zone,
    version bigint DEFAULT 1 NOT NULL,
    CONSTRAINT product_alias_submissions_status_check CHECK ((status = ANY (ARRAY['pending'::text, 'approved'::text, 'rejected'::text]))),
    CONSTRAINT product_alias_submissions_pkey PRIMARY KEY (id),
    CONSTRAINT product_alias_submissions_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id)
);

CREATE TABLE public.product_aliases (
    company_id uuid NOT NULL,
    product_id uuid NOT NULL,
    alias text NOT NULL,
    active boolean DEFAULT true NOT NULL,
    reviewed_by uuid,
    reviewed_at timestamp with time zone,
    CONSTRAINT product_aliases_pkey PRIMARY KEY (product_id, alias)
);

CREATE TABLE public.product_brands (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    name character varying(360) NOT NULL,
    active boolean DEFAULT true NOT NULL,
    is_default boolean DEFAULT false NOT NULL,
    version bigint DEFAULT 1 NOT NULL,
    CONSTRAINT product_brands_check CHECK (((NOT is_default) OR active)),
    CONSTRAINT product_brands_name_check CHECK ((length(TRIM(BOTH FROM name)) > 0)),
    CONSTRAINT product_brands_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT product_brands_pkey PRIMARY KEY (id),
    CONSTRAINT product_brands_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id)
);

CREATE TABLE public.product_categories (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    parent_id uuid,
    name text NOT NULL,
    active boolean DEFAULT true NOT NULL,
    version bigint DEFAULT 1 NOT NULL,
    CONSTRAINT product_categories_check CHECK ((parent_id IS DISTINCT FROM id)),
    CONSTRAINT product_categories_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT product_categories_company_id_parent_id_name_key UNIQUE NULLS NOT DISTINCT (company_id, parent_id, name),
    CONSTRAINT product_categories_pkey PRIMARY KEY (id),
    CONSTRAINT product_categories_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id),
    CONSTRAINT product_categories_company_id_parent_id_fkey FOREIGN KEY (company_id, parent_id) REFERENCES public.product_categories(company_id, id)
);

CREATE TABLE public.product_images (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    product_id uuid NOT NULL,
    caption text NOT NULL,
    is_cover boolean DEFAULT false NOT NULL,
    sort_order integer DEFAULT 0 NOT NULL,
    active boolean DEFAULT true NOT NULL,
    created_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    file_id uuid NOT NULL,
    is_shared boolean DEFAULT true NOT NULL,
    CONSTRAINT product_image_cover_scope CHECK (((NOT is_cover) OR is_shared)),
    CONSTRAINT product_image_owner_key UNIQUE (company_id, product_id, id),
    CONSTRAINT product_images_pkey PRIMARY KEY (id),
    CONSTRAINT product_images_company_id_file_id_fkey FOREIGN KEY (company_id, file_id) REFERENCES public.stored_files(company_id, id)
);

CREATE VIEW public.product_images_read AS
 SELECT b.id,
    b.company_id,
    b.product_id,
    b.caption,
    b.is_cover,
    b.sort_order,
    b.active,
    b.created_by,
    b.created_at,
    b.file_id,
    f.id AS file_key,
    f.content_type,
    f.size,
    f.sha256,
    b.is_shared
   FROM (public.product_images b
     JOIN public.stored_files f ON (((f.company_id = b.company_id) AND (f.id = b.file_id))));

CREATE TABLE public.product_parameter_definitions (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    category_id uuid NOT NULL,
    key text NOT NULL,
    label text NOT NULL,
    kind text NOT NULL,
    unit text DEFAULT ''::text NOT NULL,
    required boolean DEFAULT false NOT NULL,
    sort_order integer DEFAULT 0 NOT NULL,
    active boolean DEFAULT true NOT NULL,
    version bigint DEFAULT 1 NOT NULL,
    CONSTRAINT product_parameter_definitions_kind_check CHECK ((kind = ANY (ARRAY['Number'::text, 'Text'::text, 'Boolean'::text]))),
    CONSTRAINT product_parameter_definitions_company_id_category_id_key_key UNIQUE (company_id, category_id, key),
    CONSTRAINT product_parameter_definitions_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT product_parameter_definitions_pkey PRIMARY KEY (id),
    CONSTRAINT product_parameter_definitions_company_id_category_id_fkey FOREIGN KEY (company_id, category_id) REFERENCES public.product_categories(company_id, id),
    CONSTRAINT product_parameter_definitions_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id)
);

CREATE TABLE public.product_parameter_values (
    company_id uuid NOT NULL,
    product_id uuid NOT NULL,
    definition_id uuid NOT NULL,
    number_value numeric(28,10),
    text_value text,
    bool_value boolean,
    CONSTRAINT product_parameter_values_check CHECK ((num_nonnulls(number_value, text_value, bool_value) <= 1)),
    CONSTRAINT product_parameter_values_pkey PRIMARY KEY (product_id, definition_id),
    CONSTRAINT product_parameter_values_company_id_definition_id_fkey FOREIGN KEY (company_id, definition_id) REFERENCES public.product_parameter_definitions(company_id, id)
);

CREATE TABLE public.product_specifications (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    product_id uuid NOT NULL,
    code text NOT NULL,
    name text NOT NULL,
    active boolean DEFAULT true NOT NULL,
    is_default boolean DEFAULT false NOT NULL,
    version bigint DEFAULT 1 NOT NULL,
    values_json jsonb NOT NULL,
    removed_at timestamp with time zone,
    price_version bigint DEFAULT 0 NOT NULL,
    image_id uuid,
    brand_id uuid,
    CONSTRAINT product_specifications_values_json_check CHECK ((jsonb_typeof(values_json) = 'array'::text)),
    CONSTRAINT removed_specification_not_default CHECK (((removed_at IS NULL) OR ((NOT is_default) AND (NOT active)))),
    CONSTRAINT product_specifications_company_id_code_key UNIQUE (company_id, code),
    CONSTRAINT product_specifications_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT product_specifications_pkey PRIMARY KEY (id),
    CONSTRAINT product_specifications_product_key UNIQUE (company_id, product_id, id),
    CONSTRAINT product_specifications_company_id_brand_id_fkey FOREIGN KEY (company_id, brand_id) REFERENCES public.product_brands(company_id, id),
    CONSTRAINT specification_image_owner_fk FOREIGN KEY (company_id, product_id, image_id) REFERENCES public.product_images(company_id, product_id, id)
);

CREATE TABLE public.products (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    category_id uuid NOT NULL,
    code text NOT NULL,
    name text NOT NULL,
    unit text NOT NULL,
    description text DEFAULT ''::text NOT NULL,
    active boolean DEFAULT true NOT NULL,
    fulfillment_blocked boolean DEFAULT false NOT NULL,
    version bigint DEFAULT 1 NOT NULL,
    created_by uuid NOT NULL,
    updated_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    updated_at timestamp with time zone DEFAULT now() NOT NULL,
    tags text[] DEFAULT '{}'::text[] NOT NULL,
    brand_id uuid,
    kind text DEFAULT 'goods'::text NOT NULL,
    CONSTRAINT product_tags_count CHECK (((cardinality(tags) <= 12) AND (array_position(tags, NULL::text) IS NULL))),
    CONSTRAINT products_code_check CHECK ((code = upper(code))),
    CONSTRAINT products_kind_check CHECK ((kind = ANY (ARRAY['goods'::text, 'service'::text]))),
    CONSTRAINT products_company_id_code_key UNIQUE (company_id, code),
    CONSTRAINT products_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT products_pkey PRIMARY KEY (id),
    CONSTRAINT products_company_id_brand_id_fkey FOREIGN KEY (company_id, brand_id) REFERENCES public.product_brands(company_id, id),
    CONSTRAINT products_company_id_category_id_fkey FOREIGN KEY (company_id, category_id) REFERENCES public.product_categories(company_id, id),
    CONSTRAINT products_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id)
);

CREATE TABLE public.quotation_items (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    version_id uuid NOT NULL,
    source_line_id uuid,
    "position" integer NOT NULL,
    product_id uuid NOT NULL,
    product_code text NOT NULL,
    product_name text NOT NULL,
    unit text NOT NULL,
    parameter_snapshot jsonb NOT NULL,
    quantity numeric(20,2) NOT NULL,
    delivery_date date,
    unit_price numeric(18,6) NOT NULL,
    discount_percent numeric(5,2) NOT NULL,
    tax_rate numeric(5,2) NOT NULL,
    original_net numeric(24,2) NOT NULL,
    original_tax numeric(24,2) NOT NULL,
    original_gross numeric(24,2) NOT NULL,
    allocated_discount numeric(24,2) NOT NULL,
    net numeric(24,2) NOT NULL,
    tax numeric(24,2) NOT NULL,
    gross numeric(24,2) NOT NULL,
    price_revision bigint NOT NULL,
    tier_minimum numeric(20,2) NOT NULL,
    price_source text NOT NULL,
    specification_json jsonb DEFAULT '{}'::jsonb NOT NULL,
    group_name character varying(80) DEFAULT ''::character varying NOT NULL,
    brand character varying(360) DEFAULT ''::character varying NOT NULL,
    manufacturer character varying(200) DEFAULT ''::character varying NOT NULL,
    kind text DEFAULT 'goods'::text NOT NULL,
    description text DEFAULT ''::text NOT NULL,
    gross_unit_price numeric(18,6),
    CONSTRAINT quotation_items_check CHECK (((gross = (net + tax)) AND (gross >= (0)::numeric))),
    CONSTRAINT quotation_items_gross_unit_price_check CHECK ((gross_unit_price >= (0)::numeric)),
    CONSTRAINT quotation_items_kind_check CHECK ((kind = ANY (ARRAY['goods'::text, 'service'::text]))),
    CONSTRAINT quotation_items_quantity_check CHECK ((quantity > (0)::numeric)),
    CONSTRAINT quotation_items_company_id_version_id_id_key UNIQUE (company_id, version_id, id),
    CONSTRAINT quotation_items_pkey PRIMARY KEY (version_id, id),
    CONSTRAINT quotation_items_version_id_position_key UNIQUE (version_id, "position"),
    CONSTRAINT quotation_items_company_id_product_id_fkey FOREIGN KEY (company_id, product_id) REFERENCES public.products(company_id, id)
);

CREATE TABLE public.quotation_versions (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    quotation_id uuid NOT NULL,
    revision integer NOT NULL,
    status text DEFAULT 'draft'::text NOT NULL,
    quote_date date NOT NULL,
    valid_until date NOT NULL,
    currency text DEFAULT 'CNY'::text NOT NULL,
    customer_code text NOT NULL,
    customer_name text NOT NULL,
    recipient text DEFAULT ''::text NOT NULL,
    phone text DEFAULT ''::text NOT NULL,
    shipping_address text DEFAULT ''::text NOT NULL,
    terms text DEFAULT ''::text NOT NULL,
    discount_reason text DEFAULT ''::text NOT NULL,
    negotiated_gross numeric(24,2),
    original_gross numeric(24,2) NOT NULL,
    net numeric(24,2) NOT NULL,
    tax numeric(24,2) NOT NULL,
    gross numeric(24,2) NOT NULL,
    needs_review boolean NOT NULL,
    reviewed_by uuid,
    review_note text,
    issued_at timestamp with time zone,
    accepted_at timestamp with time zone,
    acceptance_note text,
    contact_id uuid,
    contact_name character varying(80) DEFAULT ''::character varying NOT NULL,
    contact_phone character varying(50) DEFAULT ''::character varying NOT NULL,
    contact_email character varying(160) DEFAULT ''::character varying NOT NULL,
    billing_snapshot jsonb,
    title text DEFAULT ''::text NOT NULL,
    price_basis text DEFAULT 'exclusive'::text NOT NULL,
    handler_name text DEFAULT ''::text NOT NULL,
    handler_phone text DEFAULT ''::text NOT NULL,
    handler_email text DEFAULT ''::text NOT NULL,
    CONSTRAINT quotation_versions_check CHECK ((valid_until >= quote_date)),
    CONSTRAINT quotation_versions_check1 CHECK (((gross = (net + tax)) AND (gross > (0)::numeric))),
    CONSTRAINT quotation_versions_currency_check CHECK ((currency = 'CNY'::text)),
    CONSTRAINT quotation_versions_price_basis_check CHECK ((price_basis = ANY (ARRAY['inclusive'::text, 'exclusive'::text]))),
    CONSTRAINT quotation_versions_status_check CHECK ((status = ANY (ARRAY['draft'::text, 'issued'::text, 'accepted'::text, 'declined'::text, 'void'::text]))),
    CONSTRAINT quotation_versions_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT quotation_versions_company_id_quotation_id_id_key UNIQUE (company_id, quotation_id, id),
    CONSTRAINT quotation_versions_pkey PRIMARY KEY (id),
    CONSTRAINT quotation_versions_quotation_id_revision_key UNIQUE (quotation_id, revision)
);

CREATE TABLE public.quotations (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    owner_id uuid NOT NULL,
    customer_id uuid NOT NULL,
    number text NOT NULL,
    numbering_date date NOT NULL,
    current_revision integer DEFAULT 1 NOT NULL,
    deleted_order_id uuid,
    version bigint DEFAULT 1 NOT NULL,
    created_by uuid NOT NULL,
    updated_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    updated_at timestamp with time zone DEFAULT now() NOT NULL,
    deleted_at timestamp with time zone,
    CONSTRAINT quotations_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT quotations_company_id_number_key UNIQUE (company_id, number),
    CONSTRAINT quotations_pkey PRIMARY KEY (id),
    CONSTRAINT quotations_company_id_customer_id_fkey FOREIGN KEY (company_id, customer_id) REFERENCES public.customers(company_id, id),
    CONSTRAINT quotations_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id)
);

CREATE TABLE public.restore_drills (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    backup_id uuid NOT NULL,
    created_by uuid NOT NULL,
    state text NOT NULL,
    result text DEFAULT ''::text NOT NULL,
    error_code text DEFAULT ''::text NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    completed_at timestamp with time zone,
    CONSTRAINT restore_drills_state_check CHECK ((state = ANY (ARRAY['running'::text, 'verified'::text, 'failed'::text]))),
    CONSTRAINT restore_drills_pkey PRIMARY KEY (id),
    CONSTRAINT restore_drills_backup_id_fkey FOREIGN KEY (backup_id) REFERENCES public.backup_sets(id)
);

CREATE TABLE public.role_grants (
    company_id uuid NOT NULL,
    role_id uuid NOT NULL,
    permission text NOT NULL,
    scope text NOT NULL,
    CONSTRAINT role_grants_scope_check CHECK ((scope = ANY (ARRAY['Owner'::text, 'Business'::text, 'Delivery'::text, 'All'::text]))),
    CONSTRAINT role_grants_pkey PRIMARY KEY (role_id, permission),
    CONSTRAINT role_grants_permission_fkey FOREIGN KEY (permission) REFERENCES public.permissions(code)
);

CREATE TABLE public.roles (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    name text NOT NULL,
    version bigint DEFAULT 1 NOT NULL,
    deleted_at timestamp with time zone,
    CONSTRAINT roles_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT roles_company_id_name_key UNIQUE (company_id, name),
    CONSTRAINT roles_pkey PRIMARY KEY (id),
    CONSTRAINT roles_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id)
);

CREATE TABLE public.sales_commands (
    actor_id uuid NOT NULL,
    action text NOT NULL,
    key uuid NOT NULL,
    hash text NOT NULL,
    result uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT sales_commands_pkey PRIMARY KEY (actor_id, action, key)
);

CREATE TABLE public.shipment_corrections (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    shipment_id uuid NOT NULL,
    reason text NOT NULL,
    created_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT shipment_corrections_company_id_id_shipment_id_key UNIQUE (company_id, id, shipment_id),
    CONSTRAINT shipment_corrections_pkey PRIMARY KEY (id),
    CONSTRAINT shipment_corrections_company_id_shipment_id_fkey FOREIGN KEY (company_id, shipment_id) REFERENCES public.shipments(company_id, id)
);

CREATE TABLE public.shipment_item_serials (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    shipment_item_id uuid NOT NULL,
    "position" integer NOT NULL,
    serial text NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT shipment_item_serials_position_check CHECK (("position" >= 1)),
    CONSTRAINT shipment_item_serials_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT shipment_item_serials_company_id_shipment_item_id_position_key UNIQUE (company_id, shipment_item_id, "position"),
    CONSTRAINT shipment_item_serials_pkey PRIMARY KEY (id),
    CONSTRAINT shipment_item_serials_shipment_item_id_fkey FOREIGN KEY (shipment_item_id) REFERENCES public.shipment_items(id) ON DELETE CASCADE
);

CREATE TABLE public.shipment_receipt_files (
    company_id uuid NOT NULL,
    shipment_id uuid NOT NULL,
    file_id uuid NOT NULL,
    linked_by uuid NOT NULL,
    linked_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT shipment_receipt_files_pkey PRIMARY KEY (company_id, shipment_id, file_id),
    CONSTRAINT shipment_receipt_files_company_id_shipment_id_file_id_fkey FOREIGN KEY (company_id, shipment_id, file_id) REFERENCES public.document_attachments(company_id, shipment_id, id)
);

CREATE TABLE public.shipment_returns (
    company_id uuid NOT NULL,
    record_id uuid NOT NULL,
    shipment_id uuid NOT NULL,
    shipment_item_id uuid NOT NULL,
    quantity numeric(18,0) NOT NULL,
    returned_date date NOT NULL,
    CONSTRAINT shipment_returns_quantity_check CHECK ((quantity > (0)::numeric)),
    CONSTRAINT shipment_returns_pkey PRIMARY KEY (record_id, shipment_item_id),
    CONSTRAINT shipment_returns_company_id_record_id_fkey FOREIGN KEY (company_id, record_id) REFERENCES public.fulfillment_records(company_id, id),
    CONSTRAINT shipment_returns_company_id_shipment_id_fkey FOREIGN KEY (company_id, shipment_id) REFERENCES public.shipments(company_id, id),
    CONSTRAINT shipment_returns_company_id_shipment_id_shipment_item_id_fkey FOREIGN KEY (company_id, shipment_id, shipment_item_id) REFERENCES public.shipment_items(company_id, shipment_id, id)
);

CREATE VIEW public.shipment_source_orders AS
 SELECT DISTINCT company_id,
    shipment_id,
    order_id
   FROM public.shipment_items
  WHERE (order_id IS NOT NULL);

CREATE TABLE public.signing_parties (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    version bigint DEFAULT 1 NOT NULL,
    label text NOT NULL,
    active boolean DEFAULT true NOT NULL,
    is_default boolean DEFAULT false NOT NULL,
    profile jsonb NOT NULL,
    updated_by uuid NOT NULL,
    updated_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT signing_parties_check CHECK (((NOT is_default) OR active)),
    CONSTRAINT signing_parties_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT signing_parties_pkey PRIMARY KEY (id),
    CONSTRAINT signing_parties_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id)
);

CREATE TABLE public.sku_price_versions (
    company_id uuid NOT NULL,
    product_id uuid NOT NULL,
    specification_id uuid NOT NULL,
    revision bigint NOT NULL,
    tiers_json jsonb NOT NULL,
    created_by uuid NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT sku_price_versions_revision_check CHECK ((revision > 0)),
    CONSTRAINT sku_price_versions_tiers_json_check CHECK ((jsonb_typeof(tiers_json) = 'array'::text)),
    CONSTRAINT sku_price_versions_pkey PRIMARY KEY (specification_id, revision),
    CONSTRAINT sku_price_versions_company_id_product_id_fkey FOREIGN KEY (company_id, product_id) REFERENCES public.products(company_id, id),
    CONSTRAINT sku_price_versions_company_id_specification_id_fkey FOREIGN KEY (company_id, specification_id) REFERENCES public.product_specifications(company_id, id)
);

CREATE TABLE public.system_settings (
    company_id uuid NOT NULL,
    key text NOT NULL,
    schema_version integer DEFAULT 1 NOT NULL,
    payload jsonb NOT NULL,
    revision bigint DEFAULT 1 NOT NULL,
    updated_by uuid NOT NULL,
    updated_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT system_settings_key_check CHECK ((key = ANY (ARRAY['display.branding'::text, 'display.business_numbers'::text, 'display.language'::text, 'processing.resources'::text]))),
    CONSTRAINT system_settings_pkey PRIMARY KEY (company_id, key),
    CONSTRAINT system_settings_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id)
);

CREATE TABLE public.template_defaults (
    company_id uuid NOT NULL,
    kind text NOT NULL,
    language text NOT NULL,
    publication_id uuid NOT NULL,
    revision bigint DEFAULT 1 NOT NULL,
    updated_by uuid NOT NULL,
    updated_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT template_defaults_kind_check CHECK ((kind = ANY (ARRAY['quotation'::text, 'shipment'::text, 'contract'::text]))),
    CONSTRAINT template_defaults_language_check CHECK ((language = ANY (ARRAY['zh-CN'::text, 'en-US'::text]))),
    CONSTRAINT template_defaults_pkey PRIMARY KEY (company_id, kind, language),
    CONSTRAINT template_defaults_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id),
    CONSTRAINT template_defaults_company_id_publication_id_fkey FOREIGN KEY (company_id, publication_id) REFERENCES public.print_template_publications(company_id, id)
);

CREATE TABLE public.template_patch_proposals (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    conversation_id uuid NOT NULL,
    turn_id uuid NOT NULL,
    template_id uuid NOT NULL,
    patch_json text NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    applied_at timestamp with time zone,
    CONSTRAINT template_patch_proposals_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT template_patch_proposals_pkey PRIMARY KEY (id),
    CONSTRAINT template_patch_proposals_company_id_conversation_id_fkey FOREIGN KEY (company_id, conversation_id) REFERENCES public.agent_conversations(company_id, id),
    CONSTRAINT template_patch_proposals_company_id_template_id_fkey FOREIGN KEY (company_id, template_id) REFERENCES public.print_templates(company_id, id),
    CONSTRAINT template_patch_proposals_company_id_turn_id_fkey FOREIGN KEY (company_id, turn_id) REFERENCES public.agent_turns(company_id, id)
);

CREATE TABLE public.user_collaboration_profile_jobs (
    company_id uuid NOT NULL,
    user_id uuid NOT NULL,
    turn_id uuid NOT NULL,
    generation bigint NOT NULL,
    observed_number bigint NOT NULL,
    attempts integer DEFAULT 0 NOT NULL,
    next_attempt_at timestamp with time zone DEFAULT clock_timestamp() NOT NULL,
    CONSTRAINT user_collaboration_profile_jobs_pkey PRIMARY KEY (turn_id),
    CONSTRAINT user_collaboration_profile_jobs_company_id_turn_id_fkey FOREIGN KEY (company_id, turn_id) REFERENCES public.agent_turns(company_id, id)
);

CREATE TABLE public.user_collaboration_profiles (
    company_id uuid NOT NULL,
    user_id uuid NOT NULL,
    enabled boolean DEFAULT true NOT NULL,
    summary text DEFAULT ''::text NOT NULL,
    profile_json jsonb DEFAULT '{}'::jsonb NOT NULL,
    revision bigint DEFAULT 1 NOT NULL,
    generation bigint DEFAULT 1 NOT NULL,
    learning_since timestamp with time zone DEFAULT '-infinity'::timestamp with time zone NOT NULL,
    observed_turn_count bigint DEFAULT 0 NOT NULL,
    generated_by_model text DEFAULT ''::text NOT NULL,
    generated_at timestamp with time zone,
    memory_enabled boolean DEFAULT true NOT NULL,
    learn_memory boolean DEFAULT true NOT NULL,
    recall_history boolean DEFAULT true NOT NULL,
    CONSTRAINT user_collaboration_profiles_observed_turn_count_check CHECK ((observed_turn_count >= 0)),
    CONSTRAINT user_collaboration_profiles_profile_json_check CHECK ((jsonb_typeof(profile_json) = 'object'::text)),
    CONSTRAINT user_collaboration_profiles_summary_check CHECK ((length(summary) <= 1200)),
    CONSTRAINT user_collaboration_profiles_pkey PRIMARY KEY (company_id, user_id)
);

CREATE TABLE public.user_interface_preferences (
    company_id uuid NOT NULL,
    user_id uuid NOT NULL,
    language_override text,
    revision bigint DEFAULT 1 NOT NULL,
    updated_at timestamp with time zone DEFAULT now() NOT NULL,
    CONSTRAINT user_interface_preferences_language_override_check CHECK ((language_override = ANY (ARRAY['zh-CN'::text, 'en-US'::text]))),
    CONSTRAINT user_interface_preferences_pkey PRIMARY KEY (company_id, user_id)
);

CREATE TABLE public.user_roles (
    company_id uuid NOT NULL,
    user_id uuid NOT NULL,
    role_id uuid NOT NULL,
    CONSTRAINT user_roles_pkey PRIMARY KEY (user_id, role_id),
    CONSTRAINT user_roles_company_id_role_id_fkey FOREIGN KEY (company_id, role_id) REFERENCES public.roles(company_id, id)
);

CREATE TABLE public.users (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    login text NOT NULL,
    name text NOT NULL,
    password_hash text NOT NULL,
    active boolean DEFAULT true NOT NULL,
    version bigint DEFAULT 1 NOT NULL,
    failures integer DEFAULT 0 NOT NULL,
    locked_until timestamp with time zone,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    updated_at timestamp with time zone DEFAULT now() NOT NULL,
    deleted_at timestamp with time zone,
    customer_id uuid,
    daily_token_budget bigint DEFAULT 40000000 NOT NULL,
    quota_reset_at timestamp with time zone,
    phone text DEFAULT ''::text NOT NULL,
    email text DEFAULT ''::text NOT NULL,
    security_version bigint DEFAULT 1 NOT NULL,
    CONSTRAINT deleted_user_inactive CHECK (((deleted_at IS NULL) OR (NOT active))),
    CONSTRAINT users_daily_token_budget_check CHECK ((daily_token_budget >= 0)),
    CONSTRAINT users_login_check CHECK ((login = lower(login))),
    CONSTRAINT users_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT users_login_key UNIQUE (login),
    CONSTRAINT users_pkey PRIMARY KEY (id),
    CONSTRAINT user_customer_fk FOREIGN KEY (company_id, customer_id) REFERENCES public.customers(company_id, id),
    CONSTRAINT users_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id)
);

CREATE TABLE public.weixin_bindings (
    id uuid NOT NULL,
    user_id uuid NOT NULL,
    conversation_id uuid NOT NULL,
    peer text NOT NULL,
    bot text NOT NULL,
    generation uuid NOT NULL,
    credential text NOT NULL,
    endpoint text NOT NULL,
    site text NOT NULL,
    cursor text DEFAULT ''::text NOT NULL,
    reply_context text DEFAULT ''::text NOT NULL,
    state text NOT NULL,
    challenge text NOT NULL,
    deadline timestamp with time zone NOT NULL,
    attempts integer DEFAULT 0 NOT NULL,
    notifications_enabled boolean DEFAULT false NOT NULL,
    last_notification_at bigint DEFAULT 0 NOT NULL,
    CONSTRAINT weixin_bindings_state_check CHECK ((state = ANY (ARRAY['pairing'::text, 'active'::text, 'offline'::text]))),
    CONSTRAINT weixin_bindings_conversation_id_key UNIQUE (conversation_id),
    CONSTRAINT weixin_bindings_peer_key UNIQUE (peer),
    CONSTRAINT weixin_bindings_pkey PRIMARY KEY (id),
    CONSTRAINT weixin_bindings_user_id_key UNIQUE (user_id),
    CONSTRAINT weixin_bindings_conversation_id_fkey FOREIGN KEY (conversation_id) REFERENCES public.agent_conversations(id) ON DELETE CASCADE,
    CONSTRAINT weixin_bindings_user_id_fkey FOREIGN KEY (user_id) REFERENCES public.users(id) ON DELETE CASCADE
);

CREATE TABLE public.weixin_media_chunks (
    message_id uuid NOT NULL,
    upload_id uuid NOT NULL,
    part integer NOT NULL,
    data bytea NOT NULL,
    CONSTRAINT weixin_media_chunks_pkey PRIMARY KEY (message_id, upload_id, part)
);

CREATE TABLE public.weixin_messages (
    id uuid NOT NULL,
    binding_id uuid NOT NULL,
    external_id text NOT NULL,
    payload text NOT NULL,
    phase text NOT NULL,
    retry_after timestamp with time zone DEFAULT '-infinity'::timestamp with time zone NOT NULL,
    sequence bigint GENERATED ALWAYS AS IDENTITY (
    SEQUENCE NAME public.weixin_messages_sequence_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
) NOT NULL,
    proposal_id uuid,
    completed_at timestamp with time zone,
    failures integer DEFAULT 0 NOT NULL,
    failure text DEFAULT ''::text NOT NULL,
    received_at timestamp with time zone DEFAULT clock_timestamp(),
    web_confirmation_only boolean DEFAULT false NOT NULL,
    CONSTRAINT weixin_messages_phase_check CHECK ((phase = ANY (ARRAY['media'::text, 'notice'::text, 'input'::text, 'welcome'::text, 'answer'::text, 'receipt'::text, 'outputs'::text, 'file'::text, 'notification'::text, 'notification_sending'::text, 'done'::text, 'failed'::text]))),
    CONSTRAINT weixin_messages_binding_id_external_id_key UNIQUE (binding_id, external_id),
    CONSTRAINT weixin_messages_pkey PRIMARY KEY (id),
    CONSTRAINT weixin_messages_binding_id_fkey FOREIGN KEY (binding_id) REFERENCES public.weixin_bindings(id) ON DELETE CASCADE
);

CREATE TABLE public.weixin_seen (
    binding_id uuid NOT NULL,
    external_id text NOT NULL,
    CONSTRAINT weixin_seen_pkey PRIMARY KEY (binding_id, external_id),
    CONSTRAINT weixin_seen_binding_id_fkey FOREIGN KEY (binding_id) REFERENCES public.weixin_bindings(id) ON DELETE CASCADE
);

CREATE TABLE public.work_items (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    quotation_id uuid,
    order_id uuid,
    contract_id uuid,
    kind text GENERATED ALWAYS AS (
CASE
    WHEN (quotation_id IS NOT NULL) THEN 'quotation'::text
    WHEN (order_id IS NOT NULL) THEN 'order'::text
    ELSE 'contract'::text
END) STORED,
    document_id uuid GENERATED ALWAYS AS (COALESCE(quotation_id, order_id, contract_id)) STORED,
    assignee_id uuid NOT NULL,
    created_by uuid NOT NULL,
    title text NOT NULL,
    due_date date,
    status text DEFAULT 'open'::text NOT NULL,
    result text DEFAULT ''::text NOT NULL,
    version bigint DEFAULT 1 NOT NULL,
    created_at timestamp with time zone DEFAULT now() NOT NULL,
    updated_at timestamp with time zone DEFAULT now() NOT NULL,
    ended_at timestamp with time zone,
    ended_by uuid,
    CONSTRAINT work_items_check CHECK ((num_nonnulls(quotation_id, order_id, contract_id) = 1)),
    CONSTRAINT work_items_check1 CHECK ((((status = 'open'::text) AND (ended_at IS NULL) AND (ended_by IS NULL) AND (result = ''::text)) OR ((status <> 'open'::text) AND (ended_at IS NOT NULL) AND (ended_by IS NOT NULL) AND (length(TRIM(BOTH FROM result)) > 0)))),
    CONSTRAINT work_items_result_check CHECK ((length(result) <= 1000)),
    CONSTRAINT work_items_status_check CHECK ((status = ANY (ARRAY['open'::text, 'completed'::text, 'cancelled'::text]))),
    CONSTRAINT work_items_title_check CHECK (((length(TRIM(BOTH FROM title)) >= 1) AND (length(TRIM(BOTH FROM title)) <= 100))),
    CONSTRAINT work_items_company_id_id_key UNIQUE (company_id, id),
    CONSTRAINT work_items_pkey PRIMARY KEY (id),
    CONSTRAINT work_items_company_id_assignee_id_fkey FOREIGN KEY (company_id, assignee_id) REFERENCES public.users(company_id, id),
    CONSTRAINT work_items_company_id_contract_id_fkey FOREIGN KEY (company_id, contract_id) REFERENCES public.contracts(company_id, id),
    CONSTRAINT work_items_company_id_created_by_fkey FOREIGN KEY (company_id, created_by) REFERENCES public.users(company_id, id),
    CONSTRAINT work_items_company_id_ended_by_fkey FOREIGN KEY (company_id, ended_by) REFERENCES public.users(company_id, id),
    CONSTRAINT work_items_company_id_order_id_fkey FOREIGN KEY (company_id, order_id) REFERENCES public.orders(company_id, id),
    CONSTRAINT work_items_company_id_quotation_id_fkey FOREIGN KEY (company_id, quotation_id) REFERENCES public.quotations(company_id, id)
);

CREATE INDEX agent_access_uploads_expiry ON public.agent_access_uploads USING btree (expires_at);

CREATE INDEX agent_access_uploads_file ON public.agent_access_uploads USING btree (file_id);

CREATE INDEX agent_artifact_files_conversation ON public.agent_artifact_files USING btree (company_id, conversation_id, created_at DESC);

CREATE INDEX agent_artifact_files_file ON public.agent_artifact_files USING btree (file_id);

CREATE INDEX agent_artifacts_conversation ON public.agent_artifacts USING btree (company_id, conversation_id, created_at DESC);

CREATE UNIQUE INDEX agent_company_memory_unique ON public.agent_memories USING btree (company_id, lower(content)) WHERE ((pending = ''::text) AND (user_id IS NULL));

CREATE INDEX agent_conversations_closed ON public.agent_conversations USING btree (id) WHERE closed;

CREATE INDEX agent_conversations_owner ON public.agent_conversations USING btree (company_id, owner_id, created_at DESC);

CREATE INDEX agent_conversations_personal_activity ON public.agent_conversations USING btree (company_id, owner_id, archived, last_activity_at DESC, id) WHERE ((kind = 'private'::text) AND (NOT closed));

CREATE INDEX agent_conversations_template ON public.agent_conversations USING btree (company_id, template_id, last_activity_at DESC) WHERE (template_id IS NOT NULL);

CREATE UNIQUE INDEX agent_group_sequence ON public.agent_turns USING btree (company_id, conversation_id, sequence) WHERE (sequence > 0);

CREATE INDEX agent_memories_owner ON public.agent_memories USING btree (company_id, user_id, updated_at DESC);

CREATE INDEX agent_memories_source ON public.agent_memories USING btree (company_id, source_turn_id) WHERE (source_turn_id IS NOT NULL);

CREATE INDEX agent_memories_target ON public.agent_memories USING btree (target_id) WHERE (target_id IS NOT NULL);

CREATE UNIQUE INDEX agent_one_continuation ON public.agent_turns USING btree (company_id, continuation_proposal_id) WHERE ((continuation_proposal_id IS NOT NULL) AND (state = 'running'::text));

CREATE UNIQUE INDEX agent_one_running_turn ON public.agent_turns USING btree (company_id, conversation_id) WHERE (state = 'running'::text);

CREATE INDEX agent_pending_proposals ON public.agent_proposals USING btree (company_id, conversation_id) WHERE (state = 'pending'::text);

CREATE UNIQUE INDEX agent_personal_memory_unique ON public.agent_memories USING btree (company_id, user_id, lower(content)) WHERE ((pending = ''::text) AND (user_id IS NOT NULL));

CREATE INDEX agent_proposals_confirmed_conversation ON public.agent_proposals USING btree (company_id, conversation_id) WHERE (state = 'confirmed'::text);

CREATE INDEX agent_proposals_conversation ON public.agent_proposals USING btree (company_id, conversation_id, created_at, id);

CREATE UNIQUE INDEX agent_proposals_draft_turn ON public.agent_proposals USING btree (turn_id) WHERE (state = ANY (ARRAY['pending'::text, 'superseded'::text]));

CREATE UNIQUE INDEX agent_schedule_active ON public.agent_scheduled_runs USING btree (company_id, task_id) WHERE (state = ANY (ARRAY['queued'::text, 'running'::text, 'awaiting_confirmation'::text]));

CREATE INDEX agent_schedule_due ON public.agent_scheduled_tasks USING btree (next_run_at) WHERE (enabled AND (deleted_at IS NULL));

CREATE INDEX agent_schedule_runs_owner ON public.agent_scheduled_runs USING btree (company_id, owner_id, scheduled_for DESC);

CREATE INDEX agent_turn_files_conversation ON public.agent_turn_files USING btree (company_id, conversation_id, turn_id);

CREATE INDEX agent_turns_conversation_page ON public.agent_turns USING btree (company_id, conversation_id, sequence, created_at, id) WHERE (deleted_at IS NULL);

CREATE INDEX agent_turns_personal_recall ON public.agent_turns USING btree (company_id, author_id, created_at DESC, id DESC) WHERE ((state = 'ready'::text) AND (deleted_at IS NULL) AND invoke_agent);

CREATE INDEX agent_turns_visible ON public.agent_turns USING btree (company_id, conversation_id, created_at, id) WHERE (deleted_at IS NULL);

CREATE INDEX alias_pending_lookup ON public.product_alias_submissions USING btree (company_id, status, created_at);

CREATE INDEX alias_submissions_page ON public.product_alias_submissions USING btree (company_id, created_at DESC, id);

CREATE INDEX aliases_lookup ON public.product_aliases USING btree (company_id, alias);

CREATE INDEX attachment_contract ON public.document_attachments USING btree (company_id, contract_id, version_id, created_at, id);

CREATE INDEX attachment_order ON public.document_attachments USING btree (company_id, order_id, created_at, id);

CREATE INDEX attachment_quotation ON public.document_attachments USING btree (company_id, quotation_id, quotation_version_id, created_at, id);

CREATE INDEX attachment_replacements_new ON public.attachment_replacements USING btree (company_id, new_attachment_id);

CREATE INDEX attachment_shipment ON public.document_attachments USING btree (company_id, shipment_id, created_at, id);

CREATE INDEX audit_company_time ON public.audit_log USING btree (company_id, at DESC);

CREATE INDEX audit_deleted_document_sources ON public.audit_log USING gin (((details)::jsonb) jsonb_path_ops) WHERE (action = ANY (ARRAY['order.delete'::text, 'contract.delete'::text]));

CREATE INDEX audit_deleted_documents ON public.audit_log USING btree (company_id, resource_id, action, id DESC) WHERE (action = ANY (ARRAY['order.delete'::text, 'contract.delete'::text]));

CREATE INDEX audit_deleted_shipment_sources ON public.audit_log USING gin (((details)::jsonb) jsonb_path_ops) WHERE (action = 'shipment.delete'::text);

CREATE INDEX audit_deleted_shipments ON public.audit_log USING btree (company_id, resource_id, id DESC) WHERE (action = 'shipment.delete'::text);

CREATE INDEX automatic_work_items_open ON public.automatic_work_items USING btree (company_id, status, assignee_id);

CREATE INDEX business_notifications_user ON public.business_notifications USING btree (company_id, user_id, created_at DESC);

CREATE INDEX business_search_queue ON public.business_search_jobs USING btree (state, updated_at);

CREATE INDEX collaboration_profile_jobs_pending ON public.user_collaboration_profile_jobs USING btree (next_attempt_at);

CREATE INDEX collaboration_profile_jobs_user ON public.user_collaboration_profile_jobs USING btree (company_id, user_id, observed_number);

CREATE INDEX collaborators_user ON public.customer_collaborators USING btree (company_id, user_id, customer_id);

CREATE INDEX contract_invoices_attachment ON public.contract_invoices USING btree (attachment_id) WHERE (attachment_id IS NOT NULL);

CREATE INDEX contract_list ON public.contracts USING btree (company_id, updated_at DESC, id);

CREATE INDEX contract_receipts_attachment ON public.contract_receipts USING btree (attachment_id) WHERE (attachment_id IS NOT NULL);

CREATE INDEX contracts_customer_business ON public.contracts USING btree (company_id, customer_id, updated_at DESC, id);

CREATE INDEX conversation_events_sequence ON public.conversation_events USING btree (company_id, conversation_id, sequence);

CREATE INDEX conversation_files_file ON public.conversation_files USING btree (file_id);

CREATE UNIQUE INDEX conversation_invitation_pending ON public.conversation_invitations USING btree (company_id, conversation_id, user_id) WHERE (state = 'pending'::text);

CREATE INDEX conversation_invitation_pending_user ON public.conversation_invitations USING btree (company_id, user_id, created_at DESC) WHERE (state = 'pending'::text);

CREATE INDEX conversation_members_user ON public.conversation_members USING btree (company_id, user_id) WHERE active;

CREATE UNIQUE INDEX conversation_mention_recipient ON public.conversation_notices USING btree (company_id, user_id, turn_id) WHERE (turn_id IS NOT NULL);

CREATE INDEX conversation_notice_unread ON public.conversation_notices USING btree (company_id, user_id, created_at DESC) WHERE ((read_at IS NULL) AND (dismissed_at IS NULL));

CREATE INDEX correction_source_lines ON public.shipment_correction_items USING btree (company_id, shipment_item_id);

CREATE INDEX customer_activities_history ON public.customer_activities USING btree (company_id, customer_id, occurred_on DESC, created_at DESC, id);

CREATE INDEX customer_contacts_active_directory ON public.customer_contacts USING btree (company_id, customer_id, is_primary DESC, id) WHERE (active AND (removed_at IS NULL));

CREATE INDEX customers_owner ON public.customers USING btree (company_id, owner_id, active);

CREATE INDEX customers_page ON public.customers USING btree (company_id, updated_at DESC, id);

CREATE INDEX delivery_work_open ON public.delivery_work_items USING btree (company_id, assignee_id, state);

CREATE INDEX document_attachments_file ON public.document_attachments USING btree (file_id);

CREATE INDEX document_deletion_files_file ON public.document_deletion_files USING btree (file_id);

CREATE UNIQUE INDEX document_one_running_output ON public.document_outputs USING btree (company_id, COALESCE(quotation_version_id, contract_version_id, shipment_id)) WHERE (state = 'running'::text);

CREATE INDEX document_output_contract_history ON public.document_outputs USING btree (company_id, contract_id, revision, created_at DESC);

CREATE INDEX document_output_quote_history ON public.document_outputs USING btree (company_id, quotation_id, revision, created_at DESC);

CREATE INDEX document_output_shipment_history ON public.document_outputs USING btree (company_id, shipment_id, created_at DESC);

CREATE INDEX document_outputs_office_file ON public.document_outputs USING btree (office_file_id) WHERE (office_file_id IS NOT NULL);

CREATE INDEX document_outputs_pdf_file ON public.document_outputs USING btree (pdf_file_id) WHERE (pdf_file_id IS NOT NULL);

CREATE INDEX document_participants_user ON public.document_participants USING btree (company_id, user_id, kind, document_id);

CREATE UNIQUE INDEX flow_active_kind ON public.document_flow_definitions USING btree (company_id, kind) WHERE active;

CREATE UNIQUE INDEX flow_draft_kind ON public.document_flow_definitions USING btree (company_id, kind) WHERE (state = 'draft'::text);

CREATE INDEX flow_events_instance ON public.document_flow_events USING btree (company_id, instance_id, id);

CREATE UNIQUE INDEX flow_published_revision ON public.document_flow_definitions USING btree (company_id, kind, revision) WHERE (state = 'published'::text);

CREATE INDEX knowledge_chunks_version ON public.knowledge_chunks USING btree (company_id, version_id);

CREATE INDEX knowledge_documents_visibility ON public.knowledge_documents USING btree (company_id, owner_id, visibility) WHERE (removed_at IS NULL);

CREATE INDEX knowledge_embedding_jobs_queue ON public.knowledge_embedding_jobs USING btree (profile_id, status, updated_at);

CREATE INDEX knowledge_jobs_pending ON public.knowledge_jobs USING btree (status, lease_until, updated_at);

CREATE INDEX knowledge_jobs_user_queue ON public.knowledge_jobs USING btree (company_id, requested_by, enqueued_at, id);

CREATE INDEX knowledge_page_images_lru ON public.knowledge_page_images USING btree (last_used_at);

CREATE INDEX knowledge_products_model ON public.knowledge_products USING btree (company_id, product_id, document_id);

CREATE INDEX knowledge_versions_file ON public.knowledge_versions USING btree (file_id);

CREATE INDEX knowledge_versions_origin_conversation ON public.knowledge_versions USING btree (company_id, ((origin_json ->> 'ConversationId'::text)));

CREATE INDEX loan_items_loan ON public.loan_items USING btree (company_id, loan_id, "position");

CREATE INDEX loan_returns_loan ON public.loan_returns USING btree (company_id, loan_id, returned_on, created_at);

CREATE INDEX loans_contract_idx ON public.loans USING btree (company_id, contract_id) WHERE (contract_id IS NOT NULL);

CREATE INDEX loans_customer ON public.loans USING btree (company_id, customer_id, updated_at DESC);

CREATE INDEX loans_handler ON public.loans USING btree (company_id, handler_user_id, updated_at DESC);

CREATE INDEX loans_status_due ON public.loans USING btree (company_id, status, due_date, updated_at DESC);

CREATE INDEX login_sessions_expiry ON public.login_sessions USING btree (expires_at);

CREATE INDEX login_sessions_user ON public.login_sessions USING btree (user_id);

CREATE INDEX maintenance_sql_jobs_history ON public.maintenance_sql_jobs USING btree (company_id, created_at DESC, id DESC);

CREATE INDEX maintenance_sql_jobs_preview ON public.maintenance_sql_jobs USING btree (company_id, state, expires_at);

CREATE UNIQUE INDEX model_observations_response_round ON public.model_observations USING btree (turn_id, round) WHERE (phase = 'response'::text);

CREATE INDEX model_observations_user_usage ON public.model_observations USING btree (company_id, user_id, created_at);

CREATE INDEX model_tests_by_version ON public.model_capability_tests USING btree (company_id, version_id, tested_at DESC, id);

CREATE UNIQUE INDEX one_active_model_per_company ON public.model_endpoints USING btree (company_id) WHERE (active_version_id IS NOT NULL);

CREATE UNIQUE INDEX one_billing_address ON public.customer_addresses USING btree (customer_id) WHERE (active AND default_billing);

CREATE UNIQUE INDEX one_primary_contact ON public.customer_contacts USING btree (customer_id) WHERE (active AND is_primary);

CREATE UNIQUE INDEX one_product_cover ON public.product_images USING btree (product_id) WHERE (is_cover AND active);

CREATE UNIQUE INDEX one_shipping_address ON public.customer_addresses USING btree (customer_id) WHERE (active AND default_shipping);

CREATE INDEX order_list ON public.orders USING btree (company_id, updated_at DESC, id);

CREATE INDEX orders_customer_business ON public.orders USING btree (company_id, customer_id, updated_at DESC, id);

CREATE INDEX personal_api_tokens_owner ON public.personal_api_tokens USING btree (company_id, user_id);

CREATE INDEX print_template_revisions_file ON public.print_template_revisions USING btree (file_id);

CREATE INDEX print_template_trial_files_file ON public.print_template_trial_files USING btree (file_id);

CREATE UNIQUE INDEX product_brands_default ON public.product_brands USING btree (company_id) WHERE is_default;

CREATE UNIQUE INDEX product_brands_name ON public.product_brands USING btree (company_id, lower((name)::text));

CREATE INDEX product_images_file ON public.product_images USING btree (file_id);

CREATE INDEX product_images_lookup ON public.product_images USING btree (company_id, product_id, sort_order);

CREATE INDEX product_specifications_company_id_product_id_idx ON public.product_specifications USING btree (company_id, product_id);

CREATE UNIQUE INDEX product_specifications_one_default ON public.product_specifications USING btree (company_id, product_id) WHERE is_default;

CREATE INDEX products_page ON public.products USING btree (company_id, updated_at DESC, id);

CREATE INDEX quotation_list ON public.quotations USING btree (company_id, updated_at DESC, id);

CREATE INDEX quotations_customer_business ON public.quotations USING btree (company_id, customer_id, updated_at DESC, id);

CREATE INDEX shipment_item_serials_item ON public.shipment_item_serials USING btree (company_id, shipment_item_id, "position");

CREATE INDEX shipment_list ON public.shipments USING btree (company_id, updated_at DESC, id);

CREATE INDEX shipment_source_lines ON public.shipment_items USING btree (company_id, order_id, order_item_id);

CREATE INDEX shipment_source_orders_by_order ON public.shipment_items USING btree (company_id, order_id, shipment_id) WHERE (order_id IS NOT NULL);

CREATE INDEX shipments_customer_idx ON public.shipments USING btree (company_id, customer_id);

CREATE INDEX shipments_loan_idx ON public.shipments USING btree (company_id, loan_id) WHERE (loan_id IS NOT NULL);

CREATE UNIQUE INDEX signing_party_default ON public.signing_parties USING btree (company_id) WHERE is_default;

CREATE INDEX specification_image_lookup ON public.product_specifications USING btree (image_id) WHERE ((image_id IS NOT NULL) AND (removed_at IS NULL));

CREATE INDEX stored_files_cleanup_after_idx ON public.stored_files USING btree (cleanup_after) WHERE (cleanup_after IS NOT NULL);

CREATE INDEX template_mappings_revision ON public.print_template_mappings USING btree (company_id, revision_id, created_at DESC, id);

CREATE UNIQUE INDEX template_one_running_trial ON public.print_template_trials USING btree (company_id, template_id) WHERE (status = 'running'::text);

CREATE INDEX template_patch_proposals_conversation ON public.template_patch_proposals USING btree (company_id, conversation_id, created_at DESC);

CREATE INDEX weixin_completed_at ON public.weixin_messages USING btree (completed_at) WHERE (phase = ANY (ARRAY['done'::text, 'failed'::text]));

CREATE INDEX weixin_inbound_sequence ON public.weixin_messages USING btree (binding_id, sequence) WHERE (external_id ~~ 'in/%'::text);

CREATE INDEX weixin_pending ON public.weixin_messages USING btree (binding_id, sequence) WHERE (phase <> ALL (ARRAY['done'::text, 'failed'::text]));

CREATE INDEX work_items_assignee ON public.work_items USING btree (company_id, assignee_id, status, due_date);

CREATE INDEX work_items_document ON public.work_items USING btree (company_id, kind, document_id, status);

CREATE TRIGGER business_search_category_changed AFTER UPDATE ON public.product_categories FOR EACH ROW EXECUTE FUNCTION public.mark_product_search_category();

CREATE TRIGGER business_search_changed AFTER INSERT OR DELETE OR UPDATE ON public.customer_activities FOR EACH ROW EXECUTE FUNCTION public.mark_business_search('customer_activity', 'id');

CREATE TRIGGER business_search_changed AFTER INSERT OR DELETE OR UPDATE ON public.customer_addresses FOR EACH ROW EXECUTE FUNCTION public.mark_business_search('customer', 'customer_id');

CREATE TRIGGER business_search_changed AFTER INSERT OR DELETE OR UPDATE ON public.customer_contacts FOR EACH ROW EXECUTE FUNCTION public.mark_business_search('customer', 'customer_id');

CREATE TRIGGER business_search_changed AFTER INSERT OR DELETE OR UPDATE ON public.customers FOR EACH ROW EXECUTE FUNCTION public.mark_business_search('customer', 'id');

CREATE TRIGGER business_search_changed AFTER INSERT OR DELETE OR UPDATE ON public.order_items FOR EACH ROW EXECUTE FUNCTION public.mark_business_search('order', 'order_id');

CREATE TRIGGER business_search_changed AFTER INSERT OR DELETE OR UPDATE ON public.orders FOR EACH ROW EXECUTE FUNCTION public.mark_business_search('order', 'id');

CREATE TRIGGER business_search_changed AFTER INSERT OR DELETE OR UPDATE ON public.product_aliases FOR EACH ROW EXECUTE FUNCTION public.mark_business_search('product', 'product_id');

CREATE TRIGGER business_search_changed AFTER INSERT OR DELETE OR UPDATE ON public.product_parameter_values FOR EACH ROW EXECUTE FUNCTION public.mark_business_search('product', 'product_id');

CREATE TRIGGER business_search_changed AFTER INSERT OR DELETE OR UPDATE ON public.product_specifications FOR EACH ROW EXECUTE FUNCTION public.mark_business_search('product', 'product_id');

CREATE TRIGGER business_search_changed AFTER INSERT OR DELETE OR UPDATE ON public.products FOR EACH ROW EXECUTE FUNCTION public.mark_business_search('product', 'id');

CREATE TRIGGER business_search_changed AFTER INSERT OR DELETE OR UPDATE ON public.quotation_items FOR EACH ROW EXECUTE FUNCTION public.mark_business_search('quotation', 'quotation_version');

CREATE TRIGGER business_search_changed AFTER INSERT OR DELETE OR UPDATE ON public.quotation_versions FOR EACH ROW EXECUTE FUNCTION public.mark_business_search('quotation', 'quotation_id');

CREATE TRIGGER business_search_changed AFTER INSERT OR DELETE OR UPDATE ON public.quotations FOR EACH ROW EXECUTE FUNCTION public.mark_business_search('quotation', 'id');

CREATE TRIGGER business_search_parameter_changed AFTER INSERT OR DELETE OR UPDATE ON public.product_parameter_definitions FOR EACH ROW EXECUTE FUNCTION public.mark_product_search_category();

CREATE TRIGGER file_cleanup_reference AFTER INSERT OR DELETE OR UPDATE ON public.agent_artifact_files FOR EACH ROW EXECUTE FUNCTION public.track_stored_file_cleanup('file_id');

CREATE TRIGGER file_cleanup_reference AFTER INSERT OR DELETE OR UPDATE ON public.conversation_files FOR EACH ROW EXECUTE FUNCTION public.track_stored_file_cleanup('file_id');

CREATE TRIGGER file_cleanup_reference AFTER INSERT OR DELETE OR UPDATE ON public.document_attachments FOR EACH ROW EXECUTE FUNCTION public.track_stored_file_cleanup('file_id');

CREATE TRIGGER file_cleanup_reference AFTER INSERT OR DELETE OR UPDATE ON public.document_outputs FOR EACH ROW EXECUTE FUNCTION public.track_stored_file_cleanup('office_file_id', 'pdf_file_id');

CREATE TRIGGER file_cleanup_reference AFTER INSERT OR DELETE OR UPDATE ON public.knowledge_versions FOR EACH ROW EXECUTE FUNCTION public.track_stored_file_cleanup('file_id');

CREATE TRIGGER file_cleanup_reference AFTER INSERT OR DELETE OR UPDATE ON public.print_template_revisions FOR EACH ROW EXECUTE FUNCTION public.track_stored_file_cleanup('file_id');

CREATE TRIGGER file_cleanup_reference AFTER INSERT OR DELETE OR UPDATE ON public.print_template_trial_files FOR EACH ROW EXECUTE FUNCTION public.track_stored_file_cleanup('file_id');

CREATE TRIGGER file_cleanup_reference AFTER INSERT OR DELETE OR UPDATE ON public.product_images FOR EACH ROW EXECUTE FUNCTION public.track_stored_file_cleanup('file_id');

CREATE TRIGGER immutable_actual_return BEFORE DELETE OR UPDATE ON public.shipment_returns FOR EACH ROW EXECUTE FUNCTION public.protect_archived_document_evidence('shipment', 'shipment_id');

CREATE TRIGGER immutable_comment_revision BEFORE DELETE OR UPDATE ON public.document_comment_revisions FOR EACH ROW EXECUTE FUNCTION public.protect_document_comment_revision();

CREATE TRIGGER immutable_commercial_copy_source BEFORE DELETE OR UPDATE ON public.commercial_copy_sources FOR EACH ROW EXECUTE FUNCTION public.protect_retained_document_record('copy');

CREATE TRIGGER immutable_contract_termination BEFORE DELETE OR UPDATE ON public.contract_termination_evidence FOR EACH ROW EXECUTE FUNCTION public.protect_archived_document_evidence('contract', 'contract_id');

CREATE TRIGGER immutable_document_deletion_evidence BEFORE DELETE OR UPDATE ON public.document_deletion_evidence FOR EACH ROW EXECUTE FUNCTION public.protect_business_evidence();

CREATE TRIGGER immutable_document_deletion_files BEFORE DELETE OR UPDATE ON public.document_deletion_files FOR EACH ROW EXECUTE FUNCTION public.protect_business_evidence();

CREATE TRIGGER immutable_fulfillment_record BEFORE DELETE OR UPDATE ON public.fulfillment_records FOR EACH ROW EXECUTE FUNCTION public.protect_fulfillment_record();

CREATE TRIGGER immutable_knowledge_correction_revision BEFORE DELETE OR UPDATE ON public.knowledge_correction_revisions FOR EACH ROW EXECUTE FUNCTION public.protect_business_evidence();

CREATE TRIGGER immutable_loan_return BEFORE DELETE OR UPDATE ON public.loan_returns FOR EACH ROW EXECUTE FUNCTION public.protect_archived_document_evidence('loan', 'loan_id');

CREATE TRIGGER immutable_order_confirmation_snapshot BEFORE DELETE OR UPDATE ON public.order_confirmation_snapshots FOR EACH ROW EXECUTE FUNCTION public.protect_order_confirmation_snapshot();

CREATE TRIGGER immutable_service_completion BEFORE DELETE OR UPDATE ON public.service_completions FOR EACH ROW EXECUTE FUNCTION public.protect_retained_document_record('service');

CREATE TRIGGER immutable_service_reversal BEFORE DELETE OR UPDATE ON public.service_completion_reversals FOR EACH ROW EXECUTE FUNCTION public.protect_retained_document_record('service');

CREATE TRIGGER immutable_terminated_quantity BEFORE DELETE OR UPDATE ON public.order_quantity_terminations FOR EACH ROW EXECUTE FUNCTION public.protect_business_evidence();

CREATE TRIGGER shipment_order_customer BEFORE INSERT OR UPDATE OF order_id, shipment_id ON public.shipment_items FOR EACH ROW EXECUTE FUNCTION public.check_shipment_order_customer();

ALTER TABLE ONLY public.agent_access_uploads
    ADD CONSTRAINT agent_access_uploads_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id);

ALTER TABLE ONLY public.agent_access_uploads
    ADD CONSTRAINT agent_access_uploads_file_id_fkey FOREIGN KEY (file_id) REFERENCES public.stored_files(id);

ALTER TABLE ONLY public.agent_access_uploads
    ADD CONSTRAINT agent_access_uploads_user_id_fkey FOREIGN KEY (user_id) REFERENCES public.users(id);

ALTER TABLE ONLY public.agent_artifact_files
    ADD CONSTRAINT agent_artifact_files_company_id_artifact_id_fkey FOREIGN KEY (company_id, artifact_id) REFERENCES public.agent_artifacts(company_id, id);

ALTER TABLE ONLY public.agent_artifact_files
    ADD CONSTRAINT agent_artifact_files_company_id_conversation_id_fkey FOREIGN KEY (company_id, conversation_id) REFERENCES public.agent_conversations(company_id, id);

ALTER TABLE ONLY public.agent_artifact_files
    ADD CONSTRAINT agent_artifact_files_company_id_created_by_fkey FOREIGN KEY (company_id, created_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.agent_artifact_files
    ADD CONSTRAINT agent_artifact_files_company_id_file_id_fkey FOREIGN KEY (company_id, file_id) REFERENCES public.stored_files(company_id, id);

ALTER TABLE ONLY public.agent_artifacts
    ADD CONSTRAINT agent_artifacts_company_id_conversation_id_fkey FOREIGN KEY (company_id, conversation_id) REFERENCES public.agent_conversations(company_id, id);

ALTER TABLE ONLY public.agent_artifacts
    ADD CONSTRAINT agent_artifacts_company_id_conversation_id_turn_id_fkey FOREIGN KEY (company_id, conversation_id, turn_id) REFERENCES public.agent_turns(company_id, conversation_id, id);

ALTER TABLE ONLY public.agent_artifacts
    ADD CONSTRAINT agent_artifacts_company_id_created_by_fkey FOREIGN KEY (company_id, created_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.agent_conversations
    ADD CONSTRAINT agent_conversations_company_id_owner_id_fkey FOREIGN KEY (company_id, owner_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.agent_memories
    ADD CONSTRAINT agent_memories_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id);

ALTER TABLE ONLY public.agent_memories
    ADD CONSTRAINT agent_memories_company_id_source_turn_id_fkey FOREIGN KEY (company_id, source_turn_id) REFERENCES public.agent_turns(company_id, id);

ALTER TABLE ONLY public.agent_memories
    ADD CONSTRAINT agent_memories_company_id_user_id_fkey FOREIGN KEY (company_id, user_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.agent_native_tool_results
    ADD CONSTRAINT agent_native_tool_results_company_id_turn_id_fkey FOREIGN KEY (company_id, turn_id) REFERENCES public.agent_turns(company_id, id) ON DELETE CASCADE;

ALTER TABLE ONLY public.agent_proposals
    ADD CONSTRAINT agent_proposals_company_id_conversation_id_turn_id_fkey FOREIGN KEY (company_id, conversation_id, turn_id) REFERENCES public.agent_turns(company_id, conversation_id, id);

ALTER TABLE ONLY public.agent_proposals
    ADD CONSTRAINT agent_proposals_company_id_executor_user_id_fkey FOREIGN KEY (company_id, executor_user_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.agent_proposals
    ADD CONSTRAINT agent_proposals_company_id_requested_by_fkey FOREIGN KEY (company_id, requested_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.agent_runtime_policies
    ADD CONSTRAINT agent_runtime_policies_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id);

ALTER TABLE ONLY public.agent_runtime_policies
    ADD CONSTRAINT agent_runtime_policies_created_by_fkey FOREIGN KEY (created_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.agent_scheduled_runs
    ADD CONSTRAINT agent_scheduled_runs_company_id_owner_id_fkey FOREIGN KEY (company_id, owner_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.agent_scheduled_runs
    ADD CONSTRAINT agent_scheduled_runs_company_id_task_id_fkey FOREIGN KEY (company_id, task_id) REFERENCES public.agent_scheduled_tasks(company_id, id);

ALTER TABLE ONLY public.agent_scheduled_tasks
    ADD CONSTRAINT agent_scheduled_tasks_company_id_owner_id_fkey FOREIGN KEY (company_id, owner_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.agent_tool_results
    ADD CONSTRAINT agent_tool_results_company_id_turn_id_fkey FOREIGN KEY (company_id, turn_id) REFERENCES public.agent_turns(company_id, id) ON DELETE CASCADE;

ALTER TABLE ONLY public.agent_turn_events
    ADD CONSTRAINT agent_turn_events_company_id_turn_id_fkey FOREIGN KEY (company_id, turn_id) REFERENCES public.agent_turns(company_id, id);

ALTER TABLE ONLY public.agent_turn_files
    ADD CONSTRAINT agent_turn_files_company_id_conversation_id_file_id_fkey FOREIGN KEY (company_id, conversation_id, file_id) REFERENCES public.conversation_files(company_id, conversation_id, id);

ALTER TABLE ONLY public.agent_turn_files
    ADD CONSTRAINT agent_turn_files_company_id_conversation_id_turn_id_fkey FOREIGN KEY (company_id, conversation_id, turn_id) REFERENCES public.agent_turns(company_id, conversation_id, id);

ALTER TABLE ONLY public.agent_turns
    ADD CONSTRAINT agent_turns_company_id_author_id_fkey FOREIGN KEY (company_id, author_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.agent_turns
    ADD CONSTRAINT agent_turns_company_id_executor_user_id_fkey FOREIGN KEY (company_id, executor_user_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.agent_turns
    ADD CONSTRAINT agent_turns_company_id_model_version_id_fkey FOREIGN KEY (company_id, model_version_id) REFERENCES public.model_endpoint_versions(company_id, id);

ALTER TABLE ONLY public.document_attachments
    ADD CONSTRAINT attachment_quotation_version FOREIGN KEY (company_id, quotation_id, quotation_version_id) REFERENCES public.quotation_versions(company_id, quotation_id, id) DEFERRABLE INITIALLY DEFERRED;

ALTER TABLE ONLY public.attachment_replacements
    ADD CONSTRAINT attachment_replacements_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id);

ALTER TABLE ONLY public.attachment_replacements
    ADD CONSTRAINT attachment_replacements_replaced_by_fkey FOREIGN KEY (replaced_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.audit_log
    ADD CONSTRAINT audit_log_actor_id_fkey FOREIGN KEY (actor_id) REFERENCES public.users(id);

ALTER TABLE ONLY public.audit_log
    ADD CONSTRAINT audit_log_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id);

ALTER TABLE ONLY public.automatic_work_items
    ADD CONSTRAINT automatic_work_items_company_id_assignee_id_fkey FOREIGN KEY (company_id, assignee_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.automatic_work_items
    ADD CONSTRAINT automatic_work_items_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id);

ALTER TABLE ONLY public.backup_sets
    ADD CONSTRAINT backup_sets_company_id_created_by_fkey FOREIGN KEY (company_id, created_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.backup_sets
    ADD CONSTRAINT backup_sets_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id);

ALTER TABLE ONLY public.business_event_deliveries
    ADD CONSTRAINT business_event_deliveries_event_id_fkey FOREIGN KEY (event_id) REFERENCES public.business_outbox(id);

ALTER TABLE ONLY public.business_notifications
    ADD CONSTRAINT business_notifications_company_id_user_id_fkey FOREIGN KEY (company_id, user_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.business_notifications
    ADD CONSTRAINT business_notifications_event_id_fkey FOREIGN KEY (event_id) REFERENCES public.business_outbox(id);

ALTER TABLE ONLY public.business_outbox
    ADD CONSTRAINT business_outbox_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id);

ALTER TABLE ONLY public.business_search_chunks
    ADD CONSTRAINT business_search_chunks_company_id_kind_entity_id_fkey FOREIGN KEY (company_id, kind, entity_id) REFERENCES public.business_search_jobs(company_id, kind, entity_id) ON DELETE CASCADE;

ALTER TABLE ONLY public.business_search_jobs
    ADD CONSTRAINT business_search_jobs_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id);

ALTER TABLE ONLY public.commercial_copy_sources
    ADD CONSTRAINT commercial_copy_sources_company_id_created_by_fkey FOREIGN KEY (company_id, created_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.commercial_copy_sources
    ADD CONSTRAINT commercial_copy_sources_company_id_order_id_fkey FOREIGN KEY (company_id, order_id) REFERENCES public.orders(company_id, id);

ALTER TABLE ONLY public.commercial_copy_sources
    ADD CONSTRAINT commercial_copy_sources_company_id_quotation_id_fkey FOREIGN KEY (company_id, quotation_id) REFERENCES public.quotations(company_id, id);

ALTER TABLE ONLY public.commercial_copy_sources
    ADD CONSTRAINT commercial_copy_sources_company_id_source_order_id_fkey FOREIGN KEY (company_id, source_order_id) REFERENCES public.orders(company_id, id);

ALTER TABLE ONLY public.commercial_copy_sources
    ADD CONSTRAINT commercial_copy_sources_company_id_source_quotation_id_fkey FOREIGN KEY (company_id, source_quotation_id) REFERENCES public.quotations(company_id, id);

ALTER TABLE ONLY public.document_attachments
    ADD CONSTRAINT contract_files_created_by_fkey FOREIGN KEY (created_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.contract_invoices
    ADD CONSTRAINT contract_invoices_company_id_attachment_id_fkey FOREIGN KEY (company_id, attachment_id) REFERENCES public.document_attachments(company_id, id);

ALTER TABLE ONLY public.contract_invoices
    ADD CONSTRAINT contract_invoices_company_id_contract_id_fkey FOREIGN KEY (company_id, contract_id) REFERENCES public.contracts(company_id, id);

ALTER TABLE ONLY public.contract_invoices
    ADD CONSTRAINT contract_invoices_company_id_order_id_fkey FOREIGN KEY (company_id, order_id) REFERENCES public.orders(company_id, id);

ALTER TABLE ONLY public.contract_invoices
    ADD CONSTRAINT contract_invoices_created_by_fkey FOREIGN KEY (created_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.contract_payments
    ADD CONSTRAINT contract_payments_company_id_version_id_fkey FOREIGN KEY (company_id, version_id) REFERENCES public.contract_versions(company_id, id);

ALTER TABLE ONLY public.contract_receipts
    ADD CONSTRAINT contract_receipts_company_id_attachment_id_fkey FOREIGN KEY (company_id, attachment_id) REFERENCES public.document_attachments(company_id, id);

ALTER TABLE ONLY public.contract_receipts
    ADD CONSTRAINT contract_receipts_company_id_contract_id_fkey FOREIGN KEY (company_id, contract_id) REFERENCES public.contracts(company_id, id);

ALTER TABLE ONLY public.contract_receipts
    ADD CONSTRAINT contract_receipts_company_id_order_id_fkey FOREIGN KEY (company_id, order_id) REFERENCES public.orders(company_id, id);

ALTER TABLE ONLY public.contract_receipts
    ADD CONSTRAINT contract_receipts_created_by_fkey FOREIGN KEY (created_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.contract_termination_evidence
    ADD CONSTRAINT contract_termination_evidence_company_id_contract_id_versi_fkey FOREIGN KEY (company_id, contract_id, version_id) REFERENCES public.contract_versions(company_id, contract_id, id);

ALTER TABLE ONLY public.contract_termination_evidence
    ADD CONSTRAINT contract_termination_evidence_company_id_version_id_file_i_fkey FOREIGN KEY (company_id, version_id, file_id) REFERENCES public.document_attachments(company_id, version_id, id);

ALTER TABLE ONLY public.contract_version_items
    ADD CONSTRAINT contract_version_items_company_id_product_id_fkey FOREIGN KEY (company_id, product_id) REFERENCES public.products(company_id, id);

ALTER TABLE ONLY public.contract_version_items
    ADD CONSTRAINT contract_version_items_company_id_source_order_id_source_l_fkey FOREIGN KEY (company_id, source_order_id, source_line_id) REFERENCES public.order_items(company_id, order_id, id);

ALTER TABLE ONLY public.contract_version_items
    ADD CONSTRAINT contract_version_items_company_id_version_id_fkey FOREIGN KEY (company_id, version_id) REFERENCES public.contract_versions(company_id, id);

ALTER TABLE ONLY public.contract_version_items
    ADD CONSTRAINT contract_version_items_company_id_version_id_source_order__fkey FOREIGN KEY (company_id, version_id, source_order_id) REFERENCES public.contract_versions(company_id, id, order_id);

ALTER TABLE ONLY public.contract_versions
    ADD CONSTRAINT contract_versions_approved_by_fkey FOREIGN KEY (approved_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.contract_versions
    ADD CONSTRAINT contract_versions_company_id_approved_body_file_id_fkey FOREIGN KEY (company_id, approved_body_file_id) REFERENCES public.document_attachments(company_id, id);

ALTER TABLE ONLY public.contract_versions
    ADD CONSTRAINT contract_versions_company_id_approved_body_pdf_file_id_fkey FOREIGN KEY (company_id, approved_body_pdf_file_id) REFERENCES public.stored_files(company_id, id);

ALTER TABLE ONLY public.contract_versions
    ADD CONSTRAINT contract_versions_company_id_body_output_id_fkey FOREIGN KEY (company_id, body_output_id) REFERENCES public.document_outputs(company_id, id);

ALTER TABLE ONLY public.contract_versions
    ADD CONSTRAINT contract_versions_company_id_cancelled_by_fkey FOREIGN KEY (company_id, cancelled_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.contract_versions
    ADD CONSTRAINT contract_versions_company_id_contract_id_order_id_fkey FOREIGN KEY (company_id, contract_id, order_id) REFERENCES public.contracts(company_id, id, order_id);

ALTER TABLE ONLY public.contract_versions
    ADD CONSTRAINT contract_versions_company_id_id_signed_file_id_fkey FOREIGN KEY (company_id, id, signed_file_id) REFERENCES public.document_attachments(company_id, version_id, id);

ALTER TABLE ONLY public.contract_versions
    ADD CONSTRAINT contract_versions_company_id_signing_party_id_fkey FOREIGN KEY (company_id, signing_party_id) REFERENCES public.signing_parties(company_id, id);

ALTER TABLE ONLY public.contract_versions
    ADD CONSTRAINT contract_versions_parent_fkey FOREIGN KEY (company_id, contract_id) REFERENCES public.contracts(company_id, id);

ALTER TABLE ONLY public.contract_versions
    ADD CONSTRAINT contract_versions_signed_by_fkey FOREIGN KEY (signed_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.contracts
    ADD CONSTRAINT contracts_company_id_customer_id_fkey FOREIGN KEY (company_id, customer_id) REFERENCES public.customers(company_id, id);

ALTER TABLE ONLY public.contracts
    ADD CONSTRAINT contracts_company_id_order_id_customer_id_fkey FOREIGN KEY (company_id, order_id, customer_id) REFERENCES public.orders(company_id, id, customer_id);

ALTER TABLE ONLY public.contracts
    ADD CONSTRAINT contracts_company_id_order_id_fkey FOREIGN KEY (company_id, order_id) REFERENCES public.orders(company_id, id);

ALTER TABLE ONLY public.contracts
    ADD CONSTRAINT contracts_company_id_owner_id_fkey FOREIGN KEY (company_id, owner_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.contracts
    ADD CONSTRAINT contracts_created_by_fkey FOREIGN KEY (created_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.contracts
    ADD CONSTRAINT contracts_settled_by_fkey FOREIGN KEY (settled_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.contracts
    ADD CONSTRAINT contracts_updated_by_fkey FOREIGN KEY (updated_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.conversation_associations
    ADD CONSTRAINT conversation_associations_company_id_created_by_fkey FOREIGN KEY (company_id, created_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.conversation_associations
    ADD CONSTRAINT conversation_associations_company_id_order_id_fkey FOREIGN KEY (company_id, order_id) REFERENCES public.orders(company_id, id);

ALTER TABLE ONLY public.conversation_associations
    ADD CONSTRAINT conversation_associations_company_id_quotation_id_fkey FOREIGN KEY (company_id, quotation_id) REFERENCES public.quotations(company_id, id);

ALTER TABLE ONLY public.conversation_associations
    ADD CONSTRAINT conversation_associations_company_id_shipment_id_fkey FOREIGN KEY (company_id, shipment_id) REFERENCES public.shipments(company_id, id);

ALTER TABLE ONLY public.conversation_events
    ADD CONSTRAINT conversation_events_company_id_actor_id_fkey FOREIGN KEY (company_id, actor_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.conversation_events
    ADD CONSTRAINT conversation_events_company_id_subject_id_fkey FOREIGN KEY (company_id, subject_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.conversation_files
    ADD CONSTRAINT conversation_files_company_id_created_by_fkey FOREIGN KEY (company_id, created_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.conversation_files
    ADD CONSTRAINT conversation_files_company_id_file_id_fkey FOREIGN KEY (company_id, file_id) REFERENCES public.stored_files(company_id, id);

ALTER TABLE ONLY public.conversation_invitations
    ADD CONSTRAINT conversation_invitations_company_id_invited_by_fkey FOREIGN KEY (company_id, invited_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.conversation_invitations
    ADD CONSTRAINT conversation_invitations_company_id_user_id_fkey FOREIGN KEY (company_id, user_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.conversation_members
    ADD CONSTRAINT conversation_members_company_id_user_id_fkey FOREIGN KEY (company_id, user_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.conversation_notices
    ADD CONSTRAINT conversation_notices_company_id_user_id_fkey FOREIGN KEY (company_id, user_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.conversation_preferences
    ADD CONSTRAINT conversation_preferences_company_id_user_id_fkey FOREIGN KEY (company_id, user_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.customer_activities
    ADD CONSTRAINT customer_activities_company_id_created_by_fkey FOREIGN KEY (company_id, created_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.customer_activities
    ADD CONSTRAINT customer_activities_company_id_customer_id_fkey FOREIGN KEY (company_id, customer_id) REFERENCES public.customers(company_id, id);

ALTER TABLE ONLY public.customer_activities
    ADD CONSTRAINT customer_activities_company_id_updated_by_fkey FOREIGN KEY (company_id, updated_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.customer_addresses
    ADD CONSTRAINT customer_addresses_company_id_customer_id_fkey FOREIGN KEY (company_id, customer_id) REFERENCES public.customers(company_id, id);

ALTER TABLE ONLY public.customer_addresses
    ADD CONSTRAINT customer_addresses_removed_by_fkey FOREIGN KEY (removed_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.customer_collaborators
    ADD CONSTRAINT customer_collaborators_company_id_customer_id_fkey FOREIGN KEY (company_id, customer_id) REFERENCES public.customers(company_id, id);

ALTER TABLE ONLY public.customer_collaborators
    ADD CONSTRAINT customer_collaborators_company_id_user_id_fkey FOREIGN KEY (company_id, user_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.customer_contacts
    ADD CONSTRAINT customer_contacts_company_id_customer_id_fkey FOREIGN KEY (company_id, customer_id) REFERENCES public.customers(company_id, id);

ALTER TABLE ONLY public.customer_contacts
    ADD CONSTRAINT customer_contacts_removed_by_fkey FOREIGN KEY (removed_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.customers
    ADD CONSTRAINT customers_company_id_owner_id_fkey FOREIGN KEY (company_id, owner_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.customers
    ADD CONSTRAINT customers_created_by_fkey FOREIGN KEY (created_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.customers
    ADD CONSTRAINT customers_updated_by_fkey FOREIGN KEY (updated_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.delivery_work_items
    ADD CONSTRAINT delivery_work_items_company_id_assignee_id_fkey FOREIGN KEY (company_id, assignee_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.delivery_work_items
    ADD CONSTRAINT delivery_work_items_company_id_created_by_fkey FOREIGN KEY (company_id, created_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.delivery_work_items
    ADD CONSTRAINT delivery_work_items_company_id_order_id_fkey FOREIGN KEY (company_id, order_id) REFERENCES public.orders(company_id, id);

ALTER TABLE ONLY public.document_attachments
    ADD CONSTRAINT document_attachments_company_id_order_id_fkey FOREIGN KEY (company_id, order_id) REFERENCES public.orders(company_id, id);

ALTER TABLE ONLY public.document_attachments
    ADD CONSTRAINT document_attachments_company_id_shipment_id_fkey FOREIGN KEY (company_id, shipment_id) REFERENCES public.shipments(company_id, id);

ALTER TABLE ONLY public.document_attachments
    ADD CONSTRAINT document_attachments_removed_by_fkey FOREIGN KEY (removed_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.document_comment_revisions
    ADD CONSTRAINT document_comment_revisions_company_id_comment_id_fkey FOREIGN KEY (company_id, comment_id) REFERENCES public.document_comments(company_id, id) ON DELETE CASCADE;

ALTER TABLE ONLY public.document_comments
    ADD CONSTRAINT document_comments_company_id_author_id_fkey FOREIGN KEY (company_id, author_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.document_comments
    ADD CONSTRAINT document_comments_company_id_order_id_fkey FOREIGN KEY (company_id, order_id) REFERENCES public.orders(company_id, id);

ALTER TABLE ONLY public.document_comments
    ADD CONSTRAINT document_comments_company_id_quotation_id_fkey FOREIGN KEY (company_id, quotation_id) REFERENCES public.quotations(company_id, id);

ALTER TABLE ONLY public.document_flow_definitions
    ADD CONSTRAINT document_flow_definitions_company_id_updated_by_fkey FOREIGN KEY (company_id, updated_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.document_flow_events
    ADD CONSTRAINT document_flow_events_company_id_actor_id_fkey FOREIGN KEY (company_id, actor_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.document_flow_events
    ADD CONSTRAINT document_flow_events_company_id_instance_id_fkey FOREIGN KEY (company_id, instance_id) REFERENCES public.document_flow_instances(company_id, id);

ALTER TABLE ONLY public.document_handoffs
    ADD CONSTRAINT document_handoffs_company_id_changed_by_fkey FOREIGN KEY (company_id, changed_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.document_handoffs
    ADD CONSTRAINT document_handoffs_company_id_order_id_fkey FOREIGN KEY (company_id, order_id) REFERENCES public.orders(company_id, id);

ALTER TABLE ONLY public.document_handoffs
    ADD CONSTRAINT document_handoffs_company_id_quotation_id_fkey FOREIGN KEY (company_id, quotation_id) REFERENCES public.quotations(company_id, id);

ALTER TABLE ONLY public.document_outputs
    ADD CONSTRAINT document_outputs_company_id_publication_id_fkey FOREIGN KEY (company_id, publication_id) REFERENCES public.print_template_publications(company_id, id);

ALTER TABLE ONLY public.document_outputs
    ADD CONSTRAINT document_outputs_company_id_quotation_id_quotation_version_fkey FOREIGN KEY (company_id, quotation_id, quotation_version_id) REFERENCES public.quotation_versions(company_id, quotation_id, id);

ALTER TABLE ONLY public.document_outputs
    ADD CONSTRAINT document_outputs_company_id_shipment_id_fkey FOREIGN KEY (company_id, shipment_id) REFERENCES public.shipments(company_id, id);

ALTER TABLE ONLY public.document_outputs
    ADD CONSTRAINT document_outputs_created_by_fkey FOREIGN KEY (created_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.document_participants
    ADD CONSTRAINT document_participants_company_id_order_id_fkey FOREIGN KEY (company_id, order_id) REFERENCES public.orders(company_id, id);

ALTER TABLE ONLY public.document_participants
    ADD CONSTRAINT document_participants_company_id_quotation_id_fkey FOREIGN KEY (company_id, quotation_id) REFERENCES public.quotations(company_id, id);

ALTER TABLE ONLY public.document_participants
    ADD CONSTRAINT document_participants_company_id_user_id_fkey FOREIGN KEY (company_id, user_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.fulfillment_records
    ADD CONSTRAINT fulfillment_records_company_id_created_by_fkey FOREIGN KEY (company_id, created_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.fulfillment_records
    ADD CONSTRAINT fulfillment_records_company_id_order_id_fkey FOREIGN KEY (company_id, order_id) REFERENCES public.orders(company_id, id) ON DELETE CASCADE;

ALTER TABLE ONLY public.knowledge_chunks
    ADD CONSTRAINT knowledge_chunks_company_id_version_id_fkey FOREIGN KEY (company_id, version_id) REFERENCES public.knowledge_versions(company_id, id);

ALTER TABLE ONLY public.knowledge_correction_revisions
    ADD CONSTRAINT knowledge_correction_revisions_author_id_fkey FOREIGN KEY (author_id) REFERENCES public.users(id);

ALTER TABLE ONLY public.knowledge_correction_revisions
    ADD CONSTRAINT knowledge_correction_revisions_correction_id_fkey FOREIGN KEY (correction_id) REFERENCES public.knowledge_corrections(id);

ALTER TABLE ONLY public.knowledge_corrections
    ADD CONSTRAINT knowledge_corrections_company_id_created_by_fkey FOREIGN KEY (company_id, created_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.knowledge_corrections
    ADD CONSTRAINT knowledge_corrections_company_id_document_id_fkey FOREIGN KEY (company_id, document_id) REFERENCES public.knowledge_documents(company_id, id);

ALTER TABLE ONLY public.knowledge_corrections
    ADD CONSTRAINT knowledge_corrections_company_id_source_version_id_fkey FOREIGN KEY (company_id, source_version_id) REFERENCES public.knowledge_versions(company_id, id);

ALTER TABLE ONLY public.knowledge_corrections
    ADD CONSTRAINT knowledge_corrections_company_id_submitted_version_id_fkey FOREIGN KEY (company_id, submitted_version_id) REFERENCES public.knowledge_versions(company_id, id);

ALTER TABLE ONLY public.knowledge_documents
    ADD CONSTRAINT knowledge_documents_company_id_id_active_version_id_fkey FOREIGN KEY (company_id, id, active_version_id) REFERENCES public.knowledge_versions(company_id, document_id, id);

ALTER TABLE ONLY public.knowledge_documents
    ADD CONSTRAINT knowledge_documents_company_id_id_latest_version_id_fkey FOREIGN KEY (company_id, id, latest_version_id) REFERENCES public.knowledge_versions(company_id, document_id, id) DEFERRABLE INITIALLY DEFERRED;

ALTER TABLE ONLY public.knowledge_documents
    ADD CONSTRAINT knowledge_documents_company_id_owner_id_fkey FOREIGN KEY (company_id, owner_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.knowledge_extraction_pages
    ADD CONSTRAINT knowledge_extraction_pages_job_id_fkey FOREIGN KEY (job_id) REFERENCES public.knowledge_jobs(id);

ALTER TABLE ONLY public.knowledge_index_jobs
    ADD CONSTRAINT knowledge_index_jobs_company_id_version_id_fkey FOREIGN KEY (company_id, version_id) REFERENCES public.knowledge_versions(company_id, id);

ALTER TABLE ONLY public.knowledge_jobs
    ADD CONSTRAINT knowledge_jobs_company_id_requested_by_fkey FOREIGN KEY (company_id, requested_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.knowledge_jobs
    ADD CONSTRAINT knowledge_jobs_company_id_version_id_fkey FOREIGN KEY (company_id, version_id) REFERENCES public.knowledge_versions(company_id, id);

ALTER TABLE ONLY public.knowledge_page_images
    ADD CONSTRAINT knowledge_page_images_company_id_version_id_fkey FOREIGN KEY (company_id, version_id) REFERENCES public.knowledge_versions(company_id, id);

ALTER TABLE ONLY public.knowledge_products
    ADD CONSTRAINT knowledge_products_company_id_product_id_fkey FOREIGN KEY (company_id, product_id) REFERENCES public.products(company_id, id);

ALTER TABLE ONLY public.knowledge_documents
    ADD CONSTRAINT knowledge_published_version_fk FOREIGN KEY (company_id, id, published_version_id) REFERENCES public.knowledge_versions(company_id, document_id, id) DEFERRABLE INITIALLY DEFERRED;

ALTER TABLE ONLY public.knowledge_user_turns
    ADD CONSTRAINT knowledge_user_turns_company_id_user_id_fkey FOREIGN KEY (company_id, user_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.loan_item_serials
    ADD CONSTRAINT loan_item_serials_company_id_loan_id_loan_item_id_fkey FOREIGN KEY (company_id, loan_id, loan_item_id) REFERENCES public.loan_items(company_id, loan_id, id) ON DELETE CASCADE;

ALTER TABLE ONLY public.loan_items
    ADD CONSTRAINT loan_items_company_id_loan_id_fkey FOREIGN KEY (company_id, loan_id) REFERENCES public.loans(company_id, id);

ALTER TABLE ONLY public.loan_items
    ADD CONSTRAINT loan_items_company_id_product_id_fkey FOREIGN KEY (company_id, product_id) REFERENCES public.products(company_id, id);

ALTER TABLE ONLY public.loan_returns
    ADD CONSTRAINT loan_returns_company_id_created_by_fkey FOREIGN KEY (company_id, created_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.loan_returns
    ADD CONSTRAINT loan_returns_company_id_loan_id_fkey FOREIGN KEY (company_id, loan_id) REFERENCES public.loans(company_id, id);

ALTER TABLE ONLY public.loans
    ADD CONSTRAINT loans_company_id_created_by_fkey FOREIGN KEY (company_id, created_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.loans
    ADD CONSTRAINT loans_company_id_handler_user_id_fkey FOREIGN KEY (company_id, handler_user_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.loans
    ADD CONSTRAINT loans_company_id_updated_by_fkey FOREIGN KEY (company_id, updated_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.login_sessions
    ADD CONSTRAINT login_sessions_user_id_fkey FOREIGN KEY (user_id) REFERENCES public.users(id);

ALTER TABLE ONLY public.maintenance_jobs
    ADD CONSTRAINT maintenance_jobs_company_id_actor_id_fkey FOREIGN KEY (company_id, actor_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.maintenance_sql_jobs
    ADD CONSTRAINT maintenance_sql_jobs_actor_id_fkey FOREIGN KEY (actor_id) REFERENCES public.users(id);

ALTER TABLE ONLY public.model_call_leases
    ADD CONSTRAINT model_call_leases_company_id_model_version_id_fkey FOREIGN KEY (company_id, model_version_id) REFERENCES public.model_endpoint_versions(company_id, id);

ALTER TABLE ONLY public.model_capability_tests
    ADD CONSTRAINT model_capability_tests_company_id_version_id_fkey FOREIGN KEY (company_id, version_id) REFERENCES public.model_endpoint_versions(company_id, id);

ALTER TABLE ONLY public.model_capability_tests
    ADD CONSTRAINT model_capability_tests_tested_by_fkey FOREIGN KEY (tested_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.model_endpoint_versions
    ADD CONSTRAINT model_endpoint_versions_company_id_endpoint_id_fkey FOREIGN KEY (company_id, endpoint_id) REFERENCES public.model_endpoints(company_id, id);

ALTER TABLE ONLY public.model_endpoint_versions
    ADD CONSTRAINT model_endpoint_versions_created_by_fkey FOREIGN KEY (created_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.model_endpoints
    ADD CONSTRAINT model_endpoints_created_by_fkey FOREIGN KEY (created_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.model_observations
    ADD CONSTRAINT model_observations_company_id_user_id_fkey FOREIGN KEY (company_id, user_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.number_counters
    ADD CONSTRAINT number_counters_company_id_kind_year_fkey FOREIGN KEY (company_id, kind, year) REFERENCES public.number_rules(company_id, kind, year);

ALTER TABLE ONLY public.order_confirmation_snapshots
    ADD CONSTRAINT order_confirmation_snapshots_company_id_captured_by_fkey FOREIGN KEY (company_id, captured_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.order_confirmation_snapshots
    ADD CONSTRAINT order_confirmation_snapshots_company_id_order_id_fkey FOREIGN KEY (company_id, order_id) REFERENCES public.orders(company_id, id) ON DELETE CASCADE;

ALTER TABLE ONLY public.order_delivery_users
    ADD CONSTRAINT order_delivery_users_company_id_order_id_fkey FOREIGN KEY (company_id, order_id) REFERENCES public.orders(company_id, id);

ALTER TABLE ONLY public.order_delivery_users
    ADD CONSTRAINT order_delivery_users_company_id_user_id_fkey FOREIGN KEY (company_id, user_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.order_items
    ADD CONSTRAINT order_items_company_id_order_id_fkey FOREIGN KEY (company_id, order_id) REFERENCES public.orders(company_id, id);

ALTER TABLE ONLY public.order_items
    ADD CONSTRAINT order_items_company_id_order_id_source_version_id_fkey FOREIGN KEY (company_id, order_id, source_version_id) REFERENCES public.orders(company_id, id, source_version_id);

ALTER TABLE ONLY public.order_items
    ADD CONSTRAINT order_items_company_id_product_id_fkey FOREIGN KEY (company_id, product_id) REFERENCES public.products(company_id, id);

ALTER TABLE ONLY public.order_items
    ADD CONSTRAINT order_items_company_id_source_version_id_source_line_id_fkey FOREIGN KEY (company_id, source_version_id, source_line_id) REFERENCES public.quotation_items(company_id, version_id, id);

ALTER TABLE ONLY public.orders
    ADD CONSTRAINT orders_company_id_ended_by_fkey FOREIGN KEY (company_id, ended_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.orders
    ADD CONSTRAINT orders_company_id_owner_id_fkey FOREIGN KEY (company_id, owner_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.orders
    ADD CONSTRAINT orders_company_id_reviewed_by_fkey FOREIGN KEY (company_id, reviewed_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.orders
    ADD CONSTRAINT orders_company_id_source_quotation_id_source_version_id_fkey FOREIGN KEY (company_id, source_quotation_id, source_version_id) REFERENCES public.quotation_versions(company_id, quotation_id, id);

ALTER TABLE ONLY public.orders
    ADD CONSTRAINT orders_created_by_fkey FOREIGN KEY (created_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.orders
    ADD CONSTRAINT orders_updated_by_fkey FOREIGN KEY (updated_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.personal_api_tokens
    ADD CONSTRAINT personal_api_tokens_user_id_fkey FOREIGN KEY (user_id) REFERENCES public.users(id);

ALTER TABLE ONLY public.print_template_analysis_jobs
    ADD CONSTRAINT print_template_analysis_jobs_company_id_revision_id_fkey FOREIGN KEY (company_id, revision_id) REFERENCES public.print_template_revisions(company_id, id);

ALTER TABLE ONLY public.print_template_analysis_jobs
    ADD CONSTRAINT print_template_analysis_jobs_company_id_template_id_fkey FOREIGN KEY (company_id, template_id) REFERENCES public.print_templates(company_id, id);

ALTER TABLE ONLY public.print_template_analysis_jobs
    ADD CONSTRAINT print_template_analysis_jobs_created_by_fkey FOREIGN KEY (created_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.print_template_mappings
    ADD CONSTRAINT print_template_mappings_company_id_revision_id_fkey FOREIGN KEY (company_id, revision_id) REFERENCES public.print_template_revisions(company_id, id);

ALTER TABLE ONLY public.print_template_mappings
    ADD CONSTRAINT print_template_mappings_created_by_fkey FOREIGN KEY (created_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.print_template_publications
    ADD CONSTRAINT print_template_publications_company_id_template_id_fkey FOREIGN KEY (company_id, template_id) REFERENCES public.print_templates(company_id, id);

ALTER TABLE ONLY public.print_template_publications
    ADD CONSTRAINT print_template_publications_company_id_trial_id_fkey FOREIGN KEY (company_id, trial_id) REFERENCES public.print_template_trials(company_id, id);

ALTER TABLE ONLY public.print_template_publications
    ADD CONSTRAINT print_template_publications_created_by_fkey FOREIGN KEY (created_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.print_template_revisions
    ADD CONSTRAINT print_template_revisions_company_id_template_id_fkey FOREIGN KEY (company_id, template_id) REFERENCES public.print_templates(company_id, id);

ALTER TABLE ONLY public.print_template_revisions
    ADD CONSTRAINT print_template_revisions_created_by_fkey FOREIGN KEY (created_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.print_template_trial_files
    ADD CONSTRAINT print_template_trial_files_company_id_trial_id_fkey FOREIGN KEY (company_id, trial_id) REFERENCES public.print_template_trials(company_id, id);

ALTER TABLE ONLY public.print_template_trials
    ADD CONSTRAINT print_template_trials_company_id_template_id_fkey FOREIGN KEY (company_id, template_id) REFERENCES public.print_templates(company_id, id);

ALTER TABLE ONLY public.print_template_trials
    ADD CONSTRAINT print_template_trials_created_by_fkey FOREIGN KEY (created_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.print_templates
    ADD CONSTRAINT print_templates_created_by_fkey FOREIGN KEY (created_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.product_alias_submissions
    ADD CONSTRAINT product_alias_submissions_company_id_product_id_fkey FOREIGN KEY (company_id, product_id) REFERENCES public.products(company_id, id);

ALTER TABLE ONLY public.product_alias_submissions
    ADD CONSTRAINT product_alias_submissions_reviewed_by_fkey FOREIGN KEY (reviewed_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.product_alias_submissions
    ADD CONSTRAINT product_alias_submissions_submitted_by_fkey FOREIGN KEY (submitted_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.product_aliases
    ADD CONSTRAINT product_aliases_company_id_product_id_fkey FOREIGN KEY (company_id, product_id) REFERENCES public.products(company_id, id);

ALTER TABLE ONLY public.product_aliases
    ADD CONSTRAINT product_aliases_reviewed_by_fkey FOREIGN KEY (reviewed_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.product_images
    ADD CONSTRAINT product_images_company_id_product_id_fkey FOREIGN KEY (company_id, product_id) REFERENCES public.products(company_id, id);

ALTER TABLE ONLY public.product_images
    ADD CONSTRAINT product_images_created_by_fkey FOREIGN KEY (created_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.product_parameter_values
    ADD CONSTRAINT product_parameter_values_company_id_product_id_fkey FOREIGN KEY (company_id, product_id) REFERENCES public.products(company_id, id);

ALTER TABLE ONLY public.product_specifications
    ADD CONSTRAINT product_specifications_company_id_product_id_fkey FOREIGN KEY (company_id, product_id) REFERENCES public.products(company_id, id);

ALTER TABLE ONLY public.products
    ADD CONSTRAINT products_created_by_fkey FOREIGN KEY (created_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.products
    ADD CONSTRAINT products_updated_by_fkey FOREIGN KEY (updated_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.quotation_items
    ADD CONSTRAINT quotation_items_company_id_version_id_fkey FOREIGN KEY (company_id, version_id) REFERENCES public.quotation_versions(company_id, id);

ALTER TABLE ONLY public.quotation_versions
    ADD CONSTRAINT quotation_versions_company_id_quotation_id_fkey FOREIGN KEY (company_id, quotation_id) REFERENCES public.quotations(company_id, id);

ALTER TABLE ONLY public.quotation_versions
    ADD CONSTRAINT quotation_versions_reviewed_by_fkey FOREIGN KEY (reviewed_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.quotations
    ADD CONSTRAINT quotations_company_id_owner_id_fkey FOREIGN KEY (company_id, owner_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.quotations
    ADD CONSTRAINT quotations_created_by_fkey FOREIGN KEY (created_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.quotations
    ADD CONSTRAINT quotations_updated_by_fkey FOREIGN KEY (updated_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.restore_drills
    ADD CONSTRAINT restore_drills_company_id_created_by_fkey FOREIGN KEY (company_id, created_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.role_grants
    ADD CONSTRAINT role_grants_company_id_role_id_fkey FOREIGN KEY (company_id, role_id) REFERENCES public.roles(company_id, id);

ALTER TABLE ONLY public.sales_commands
    ADD CONSTRAINT sales_commands_actor_id_fkey FOREIGN KEY (actor_id) REFERENCES public.users(id);

ALTER TABLE ONLY public.service_completion_reversals
    ADD CONSTRAINT service_completion_reversals_company_id_completion_id_fkey FOREIGN KEY (company_id, completion_id) REFERENCES public.service_completions(company_id, id);

ALTER TABLE ONLY public.service_completion_reversals
    ADD CONSTRAINT service_completion_reversals_company_id_created_by_fkey FOREIGN KEY (company_id, created_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.service_completions
    ADD CONSTRAINT service_completions_company_id_created_by_fkey FOREIGN KEY (company_id, created_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.shipment_correction_items
    ADD CONSTRAINT shipment_correction_items_company_id_correction_id_shipmen_fkey FOREIGN KEY (company_id, correction_id, shipment_id) REFERENCES public.shipment_corrections(company_id, id, shipment_id);

ALTER TABLE ONLY public.shipment_correction_items
    ADD CONSTRAINT shipment_correction_items_company_id_shipment_id_shipment__fkey FOREIGN KEY (company_id, shipment_id, shipment_item_id) REFERENCES public.shipment_items(company_id, shipment_id, id);

ALTER TABLE ONLY public.shipment_corrections
    ADD CONSTRAINT shipment_corrections_created_by_fkey FOREIGN KEY (created_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.shipment_items
    ADD CONSTRAINT shipment_items_company_id_order_id_fkey FOREIGN KEY (company_id, order_id) REFERENCES public.orders(company_id, id);

ALTER TABLE ONLY public.shipment_items
    ADD CONSTRAINT shipment_items_loan_source_fk FOREIGN KEY (company_id, shipment_id, loan_id) REFERENCES public.shipments(company_id, id, loan_id);

ALTER TABLE ONLY public.shipment_items
    ADD CONSTRAINT shipment_items_product_fk FOREIGN KEY (company_id, product_id) REFERENCES public.products(company_id, id);

ALTER TABLE ONLY public.shipment_items
    ADD CONSTRAINT shipment_items_sku_fk FOREIGN KEY (company_id, product_id, specification_id) REFERENCES public.product_specifications(company_id, product_id, id);

ALTER TABLE ONLY public.shipment_items
    ADD CONSTRAINT shipment_items_source_fk FOREIGN KEY (company_id, shipment_id, source_kind) REFERENCES public.shipments(company_id, id, source_kind) DEFERRABLE;

ALTER TABLE ONLY public.shipment_receipt_files
    ADD CONSTRAINT shipment_receipt_files_linked_by_fkey FOREIGN KEY (linked_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.shipments
    ADD CONSTRAINT shipments_advance_actor_fk FOREIGN KEY (company_id, advance_approved_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.shipments
    ADD CONSTRAINT shipments_company_id_order_id_customer_id_fkey FOREIGN KEY (company_id, order_id, customer_id) REFERENCES public.orders(company_id, id, customer_id);

ALTER TABLE ONLY public.shipments
    ADD CONSTRAINT shipments_created_by_fkey FOREIGN KEY (created_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.shipments
    ADD CONSTRAINT shipments_owner_fk FOREIGN KEY (company_id, owner_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.shipments
    ADD CONSTRAINT shipments_updated_by_fkey FOREIGN KEY (updated_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.signing_parties
    ADD CONSTRAINT signing_parties_company_id_updated_by_fkey FOREIGN KEY (company_id, updated_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.sku_price_versions
    ADD CONSTRAINT sku_price_versions_created_by_fkey FOREIGN KEY (created_by) REFERENCES public.users(id);

ALTER TABLE ONLY public.stored_files
    ADD CONSTRAINT stored_files_company_id_created_by_fkey FOREIGN KEY (company_id, created_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.system_settings
    ADD CONSTRAINT system_settings_company_id_updated_by_fkey FOREIGN KEY (company_id, updated_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.template_defaults
    ADD CONSTRAINT template_defaults_company_id_updated_by_fkey FOREIGN KEY (company_id, updated_by) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.user_collaboration_profile_jobs
    ADD CONSTRAINT user_collaboration_profile_jobs_company_id_user_id_fkey FOREIGN KEY (company_id, user_id) REFERENCES public.user_collaboration_profiles(company_id, user_id);

ALTER TABLE ONLY public.user_collaboration_profiles
    ADD CONSTRAINT user_collaboration_profiles_company_id_user_id_fkey FOREIGN KEY (company_id, user_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.user_interface_preferences
    ADD CONSTRAINT user_interface_preferences_company_id_user_id_fkey FOREIGN KEY (company_id, user_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.user_roles
    ADD CONSTRAINT user_roles_company_id_user_id_fkey FOREIGN KEY (company_id, user_id) REFERENCES public.users(company_id, id);

ALTER TABLE ONLY public.weixin_media_chunks
    ADD CONSTRAINT weixin_media_chunks_message_id_fkey FOREIGN KEY (message_id) REFERENCES public.weixin_messages(id) ON DELETE CASCADE;

--
-- PostgreSQL database dump complete
--

INSERT INTO public.permissions VALUES ('business.setting', '管理业务配置（签约主体与单据流程）', false);
INSERT INTO public.permissions VALUES ('contract.amount.override', '调整合同约定总额并记录差异', true);
INSERT INTO public.permissions VALUES ('contract.amount.read', '查看合同金额与条款', true);
INSERT INTO public.permissions VALUES ('contract.approve', '批准合同', true);
INSERT INTO public.permissions VALUES ('contract.archive', '归档合同', true);
INSERT INTO public.permissions VALUES ('contract.attachment.read', '查看合同附件', true);
INSERT INTO public.permissions VALUES ('contract.attachment.remove', '移除合同普通附件', true);
INSERT INTO public.permissions VALUES ('contract.attachment.upload', '上传合同附件', true);
INSERT INTO public.permissions VALUES ('contract.cancel', '取消未签署合同', true);
INSERT INTO public.permissions VALUES ('contract.delete', '删除合同草稿', true);
INSERT INTO public.permissions VALUES ('contract.invoice.reverse', '冲销合同开票', true);
INSERT INTO public.permissions VALUES ('contract.invoice.write', '登记合同开票', true);
INSERT INTO public.permissions VALUES ('contract.print', '打印与导出合同', true);
INSERT INTO public.permissions VALUES ('contract.receipt.reverse', '冲销合同回款', true);
INSERT INTO public.permissions VALUES ('contract.receipt.write', '登记合同回款', true);
INSERT INTO public.permissions VALUES ('contract.recording.correct', '纠正合同录入', true);
INSERT INTO public.permissions VALUES ('contract.sign', '登记合同签署', true);
INSERT INTO public.permissions VALUES ('contract.terminate', '登记已签合同解除', true);
INSERT INTO public.permissions VALUES ('contract.view', '查看合同', true);
INSERT INTO public.permissions VALUES ('contract.write', '维护合同草稿', true);
INSERT INTO public.permissions VALUES ('customer.delete', '删除或停用客户', true);
INSERT INTO public.permissions VALUES ('customer.view', '查看客户', true);
INSERT INTO public.permissions VALUES ('customer.write', '维护客户', true);
INSERT INTO public.permissions VALUES ('deliverywork.assign', '指派无金额交付待办', true);
INSERT INTO public.permissions VALUES ('deliverywork.complete', '完成本人交付待办', true);
INSERT INTO public.permissions VALUES ('document.comment', '编写本人商业评论', true);
INSERT INTO public.permissions VALUES ('document.flow.act', '办理自定义审核与阶段流转', true);
INSERT INTO public.permissions VALUES ('document.share', '业务协作与交接', true);
INSERT INTO public.permissions VALUES ('knowledge.publish', '发布或撤回本人客户资料', false);
INSERT INTO public.permissions VALUES ('knowledge.remove', '移除本人知识资料', false);
INSERT INTO public.permissions VALUES ('knowledge.view', '查看知识资料', false);
INSERT INTO public.permissions VALUES ('knowledge.write', '上传与维护本人知识资料', false);
INSERT INTO public.permissions VALUES ('loan.delete', '删除未归还的租借记录', true);
INSERT INTO public.permissions VALUES ('loan.recording.correct', '纠正租借台账录入', true);
INSERT INTO public.permissions VALUES ('loan.return', '登记归还与结束租借', true);
INSERT INTO public.permissions VALUES ('loan.view', '查看租借台账', true);
INSERT INTO public.permissions VALUES ('loan.write', '登记与维护租借台账', true);
INSERT INTO public.permissions VALUES ('order.amount.read', '查看订单金额', true);
INSERT INTO public.permissions VALUES ('order.attachment.read', '查看订单附件', true);
INSERT INTO public.permissions VALUES ('order.attachment.remove', '移除订单普通附件', true);
INSERT INTO public.permissions VALUES ('order.attachment.upload', '上传订单附件', true);
INSERT INTO public.permissions VALUES ('order.cancel', '取消未履约订单', true);
INSERT INTO public.permissions VALUES ('order.close', '关闭已完成订单', true);
INSERT INTO public.permissions VALUES ('order.confirm', '确认销售订单', true);
INSERT INTO public.permissions VALUES ('order.delete', '删除直接订单草稿', true);
INSERT INTO public.permissions VALUES ('order.discount.approve', '复核直接订单优惠', true);
INSERT INTO public.permissions VALUES ('order.invoice.reverse', '冲销订单开票', true);
INSERT INTO public.permissions VALUES ('order.invoice.write', '登记订单开票', true);
INSERT INTO public.permissions VALUES ('order.price.override', '调整直接订单价格与整单优惠', true);
INSERT INTO public.permissions VALUES ('order.receipt.reverse', '冲销订单回款', true);
INSERT INTO public.permissions VALUES ('order.receipt.write', '登记订单回款', true);
INSERT INTO public.permissions VALUES ('order.recording.correct', '纠正销售订单录入', true);
INSERT INTO public.permissions VALUES ('order.reopen', '办理关闭后纠错', true);
INSERT INTO public.permissions VALUES ('order.replace', '创建关联替代订单', true);
INSERT INTO public.permissions VALUES ('order.service.complete', '确认与撤销服务完成', true);
INSERT INTO public.permissions VALUES ('order.terminate', '终止剩余交付', true);
INSERT INTO public.permissions VALUES ('order.view', '查看销售订单', true);
INSERT INTO public.permissions VALUES ('order.write', '创建订单与维护交付资料', true);
INSERT INTO public.permissions VALUES ('product.alias.review', '审核产品别名', false);
INSERT INTO public.permissions VALUES ('product.alias.submit', '提交产品叫法', false);
INSERT INTO public.permissions VALUES ('product.delete', '删除或停用产品资料', false);
INSERT INTO public.permissions VALUES ('product.price.read', '查看 SKU 价格', false);
INSERT INTO public.permissions VALUES ('product.price.write', '维护 SKU 价格', false);
INSERT INTO public.permissions VALUES ('product.view', '查看产品与型号', false);
INSERT INTO public.permissions VALUES ('product.write', '维护产品与分类', false);
INSERT INTO public.permissions VALUES ('quotation.accept', '记录报价接受或拒绝', true);
INSERT INTO public.permissions VALUES ('quotation.amount.read', '查看报价金额', true);
INSERT INTO public.permissions VALUES ('quotation.attachment.read', '查看报价附件', true);
INSERT INTO public.permissions VALUES ('quotation.attachment.remove', '移除报价普通附件', true);
INSERT INTO public.permissions VALUES ('quotation.attachment.upload', '上传报价附件', true);
INSERT INTO public.permissions VALUES ('quotation.convert', '报价转订单', true);
INSERT INTO public.permissions VALUES ('quotation.delete', '删除报价草稿', true);
INSERT INTO public.permissions VALUES ('quotation.discount.approve', '复核报价优惠', true);
INSERT INTO public.permissions VALUES ('quotation.issue', '发布报价', true);
INSERT INTO public.permissions VALUES ('quotation.price.override', '调整报价价格与整单优惠', true);
INSERT INTO public.permissions VALUES ('quotation.print', '打印与导出报价单', true);
INSERT INTO public.permissions VALUES ('quotation.view', '查看报价单', true);
INSERT INTO public.permissions VALUES ('quotation.write', '保存报价草稿', true);
INSERT INTO public.permissions VALUES ('shipment.attachment.read', '查看发货附件', true);
INSERT INTO public.permissions VALUES ('shipment.attachment.remove', '移除发货普通附件', true);
INSERT INTO public.permissions VALUES ('shipment.attachment.upload', '上传发货附件', true);
INSERT INTO public.permissions VALUES ('shipment.confirm', '确认实际发货', true);
INSERT INTO public.permissions VALUES ('shipment.correct', '批准发货冲正', true);
INSERT INTO public.permissions VALUES ('shipment.delete', '删除待发货单或已取消发货单', true);
INSERT INTO public.permissions VALUES ('shipment.overage.release', '批准订单超发及随货附加行', true);
INSERT INTO public.permissions VALUES ('shipment.print', '打印与导出发货单', true);
INSERT INTO public.permissions VALUES ('shipment.receive', '登记签收', true);
INSERT INTO public.permissions VALUES ('shipment.recording.correct', '纠正发货单录入', true);
INSERT INTO public.permissions VALUES ('shipment.release', '批准销售先行发货', true);
INSERT INTO public.permissions VALUES ('shipment.return', '登记实际退货', true);
INSERT INTO public.permissions VALUES ('shipment.view', '查看发货单', true);
INSERT INTO public.permissions VALUES ('shipment.write', '准备发货与取消草稿', true);
INSERT INTO public.permissions VALUES ('system.audit', '查看审计日志', false);
INSERT INTO public.permissions VALUES ('system.backup', '管理备份与隔离恢复演练', false);
INSERT INTO public.permissions VALUES ('system.delivery', '配置发货条件', false);
INSERT INTO public.permissions VALUES ('system.document.delete', '特殊删除已流转单据', false);
INSERT INTO public.permissions VALUES ('system.info', '查看运行状态', false);
INSERT INTO public.permissions VALUES ('system.maintenance', '执行维护与重试后台事件', false);
INSERT INTO public.permissions VALUES ('system.model', '配置 Agent 模型与策略', false);
INSERT INTO public.permissions VALUES ('system.number', '管理单据编号规则与年度', false);
INSERT INTO public.permissions VALUES ('system.role', '管理角色与授权', false);
INSERT INTO public.permissions VALUES ('system.setting', '管理品牌、显示与默认语言', false);
INSERT INTO public.permissions VALUES ('system.sqlfix', '执行紧急数据修复语句', false);
INSERT INTO public.permissions VALUES ('system.user', '管理用户', false);
INSERT INTO public.permissions VALUES ('template.manage', '上传、整理与试打打印模板', false);
INSERT INTO public.permissions VALUES ('template.publish', '发布或停用打印模板', false);
INSERT INTO public.permissions VALUES ('template.use', '使用已发布打印模板', false);
INSERT INTO public.permissions VALUES ('workitem.assign', '指派与管理商务待办', true);
INSERT INTO public.permissions VALUES ('workitem.complete', '处理本人商务待办', true);

-- Initialize the counter independently of any activity in the source database.
INSERT INTO public.agent_read_revision_base (revision) VALUES (0);
SELECT public.ensure_agent_read_revision_triggers();
