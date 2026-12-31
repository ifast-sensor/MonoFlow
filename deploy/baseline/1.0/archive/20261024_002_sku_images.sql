-- Existing images remain shared model photos; a SKU may explicitly reuse one image.
ALTER TABLE public.product_images ADD COLUMN is_shared boolean NOT NULL DEFAULT true;
ALTER TABLE public.product_images ADD CONSTRAINT product_image_cover_scope CHECK (NOT is_cover OR is_shared);
ALTER TABLE public.product_images ADD CONSTRAINT product_image_owner_key UNIQUE(company_id,product_id,id);
ALTER TABLE public.product_specifications ADD COLUMN image_id uuid;
ALTER TABLE public.product_specifications ADD CONSTRAINT specification_image_owner_fk
 FOREIGN KEY(company_id,product_id,image_id) REFERENCES public.product_images(company_id,product_id,id);
CREATE INDEX specification_image_lookup ON public.product_specifications(image_id) WHERE image_id IS NOT NULL AND removed_at IS NULL;
CREATE OR REPLACE VIEW public.product_images_read AS
 SELECT b.id,b.company_id,b.product_id,b.caption,b.is_cover,b.sort_order,b.active,b.created_by,b.created_at,b.file_id,
 f.id AS file_key,f.content_type,f.size,f.sha256,b.is_shared
 FROM public.product_images b JOIN public.stored_files f ON f.company_id=b.company_id AND f.id=b.file_id;

-- The existing image proposal handler must also be accepted by the database.
-- Preserve any previously deployed allowed operations while adding this pair.
DO $$
DECLARE predicate text;
BEGIN
 SELECT pg_get_expr(conbin,conrelid) INTO STRICT predicate FROM pg_constraint
 WHERE conrelid='public.agent_proposals'::regclass AND conname='agent_proposals_operation_check';
 ALTER TABLE public.agent_proposals DROP CONSTRAINT agent_proposals_operation_check;
 EXECUTE format('ALTER TABLE public.agent_proposals ADD CONSTRAINT agent_proposals_operation_check CHECK ((%s) OR (kind = ''product'' AND operation = ''image''))',predicate);
END $$;
