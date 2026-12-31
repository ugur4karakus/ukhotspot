-- One row per finished day of the traffic log. The files are in logs/: they are far too large for the database.
CREATE TABLE traffic_seals (
  day         date PRIMARY KEY,
  row_count   bigint NOT NULL,
  prev_sha256 text NOT NULL,
  file_sha256 text NOT NULL,
  sha256      text NOT NULL,   -- of the seal text, which holds the two hashes above
  created_at  timestamptz NOT NULL DEFAULT now()
);
GRANT SELECT, INSERT ON traffic_seals TO hotspot_app;
