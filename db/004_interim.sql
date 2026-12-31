-- Asks gateways that follow it (MikroTik, pfSense) for an update every 10 minutes; the panel counts sessions with older news as offline.
CREATE OR REPLACE VIEW radius_reply AS
SELECT g.id, g.username, a.attribute, ':='::text AS op, a.value
FROM access_grants g, LATERAL (VALUES ('Session-Timeout'::text, g.session_seconds::text), ('Fortinet-Group-Name', 'misafir'), ('Acct-Interim-Interval', '600')) a (attribute, value)
WHERE g.expires_at > now();
