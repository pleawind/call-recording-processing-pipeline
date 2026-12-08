-- The API learns the tenant from the key before any tenant is set, so, like claim_next_recording, this is a
-- narrow exception to RLS: it returns only the id of the tenant whose key hash matches, or NULL.
CREATE FUNCTION tenant_for_api_key(key_hash text)
RETURNS text
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = public AS $$
    SELECT id FROM tenants WHERE api_key_hash = key_hash;
$$;

REVOKE ALL ON FUNCTION tenant_for_api_key(text) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION tenant_for_api_key(text) TO callpipeline_app;
