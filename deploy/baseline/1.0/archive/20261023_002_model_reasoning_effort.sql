-- Keep existing revisions on provider defaults; new choices follow the revision/test/activate flow.
ALTER TABLE public.model_endpoint_versions
    ADD COLUMN reasoning_effort text NOT NULL DEFAULT '',
    ADD CONSTRAINT model_endpoint_versions_reasoning_effort_check
        CHECK (reasoning_effort IN ('', 'none', 'minimal', 'low', 'medium', 'high', 'xhigh', 'max')
            AND (api_format <> 'messages' OR reasoning_effort <> 'minimal'));
