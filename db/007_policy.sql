-- Speed and daily quota of a login, decided by the portal (settings "policy") and carried to the gateway by RADIUS.
ALTER TABLE access_grants ADD COLUMN down_kbps int, ADD COLUMN up_kbps int, ADD COLUMN quota_bytes bigint;
CREATE OR REPLACE VIEW radius_reply AS
SELECT g.id, g.username, a.attribute, ':='::text AS op, a.value
FROM access_grants g, LATERAL (VALUES
  ('Session-Timeout'::text, g.session_seconds::text), ('Fortinet-Group-Name', 'misafir'), ('Acct-Interim-Interval', '600'),
  -- pfSense and WISPr gateways: bits per second. MikroTik: upload/download as the router sees them.
  ('WISPr-Bandwidth-Max-Down', (g.down_kbps::bigint * 1000)::text), ('WISPr-Bandwidth-Max-Up', (g.up_kbps::bigint * 1000)::text),
  ('Mikrotik-Rate-Limit', CASE WHEN g.down_kbps IS NOT NULL OR g.up_kbps IS NOT NULL THEN coalesce(g.up_kbps || 'k', '0') || '/' || coalesce(g.down_kbps || 'k', '0') END),
  ('Mikrotik-Total-Limit', (g.quota_bytes % 4294967296)::text), ('Mikrotik-Total-Limit-Gigawords', nullif(g.quota_bytes / 4294967296, 0)::text),
  ('pfSense-Max-Total-Octets', least(g.quota_bytes, 4294967295)::text)) a (attribute, value)
WHERE g.expires_at > now() AND a.value IS NOT NULL;
