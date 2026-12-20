-- DESTRUCTIVE. Offline recovery of the entire portal database only.
-- Fence the old primary and stop all writers first. See docs/grant-storage.md.
BEGIN;
DO $$
BEGIN
    IF pg_is_in_recovery() OR current_setting('transaction_read_only') <> 'off' THEN
        RAISE EXCEPTION 'Recovery requires a writable primary';
    END IF;
END $$;

TRUNCATE backend_auth.registrations, backend_auth.continuations, backend_auth.logins, backend_auth.named_grants, public."Interactions",
    public."OpenIddictTokens", public."OpenIddictAuthorizations", public."DataProtectionKeys";
COMMIT;

-- Require true on the designated primary before starting any portal.
SELECT NOT pg_is_in_recovery() AND current_setting('transaction_read_only') = 'off'
    AND NOT EXISTS (SELECT FROM backend_auth.registrations)
    AND NOT EXISTS (SELECT FROM backend_auth.continuations)
    AND NOT EXISTS (SELECT FROM backend_auth.logins)
    AND NOT EXISTS (SELECT FROM backend_auth.named_grants)
    AND NOT EXISTS (SELECT FROM public."Interactions")
    AND NOT EXISTS (SELECT FROM public."OpenIddictTokens")
    AND NOT EXISTS (SELECT FROM public."OpenIddictAuthorizations")
    AND NOT EXISTS (SELECT FROM public."DataProtectionKeys") AS invalidated;
