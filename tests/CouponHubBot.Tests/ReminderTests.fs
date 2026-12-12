namespace CouponHubBot.Tests

open System
open System.Diagnostics
open System.Globalization
open System.Threading.Tasks
open System.Text
open System.Net.Http
open System.Text.Json
open Dapper
open Npgsql
open Xunit
open BotTestInfra
open Funogram.Telegram.Types
open FakeCallHelpers

/// `/test/run-reminder` is fire-and-forget, so the HTTP response returns before the job's DB
/// writes land. Every test below polls `last_completed_at` instead of trusting the POST timing.
type ReminderTests(fixture: DefaultCouponHubTestContainers) =

    let lastCompletedAt () =
        fixture.QuerySingleOrDefault<Nullable<DateTime>>(
            "SELECT last_completed_at FROM scheduled_job WHERE job_name = 'reminder_daily'", null)

    /// Polls for a value CHANGE, not "greater than a host-side timestamp" -- the poller runs on
    /// the test host while the write happens in the bot container; cross-clock compares bit BatchDebounce before.
    let waitForReminderCompletion (before: Nullable<DateTime>) (timeoutMs: int) =
        task {
            let sw = Stopwatch.StartNew()
            let mutable completed = false
            while not completed && sw.ElapsedMilliseconds < int64 timeoutMs do
                let! completedAt = lastCompletedAt ()
                completed <- completedAt.HasValue && completedAt <> before
                if not completed then do! Task.Delay 25
            if not completed then
                failwith $"Timeout: reminder_daily did not complete after {timeoutMs}ms"
        }

    /// Triggers the reminder job and waits for it to finish. `nowUtc`, if given, moves the shared
    /// FakeTimeProvider's reported "now" only -- outstanding timers are left alone.
    let runReminder (nowUtc: string option) =
        task {
            let! before = lastCompletedAt ()
            let path =
                match nowUtc with
                | Some raw -> $"/test/run-reminder?nowUtc={raw}"
                | None -> "/test/run-reminder"
            use body = new StringContent("", Encoding.UTF8, "application/json")
            let! resp = fixture.Bot.PostAsync(path, body)
            if not resp.IsSuccessStatusCode then
                let! text = resp.Content.ReadAsStringAsync()
                failwith $"Expected 2xx from /test/run-reminder, got {resp.StatusCode}. Body: {text}"
            do! waitForReminderCompletion before 5000
        }

    let addReminderText = "Не забудь добавить купоны в бота"

    let runReminderOn (day: DateOnly) =
        runReminder (Some(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T08:00:00Z"))

    /// Coupon events land on the DB wall clock, not the bot's frozen one, so the reminder runs
    /// are dated off the real `used` event instead of `FixedToday`.
    let lastUsedDay (userId: int64) =
        task {
            let! iso =
                fixture.QuerySingle<string>(
                    "SELECT to_char(MAX(created_at) AT TIME ZONE 'utc', 'YYYY-MM-DD') FROM coupon_event WHERE user_id = @user_id AND event_type = 'used'",
                    {| user_id = userId |})
            return DateOnly.ParseExact(iso, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None)
        }

    let addCoupon (owner: User) (photoTag: string) =
        task {
            do! fixture.SetChatMemberStatus(owner.Id, "member")
            let! _ = fixture.SendUpdate(Tg.dmPhotoWithCaption("/add 10 50 2026-01-25", owner, fileId = photoTag))
            return!
                fixture.QuerySingle<int>(
                    "SELECT id FROM coupon WHERE owner_id = @owner_id ORDER BY id DESC LIMIT 1",
                    {| owner_id = owner.Id |})
        }

    /// Full Telegram round trip: owner posts a coupon, taker takes it and taps «Использован».
    let takeAndUse (owner: User) (taker: User) (photoTag: string) =
        task {
            let! couponId = addCoupon owner photoTag
            do! fixture.SetChatMemberStatus(taker.Id, "member")
            let! _ = fixture.SendUpdate(Tg.dmMessage($"/take {couponId}", taker))
            let! _ = fixture.SendUpdate(Tg.dmCallback($"used:{couponId}", taker))
            return couponId
        }

    let countAddReminders (userId: int64) =
        task {
            let! calls = fixture.GetFakeCalls("sendMessage")
            return
                calls
                |> Array.filter (fun c ->
                    match parseCallBody c.Body with
                    | Some p -> p.ChatId = Some userId && p.Text = Some addReminderText
                    | _ -> false)
                |> Array.length
        }

    let countAllAddReminders () =
        task {
            let! calls = fixture.GetFakeCalls("sendMessage")
            return
                calls
                |> Array.filter (fun c ->
                    match parseCallBody c.Body with
                    | Some p -> p.Text = Some addReminderText
                    | _ -> false)
                |> Array.length
        }

    /// Every test that asserts on the add-coupon nag sets the window it needs up front — the
    /// setting is fixture-wide, so leaving it to a previous test's value would be order-dependent.
    let setLookbackDays (days: int) =
        task {
            let! _ =
                fixture.Execute(
                    """
INSERT INTO bot_setting(key, value, type, feature_group)
VALUES ('ADD_COUPON_REMINDER_LOOKBACK_DAYS', @value, 'FREE_FORM', 'REMINDER')
ON CONFLICT (key) DO UPDATE SET value = EXCLUDED.value
""",
                    {| value = string days |})
            use body = new StringContent("", Encoding.UTF8, "application/json")
            let! resp = fixture.Bot.PostAsync("/reload-settings", body)
            if not resp.IsSuccessStatusCode then
                failwith $"Expected 2xx from /reload-settings, got {resp.StatusCode}"
        }

    [<Theory>]
    [<InlineData(1, "Сегодня истекает 1 купон на сумму")>]
    [<InlineData(2, "Сегодня истекает 2 купона на сумму")>]
    [<InlineData(7, "Сегодня истекает 7 купонов на сумму")>]
    let ``Reminder uses correct Russian plural form for expiring coupons`` (couponCount: int, expectedText: string) =
        task {
            do! fixture.ClearFakeCalls()
            do! fixture.TruncateCoupons()

            use conn = new NpgsqlConnection(fixture.DbConnectionString)
            do! conn.ExecuteAsync("INSERT INTO \"user\"(id, username, first_name, created_at, updated_at) VALUES (500,'owner','Owner',NOW(),NOW()) ON CONFLICT DO NOTHING;") :> Task

            let todayIso = fixture.FixedToday.ToString("yyyy-MM-dd")
            for i in 1..couponCount do
                do! conn.ExecuteAsync(
                    "INSERT INTO coupon(owner_id, photo_file_id, value, min_check, expires_at, status) VALUES (500,@photoId,10.00,50.00,@today::date,'available');",
                    {| photoId = $"seed-photo-plural-{couponCount}-{i}"; today = todayIso |}) :> Task

            do! runReminder None

            let! calls = fixture.GetFakeCalls("sendMessage")
            Assert.True(findCallWithText calls -42L expectedText,
                $"Expected reminder to group -42 with '{expectedText}'. Got %d{calls.Length} calls")
        }

    [<Fact>]
    let ``Monthly all-time stats are posted on first Tuesday of month`` () =
        task {
            do! fixture.ClearFakeCalls()

            use conn = new NpgsqlConnection(fixture.DbConnectionString)

            // Seed users + coupons + events (older than 7 days — all-time stats must include them).
            do!
                conn.ExecuteAsync(
                    """
INSERT INTO "user"(id, username, first_name, created_at, updated_at)
VALUES (501,'u501','U501',NOW(),NOW()),
       (502,'u502','U502',NOW(),NOW()),
       (710401,'withdrawn_holder','Holder',NOW(),NOW())
ON CONFLICT (id) DO NOTHING;

INSERT INTO coupon(id, owner_id, photo_file_id, value, min_check, expires_at, status)
VALUES
  (7101,501,'p-7101',10.00,50.00,'2026-02-01','used'),
  (7102,501,'p-7102',10.00,50.00,'2026-02-01','used'),
  (7103,502,'p-7103',10.00,50.00,'2026-02-01','available'),
  (7104,502,'p-7104',10.00,50.00,'2026-02-01','voided')
ON CONFLICT (id) DO NOTHING;

INSERT INTO coupon_event(coupon_id, user_id, event_type, created_at)
VALUES
  (7101,501,'used','2026-01-18T10:00:00Z'),
  (7102,501,'used','2026-01-18T11:00:00Z'),
  (7103,502,'added','2026-01-18T12:00:00Z'),
  (7104,502,'added','2026-01-18T13:00:00Z'),
  (7104,710401,'taken','2026-01-18T14:00:00Z'),
  (7104,502,'voided','2026-01-18T15:00:00Z');
"""
                )
                :> Task

            do! runReminder (Some "2026-02-03T10:00:00Z")

            let! calls = fixture.GetFakeCalls("sendMessage")

            let tryGetText (body: string) =
                try
                    use doc = JsonDocument.Parse(body)
                    match doc.RootElement.TryGetProperty("text") with
                    | true, v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
                    | _ -> None
                with _ -> None

            let has (s: string) =
                calls
                |> Array.choose (fun c -> tryGetText c.Body)
                |> Array.exists (fun t -> t.Contains(s))

            Assert.True(has "Статистика за всё время (использовано/добавлено)",
                "Expected all-time stats message in group on first Tuesday of month")
            Assert.False(has "@withdrawn_holder")
        }

    [<Fact>]
    let ``Monthly stats are NOT posted on second Tuesday`` () =
        task {
            do! fixture.ClearFakeCalls()

            do! runReminder (Some "2026-01-13T10:00:00Z")

            let! calls = fixture.GetFakeCalls("sendMessage")

            let tryGetText (body: string) =
                try
                    use doc = JsonDocument.Parse(body)
                    match doc.RootElement.TryGetProperty("text") with
                    | true, v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
                    | _ -> None
                with _ -> None

            let hasStats =
                calls
                |> Array.choose (fun c -> tryGetText c.Body)
                |> Array.exists (fun t -> t.Contains("Статистика за всё время"))

            Assert.False(hasStats, "Expected NO stats message on the second Tuesday of month")
        }

    [<Theory>]
    [<InlineData("2026-02-02T10:00:00Z")>]
    [<InlineData("2026-01-07T10:00:00Z")>]
    let ``Monthly stats are NOT posted on non-Tuesday first week`` (nowUtc: string) =
        task {
            do! fixture.ClearFakeCalls()

            do! runReminder (Some nowUtc)

            let! calls = fixture.GetFakeCalls("sendMessage")

            let tryGetText (body: string) =
                try
                    use doc = JsonDocument.Parse(body)
                    match doc.RootElement.TryGetProperty("text") with
                    | true, v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
                    | _ -> None
                with _ -> None

            let hasStats =
                calls
                |> Array.choose (fun c -> tryGetText c.Body)
                |> Array.exists (fun t -> t.Contains("Статистика за всё время"))

            Assert.False(hasStats, "Expected NO stats message on a non-Tuesday first-week day")
        }

    [<Fact>]
    let ``Overdue taken coupons trigger one DM reminder per user`` () =
        task {
            do! fixture.ClearFakeCalls()

            use conn = new NpgsqlConnection(fixture.DbConnectionString)
            do!
                conn.ExecuteAsync(
                    """
INSERT INTO "user"(id, username, first_name, created_at, updated_at)
VALUES (601,'u601','U601',NOW(),NOW())
ON CONFLICT (id) DO NOTHING;

-- Two overdue taken coupons for same user, both still valid on the run date
-- (should still only get 1 DM, naming both coupons)
INSERT INTO coupon(id, owner_id, photo_file_id, value, min_check, expires_at, status, taken_by, taken_at)
VALUES
  (8101,601,'p-8101',10.00,50.00,'2026-02-01','taken',601,'2026-01-17T08:00:00Z'),
  (8102,601,'p-8102',10.00,50.00,'2026-01-25','taken',601,'2026-01-17T09:00:00Z')
ON CONFLICT (id) DO NOTHING;
"""
                )
                :> Task

            do! runReminder (Some "2026-01-19T08:00:00Z")

            let! calls = fixture.GetFakeCalls("sendMessage")
            let dmCallsToUser =
                calls
                |> Array.filter (fun c ->
                    match parseCallBody c.Body with
                    | Some p -> p.ChatId = Some 601L
                    | _ -> false)

            Assert.Equal(1, dmCallsToUser.Length)
            Assert.True(findCallWithText calls 601L "ID:8101", "Expected DM to name coupon 8101")
            Assert.True(findCallWithText calls 601L "ID:8102", "Expected DM to name coupon 8102")
        }

    [<Fact>]
    let ``Overdue taken coupon that has already expired does not trigger nag reminder`` () =
        // Bug repro (2026-07-24 "Elena Fedulova" report): coupon 1409 was taken 2026-07-22,
        // expired 2026-07-23, and was still unmarked when the 2026-07-24 09:00 UTC reminder run
        // fired. GetUsersWithOverdueTakenCoupons (DbService.fs) has no expires_at filter at all,
        // so it nags about coupons the user can no longer act on (past their expiry). Correct
        // behavior: an overdue-taken coupon whose expires_at is in the past should NOT produce
        // the "Напоминание: ..." DM. This currently FAILS against main.
        task {
            do! fixture.ClearFakeCalls()

            use conn = new NpgsqlConnection(fixture.DbConnectionString)
            do!
                conn.ExecuteAsync(
                    """
INSERT INTO "user"(id, username, first_name, created_at, updated_at)
VALUES (1409601,'u1409601','U1409601',NOW(),NOW())
ON CONFLICT (id) DO NOTHING;

-- Taken 2026-07-22 18:25 UTC, expired 2026-07-23 (before the 2026-07-24 09:00 UTC reminder run),
-- still unmarked ('taken') — mirrors coupon 1409 in prod.
INSERT INTO coupon(id, owner_id, photo_file_id, value, min_check, expires_at, status, taken_by, taken_at)
VALUES
  (140901,1409601,'p-140901',5.00,25.00,'2026-07-23','taken',1409601,'2026-07-22T18:25:17Z')
ON CONFLICT (id) DO NOTHING;
"""
                )
                :> Task

            do! runReminder (Some "2026-07-24T09:00:00Z")

            let! calls = fixture.GetFakeCalls("sendMessage")
            let dmCallsToUser =
                calls
                |> Array.filter (fun c ->
                    match parseCallBody c.Body with
                    | Some p -> p.ChatId = Some 1409601L
                    | _ -> false)

            Assert.Equal(0, dmCallsToUser.Length)
        }

    [<Fact>]
    let ``Overdue taken coupon expiring today still triggers nag reminder and names the coupon`` () =
        // Pins the inclusive boundary (expires_at = @today must still nag — the coupon is usable
        // through the end of today) together with the new identity requirement (DM must name it).
        task {
            do! fixture.ClearFakeCalls()

            use conn = new NpgsqlConnection(fixture.DbConnectionString)
            do!
                conn.ExecuteAsync(
                    """
INSERT INTO "user"(id, username, first_name, created_at, updated_at)
VALUES (1409701,'u1409701','U1409701',NOW(),NOW())
ON CONFLICT (id) DO NOTHING;

-- Taken 2 days before the run, expires exactly on the run's UTC date — still usable today.
INSERT INTO coupon(id, owner_id, photo_file_id, value, min_check, expires_at, status, taken_by, taken_at)
VALUES
  (140971,1409701,'p-140971',5.00,25.00,'2026-07-24','taken',1409701,'2026-07-22T18:25:17Z')
ON CONFLICT (id) DO NOTHING;
"""
                )
                :> Task

            do! runReminder (Some "2026-07-24T09:00:00Z")

            let! calls = fixture.GetFakeCalls("sendMessage")
            let dmCallsToUser =
                calls
                |> Array.filter (fun c ->
                    match parseCallBody c.Body with
                    | Some p -> p.ChatId = Some 1409701L
                    | _ -> false)

            Assert.Equal(1, dmCallsToUser.Length)
            Assert.True(findCallWithText calls 1409701L "ID:140971", "Expected DM to name coupon 140971")
        }

    [<Fact>]
    let ``User who used coupon yesterday but did not add gets reminder`` () =
        task {
            do! setLookbackDays 2
            do! fixture.ClearFakeCalls()

            use conn = new NpgsqlConnection(fixture.DbConnectionString)
            do!
                conn.ExecuteAsync(
                    """
INSERT INTO "user"(id, username, first_name, created_at, updated_at)
VALUES (27101,'u27101','U27101',NOW(),NOW())
ON CONFLICT (id) DO NOTHING;

-- Coupon for seeding event
INSERT INTO coupon(id, owner_id, photo_file_id, value, min_check, expires_at, status)
VALUES (271010,27101,'p-271010',10.00,50.00,'2026-02-01','used')
ON CONFLICT (id) DO NOTHING;

-- User used a coupon yesterday
INSERT INTO coupon_event(coupon_id, user_id, event_type, created_at)
VALUES (271010,27101,'used','2026-01-18T10:00:00Z');
"""
                )
                :> Task

            // Run reminder for 2026-01-19 (yesterday = 2026-01-18)
            do! runReminder (Some "2026-01-19T08:00:00Z")

            let! calls = fixture.GetFakeCalls("sendMessage")
            Assert.True(findCallWithText calls 27101L "Не забудь добавить купоны в бота",
                "Expected add-coupon reminder DM to user 27101")
        }

    [<Fact>]
    let ``User who used and added yesterday does not get reminder`` () =
        task {
            do! setLookbackDays 2
            do! fixture.ClearFakeCalls()

            use conn = new NpgsqlConnection(fixture.DbConnectionString)
            do!
                conn.ExecuteAsync(
                    """
INSERT INTO "user"(id, username, first_name, created_at, updated_at)
VALUES (702,'u702','U702',NOW(),NOW())
ON CONFLICT (id) DO NOTHING;

-- Coupons for seeding events
INSERT INTO coupon(id, owner_id, photo_file_id, value, min_check, expires_at, status)
VALUES
  (9201,702,'p-9201',10.00,50.00,'2026-02-01','used'),
  (9202,702,'p-9202',10.00,50.00,'2026-02-01','available')
ON CONFLICT (id) DO NOTHING;

-- User used a coupon AND added a coupon yesterday
INSERT INTO coupon_event(coupon_id, user_id, event_type, created_at)
VALUES
  (9201,702,'used','2026-01-18T10:00:00Z'),
  (9202,702,'added','2026-01-18T11:00:00Z');
"""
                )
                :> Task

            // Run reminder for 2026-01-19 (yesterday = 2026-01-18)
            do! runReminder (Some "2026-01-19T08:00:00Z")

            let! calls = fixture.GetFakeCalls("sendMessage")

            // User 702 should NOT receive the add-coupon reminder
            let dmCallsToUser702 =
                calls
                |> Array.filter (fun c ->
                    match parseCallBody c.Body with
                    | Some p -> p.ChatId = Some 702L && p.Text = Some "Не забудь добавить купоны в бота"
                    | _ -> false)

            Assert.Equal(0, dmCallsToUser702.Length)
        }

    [<Fact>]
    let ``User who used late at night and added next day does not get reminder`` () =
        task {
            do! setLookbackDays 2
            do! fixture.ClearFakeCalls()

            use conn = new NpgsqlConnection(fixture.DbConnectionString)
            do!
                conn.ExecuteAsync(
                    """
INSERT INTO "user"(id, username, first_name, created_at, updated_at)
VALUES (703,'u703','U703',NOW(),NOW())
ON CONFLICT (id) DO NOTHING;

-- Coupons for seeding events
INSERT INTO coupon(id, owner_id, photo_file_id, value, min_check, expires_at, status)
VALUES
  (9301,703,'p-9301',10.00,50.00,'2026-02-01','used'),
  (9302,703,'p-9302',10.00,50.00,'2026-02-01','available')
ON CONFLICT (id) DO NOTHING;

-- User used a coupon at 23:30 yesterday, then added a coupon at 01:30 today
INSERT INTO coupon_event(coupon_id, user_id, event_type, created_at)
VALUES
  (9301,703,'used','2026-01-18T23:30:00Z'),
  (9302,703,'added','2026-01-19T01:30:00Z');
"""
                )
                :> Task

            // Run reminder for 2026-01-19 at 08:00 (yesterday = 2026-01-18)
            do! runReminder (Some "2026-01-19T08:00:00Z")

            let! calls = fixture.GetFakeCalls("sendMessage")

            // User 703 should NOT receive the add-coupon reminder because they added after using
            let dmCallsToUser703 =
                calls
                |> Array.filter (fun c ->
                    match parseCallBody c.Body with
                    | Some p -> p.ChatId = Some 703L && p.Text = Some "Не забудь добавить купоны в бота"
                    | _ -> false)

            Assert.Equal(0, dmCallsToUser703.Length)
        }

    [<Fact>]
    let ``Add-coupon reminder repeats on the second day and stops on the third`` () =
        task {
            do! setLookbackDays 2
            let owner = Tg.user(id = 78001L, username = "nag_owner", firstName = "NagO")
            let taker = Tg.user(id = 78002L, username = "nag_taker", firstName = "NagT")

            let! _ = takeAndUse owner taker "nag-repeat-1"
            let! usedDay = lastUsedDay taker.Id

            do! fixture.ClearFakeCalls()
            do! runReminderOn (usedDay.AddDays 1)
            let! firstDay = countAddReminders taker.Id
            Assert.Equal(1, firstDay)

            do! fixture.ClearFakeCalls()
            do! runReminderOn (usedDay.AddDays 2)
            let! secondDay = countAddReminders taker.Id
            Assert.Equal(1, secondDay)

            do! fixture.ClearFakeCalls()
            do! runReminderOn (usedDay.AddDays 3)
            let! thirdDay = countAddReminders taker.Id
            Assert.Equal(0, thirdDay)
        }

    [<Fact>]
    let ``Add-coupon reminder is not repeated once the user adds a coupon`` () =
        task {
            do! setLookbackDays 2
            let owner = Tg.user(id = 78003L, username = "nag_stop_o", firstName = "StopO")
            let taker = Tg.user(id = 78004L, username = "nag_stop_t", firstName = "StopT")

            let! _ = takeAndUse owner taker "nag-repeat-2"
            let! usedDay = lastUsedDay taker.Id

            do! fixture.ClearFakeCalls()
            do! runReminderOn (usedDay.AddDays 1)
            let! firstDay = countAddReminders taker.Id
            Assert.Equal(1, firstDay)

            let! _ = addCoupon taker "nag-repeat-2-added"

            do! fixture.ClearFakeCalls()
            do! runReminderOn (usedDay.AddDays 2)
            let! secondDay = countAddReminders taker.Id
            Assert.Equal(0, secondDay)
        }

    [<Fact>]
    let ``Add-coupon reminder with a lookback of 1 day nags only once`` () =
        task {
            do! setLookbackDays 1
            let owner = Tg.user(id = 78005L, username = "nag_one_o", firstName = "OneO")
            let taker = Tg.user(id = 78006L, username = "nag_one_t", firstName = "OneT")

            let! _ = takeAndUse owner taker "nag-lookback-1"
            let! usedDay = lastUsedDay taker.Id

            do! fixture.ClearFakeCalls()
            do! runReminderOn (usedDay.AddDays 1)
            let! firstDay = countAddReminders taker.Id
            Assert.Equal(1, firstDay)

            do! fixture.ClearFakeCalls()
            do! runReminderOn (usedDay.AddDays 2)
            let! secondDay = countAddReminders taker.Id
            Assert.Equal(0, secondDay)

            do! setLookbackDays 2
        }

    [<Fact>]
    let ``Add-coupon reminder is switched off entirely by a lookback of 0`` () =
        task {
            do! setLookbackDays 0
            let owner = Tg.user(id = 78007L, username = "nag_off_o", firstName = "OffO")
            let taker = Tg.user(id = 78008L, username = "nag_off_t", firstName = "OffT")

            let! _ = takeAndUse owner taker "nag-lookback-0"
            let! usedDay = lastUsedDay taker.Id

            do! fixture.ClearFakeCalls()
            do! runReminderOn (usedDay.AddDays 1)

            let! toTaker = countAddReminders taker.Id
            Assert.Equal(0, toTaker)
            let! toAnyone = countAllAddReminders ()
            Assert.Equal(0, toAnyone)

            do! setLookbackDays 2
        }

    [<Fact>]
    let ``Retention cleanup deletes chat messages older than 1 year`` () =
        task {
            use conn = new NpgsqlConnection(fixture.DbConnectionString)

            // Ensure sender user exists
            do! conn.ExecuteAsync(
                """INSERT INTO "user"(id, username, first_name, created_at, updated_at) VALUES (2099,'retention_user','Ret',NOW(),NOW()) ON CONFLICT (id) DO NOTHING;""") :> Task

            // Insert an old message (2 years ago from the bot's fixed time 2026-01-01)
            do! conn.ExecuteAsync(
                """INSERT INTO chat_message(chat_id, message_id, user_id, text, has_photo, has_document, created_at)
                   VALUES (-42, 50001, 2099, 'Old message', false, false, '2024-01-01T00:00:00Z')
                   ON CONFLICT (chat_id, message_id) DO NOTHING;""") :> Task

            // Insert a recent message (within 1 year)
            do! conn.ExecuteAsync(
                """INSERT INTO chat_message(chat_id, message_id, user_id, text, has_photo, has_document, created_at)
                   VALUES (-42, 50002, 2099, 'Recent message', false, false, '2025-06-15T00:00:00Z')
                   ON CONFLICT (chat_id, message_id) DO NOTHING;""") :> Task

            // Run reminder (which triggers retention cleanup)
            do! runReminder (Some "2026-01-01T10:00:00Z")

            // Old message should be deleted
            let! oldCount = conn.QuerySingleAsync<int>(
                "SELECT COUNT(*)::int FROM chat_message WHERE message_id = 50001 AND chat_id = -42", null)
            Assert.Equal(0, oldCount)

            // Recent message should survive
            let! recentCount = conn.QuerySingleAsync<int>(
                "SELECT COUNT(*)::int FROM chat_message WHERE message_id = 50002 AND chat_id = -42", null)
            Assert.Equal(1, recentCount)
        }
