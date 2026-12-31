-- 合同类型与归档来源分开；旧合同不按标题推断租赁。租借仍使用原 loans 台账。
ALTER TABLE contracts ADD COLUMN business_kind text NOT NULL DEFAULT 'other' CHECK (business_kind IN ('sale','rental','other'));
UPDATE contracts SET business_kind='sale' WHERE order_id IS NOT NULL;
ALTER TABLE loans ADD COLUMN purpose text NOT NULL DEFAULT 'borrow' CHECK (purpose IN ('borrow','rental'));
ALTER TABLE loans ADD COLUMN contract_id uuid;
ALTER TABLE loans ADD CONSTRAINT loans_contract_company_fk FOREIGN KEY(company_id,contract_id) REFERENCES contracts(company_id,id);
CREATE INDEX loans_contract_idx ON loans(company_id,contract_id) WHERE contract_id IS NOT NULL;
