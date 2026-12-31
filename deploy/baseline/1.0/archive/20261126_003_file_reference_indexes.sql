-- Unreferenced-file checks probe every reference table by file_id. PostgreSQL does not index
-- foreign keys automatically, so each probe was a sequential scan on large tables.
CREATE INDEX IF NOT EXISTS agent_access_uploads_file ON public.agent_access_uploads(file_id);
CREATE INDEX IF NOT EXISTS document_attachments_file ON public.document_attachments(file_id);
CREATE INDEX IF NOT EXISTS knowledge_versions_file ON public.knowledge_versions(file_id);
CREATE INDEX IF NOT EXISTS conversation_files_file ON public.conversation_files(file_id);
CREATE INDEX IF NOT EXISTS print_template_revisions_file ON public.print_template_revisions(file_id);
CREATE INDEX IF NOT EXISTS print_template_trial_files_file ON public.print_template_trial_files(file_id);
CREATE INDEX IF NOT EXISTS product_images_file ON public.product_images(file_id);
CREATE INDEX IF NOT EXISTS agent_artifact_files_file ON public.agent_artifact_files(file_id);
CREATE INDEX IF NOT EXISTS document_outputs_office_file ON public.document_outputs(office_file_id) WHERE office_file_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS document_outputs_pdf_file ON public.document_outputs(pdf_file_id) WHERE pdf_file_id IS NOT NULL;

-- Candidate scans must not walk every closed conversation or proposal.
CREATE INDEX IF NOT EXISTS agent_conversations_closed ON public.agent_conversations(id) WHERE closed;
CREATE INDEX IF NOT EXISTS agent_proposals_confirmed_conversation ON public.agent_proposals(company_id, conversation_id) WHERE state='confirmed';
CREATE INDEX IF NOT EXISTS knowledge_versions_origin_conversation ON public.knowledge_versions(company_id, (origin_json->>'ConversationId'));