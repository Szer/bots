// CouponHubBot — Telegram coupon management bot
open System
open System.Globalization
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Options
open Microsoft.Extensions.Time.Testing
open CouponHubBot
open CouponHubBot.Services
open CouponHubBot.Telemetry
open BotInfra
open BotInfra.DbSettings

type Root = class end

DapperSetup.registerDateOnlyHandler()

let parseAdmins (raw: string) =
    if String.IsNullOrWhiteSpace raw then
        [||]
    else
        raw.Split([| ','; ';'; ' ' |], StringSplitOptions.RemoveEmptyEntries)
        |> Array.choose (fun s ->
            match Int64.TryParse(s.Trim()) with
            | true, v -> Some v
            | _ -> None)

let connString, initialSettings =
    DbSettings.loadStartupSettings 2 (getEnv "DATABASE_URL") |> fun t -> t.GetAwaiter().GetResult()

let loadDbSettings () = DbSettings.loadBotSettings(connString).GetAwaiter().GetResult()
let mutable dbSettings = initialSettings

let getSetting key =
    let accessor = BotSettingsAccessor(dbSettings)
    accessor.GetSetting key

let getSettingOr key def =
    let accessor = BotSettingsAccessor(dbSettings)
    accessor.GetSettingOr(key, def)

let buildBotConf () =
    { BotToken = getEnv "BOT_TELEGRAM_TOKEN"
      SecretToken = getEnv "BOT_AUTH_TOKEN"
      CommunityChatId = getSettingOr "COMMUNITY_CHAT_ID" (getEnvOr "COMMUNITY_CHAT_ID" "-1") |> int64
      TelegramApiBaseUrl =
        match getEnvOr "TELEGRAM_API_URL" "" with
        | "" -> null
        | v -> v
      ReminderHourDublin = getSettingOr "REMINDER_HOUR_DUBLIN" "10" |> int
      InactivityEnabled = getSettingOr "INACTIVITY_ENABLED" "false" |> bool.Parse
      InactivityCutoffDays = getSettingOr "INACTIVITY_CUTOFF_DAYS" "90" |> int
      InactivityStartDate = getSetting "INACTIVITY_START_DATE" |> Option.ofObj |> Option.map (fun date -> DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture))
      ReminderRunOnStart = getSettingOr "REMINDER_RUN_ON_START" "false" |> bool.Parse
      AddCouponReminderLookbackDays = getSettingOr "ADD_COUPON_REMINDER_LOOKBACK_DAYS" "2" |> int
      OcrEnabled = getSettingOr "OCR_ENABLED" "false" |> bool.Parse
      OcrMaxFileSizeBytes = getSettingOr "OCR_MAX_FILE_SIZE_BYTES" (string (20L * 1024L * 1024L)) |> int64
      AzureOcrEndpoint = getSettingOr "DOCUMENT_INTELLIGENCE_ENDPOINT" (getEnvOr "DOCUMENT_INTELLIGENCE_ENDPOINT" "")
      AzureOcrKey = getEnvOr "DOCUMENT_INTELLIGENCE_KEY" ""
      FeedbackAdminIds = getSettingOr "FEEDBACK_ADMINS" (getEnvOr "FEEDBACK_ADMINS" "") |> parseAdmins
      GitHubToken = getEnvOr "GITHUB_TOKEN" ""
      GitHubRepo = getSettingOr "GITHUB_REPO" (getEnvOr "GITHUB_REPO" "Szer/bots")
      FeedbackGitHubIssues = getSettingOr "FEEDBACK_GITHUB_ISSUES" "false" |> bool.Parse
      WebhookUrl = getSettingOr "WEBHOOK_URL" (getEnvOr "WEBHOOK_URL" "")
      DashboardUrl = getSettingOr "DASHBOARD_URL" ""
      ManagedInvitesEnabled = getSettingOr "MANAGED_INVITES_ENABLED" "false" |> bool.Parse
      DashboardEnabled = getSettingOr "DASHBOARD_ENABLED" "false" |> bool.Parse
      TestMode = getSettingOr "TEST_MODE" "false" |> bool.Parse
      MaxTakenCoupons = getSettingOr "MAX_TAKEN_COUPONS" "6" |> int
      CouponViewAlertThreshold = getSettingOr "COUPON_VIEW_ALERT_THRESHOLD" "10" |> int
      BatchDebounceMs = getSettingOr "BATCH_DEBOUNCE_MS" "5000" |> int }

let ocrConfigOf (c: BotConfiguration) =
    { OcrEnabled          = c.OcrEnabled
      DeadlineSeconds = BotOcrConfig.DefaultDeadlineSeconds
      OcrMaxFileSizeBytes = c.OcrMaxFileSizeBytes
      AzureOcrEndpoint    = c.AzureOcrEndpoint
      AzureOcrKey         = c.AzureOcrKey }

let botConfOptions = LiveOptions(buildBotConf())
let botOcrOptions  = LiveOptions(ocrConfigOf botConfOptions.Value)

let reloadSettings () =
    dbSettings <- loadDbSettings()
    let fresh = buildBotConf()
    botConfOptions.Set(fresh)
    botOcrOptions.Set(ocrConfigOf fresh)

/// Publishes the local reload to every other pod via Postgres LISTEN/NOTIFY. Run AFTER
/// reloadSettings() applied the change locally — this pod's own re-run on notify is harmless.
let notifyOtherPods () = SettingsNotify.notifySettingsChanged connString

let webhookCfg: WebhookConfig =
    let c = botConfOptions.Value
    { BotToken = c.BotToken
      SecretToken = c.SecretToken
      TelegramApiBaseUrl = c.TelegramApiBaseUrl
      OtelServiceName = "coupon-hub-bot"
      ActivitySourceName = botActivity.Name
      MeterName = "CouponHubBot.Metrics"
      WebhookRoute = "/bot" }

let builder = WebApplication.CreateBuilder()

WebhookHost.configureSharedServices webhookCfg builder
DashboardEndpoints.configure builder

%builder.Services.AddSingleton<IOptions<BotConfiguration>>(botConfOptions)

// In TestMode, replace the shared TimeProvider with a FakeTimeProvider so the
// /test/clock/advance endpoint can fire BatchDebounce timers deterministically
// without making tests wait on real wall clock. Initial time is taken from
// BOT_FIXED_UTC_NOW (same env var the production FixedTimeProvider reads), so
// existing time-sensitive tests keep their fixed-clock semantics.
// Note: WebhookHost.configureSharedServices already registered TimeProvider.
// AddSingleton with the same service type overwrites for the last registration.
if botConfOptions.Value.TestMode then
    let initial =
        match Environment.GetEnvironmentVariable Time.FixedUtcNowEnvVar with
        | null | "" -> DateTimeOffset.UtcNow
        | raw ->
            DateTimeOffset.Parse(
                raw,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal ||| DateTimeStyles.AdjustToUniversal)
    let fake = FakeTimeProvider(initial)
    %builder.Services.AddSingleton<FakeTimeProvider>(fake)
    %builder.Services.AddSingleton<TimeProvider>(fake :> TimeProvider)

%builder.Services.AddSingleton<IOptions<BotOcrConfig>>(botOcrOptions)
%builder.Services.AddSingleton<IBotOcr>(fun sp ->
    AzureBotOcr(
        sp.GetRequiredService<IOptions<BotOcrConfig>>(),
        sp.GetRequiredService<ILogger<AzureBotOcr>>(),
        null) :> IBotOcr)

%builder.Services.AddHttpClient<GitHubService>()
%builder.Services.AddSingleton<CouponOcrEngine>()

%builder
    .Services
    .AddSingleton<CommunityInvites>(fun sp -> CommunityInvites(connString, sp.GetRequiredService<_>(), sp.GetRequiredService<_>()))
    .AddSingleton<BotService>()
    .AddSingleton<CouponFlowHandler>()
    .AddSingleton<BatchDebounce>()
    .AddSingleton<CommandHandler>()
    .AddSingleton<CouponViewAlerts>(fun sp -> CouponViewAlerts(connString, sp.GetRequiredService<_>(), sp.GetRequiredService<_>(), sp.GetRequiredService<_>()))
    .AddSingleton<CallbackHandler>()
    .AddSingleton<DbService>(fun sp ->
        let opts = sp.GetRequiredService<IOptions<BotConfiguration>>()
        DbService(connString, sp.GetRequiredService<TimeProvider>(), opts.Value.MaxTakenCoupons))
    .AddSingleton<TelegramMembershipService>()
    .AddSingleton<DashboardService>(fun sp ->
        new DashboardService(connString, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ITelegramApi>()))
    .AddSingleton<TelegramNotificationService>()
    .AddHostedService<MembershipCacheCleanupService>()
    .AddSingleton<BotCommandsSetupService>()
    .AddHostedService<BotCommandsSetupService>(fun sp -> sp.GetRequiredService<BotCommandsSetupService>())
    .AddHostedService<WebhookRegistrationService>()
    .AddHostedService<BatchRecoveryService>()
    .AddSingleton<ReminderService>()
    .AddSingleton<InactivityService>(fun sp -> InactivityService(connString, sp.GetRequiredService<_>(), sp.GetRequiredService<_>(), sp.GetRequiredService<_>(), sp.GetRequiredService<_>()))
    // Lease-gated (scheduled_job) so exactly one pod sends the reminder. SchedulerHostedService
    // needs `connString` directly (like DbService), so it's built via factory closure, not ctor DI.
    .AddSingleton<SchedulerHostedService>(fun sp ->
        new SchedulerHostedService(
            connString,
            sp.GetRequiredService<TimeProvider>(),
            CouponScheduledJobs.jobDefinitions
                (sp.GetRequiredService<ReminderService>())
                (sp.GetRequiredService<InactivityService>())
                (sp.GetRequiredService<IOptions<BotConfiguration>>())
                (sp.GetRequiredService<TimeProvider>()),
            TimeSpan.FromMinutes 5.0,
            sp.GetRequiredService<ILogger<SchedulerHostedService>>()))
    .AddHostedService<SchedulerHostedService>(fun sp -> sp.GetRequiredService<SchedulerHostedService>())
    .AddHostedService<ReminderRunOnStartService>(fun sp ->
        ReminderRunOnStartService(
            connString,
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IOptions<BotConfiguration>>(),
            sp.GetRequiredService<ReminderService>(),
            sp.GetRequiredService<ILogger<ReminderRunOnStartService>>()))
    .AddHostedService<SettingsListenerHostedService>(fun sp ->
        new SettingsListenerHostedService(
            connString,
            (fun () -> task { reloadSettings() }),
            sp.GetRequiredService<ILogger<SettingsListenerHostedService>>()))

let app = builder.Build()
DashboardEndpoints.map app

%app.MapGet("/healthz", Func<string>(fun () -> "OK"))

// Readiness: DB ping (cached). Not yet wired into any k8s probe — see PR description
// for the required deploy-before-probe-wiring ordering.
let dbPingCheck = DbPingCheck(connString, app.Services.GetRequiredService<TimeProvider>())
Readiness.mapReadyEndpoint [ "db", dbPingCheck.CheckAsync ] app

// Test-only hook to advance the FakeTimeProvider, deterministically firing any
// pending TimeProvider-driven timers (notably BatchDebounce). Query: ?ms=N
// (default 1000). 404 outside TestMode; 400 if FakeTimeProvider wasn't registered.
%app.MapPost("/test/clock/advance", Func<HttpContext, Task<IResult>>(fun ctx ->
    task {
        let opts = ctx.RequestServices.GetRequiredService<IOptions<BotConfiguration>>()
        if not opts.Value.TestMode then
            return Results.NotFound()
        else
            let fake = ctx.RequestServices.GetService<FakeTimeProvider>()
            if isNull (box fake) then
                return Results.BadRequest({| error = "FakeTimeProvider not registered" |})
            else
                let ms =
                    if ctx.Request.Query.ContainsKey "ms" then
                        match Int32.TryParse(string ctx.Request.Query["ms"]) with
                        | true, v -> v
                        | _ -> 1000
                    else 1000
                fake.Advance(TimeSpan.FromMilliseconds(float ms))
                return Results.Json({| ok = true; advancedMs = ms |})
    }))

// Test-only: bypasses the lease, fire-and-forget (callers poll for effects). ?nowUtc= sets a
// one-shot override instead of moving the shared FakeTimeProvider, which would leak into later tests.
%app.MapPost("/test/run-reminder", Func<HttpContext, Task<IResult>>(fun ctx ->
    task {
        let opts = ctx.RequestServices.GetRequiredService<IOptions<BotConfiguration>>()
        if not opts.Value.TestMode then
            return Results.NotFound()
        else
            if ctx.Request.Query.ContainsKey("nowUtc") then
                try
                    let raw = string ctx.Request.Query["nowUtc"]
                    let nowUtc = DateTime.Parse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal ||| DateTimeStyles.AssumeUniversal)
                    CouponScheduledJobs.setTestNowOverride (Some nowUtc)
                with _ -> ()

            let scheduler = ctx.RequestServices.GetRequiredService<SchedulerHostedService>()
            do! scheduler.RunJobNow(CouponScheduledJobs.ReminderJobName)
            return Results.Json({| started = CouponScheduledJobs.ReminderJobName |}, statusCode = 202)
    }))

%app.MapPost("/test/membership/invalidate", Func<HttpContext, Task<IResult>>(fun ctx ->
    task {
        let opts = ctx.RequestServices.GetRequiredService<IOptions<BotConfiguration>>()
        if not opts.Value.TestMode then
            return Results.NotFound()
        else
            let db = ctx.RequestServices.GetRequiredService<DbService>()
            do! db.ClearMembershipCache()
            return Results.Json({| ok = true |})
    }))

// Config dump: live effective BotConfiguration as JSON, secret fields (token/key) redacted
// via BotInfra.SettingsDump. Gated the same as /reload-settings (auth-token header) — coupon
// has no route-level admin/user auth beyond that shared secret.
SettingsDump.mapConfigDumpEndpoint
    (WebhookHost.validateApiKey webhookCfg.SecretToken)
    (fun () ->
        let opts = app.Services.GetRequiredService<IOptions<BotConfiguration>>()
        SettingsDump.toJson (JsonSerializerOptions()) opts.Value)
    app

// Reload settings endpoint
%app.MapPost("/reload-settings", Func<HttpContext, Task<IResult>>(fun ctx ->
    task {
        if not (WebhookHost.validateApiKey webhookCfg.SecretToken ctx) then
            return Results.Text("Access Denied", statusCode = 401)
        else
            reloadSettings()
            do! ctx.RequestServices.GetRequiredService<BotCommandsSetupService>().Refresh()
            do! notifyOtherPods()
            ctx.RequestServices.GetRequiredService<ILogger<Root>>().LogInformation "Settings reloaded"
            return Results.Ok "Settings reloaded"
    }
))

// Main webhook endpoint with bot-specific update handling
WebhookHost.mapWebhookEndpoints webhookCfg FunogramJson.parseUpdate (fun ctx _rawBody update ->
    task {
        let logger = ctx.RequestServices.GetRequiredService<ILogger<Root>>()
        try
            let bot = ctx.RequestServices.GetRequiredService<BotService>()
            do! bot.OnUpdate(update)
        with ex ->
            logger.LogError(ex, "Unhandled error in update handler for {UpdateId}", update.UpdateId)
            if update.ChatMember |> Option.exists (fun change -> change.InviteLink.IsSome) then
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw ex
    }) app

app.Run()
