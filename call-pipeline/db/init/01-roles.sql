-- Runs once, as callpipeline_owner (superuser), on an empty data volume.
-- The application never connects as the owner: superusers bypass RLS.

\getenv app_password CALLPIPELINE_APP_PASSWORD

CREATE ROLE callpipeline_app LOGIN PASSWORD :'app_password'
    NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;

GRANT CONNECT ON DATABASE callpipeline TO callpipeline_app;
GRANT USAGE ON SCHEMA public TO callpipeline_app;
