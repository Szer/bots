# CouponHubBot

Telegram bot for collaborative coupon management in a private Russian-speaking community.

## Commands

### DM Commands (in menu)

- `/add` (alias `/a`) — add a coupon via wizard
- `/list` (alias `/l`, legacy `/coupons`) — available coupons (expired hidden)
- `/my` (alias `/m`) — my coupons: photo album + description with buttons
- `/stats` (alias `/s`) — user statistics
- `/dashboard` — [member-only interactive community dashboard](docs/DASHBOARD.md)
- `/feedback` (alias `/f`) — send feedback to admins (next message is forwarded)
- `/help` — help

### Additional Commands

- `/take <id>` (or `/take` as alias for `/list`) — take a coupon (transactional)
- `/used <id>` — mark coupon as used
- `/return <id>` — return coupon to available pool

### Admin commands

`FEEDBACK_ADMINS` receive a private alert when a member takes more than `COUPON_VIEW_ALERT_THRESHOLD` distinct other members’ coupons within a rolling 24 hours (default 10). Each successful reservation counts even if the photo fails to send. Each admin receives at most one alert per member per 24 hours.

- `/quarantine <Telegram ID>` blocks a registered user’s bot and dashboard access.
- `/unquarantine <Telegram ID>` restores access for community members.

### Rules

A known barcode can be uploaded again after `COUPON_BARCODE_REUSE_MONTHS` calendar months (default 12) from its last accepted upload, once the prior coupon is out of circulation. Members can ask an admin in the community chat to undo an incorrect action on the original coupon ID.

- **Take limit**: max **4** coupons at a time (race-safe)
- **Expired coupons**: hidden from available list, cannot be taken

### Notifications

- **Group**: morning reminder about expiring coupons; all-time stats (used + added) on the first Tuesday of each month
- **DM**: morning reminder for users holding coupons in `taken` status > 1 day

## Deployment

- **GHCR image**: `ghcr.io/szer/coupon-bot`
- **Deploy**: push to `main` triggers CI/CD via GitHub Actions → GHCR → ArgoCD

## Database

The startup setting `DB_MAX_POOL_SIZE` defaults to two database connections per process, capped by `DATABASE_URL`. Changes apply on the next process start.

- **Database**: `coupon_hub_bot`
- **Role**: `coupon_hub_bot_service` (always add `GRANT` in migrations)
- **Migrations**: `src/coupon-hub-bot/migrations/` (Flyway)

## Documentation

| Topic | File |
|-------|------|
| Architecture | [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) |
| Bot Logic | [docs/TELEGRAM-BOT-LOGIC.md](docs/TELEGRAM-BOT-LOGIC.md) |
| Testing | [docs/TESTING.md](docs/TESTING.md) |
| Database | [docs/DATABASE.md](docs/DATABASE.md) |
| OCR | [docs/OCR.md](docs/OCR.md) |
| Deployment | [docs/DEPLOYMENT.md](docs/DEPLOYMENT.md) |
| Observability | [docs/OBSERVABILITY.md](docs/OBSERVABILITY.md) |
| Product Vision | [docs/PRODUCT-VISION.md](docs/PRODUCT-VISION.md) |

## Local Development

See [README.dev.md](README.dev.md) for local development setup, OCR testing, and troubleshooting.

## License

MIT. See [root LICENSE](../../LICENSE).

### Personal invitations

Enable `MANAGED_INVITES_ENABLED` and reload settings to show **Ссылка для приглашения** in the private command menu. The bot needs the administrator right to invite users and webhook delivery of `chat_member`. For exclusive bot-managed admission, revoke other active invitations and turn off members’ permission to add users directly.

Telegram admits one member at a time through each personal link. On the join notification, the bot records the sponsor, revokes the link and generates a replacement. Anyone receiving the link can use it first. Admins see the sponsor of the latest recorded invitation in `/whois`, including for returning members. Disabling the feature stops issuance; outstanding Telegram links remain usable until revoked.

The sponsor’s user row holds the current invite URL for the configured community. Redemption clears or replaces that link in the same transaction as the event.

The append-only `community_invite_event` stream records `invite_link_created` for bot issuance and rotation, `invite_link_obtained` per distinct private command, and `invite_link_redeemed` per recorded join. Each payload identifies the chat, sponsor, actor kind and SHA-256 digest of the invite URL. User actions include the actor’s Telegram ID. Order by `stream_version` for processing order or `created_at` for occurrence time.
