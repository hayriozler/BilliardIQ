#!/bin/bash
# Idempotent. Creates/updates the application database and its two roles on the shared Postgres:
#   migrator  owns the database and every application schema (public, audits, ...): DML + DDL (used for EF migrations)
#   app       data access only: SELECT/INSERT/UPDATE/DELETE + sequences, no DDL (used at runtime),
#             in every application schema of the database (public, audits, ...)
# Neither role is a superuser, and neither can connect to any other database on the server
# (CONNECT is revoked from PUBLIC on every other database; roles that could connect before keep an
# explicit grant, so other applications are unaffected).
#
# Connection (superuser): PGHOST, PGUSER, PGPASSWORD (PGPORT optional). The deploy workflow streams this
# script into bash inside the Postgres container: docker exec -i --env-file provision.env <container> bash -s
# Needs psql >= 15 (\getenv), which is the server's own psql there.
# Secrets are read from the environment by psql itself; they never appear on a command line.
set -euo pipefail
: "${APP_DATABASE_NAME:?}" "${APP_DATABASE_USER:?}" "${APP_DATABASE_USER_PASSWORD:?}"
: "${APP_DATABASE_MIGRATOR_USER:?}" "${APP_DATABASE_MIGRATOR_USER_PASSWORD:?}"
for v in "$APP_DATABASE_NAME" "$APP_DATABASE_USER" "$APP_DATABASE_MIGRATOR_USER"; do
  [[ "$v" =~ ^[A-Za-z_][A-Za-z0-9_]*$ ]] || { echo "invalid name '$v' (use letters, digits, _)"; exit 1; }
done
[ "$APP_DATABASE_USER" != "$APP_DATABASE_MIGRATOR_USER" ] || { echo "app and migrator users must differ"; exit 1; }

# Roles, database ownership and connect rights are per-cluster: run in the maintenance database.
PSQL=(psql -X -q -v ON_ERROR_STOP=1 -v "db=$APP_DATABASE_NAME" -v "app=$APP_DATABASE_USER" -v "mig=$APP_DATABASE_MIGRATOR_USER")

echo "Roles and database"
"${PSQL[@]}" -d postgres <<'SQL'
\getenv apppw APP_DATABASE_USER_PASSWORD
\getenv migpw APP_DATABASE_MIGRATOR_USER_PASSWORD
SELECT format('CREATE ROLE %I LOGIN', :'mig') WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname = :'mig') \gexec
SELECT format('CREATE ROLE %I LOGIN', :'app') WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname = :'app') \gexec
SELECT format('ALTER ROLE %I LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS PASSWORD %L', :'mig', :'migpw') \gexec
SELECT format('ALTER ROLE %I LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS PASSWORD %L', :'app', :'apppw') \gexec
SELECT format('CREATE DATABASE %I OWNER %I', :'db', :'mig') WHERE NOT EXISTS (SELECT FROM pg_database WHERE datname = :'db') \gexec
SELECT format('ALTER DATABASE %I OWNER TO %I', :'db', :'mig') \gexec
SELECT format('REVOKE ALL ON DATABASE %I FROM PUBLIC', :'db') \gexec
SELECT format('GRANT CONNECT ON DATABASE %I TO %I', :'db', :'app') \gexec
SQL

echo "Schema privileges in $APP_DATABASE_NAME"
"${PSQL[@]}" -d "$APP_DATABASE_NAME" <<'SQL'
-- the migrator owns every application schema (public, audits, ...) and the objects in it, so EF migrations can
-- create new tables and alter existing ones there. Objects that already exist under another owner (a database
-- migrated under an older role, or created by hand) move to the migrator; system schemas are left alone
SELECT format('ALTER %s %I.%I OWNER TO %I',
              CASE c.relkind WHEN 'S' THEN 'SEQUENCE' WHEN 'v' THEN 'VIEW' WHEN 'm' THEN 'MATERIALIZED VIEW' ELSE 'TABLE' END,
              n.nspname, c.relname, :'mig')
FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
WHERE n.nspname !~ '^pg_' AND n.nspname <> 'information_schema' AND c.relkind IN ('r','p','S','v','m')
  AND pg_get_userbyid(c.relowner) <> :'mig'
  -- sequences owned by a column follow their table
  AND NOT (c.relkind = 'S' AND EXISTS (SELECT 1 FROM pg_depend d WHERE d.objid = c.oid AND d.deptype IN ('a','i'))) \gexec
SELECT format('ALTER SCHEMA %I OWNER TO %I', nspname, :'mig')
FROM pg_namespace WHERE nspname !~ '^pg_' AND nspname <> 'information_schema' \gexec
REVOKE ALL ON SCHEMA public FROM PUBLIC;
-- the app user gets data access in EVERY application schema (public, audits, ...): all but the system schemas
SELECT format('GRANT USAGE ON SCHEMA %I TO %I', nspname, :'app')
FROM pg_namespace WHERE nspname !~ '^pg_' AND nspname <> 'information_schema' \gexec
SELECT format('GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA %I TO %I', nspname, :'app')
FROM pg_namespace WHERE nspname !~ '^pg_' AND nspname <> 'information_schema' \gexec
SELECT format('GRANT USAGE, SELECT, UPDATE ON ALL SEQUENCES IN SCHEMA %I TO %I', nspname, :'app')
FROM pg_namespace WHERE nspname !~ '^pg_' AND nspname <> 'information_schema' \gexec
-- schemas, tables and sequences the migrator creates later are usable by the app user automatically, in any
-- schema (no IN SCHEMA): EF creates "audits" in the first migration, which runs after this script
SELECT format('ALTER DEFAULT PRIVILEGES FOR ROLE %I GRANT USAGE ON SCHEMAS TO %I', :'mig', :'app') \gexec
SELECT format('ALTER DEFAULT PRIVILEGES FOR ROLE %I GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO %I', :'mig', :'app') \gexec
SELECT format('ALTER DEFAULT PRIVILEGES FOR ROLE %I GRANT USAGE, SELECT, UPDATE ON SEQUENCES TO %I', :'mig', :'app') \gexec
SQL

echo "Isolation: app and migrator roles may connect to $APP_DATABASE_NAME only"
"${PSQL[@]}" -d postgres <<'SQL'
-- 1. keep every other non-superuser login role that can connect today (via PUBLIC) working:
--    give it an explicit CONNECT (owners and superusers do not need one)
SELECT format('GRANT CONNECT ON DATABASE %I TO %I', d.datname, r.rolname)
FROM pg_database d CROSS JOIN pg_roles r
WHERE d.datallowconn AND NOT d.datistemplate AND d.datname <> :'db'
  AND r.rolcanlogin AND NOT r.rolsuper AND r.oid <> d.datdba
  AND r.rolname NOT IN (:'app', :'mig') AND r.rolname !~ '^pg_'
  AND has_database_privilege(r.oid, d.oid, 'CONNECT') \gexec
-- 2. close the implicit door, and make sure the two roles hold no explicit one either
SELECT format('REVOKE CONNECT ON DATABASE %I FROM PUBLIC', datname)
FROM pg_database WHERE datallowconn AND NOT datistemplate AND datname <> :'db' \gexec
SELECT format('REVOKE CONNECT ON DATABASE %I FROM %I, %I', datname, :'app', :'mig')
FROM pg_database WHERE datallowconn AND NOT datistemplate AND datname <> :'db' \gexec
SQL
echo "Done: database=$APP_DATABASE_NAME app=$APP_DATABASE_USER migrator=$APP_DATABASE_MIGRATOR_USER"
