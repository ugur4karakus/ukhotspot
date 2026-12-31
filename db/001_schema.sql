-- One row per SMS code. The code itself is never stored, only its HMAC.
CREATE TABLE otp_challenges (
  id           uuid PRIMARY KEY,
  phone        text NOT NULL,
  code_hash    bytea NOT NULL,
  client_mac   text,
  client_ip    inet,
  ssid         text,
  terms_version text NOT NULL,
  sms_status   text NOT NULL DEFAULT 'pending',
  attempts     int NOT NULL DEFAULT 0,
  created_at   timestamptz NOT NULL DEFAULT now(),
  expires_at   timestamptz NOT NULL,
  verified_at  timestamptz
);
CREATE INDEX ON otp_challenges (phone, created_at);
CREATE INDEX ON otp_challenges (created_at);

-- One-time RADIUS credential handed to the gateway after a verified code.
CREATE TABLE access_grants (
  id              bigserial PRIMARY KEY,
  username        text NOT NULL UNIQUE,
  password        text,
  phone           text,          -- SMS login
  person          text,          -- full name, login with an account
  client_mac      text,
  client_ip       inet,
  ssid            text,
  gateway         text NOT NULL,
  terms_version   text NOT NULL,
  session_seconds int NOT NULL,
  created_at      timestamptz NOT NULL DEFAULT now(),
  expires_at      timestamptz NOT NULL,
  used_at         timestamptz
);
CREATE INDEX ON access_grants (phone);
CREATE INDEX ON access_grants (created_at);

-- Accounts opened by the administrator. password_hash = 16 bytes salt + PBKDF2-SHA256.
CREATE TABLE local_users (
  username      text PRIMARY KEY,
  full_name     text NOT NULL,
  password_hash bytea NOT NULL,
  enabled       boolean NOT NULL DEFAULT true,
  valid_until   timestamptz,
  failures      int NOT NULL DEFAULT 0,
  last_attempt  timestamptz NOT NULL DEFAULT 'epoch',
  created_at    timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE blocked_phones (
  phone      text PRIMARY KEY,
  reason     text NOT NULL DEFAULT '',
  created_at timestamptz NOT NULL DEFAULT now()
);

-- Daily access log files, each hash covering the previous one.
CREATE TABLE log_seals (
  day         date PRIMARY KEY,
  row_count   int NOT NULL,
  prev_sha256 text NOT NULL,
  sha256      text NOT NULL,
  created_at  timestamptz NOT NULL DEFAULT now()
);

-- FreeRADIUS 3.2 accounting tables (upstream schema).
CREATE TABLE radacct (
  RadAcctId bigserial PRIMARY KEY, AcctSessionId text NOT NULL, AcctUniqueId text NOT NULL UNIQUE,
  UserName text, Realm text, NASIPAddress inet NOT NULL, NASPortId text, NASPortType text,
  AcctStartTime timestamptz, AcctUpdateTime timestamptz, AcctStopTime timestamptz,
  AcctInterval bigint, AcctSessionTime bigint, AcctAuthentic text, ConnectInfo_start text, ConnectInfo_stop text,
  AcctInputOctets bigint, AcctOutputOctets bigint, CalledStationId text, CallingStationId text,
  AcctTerminateCause text, ServiceType text, FramedProtocol text, FramedIPAddress inet, FramedIPv6Address inet,
  FramedIPv6Prefix inet, FramedInterfaceId text, DelegatedIPv6Prefix inet, Class text
);
CREATE INDEX ON radacct (AcctUniqueId) WHERE AcctStopTime IS NULL;
CREATE INDEX ON radacct (NASIPAddress, AcctStartTime) WHERE AcctStopTime IS NULL;
CREATE INDEX ON radacct (AcctStartTime);
CREATE INDEX ON radacct (AcctStopTime);
CREATE INDEX ON radacct (UserName);
CREATE TABLE nasreload (NASIPAddress inet PRIMARY KEY, ReloadTime timestamptz NOT NULL);
CREATE TABLE radpostauth (
  id bigserial PRIMARY KEY, username text NOT NULL, pass text, reply text, CalledStationId text,
  CallingStationId text, authdate timestamptz NOT NULL DEFAULT now(), Class text
);
CREATE INDEX ON radpostauth (authdate);

-- What FreeRADIUS may see: only credentials that can still be used.
CREATE VIEW radius_check AS
  SELECT g.id, g.username, 'Cleartext-Password'::text AS attribute, ':='::text AS op, g.password AS value
  FROM access_grants g
  WHERE g.used_at IS NULL AND g.password IS NOT NULL AND g.expires_at > now()
    AND NOT EXISTS (SELECT 1 FROM blocked_phones b WHERE b.phone = g.phone);
CREATE VIEW radius_reply AS
  SELECT g.id, g.username, 'Session-Timeout'::text AS attribute, ':='::text AS op, g.session_seconds::text AS value
  FROM access_grants g WHERE g.expires_at > now()
  UNION ALL
  SELECT g.id, g.username, 'Fortinet-Group-Name', ':=', 'misafir'
  FROM access_grants g WHERE g.expires_at > now();

-- Every accepted login burns its credential; passwords never reach the login log.
CREATE FUNCTION on_radpostauth() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path = public, pg_temp AS $$
BEGIN
  NEW.pass := NULL;
  IF NEW.reply = 'Access-Accept' THEN
    UPDATE access_grants SET used_at = now(), password = NULL WHERE username = NEW.username AND used_at IS NULL;
    IF NOT FOUND THEN RAISE EXCEPTION 'credential already used'; END IF;
  END IF;
  RETURN NEW;
END $$;
CREATE TRIGGER radpostauth_consume BEFORE INSERT ON radpostauth FOR EACH ROW EXECUTE FUNCTION on_radpostauth();

GRANT SELECT, INSERT, UPDATE, DELETE ON otp_challenges, access_grants, blocked_phones, local_users TO hotspot_app;
GRANT SELECT, INSERT ON log_seals TO hotspot_app;
GRANT SELECT, DELETE ON radacct, radpostauth TO hotspot_app;
GRANT SELECT ON radius_check, radius_reply TO hotspot_radius;
GRANT SELECT, INSERT, UPDATE ON radacct, nasreload TO hotspot_radius;
GRANT SELECT, INSERT ON radpostauth TO hotspot_radius;
GRANT USAGE ON ALL SEQUENCES IN SCHEMA public TO hotspot_app;
GRANT USAGE ON SEQUENCE radacct_radacctid_seq, radpostauth_id_seq TO hotspot_radius;
