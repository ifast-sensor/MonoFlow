-- Ordinal backstop mirrors FileUploadLimits.MessageFiles; the application constant stays the source of truth.
ALTER TABLE public.agent_turn_files DROP CONSTRAINT agent_turn_files_position_check;
ALTER TABLE public.agent_turn_files ADD CONSTRAINT agent_turn_files_position_check CHECK ("position" BETWEEN 1 AND 20);