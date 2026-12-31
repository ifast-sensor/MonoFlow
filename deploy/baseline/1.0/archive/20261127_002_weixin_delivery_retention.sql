-- Keep replay protection for the lifetime of the binding, independently of queue retention.
CREATE TABLE weixin_seen (
 binding_id uuid NOT NULL REFERENCES weixin_bindings(id) ON DELETE CASCADE,
 external_id text NOT NULL,
 PRIMARY KEY(binding_id,external_id)
);
INSERT INTO weixin_seen(binding_id,external_id) SELECT binding_id,external_id FROM weixin_messages;
ALTER TABLE weixin_messages DROP CONSTRAINT weixin_messages_binding_id_external_id_key;
ALTER TABLE weixin_messages ADD COLUMN completed_at timestamptz;
UPDATE weixin_messages SET completed_at=now() WHERE phase='done';
CREATE INDEX weixin_completed_at ON weixin_messages(completed_at) WHERE phase='done';
