-- SKU 级品牌：空值沿用产品默认品牌，已有数据不回填。
ALTER TABLE public.product_specifications ADD COLUMN brand_id uuid;
ALTER TABLE public.product_specifications ADD CONSTRAINT product_specifications_company_id_brand_id_fkey FOREIGN KEY (company_id, brand_id) REFERENCES public.product_brands(company_id, id);
