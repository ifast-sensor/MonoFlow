-- Database-local generation for conversation view caching. Cluster-wide transaction snapshots
-- change when another database writes; transactional shards change only when this database commits.
CREATE TABLE public.agent_read_revision_counters (
    shard smallint PRIMARY KEY,
    revision bigint NOT NULL
);
INSERT INTO public.agent_read_revision_counters(shard,revision) SELECT value,0 FROM generate_series(0,63) AS value;

CREATE FUNCTION public.bump_agent_read_revision() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,public AS $$
BEGIN
 -- Deferred row triggers can fire many times; each transaction advances its shard only once.
 IF current_setting('monoflow.agent_revision_bumped',true)='1' THEN RETURN NULL; END IF;
 UPDATE public.agent_read_revision_counters SET revision=revision+1 WHERE shard=mod(pg_backend_pid(),64);
 PERFORM set_config('monoflow.agent_revision_bumped','1',true);
 RETURN NULL;
END;
$$;

CREATE FUNCTION public.agent_read_revision() RETURNS text
LANGUAGE sql STABLE SECURITY DEFINER SET search_path=pg_catalog,public AS $$
 SELECT coalesce(sum(revision),0)::text FROM public.agent_read_revision_counters
$$;

CREATE FUNCTION public.ensure_agent_read_revision_triggers() RETURNS void
LANGUAGE plpgsql SET search_path=pg_catalog,public AS $revision$
DECLARE target record;
BEGIN
 FOR target IN
  SELECT c.oid,c.relkind,c.oid::regclass AS relation
  FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
  WHERE n.nspname='public' AND c.relkind IN ('r','p') AND c.relname<>'agent_read_revision_counters'
 LOOP
  IF target.relkind='r' AND NOT EXISTS(SELECT 1 FROM pg_trigger t WHERE t.tgrelid=target.oid AND t.tgname='agent_read_revision_changed' AND NOT t.tgisinternal) THEN
   EXECUTE format('CREATE CONSTRAINT TRIGGER agent_read_revision_changed AFTER INSERT OR UPDATE OR DELETE ON %s DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION public.bump_agent_read_revision()',target.relation);
  END IF;
  IF NOT EXISTS(SELECT 1 FROM pg_trigger t WHERE t.tgrelid=target.oid AND t.tgname='agent_read_revision_truncated' AND NOT t.tgisinternal) THEN
   EXECUTE format('CREATE TRIGGER agent_read_revision_truncated AFTER TRUNCATE ON %s FOR EACH STATEMENT EXECUTE FUNCTION public.bump_agent_read_revision()',target.relation);
  END IF;
 END LOOP;
END;
$revision$;

SELECT public.ensure_agent_read_revision_triggers();
