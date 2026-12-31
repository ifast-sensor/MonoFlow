-- 用户联系方式与单据经办人快照：历史单据只回填经办人姓名，电话/邮箱留空，不从主体档案补值。
ALTER TABLE public.users ADD COLUMN phone text NOT NULL DEFAULT '';
ALTER TABLE public.users ADD COLUMN email text NOT NULL DEFAULT '';
ALTER TABLE public.quotation_versions ADD COLUMN handler_name text NOT NULL DEFAULT '';
ALTER TABLE public.quotation_versions ADD COLUMN handler_phone text NOT NULL DEFAULT '';
ALTER TABLE public.quotation_versions ADD COLUMN handler_email text NOT NULL DEFAULT '';
ALTER TABLE public.contract_versions ADD COLUMN handler_name text NOT NULL DEFAULT '';
ALTER TABLE public.contract_versions ADD COLUMN handler_phone text NOT NULL DEFAULT '';
ALTER TABLE public.contract_versions ADD COLUMN handler_email text NOT NULL DEFAULT '';
UPDATE public.quotation_versions v SET handler_name = u.name
FROM public.quotations q JOIN public.users u ON u.id = q.owner_id AND u.company_id = q.company_id
WHERE v.quotation_id = q.id AND v.company_id = q.company_id;
UPDATE public.contract_versions v SET handler_name = u.name
FROM public.contracts c JOIN public.users u ON u.id = c.owner_id AND u.company_id = c.company_id
WHERE v.contract_id = c.id AND v.company_id = c.company_id;