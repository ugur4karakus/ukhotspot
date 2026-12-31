-- Tickets handed out by the business. The time runs from the first use.
CREATE TABLE vouchers (
  code        text PRIMARY KEY,
  label       text NOT NULL,
  minutes     int NOT NULL,
  max_logins  int NOT NULL,
  logins      int NOT NULL DEFAULT 0,
  first_used  timestamptz,
  created_at  timestamptz NOT NULL DEFAULT now(),
  cancelled   boolean NOT NULL DEFAULT false
);
CREATE INDEX ON vouchers (created_at);
ALTER TABLE access_grants ADD COLUMN site text;
-- Several gateways may use the same private addresses.
ALTER TABLE dhcp_leases ADD COLUMN gateway text NOT NULL DEFAULT '';
ALTER TABLE dhcp_leases DROP CONSTRAINT dhcp_leases_pkey, ADD PRIMARY KEY (gateway, ip);
GRANT SELECT, INSERT, UPDATE, DELETE ON vouchers TO hotspot_app;
