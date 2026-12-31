-- People of a branch who sign in to the panel and see only their own branch.
CREATE TABLE panel_users (
  username      text PRIMARY KEY,
  full_name     text NOT NULL,
  password_hash bytea NOT NULL,
  sites         text[] NOT NULL CHECK (cardinality(sites) > 0),
  created_at    timestamptz NOT NULL DEFAULT now()
);
GRANT SELECT, INSERT, UPDATE, DELETE ON panel_users TO hotspot_app;
-- NULL: valid everywhere.
ALTER TABLE vouchers ADD COLUMN site text;
