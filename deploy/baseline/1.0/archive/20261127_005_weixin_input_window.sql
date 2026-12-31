-- Existing queued messages have no reliable arrival time.
ALTER TABLE weixin_messages ADD COLUMN received_at timestamptz;
ALTER TABLE weixin_messages ALTER COLUMN received_at SET DEFAULT clock_timestamp();
CREATE INDEX weixin_inbound_sequence ON weixin_messages(binding_id,sequence) WHERE external_id LIKE 'in/%';
