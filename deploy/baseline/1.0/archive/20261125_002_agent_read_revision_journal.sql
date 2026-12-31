-- Replace shared counter updates with transaction-local append-only writes. This also
-- upgrades installations that have already applied the first revision migration.
SET CONSTRAINTS agent_read_revision_changed IMMEDIATE;
DO $$
DECLARE t record;
BEGIN
 FOR t IN SELECT tgrelid::regclass AS relation,tgname FROM pg_trigger
          WHERE tgname IN ('agent_read_revision_changed','agent_read_revision_truncated') AND NOT tgisinternal
 LOOP EXECUTE format('DROP TRIGGER %I ON %s',t.tgname,t.relation); END LOOP;
END;
$$;

CREATE TABLE public.agent_read_revision_base (
 id boolean PRIMARY KEY DEFAULT true CHECK(id),
 revision bigint NOT NULL
);
INSERT INTO public.agent_read_revision_base(revision) SELECT coalesce(sum(revision),0) FROM public.agent_read_revision_counters;
-- No shared row or uniqueness check on the write path. One visible row per changed transaction.
CREATE TABLE public.agent_read_revision_changes (changed boolean NOT NULL DEFAULT true CHECK(changed));

CREATE OR REPLACE FUNCTION public.bump_agent_read_revision() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,public AS $$
BEGIN
 IF current_setting('monoflow.agent_revision_logged',true)='1' THEN RETURN NULL; END IF;
 INSERT INTO public.agent_read_revision_changes DEFAULT VALUES;
 PERFORM set_config('monoflow.agent_revision_logged','1',true);
 RETURN NULL;
END;
$$;

CREATE OR REPLACE FUNCTION public.agent_read_revision() RETURNS text
LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,public AS $$
 SELECT (revision+(SELECT count(*) FROM public.agent_read_revision_changes))::text FROM public.agent_read_revision_base WHERE id
$$;

-- Only the background compactor locks the base. Removal and accumulation are atomic,
-- so neither compaction nor an uncommitted writer changes a reader's version.
CREATE FUNCTION public.compact_agent_read_revision() RETURNS bigint
LANGUAGE plpgsql SET search_path=pg_catalog,public AS $$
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

CREATE OR REPLACE FUNCTION public.ensure_agent_read_revision_triggers() RETURNS void
LANGUAGE plpgsql SET search_path=pg_catalog,public AS $$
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
DROP TABLE public.agent_read_revision_counters;
SELECT public.ensure_agent_read_revision_triggers();
