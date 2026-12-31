-- 报价和订单补标题：合同早有 contract_versions.title，列表里也是「合同标题」列；
-- 报价/订单此前只能靠单号和客户辨认，同一客户多单时分不清是哪一单。
ALTER TABLE public.orders ADD COLUMN IF NOT EXISTS title text NOT NULL DEFAULT '';
ALTER TABLE public.quotation_versions ADD COLUMN IF NOT EXISTS title text NOT NULL DEFAULT '';
