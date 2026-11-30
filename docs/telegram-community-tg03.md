# TG03 — Webhook ingress
- POST /api/telegram/webhook, disabled by default.
- Telegram__WebhookSecret: independent random secret, 32–256 allowed ASCII characters. Do not reuse the bot token. Configure only during controlled deployment.
- Telegram__Enabled, Telegram__CommunityChatId, Telegram__StaffChatId: fail closed on missing/invalid settings.
- Verify Telegram secret header before reading body; cap request at 64 KiB, JSON depth 32. Ignore unsupported updates, unknown groups, anonymous senders and bots.
- Only group /start commands are recorded at this stage. No business actions, private chat membership checking, callbacks, Telegram responses, or staff authorization implemented yet. Group membership alone must never authorize staff actions.
- Schema initialization remains disconnected from startup. Do not enable endpoint or register Telegram webhook until schema provisioning, token rotation, deployment and operational checks are completed.
- Tests use existing disposable PostgreSQL validation pipeline, controller tests call action directly (not HTTP middleware); real route, reverse proxy and request limit require deployment-level tests.
- No registration or removal of Telegram webhook, no external calls, no production deployment.
