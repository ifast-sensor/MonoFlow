-- 保留所有历史版本和记账外键。
ALTER TABLE model_endpoints
  ADD COLUMN deleted_at timestamptz,
  ADD CONSTRAINT deleted_model_inactive CHECK (deleted_at IS NULL OR active_version_id IS NULL);

-- 会话及模板分析有独立的运行记录。其余短请求按调用登记，允许并发，进程异常退出后自动过期。
CREATE TABLE model_call_leases (
  id uuid PRIMARY KEY,
  company_id uuid NOT NULL,
  model_version_id uuid NOT NULL,
  deadline timestamptz NOT NULL,
  FOREIGN KEY (company_id,model_version_id) REFERENCES model_endpoint_versions(company_id,id)
);
