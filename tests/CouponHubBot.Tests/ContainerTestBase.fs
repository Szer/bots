namespace CouponHubBot.Tests

open System
open System.Globalization
open System.Threading.Tasks
open BotTestInfra
open Dapper
open Npgsql
open Xunit

module private CouponTestConfig =
    let secret = "OUR_SECRET"
    let communityChatId = -42L
    let fixedUtcNow = DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal ||| DateTimeStyles.AdjustToUniversal)
    let fakeAzureAlias = "fake-azure-ocr"

    let makeConfig (ocrEnabled: bool) (clockStart: DateTimeOffset) : BotContainerConfig =
        { BotProject = "CouponHubBot"
          MigrationsSubdir = "coupon-hub-bot"
          DbName = "coupon_hub_bot"
          DbUser = "coupon_hub_bot_service"
          DbPassword = "coupon_hub_bot_service"
          AppImageName = "coupon-hub-bot-test"
          OcrEnabled = ocrEnabled
          SecretToken = secret
          WebhookRoute = "/bot"
          AppEnvVars = [
              "BOT_TELEGRAM_TOKEN", "123:456"
              "BOT_AUTH_TOKEN", secret
              "TELEGRAM_API_URL", "http://fake-tg-api:8080"
              "GITHUB_TOKEN", ""
              "DOCUMENT_INTELLIGENCE_KEY", (if ocrEnabled then "fake-key" else "")
              "BOT_FIXED_UTC_NOW", clockStart.ToString("o")
          ]
          PostgresImage = "postgres:17.10" }

[<AbstractClass>]
type CouponHubTestContainers(seedExpiringToday: bool, ocrEnabled: bool, ?instanceCount: int, ?clockStart: DateTimeOffset) =
    inherit BotContainerBase(CouponTestConfig.makeConfig ocrEnabled (defaultArg clockStart CouponTestConfig.fixedUtcNow), ?instanceCount = instanceCount)

    let clockStart = defaultArg clockStart CouponTestConfig.fixedUtcNow
    let fixedDate = clockStart.UtcDateTime.Date
    let fixedDateIso = fixedDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)

    override this.SeedDatabase(connString: string) =
        task {
            use conn = new NpgsqlConnection(connString)
            do! conn.OpenAsync()

            // Seed bot_setting table
            let settings = [
                "COMMUNITY_CHAT_ID",      string CouponTestConfig.communityChatId, "FREE_FORM", "CORE"
                "REMINDER_HOUR_DUBLIN",    "10",                   "FREE_FORM", "REMINDER"
                "REMINDER_RUN_ON_START",   "false",                "FEATURE_FLAG", "REMINDER"
                "ADD_COUPON_REMINDER_LOOKBACK_DAYS", "2",       "FREE_FORM", "REMINDER"
                "OCR_ENABLED",             (if ocrEnabled then "true" else "false"), "FEATURE_FLAG", "OCR"
                "OCR_MAX_FILE_SIZE_BYTES", "52428800",             "FREE_FORM", "OCR"
                "DOCUMENT_INTELLIGENCE_ENDPOINT",      (if ocrEnabled then $"http://{CouponTestConfig.fakeAzureAlias}:8081" else ""), "FREE_FORM", "OCR"
                "FEEDBACK_ADMINS",         "900,901",              "FREE_FORM", "CORE"
                "GITHUB_REPO",             "",                     "FREE_FORM", "CORE"
                "FEEDBACK_GITHUB_ISSUES",  "false",                "FEATURE_FLAG", "feedback"
                "TEST_MODE",               "true",                 "FEATURE_FLAG", "CORE"
                "MAX_TAKEN_COUPONS",       "4",                    "FREE_FORM", "CORE"
                // With TestMode the bot uses FakeTimeProvider, so this debounce timer
                // does NOT fire on its own — tests call fixture.AdvanceBotClock to fire
                // it deterministically. 30s is just a defensive fallback: if the
                // FakeTimeProvider wiring breaks, batch tests still fail fast (and
                // loudly) instead of hanging.
                "BATCH_DEBOUNCE_MS",       "30000",                "FREE_FORM", "BATCH"
            ]
            for (key, value, typ, group) in settings do
                do! conn.ExecuteAsync(
                        "INSERT INTO bot_setting(key,value,type,feature_group) VALUES(@k,@v,@t,@g)
                         ON CONFLICT (key) DO UPDATE SET value = EXCLUDED.value, type = EXCLUDED.type, feature_group = EXCLUDED.feature_group",
                        {| k = key; v = value; t = typ; g = group |})
                    :> Task

            // Seed owner + expiring coupon before bot starts so ReminderRunOnStart can pick it up.
            if seedExpiringToday then
                //language=postgresql
                let userSql =
                    """
INSERT INTO "user"(id, username, first_name, created_at, updated_at)
VALUES (100, 'owner', 'Owner', NOW(), NOW())
ON CONFLICT (id) DO NOTHING;
"""
                let! _ = conn.ExecuteAsync(userSql)
                ()

                //language=postgresql
                let couponSql =
                    """
INSERT INTO coupon(owner_id, photo_file_id, value, min_check, expires_at, status)
VALUES (100, 'seed-photo', 10.00, 50.00, @expires_at::date, 'available');
"""
                let! _ = conn.ExecuteAsync(couponSql, {| expires_at = fixedDateIso |})
                ()
        }

    member _.CommunityChatId = CouponTestConfig.communityChatId
    member this.Bot = this.BotHttp
    member this.TelegramApi = this.FakeTgHttp
    member _.FixedUtcNow = clockStart
    member _.FixedToday = DateOnly.FromDateTime(fixedDate)

    member this.QuerySingle<'t>(sql: string, param: obj) =
        task {
            use conn = new NpgsqlConnection(this.DbConnectionString)
            return! conn.QuerySingleAsync<'t>(sql, param)
        }

    member this.QuerySingleOrDefault<'t>(sql: string, param: obj) =
        task {
            use conn = new NpgsqlConnection(this.DbConnectionString)
            return! conn.QuerySingleOrDefaultAsync<'t>(sql, param)
        }

    member this.Execute(sql: string, param: obj) =
        task {
            use conn = new NpgsqlConnection(this.DbConnectionString)
            return! conn.ExecuteAsync(sql, param)
        }

    member this.TruncateCoupons() =
        task {
            use conn = new NpgsqlConnection(this.AdminDbConnectionString)
            do! conn.OpenAsync()
            do! conn.ExecuteAsync("TRUNCATE coupon CASCADE") :> Task
        }

    member this.TruncateUserFeedback() =
        task {
            use conn = new NpgsqlConnection(this.AdminDbConnectionString)
            do! conn.OpenAsync()
            do! conn.ExecuteAsync("TRUNCATE user_feedback CASCADE") :> Task
        }

    /// Wipes both pending_add_batch and pending_add_batch_item (CASCADE).
    /// Use in batch-test setup so prior tests' leftover batches don't appear
    /// in global queries (e.g. COUNT(*) FROM pending_add_batch). Also defangs
    /// any leftover BatchDebounce timers: when they fire for a since-truncated
    /// batch, TryFlipBatchToAwaiting returns false and FinalizeBatch is a no-op.
    member this.TruncateBatches() =
        task {
            use conn = new NpgsqlConnection(this.AdminDbConnectionString)
            do! conn.OpenAsync()
            do! conn.ExecuteAsync("TRUNCATE pending_add_batch CASCADE") :> Task
        }

type DefaultCouponHubTestContainers() =
    inherit CouponHubTestContainers(seedExpiringToday = false, ocrEnabled = false)

type OcrCouponHubTestContainers() =
    inherit CouponHubTestContainers(seedExpiringToday = false, ocrEnabled = true)
