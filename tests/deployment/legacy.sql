-- TEST ONLY. Reconstruct the portal-bound schema on a disposable database.
-- The independent EF migrator test also builds this layout from scratch.
BEGIN;
DROP TABLE backend_auth.deployment;
ALTER TABLE backend_auth.named_grants DROP COLUMN "Revision";
ALTER TABLE backend_auth.logins DROP COLUMN "Revision";
ALTER TABLE backend_auth.continuations DROP COLUMN "Revision";
DROP INDEX backend_auth."IX_registrations_Started";
ALTER TABLE "Interactions" DROP COLUMN "Revision";
DROP INDEX token_retention, token_expiration, authorization_retention;
DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261220123621_Retention';
DELETE FROM backend_auth."__EFMigrationsHistory"
WHERE "MigrationId" IN ('20261220123622_Retention', '20261220084651_NamedConnections');
ALTER TABLE backend_auth.named_grants RENAME TO grants;
ALTER TABLE backend_auth.grants RENAME CONSTRAINT "PK_named_grants" TO "PK_grants";
ALTER INDEX backend_auth."IX_named_grants_ExpiresAt" RENAME TO "IX_grants_ExpiresAt";
ALTER TABLE backend_auth.named_mappings RENAME TO mappings;
ALTER TABLE backend_auth.mappings RENAME CONSTRAINT "PK_named_mappings" TO "PK_mappings";
INSERT INTO backend_auth.grants VALUES ('old','legacy','account','permission',now()+interval '1 hour');
INSERT INTO backend_auth.logins VALUES ('login','old','pending',now()+interval '1 hour');
INSERT INTO "OpenIddictTokens" ("Id","Subject","Status","CreationDate","ExpirationDate")
VALUES ('unrelated',repeat('a',32),'valid',now(),now()+interval '1 hour');
COMMIT;
