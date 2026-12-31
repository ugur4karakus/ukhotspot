-- A guest whose SMS code was right and who now waits for somebody of the venue. used_at: the approval opened a session.
CREATE TABLE approvals (
  id         uuid PRIMARY KEY,
  site       text NOT NULL,
  phone      text NOT NULL,
  person     text,
  reference  text,
  created_at timestamptz NOT NULL DEFAULT now(),
  expires_at timestamptz NOT NULL,
  decision   text CHECK (decision IN ('approved', 'rejected')),
  minutes    int,
  decided_by text,
  decided_at timestamptz,
  used_at    timestamptz
);
CREATE INDEX ON approvals (phone, site);
CREATE INDEX ON approvals (created_at);
CREATE TABLE allowed_phones (phone text PRIMARY KEY, note text NOT NULL DEFAULT '', created_at timestamptz NOT NULL DEFAULT now());
CREATE TABLE blocked_macs (mac text PRIMARY KEY, reason text NOT NULL DEFAULT '', created_at timestamptz NOT NULL DEFAULT now());
-- What was done in the panel, by whom. The application can add rows but not change them; it deletes them only with the other records.
CREATE TABLE audit (
  id bigserial PRIMARY KEY, at timestamptz NOT NULL DEFAULT now(), who text NOT NULL, ip text, ok boolean NOT NULL, action text NOT NULL, detail text NOT NULL DEFAULT ''
);
CREATE INDEX ON audit (at);
-- super: everything. ofis: every branch, no settings and no panel accounts. hotspot: the named branches only.
ALTER TABLE panel_users ADD COLUMN role text NOT NULL DEFAULT 'hotspot' CHECK (role IN ('super', 'ofis', 'hotspot')),
  DROP CONSTRAINT panel_users_sites_check, ADD CHECK (role <> 'hotspot' OR cardinality(sites) > 0);
-- Whom an SMS guest visits, and who let the guest in.
ALTER TABLE access_grants ADD COLUMN reference text, ADD COLUMN approved_by text;
GRANT SELECT, INSERT, UPDATE, DELETE ON approvals, allowed_phones, blocked_macs TO hotspot_app;
GRANT SELECT, INSERT, DELETE ON audit TO hotspot_app;
GRANT USAGE ON SEQUENCE audit_id_seq TO hotspot_app;
