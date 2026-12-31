-- Keep a tombstone for assistant/audit references; used publications still back historical outputs.
ALTER TABLE print_templates ADD COLUMN deleted_at timestamptz;
