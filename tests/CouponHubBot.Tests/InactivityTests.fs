namespace CouponHubBot.Tests

open System
open System.Diagnostics
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Xunit

type InactivityTestContainers() =
    inherit CouponHubTestContainers(false, false, clockStart = DateTimeOffset(2026, 11, 25, 9, 55, 0, TimeSpan.Zero))

type InactivityTests(fixture: InactivityTestContainers) =
    let advance (span: TimeSpan) = fixture.AdvanceBotClock(int span.TotalMilliseconds)

    let waitFor (check: unit -> Task<bool>) = task {
        let timer = Stopwatch.StartNew()
        let mutable ready = false
        while not ready && timer.Elapsed < TimeSpan.FromSeconds(25.0) do
            let! value = check()
            ready <- value
            if not ready then do! Task.Delay(80)
        Assert.True(ready, "Timed out waiting for the scheduled job")
    }

    let completedOn (day: string) () =
        fixture.QuerySingle<bool>(
            """SELECT coalesce(last_completed_at::date = @day::date, false)
               FROM scheduled_job WHERE job_name='community_inactivity'""", {| day = day |})

    let configureInactivity (enabled: bool) (days: int) = task {
        let! updated = fixture.Execute(
            """UPDATE bot_setting SET value = CASE key WHEN 'INACTIVITY_ENABLED' THEN @enabled ELSE @days END
               WHERE key IN ('INACTIVITY_ENABLED', 'INACTIVITY_CUTOFF_DAYS')""",
            {| enabled = string enabled; days = string days |})
        Assert.Equal(2, updated)
        use content = new Net.Http.StringContent("")
        use! response = fixture.Bot.PostAsync("/reload-settings", content)
        use _success = response.EnsureSuccessStatusCode()
        ()
    }

    let removedIds () = task {
        let! calls = fixture.GetFakeCalls("unbanChatMember")
        return calls |> Array.map (fun c ->
            use doc = JsonDocument.Parse(c.Body)
            let body = doc.RootElement
            Assert.Equal(fixture.CommunityChatId, body.GetProperty("chat_id").GetInt64())
            Assert.False(body.GetProperty("only_if_banned").GetBoolean())
            body.GetProperty("user_id").GetInt64())
    }

    [<Fact>]
    let weeklyInactivityRemovesEligibleMembersAndRetriesGroupNotices () = task {
        do! fixture.Execute(
            """INSERT INTO "user"(id, created_at)
               SELECT id, '2026-08-01'::timestamptz FROM unnest(ARRAY[900,7102,7103,7104,7105,7106,7111,7112]) id;
               INSERT INTO "user"(id, created_at) VALUES (7101, '2026-09-03'), (7107, '2026-11-01'), (7110, '2026-11-24');
               INSERT INTO coupon(owner_id, photo_file_id, value, min_check, expires_at, created_at)
               VALUES (7102,'boundary',10,50,'2026-11-01','2026-09-02 09:00Z'),
                      (7110,'short-window',10,50,'2026-12-01','2026-11-24');
               INSERT INTO chat_message(chat_id, message_id, user_id, created_at)
               VALUES (-42,1,7108,'2026-09-01'),(-43,2,7109,'2026-09-01');
               INSERT INTO community_invite_event(stream_id, stream_version, data, created_at) VALUES
                 ('coupon-invite:-42:900',1,'{"Case":"invite_link_redeemed","chatId":-42,"actorId":7111,"updateId":1,"sponsorId":900,"inviteId":"a"}','2026-11-01'),
                 ('coupon-invite:-42:900',2,'{"Case":"invite_link_redeemed","chatId":-42,"actorId":7101,"updateId":2,"sponsorId":900,"inviteId":"b"}','2026-09-02 09:00Z'),
                 ('coupon-invite:-42:7101',1,'{"Case":"invite_link_obtained","chatId":-42,"actorId":7101,"messageId":3,"sponsorId":7101,"inviteId":"c"}','2026-11-01'),
                 ('coupon-invite:-43:900',1,'{"Case":"invite_link_redeemed","chatId":-43,"actorId":7101,"updateId":4,"sponsorId":900,"inviteId":"d"}','2026-11-01');""", null) :> Task
        do! fixture.SetChatMemberStatus(7103L, "administrator")
        do! fixture.SetChatMemberStatus(7104L, "left")
        do! fixture.SetChatMemberStatus(7105L, "kicked")
        let join = """{"update_id":5512,"chat_member":{"chat":{"id":-42,"type":"supergroup","title":"test"},
                      "from":{"id":7106,"is_bot":false,"first_name":"Rejoin"},"date":1793491200,
                      "old_chat_member":{"status":"left","user":{"id":7106,"is_bot":false,"first_name":"Rejoin"}},
                      "new_chat_member":{"status":"member","user":{"id":7106,"is_bot":false,"first_name":"Rejoin"}}}}"""
        use body = new Net.Http.StringContent(join, Encoding.UTF8, "application/json")
        use! result = fixture.Bot.PostAsync("/bot", body)
        use _success = result.EnsureSuccessStatusCode()

        do! advance (TimeSpan.FromMinutes(5.0))
        do! waitFor (completedOn "2026-11-25")
        do! advance (TimeSpan.FromDays(5.0))
        do! waitFor (completedOn "2026-11-30")
        do! fixture.Execute(
            """INSERT INTO coupon(owner_id, photo_file_id, value, min_check, expires_at, created_at)
               VALUES (7112,'monday',10,50,'2026-12-31','2026-11-30 18:00Z')""", null) :> Task
        do! advance (TimeSpan.FromHours(23.0) + TimeSpan.FromMinutes(55.0))
        let! early = removedIds()
        Assert.Empty(early)

        do! fixture.SetMethodError("unbanChatMember", true)
        do! advance (TimeSpan.FromMinutes(5.0))
        do! waitFor (fun () -> task {
            let! attempts = removedIds()
            return attempts.Length = 2
        })
        let! rejected = fixture.GetFakeCalls("sendMessage")
        Assert.False(FakeCallHelpers.findCallWithText rejected fixture.CommunityChatId "исключён")
        do! fixture.SetMethodError("unbanChatMember", false)
        do! fixture.ClearFakeCalls()
        do! fixture.SetMethodError("sendMessage", true)
        do! advance (TimeSpan.FromMinutes(65.0))
        do! waitFor (fun () -> task {
            let! sends = fixture.GetFakeCalls("sendMessage")
            return FakeCallHelpers.findCallWithText sends fixture.CommunityChatId "исключён"
        })
        let! first = removedIds()
        Assert.Equal<int64[]>([|7101L; 7108L|], first)
        do! fixture.SetMethodError("sendMessage", false)
        do! configureInactivity false 104
        do! fixture.ClearFakeCalls()
        do! advance (TimeSpan.FromMinutes(65.0))
        do! waitFor (completedOn "2026-12-01")
        let! pausedNotices = fixture.GetFakeCalls("sendMessage")
        Assert.False(FakeCallHelpers.findCallWithText pausedNotices fixture.CommunityChatId "исключён")

        do! configureInactivity true 104
        do! advance (TimeSpan.FromDays(1.0))
        do! waitFor (completedOn "2026-12-02")
        let! repeats = removedIds()
        Assert.Empty(repeats)
        let! notices = fixture.GetFakeCalls("sendMessage")
        for id in first do
            Assert.True(FakeCallHelpers.findCallWithText notices fixture.CommunityChatId $"tg://user?id={id}")
        Assert.True(FakeCallHelpers.findCallWithText notices fixture.CommunityChatId "За 90 дней")

        let! remainingWork = fixture.QuerySingle<int>("SELECT count(*)::int FROM inactivity_removal", null)
        Assert.Equal(0, remainingWork)
        for id in first do do! fixture.SetChatMemberStatus(id, "left")
        do! advance (TimeSpan.FromDays(6.0) - TimeSpan.FromHours(2.0))
        do! waitFor (completedOn "2026-12-08")
        let! longerWindow = removedIds()
        Assert.Empty(longerWindow)

        do! configureInactivity false 21
        do! advance (TimeSpan.FromDays(7.0))
        do! waitFor (completedOn "2026-12-15")
        let! disabled = removedIds()
        Assert.Empty(disabled)

        do! configureInactivity true 21
        do! advance (TimeSpan.FromDays(7.0))
        do! waitFor (completedOn "2026-12-22")
        let! nextWeek = removedIds()
        Assert.Equal<int64[]>([|7102L; 7106L; 7107L; 7110L; 7111L; 7112L|], nextWeek)
        let! shortNotices = fixture.GetFakeCalls("sendMessage")
        Assert.True(FakeCallHelpers.findCallWithText shortNotices fixture.CommunityChatId "За 21 день")
    }

    interface IClassFixture<InactivityTestContainers>
