-- Mention notices reuse the inbox and retain the message for navigation and cleanup.
ALTER TABLE public.conversation_notices ADD COLUMN IF NOT EXISTS turn_id uuid;
DO $$ BEGIN
 IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname='conversation_notices_turn_fkey' AND conrelid='public.conversation_notices'::regclass) THEN
  ALTER TABLE public.conversation_notices ADD CONSTRAINT conversation_notices_turn_fkey
   FOREIGN KEY (company_id,conversation_id,turn_id) REFERENCES public.agent_turns(company_id,conversation_id,id) ON DELETE CASCADE;
 END IF;
END $$;
CREATE UNIQUE INDEX IF NOT EXISTS conversation_mention_recipient ON public.conversation_notices(company_id,user_id,turn_id) WHERE turn_id IS NOT NULL;
