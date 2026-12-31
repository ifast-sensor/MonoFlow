-- Optional business title; empty values retain the existing source/customer title rules.
ALTER TABLE shipments ADD COLUMN title varchar(120) NOT NULL DEFAULT '';
