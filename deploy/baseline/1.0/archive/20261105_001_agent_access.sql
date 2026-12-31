CREATE TABLE personal_api_tokens (
    id uuid PRIMARY KEY,
    company_id uuid NOT NULL REFERENCES companies(id),
    user_id uuid NOT NULL REFERENCES users(id),
    name text NOT NULL,
    digest text NOT NULL UNIQUE,
    created_at timestamptz NOT NULL DEFAULT now(),
    last_used_at timestamptz,
    revoked_at timestamptz
);
CREATE INDEX personal_api_tokens_owner ON personal_api_tokens(company_id,user_id);

-- Short-lived upload handles belong to the caller. Archiving consumes them in the business transaction.
CREATE TABLE agent_access_uploads (
    id uuid PRIMARY KEY,
    company_id uuid NOT NULL REFERENCES companies(id),
    user_id uuid NOT NULL REFERENCES users(id),
    file_id uuid NOT NULL REFERENCES stored_files(id),
    expires_at timestamptz NOT NULL DEFAULT now() + interval '1 day'
);
CREATE INDEX agent_access_uploads_expiry ON agent_access_uploads(expires_at);
