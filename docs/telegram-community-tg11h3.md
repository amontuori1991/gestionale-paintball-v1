# TG11H3 — controlled initialization

Operator-only command (not executed during this phase): dotnet FullMetalPaintballCarmagnola.dll --init-telegram-schema

Before running in a reviewed deployment, take a verified backup, keep both Telegram__Enabled and Telegram__DeliveryEnabled explicitly false, provide ConnectionStrings__DefaultConnection via secret environment, set Telegram__SchemaTargetDatabase to the exact database name and Telegram__SchemaInitializeConsent=INITIALIZE_TELEGRAM_SCHEMA only for the command invocation. Never place secrets in command arguments or logs. Remove the consent after use.

The command bypasses web startup, all legacy seeding and the worker. Version 1 is recorded transactionally in telegram_community.schema_version under advisory lock. Replays preserve rows. Unknown versions fail closed. Readiness requires the expected version plus required relations/columns. This is a baseline marker, not a full migration framework or exhaustive structural validation. Test uses disposable PostgreSQL; actual Render invocation method, credentials/permissions and backup must be confirmed before execution. Normal startup does not invoke this command. No production changes.