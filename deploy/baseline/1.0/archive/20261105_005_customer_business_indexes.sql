-- Customer-scoped business entry points and bounded list summaries.
CREATE INDEX orders_customer_business ON orders(company_id,customer_id,updated_at DESC,id);
CREATE INDEX quotations_customer_business ON quotations(company_id,customer_id,updated_at DESC,id);
CREATE INDEX contracts_customer_business ON contracts(company_id,customer_id,updated_at DESC,id);
CREATE INDEX customer_contacts_active_directory ON customer_contacts(company_id,customer_id,is_primary DESC,id)
    WHERE active AND removed_at IS NULL;
