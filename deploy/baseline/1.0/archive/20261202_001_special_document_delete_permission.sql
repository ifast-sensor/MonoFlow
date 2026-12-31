INSERT INTO public.permissions (code, label, scoped)
VALUES ('system.document.delete', '特殊删除已流转单据', false)
ON CONFLICT (code) DO UPDATE SET label = excluded.label, scoped = excluded.scoped;
