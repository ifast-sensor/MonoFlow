CREATE TABLE weixin_bindings (
 id uuid PRIMARY KEY, user_id uuid NOT NULL UNIQUE REFERENCES users(id) ON DELETE CASCADE,
 conversation_id uuid NOT NULL UNIQUE REFERENCES agent_conversations(id) ON DELETE CASCADE,
 peer text NOT NULL UNIQUE, bot text NOT NULL, generation uuid NOT NULL,
 credential text NOT NULL, endpoint text NOT NULL, site text NOT NULL, cursor text NOT NULL DEFAULT '',
 reply_context text NOT NULL DEFAULT '', state text NOT NULL CHECK (state IN ('pairing','active','offline')), challenge text NOT NULL,
 deadline timestamptz NOT NULL, attempts int NOT NULL DEFAULT 0
);
CREATE TABLE weixin_messages (
 id uuid PRIMARY KEY, binding_id uuid NOT NULL REFERENCES weixin_bindings(id) ON DELETE CASCADE,
 external_id text NOT NULL, payload text NOT NULL, phase text NOT NULL CHECK (phase IN ('input','welcome','answer','receipt','outputs','file','done')),
 retry_after timestamptz NOT NULL DEFAULT '-infinity',
 sequence bigint GENERATED ALWAYS AS IDENTITY, proposal_id uuid,
 UNIQUE(binding_id,external_id)
);
CREATE INDEX weixin_pending ON weixin_messages(binding_id,sequence) WHERE phase<>'done';
