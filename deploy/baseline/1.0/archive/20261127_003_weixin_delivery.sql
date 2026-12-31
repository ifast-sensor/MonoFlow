ALTER TABLE weixin_messages DROP CONSTRAINT weixin_messages_phase_check,
 ADD CONSTRAINT weixin_messages_phase_check CHECK (phase IN ('media','notice','input','welcome','answer','receipt','outputs','file','done','failed')),
 ADD COLUMN failures integer NOT NULL DEFAULT 0,
 ADD COLUMN failure text NOT NULL DEFAULT '';

-- Existing input payloads are sealed. Classify them in the media worker after upgrading.
UPDATE weixin_messages SET phase='media' WHERE phase='input';
CREATE TABLE weixin_media_chunks (
 message_id uuid NOT NULL REFERENCES weixin_messages(id) ON DELETE CASCADE,
 upload_id uuid NOT NULL, part integer NOT NULL, data bytea NOT NULL,
 PRIMARY KEY(message_id,upload_id,part)
);
DROP INDEX weixin_pending;
CREATE INDEX weixin_pending ON weixin_messages(binding_id,sequence) WHERE phase NOT IN ('done','failed');
DROP INDEX weixin_completed_at;
CREATE INDEX weixin_completed_at ON weixin_messages(completed_at) WHERE phase IN ('done','failed');
