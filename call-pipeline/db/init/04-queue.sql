-- The one deliberate cross-tenant path: hand a worker the next job, nothing else.
-- Runs as the owner (SECURITY DEFINER) and returns only identifiers; all data access
-- afterwards goes through RLS with the returned tenant.
CREATE FUNCTION claim_next_recording(worker_id text, lease interval)
RETURNS TABLE (tenant_id text, id text, step text, attempts int)
LANGUAGE sql SECURITY DEFINER SET search_path = public AS $$
    UPDATE recordings r
    SET status = 'processing',
        locked_by = worker_id,
        locked_until = now() + lease,
        attempts = r.attempts + 1,
        updated_at = now()
    WHERE (r.tenant_id, r.id) = (
        SELECT q.tenant_id, q.id
        FROM recordings q
        WHERE (q.status = 'pending' AND q.next_attempt_at <= now())
           OR (q.status = 'processing' AND q.locked_until < now())
        ORDER BY q.next_attempt_at
        FOR UPDATE SKIP LOCKED
        LIMIT 1)
    RETURNING r.tenant_id, r.id, r.step, r.attempts;
$$;

REVOKE ALL ON FUNCTION claim_next_recording(text, interval) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION claim_next_recording(text, interval) TO callpipeline_app;
