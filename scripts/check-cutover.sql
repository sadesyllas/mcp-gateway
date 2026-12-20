-- Read-only preflight on the designated dedicated database, after fencing
-- and before starting ANY new writer. Run as a maintenance administrator.
-- Supply psql variables retired and successor (login names, never passwords).
\set ON_ERROR_STOP on
SELECT NOT pg_is_in_recovery()
   AND current_setting('transaction_read_only') = 'off'
   AND EXISTS (SELECT FROM pg_roles WHERE rolname = :'retired' AND NOT rolcanlogin)
   AND EXISTS (SELECT FROM pg_roles WHERE rolname = :'successor' AND rolcanlogin
               AND NOT rolsuper AND has_database_privilege(oid, current_database(), 'CONNECT'))
   AND NOT EXISTS (SELECT FROM pg_stat_activity WHERE datname = current_database()
                   AND pid <> pg_backend_pid() AND backend_type = 'client backend')
   AND NOT EXISTS (SELECT FROM pg_prepared_xacts WHERE database = current_database())
   AS drained \gset
\if :drained
  \echo Cutover preflight passed. Keep the former writers fenced.
\else
  DO $$ BEGIN RAISE EXCEPTION 'Cutover refused. Check primary, logins, sessions and prepared transactions.'; END $$;
\endif
