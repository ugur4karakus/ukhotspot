-- Cloud mode: login by SAML, session events by webhook, SMS provider chosen in the panel.
CREATE TABLE settings (key text PRIMARY KEY, value bytea NOT NULL, updated_at timestamptz NOT NULL DEFAULT now());
CREATE TABLE dhcp_leases (ip inet PRIMARY KEY, mac text NOT NULL, hostname text, seen_at timestamptz NOT NULL DEFAULT now());
GRANT SELECT, INSERT, UPDATE, DELETE ON settings, dhcp_leases TO hotspot_app;
GRANT INSERT, UPDATE ON radacct TO hotspot_app;
GRANT USAGE ON SEQUENCE radacct_radacctid_seq TO hotspot_app;
