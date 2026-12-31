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
    CONSTRAINT maintenance_sql_jobs_company_id_fkey FOREIGN KEY (company_id) REFERENCES public.companies(id),
    CONSTRAINT maintenance_sql_jobs_actor_id_fkey FOREIGN KEY (actor_id) REFERENCES public.users(id),
    CONSTRAINT maintenance_sql_jobs_backup_set_id_fkey FOREIGN KEY (backup_set_id) REFERENCES public.backup_sets(id) ON DELETE SET NULL
);

CREATE INDEX maintenance_sql_jobs_history ON public.maintenance_sql_jobs USING btree (company_id, created_at DESC, id DESC);

CREATE INDEX maintenance_sql_jobs_preview ON public.maintenance_sql_jobs USING btree (company_id, state, expires_at);

INSERT INTO public.permissions VALUES ('system.sqlfix', '执行紧急数据修复语句', false) ON CONFLICT (code) DO UPDATE SET label=excluded.label, scoped=excluded.scoped;

INSERT INTO public.role_grants(company_id, role_id, permission, scope)
SELECT company_id, role_id, 'system.sqlfix', 'All' FROM public.role_grants WHERE permission='system.backup'
ON CONFLICT (role_id, permission) DO NOTHING;
