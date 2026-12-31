ALTER TABLE agent_conversations ADD COLUMN temporary_chat boolean NOT NULL DEFAULT false;
ALTER TABLE user_collaboration_profiles
  ADD COLUMN memory_enabled boolean NOT NULL DEFAULT true,
  ADD COLUMN learn_memory boolean NOT NULL DEFAULT true,
  ADD COLUMN recall_history boolean NOT NULL DEFAULT true;
UPDATE user_collaboration_profiles SET memory_enabled=false,learn_memory=false,recall_history=false WHERE NOT enabled;

-- A NULL owner is reserved for company-wide entries published by an administrator.
CREATE TABLE agent_memories (
  id uuid PRIMARY KEY,
  company_id uuid NOT NULL REFERENCES companies(id),
  user_id uuid,
  content text NOT NULL CHECK (char_length(content) BETWEEN 1 AND 300),
  category text NOT NULL CHECK (category IN ('preference','context','alias','convention')),
  source text NOT NULL CHECK (source IN ('manual','explicit','learned')),
  source_turn_id uuid,
  pending text NOT NULL DEFAULT '' CHECK (pending IN ('','save','update','forget')),
  target_id uuid REFERENCES agent_memories(id) ON DELETE CASCADE,
  target_revision bigint,
  revision bigint NOT NULL DEFAULT 1,
  created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
  updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
  FOREIGN KEY (company_id,user_id) REFERENCES users(company_id,id),
  FOREIGN KEY (company_id,source_turn_id) REFERENCES agent_turns(company_id,id),
  CHECK (user_id IS NOT NULL OR (source='manual' AND source_turn_id IS NULL AND pending='')),
  CHECK ((pending IN ('update','forget'))=(target_id IS NOT NULL AND target_revision IS NOT NULL)),
  CHECK (pending='' OR source_turn_id IS NOT NULL)
);
CREATE INDEX agent_memories_owner ON agent_memories(company_id,user_id,updated_at DESC);
CREATE INDEX agent_memories_source ON agent_memories(company_id,source_turn_id) WHERE source_turn_id IS NOT NULL;
CREATE INDEX agent_memories_target ON agent_memories(target_id) WHERE target_id IS NOT NULL;
CREATE UNIQUE INDEX agent_personal_memory_unique ON agent_memories(company_id,user_id,lower(content)) WHERE pending='' AND user_id IS NOT NULL;
CREATE UNIQUE INDEX agent_company_memory_unique ON agent_memories(company_id,lower(content)) WHERE pending='' AND user_id IS NULL;
CREATE INDEX agent_turns_personal_recall ON agent_turns(company_id,author_id,created_at DESC,id DESC)
  WHERE state='ready' AND deleted_at IS NULL AND invoke_agent;
