-- Offline only. Drain all writers after publishing the empty-assignment graph.
-- See docs/grant-storage.md. Never use as a substitute for restore invalidation.
DO $$
BEGIN
    LOCK TABLE backend_auth.named_mappings IN SHARE ROW EXCLUSIVE MODE;
    IF EXISTS (SELECT FROM backend_auth.named_mappings WHERE "Id" NOT LIKE 'portal:%') THEN
        RAISE EXCEPTION 'Detach requires empty backend assignments on every portal';
    END IF;

    -- Reattachment must allocate fresh portal revisions even for an identical
    -- graph. Old protected state is unusable without its original revision.
    DELETE FROM backend_auth.named_mappings WHERE "Id" LIKE 'portal:%';
END $$;

SELECT NOT pg_is_in_recovery() AND current_setting('transaction_read_only') = 'off'
    AND NOT EXISTS (SELECT FROM backend_auth.named_mappings) AS detached;
