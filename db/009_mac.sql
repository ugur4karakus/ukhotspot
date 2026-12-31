-- A FortiGate reports A0-80-69-..., other gateways and the DHCP events a0:80:69:...: one form, so that a device counts once and the lists match.
CREATE FUNCTION on_radacct_mac() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  IF NEW.callingstationid ~* '^([0-9a-f]{2}[:-]){5}[0-9a-f]{2}$' THEN NEW.callingstationid := replace(lower(NEW.callingstationid), '-', ':'); END IF;
  RETURN NEW;
END $$;
CREATE TRIGGER radacct_mac BEFORE INSERT OR UPDATE ON radacct FOR EACH ROW EXECUTE FUNCTION on_radacct_mac();
UPDATE radacct SET callingstationid = callingstationid WHERE callingstationid ~* '^([0-9a-f]{2}-){5}[0-9a-f]{2}$';
