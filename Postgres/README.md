# Postgres

BilliardIQ does not deploy, back up or restore Postgres; the shared Infra repo owns it (`infra-postgres:5432` on the `infra-net` network).
The first step of the deploy workflow (`Create application database, users and permissions`) connects as `POSTGRES_USER` / `POSTGRES_PASSWORD` to the Postgres container named by `POSTGRES_HOST` and runs `Postgres/provision-app-database.sh` inside it (`docker exec -i ... bash -s`, so `psql` is the server's own version; the container needs `bash`, i.e. a Debian-based image). It creates or updates, idempotently:

| Role | Purpose | Rights |
|---|---|---|
| `APP_DATABASE_MIGRATOR_USER` | EF migrations | owns the database and every application schema with the tables in them, so migrations can create new tables and alter existing ones; DML + DDL |
| `APP_DATABASE_USER` | running app | CONNECT, and in every application schema: USAGE on the schema, SELECT/INSERT/UPDATE/DELETE on tables, USAGE/SELECT/UPDATE on sequences. Tables and sequences the migrator creates later get the same rights through `ALTER DEFAULT PRIVILEGES` |

Both are `NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION`. Existing objects owned by an older role move to the migrator.

## How the WebApp uses them
`ConnectionStrings__Default` uses the app role. `ConnectionStrings__Migrator` uses the migrator role; when it is set, the startup migration (`Database__MigrateOnStartup`) runs on that connection and everything else runs on the app role. Without `ConnectionStrings__Migrator` (local development) the migration uses `Default`.

## Isolation
`CONNECT` is revoked from `PUBLIC` on every other database; every other non-superuser login role that could connect at that moment gets an explicit `CONNECT` first, so other apps keep working. Trade-off: a login role created later on that server needs an explicit `GRANT CONNECT` (or to own its database), and a database created later is open to `PUBLIC` again until the next deploy of an app that uses this script. `provision-app-database.sh` is shared with StreamCircle and is kept identical to it.

## Configuration
Repository or organization variables: `POSTGRES_HOST` (the Postgres container name, also the host the app connects to; default `infra-postgres`), `POSTGRES_PORT` (default `5432`), `APP_DATABASE_NAME`, `APP_DATABASE_USER`, `APP_DATABASE_MIGRATOR_USER`.
Secrets: `APP_DATABASE_USER_PASSWORD`, `APP_DATABASE_MIGRATOR_USER_PASSWORD`, `POSTGRES_USER`, `POSTGRES_PASSWORD`, `JWT_KEY`, `SSH_PRIVATE_KEY`, `SSH_HOST`, `SSH_USER`.
Passwords should not contain `;` (connection-string separator) or a space followed by `#` (a comment in the Compose `.env`). A `$` is fine: the deploy doubles it in `.env`.

## Moving the existing database
The provisioning creates the database `APP_DATABASE_NAME` if it does not exist. To keep the current data, restore the `pg_dump` into that database before the first deploy, or point `APP_DATABASE_NAME` at the existing database. The script then moves the ownership of the existing tables to the migrator role.
