namespace CouponHubBot.Services

open System
open BotInfra
open CouponHubBot
open Dapper
open Funogram.Telegram
open Funogram.Telegram.Types
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Options
open Npgsql

[<CLIMutable>]
type private RemovalNotice =
    { user_id: int64
      run_date: DateOnly
      display_name: string
      cutoff_days: int }

type InactivityService(connString: string, tg: ITelegramApi, options: IOptions<BotConfiguration>,
                       time: TimeProvider, logger: ILogger<InactivityService>) =
    let dublin = Utils.TimeZones.getDublinTimeZone()
    let localNow () = TimeZoneInfo.ConvertTimeFromUtc(time.GetUtcNow().UtcDateTime, dublin)
    let scheduledLocal (today: DateTime) = today.Date.AddHours(10)

    let eligibleMembers (conn: NpgsqlConnection) (tx: NpgsqlTransaction option) (chatId: int64)
                        (day: DateOnly) (cutoff: DateTime) (userId: int64 option) =
        conn.QueryAsync<int64>(
            """WITH sightings AS (
                   SELECT id, created_at FROM "user"
                   UNION ALL
                   SELECT user_id, created_at FROM chat_message WHERE chat_id = @chat AND user_id > 0
               ), latest_join AS (
                   SELECT (data->>'actorId')::bigint AS member_id, MAX(created_at) AS occurred_at
                   FROM community_invite_event
                   WHERE (data->>'chatId')::bigint = @chat
                     AND event_type IN ('invite_link_redeemed', 'community_member_joined')
                   GROUP BY (data->>'actorId')::bigint
               )
               SELECT m.id FROM sightings m LEFT JOIN latest_join j ON j.member_id = m.id
               WHERE (@userId::bigint IS NULL OR m.id = @userId)
                 AND m.id <> ALL(@admins)
                 AND NOT EXISTS (
                     SELECT 1 FROM coupon WHERE owner_id = m.id AND created_at >= @cutoff)
                 AND NOT EXISTS (
                     SELECT 1 FROM inactivity_removal
                     WHERE chat_id = @chat AND user_id = m.id AND run_date = @day)
               GROUP BY m.id, j.occurred_at
               HAVING COALESCE(j.occurred_at, MIN(m.created_at)) <= @cutoff
               ORDER BY m.id""",
            {| chat = chatId; day = day; cutoff = cutoff; userId = Option.toNullable userId
               admins = options.Value.FeedbackAdminIds |}, Option.toObj tx)

    let removeIfInactive (conn: NpgsqlConnection) (chatId: int64) (userId: int64) (runDate: DateOnly) (cutoff: DateTime) (cutoffDays: int) = task {
        let! status = tg.Call(Req.GetChatMember.Make(chatId, userId))
        match status with
        | Error e when e.ErrorCode = 400 && e.Description.Contains("user not found", StringComparison.OrdinalIgnoreCase) -> ()
        | Error e -> raise (TelegramApiException e)
        | Ok memberStatus ->
            let user = Utils.Tg.chatMemberUser memberStatus
            let removable =
                match memberStatus with
                | ChatMember.Member _ -> true
                | ChatMember.Restricted m -> m.IsMember
                | _ -> false
            if removable && not user.IsBot && user.Id = userId then
                use! tx = conn.BeginTransactionAsync()
                // Coupon inserts reference this user. Recheck after any concurrent add or join commits.
                do! conn.ExecuteAsync(
                    """INSERT INTO "user" (id, username, first_name, last_name) VALUES (@user, @username, @firstName, @lastName)
                       ON CONFLICT (id) DO NOTHING;
                       SELECT id FROM "user" WHERE id=@user FOR UPDATE;""",
                    {| user = userId; username = Option.toObj user.Username; firstName = user.FirstName
                       lastName = Option.toObj user.LastName |}, tx) |> taskIgnore
                let! eligible = eligibleMembers conn (Some tx) chatId runDate cutoff (Some userId)
                let current = options.Value
                if Seq.contains userId eligible && current.InactivityEnabled && current.InactivityCutoffDays = cutoffDays then
                    // Telegram's default unbanChatMember removes a current member and allows rejoining.
                    let! removed = tg.CallExn(Req.UnbanChatMember.Make(chatId, userId, onlyIfBanned = false))
                    if not removed then failwith "Telegram did not confirm the inactivity removal"
                    let name = BotHelpers.formatUserHandle user.Id (Option.toObj user.Username) user.FirstName
                    do! conn.ExecuteAsync(
                        """INSERT INTO inactivity_removal (chat_id, user_id, run_date, display_name, cutoff_days)
                           VALUES (@chat, @user, @day, @name, @cutoffDays)""",
                        {| chat = chatId; user = userId; day = runDate; name = name; cutoffDays = cutoffDays |}, tx) |> taskIgnore
                    do! conn.ExecuteAsync("DELETE FROM community_membership_cache WHERE chat_id=@chat AND user_id=@user",
                                          {| chat = chatId; user = userId |}, tx) |> taskIgnore
                do! tx.CommitAsync()
    }

    let sendPending (conn: NpgsqlConnection) (chatId: int64) = task {
        let mutable sending = true
        while sending do
            use! tx = conn.BeginTransactionAsync()
            let! notice = conn.QuerySingleOrDefaultAsync<RemovalNotice>(
                """SELECT user_id, run_date, display_name, cutoff_days FROM inactivity_removal
                   WHERE chat_id=@chat AND NOT notified ORDER BY run_date, user_id LIMIT 1 FOR UPDATE SKIP LOCKED""", {| chat = chatId |}, tx)
            if isNull (box notice) || not options.Value.InactivityEnabled then sending <- false
            else
                let label = BotHelpers.htmlEscape notice.display_name
                let who = $"<a href=\"tg://user?id={notice.user_id}\">{label}</a>"
                let days = Utils.RussianPlural.choose notice.cutoff_days "день" "дня" "дней"
                let text = $"Аккаунт {who} исключён из группы. За {notice.cutoff_days} {days} с этого аккаунта не добавили ни одного купона."
                do! BotHelpers.sendHtml tg chatId text
                do! conn.ExecuteAsync(
                    """UPDATE inactivity_removal SET notified=true WHERE chat_id=@chat AND user_id=@user AND run_date=@day""",
                    {| chat = chatId; user = notice.user_id; day = notice.run_date |}, tx) |> taskIgnore
            do! tx.CommitAsync()
    }

    member _.ScheduledUtc() = TimeZoneInfo.ConvertTimeToUtc(scheduledLocal (localNow ()), dublin)

    member _.RunOnce() = task {
        let config = options.Value
        if config.InactivityEnabled then
            let now = localNow ()
            let runDate = DateOnly.FromDateTime(now)
            let due = config.InactivityStartDate |> Option.exists (fun start -> runDate >= start)
            let chatId = config.CommunityChatId
            let cutoffDays = config.InactivityCutoffDays
            use conn = new NpgsqlConnection(connString)
            do! conn.OpenAsync()
            let mutable failed = 0
            if due && cutoffDays <= runDate.DayNumber && now.DayOfWeek = DayOfWeek.Tuesday && now >= scheduledLocal now && now.Hour < 12 then
                let cutoff = TimeZoneInfo.ConvertTimeToUtc((scheduledLocal now).AddDays(-(float cutoffDays)), dublin)
                let! users = eligibleMembers conn None chatId runDate cutoff None
                for userId in users do
                    try
                        if options.Value.InactivityEnabled then
                            do! removeIfInactive conn chatId userId runDate cutoff cutoffDays
                    with ex ->
                        failed <- failed + 1
                        logger.LogError(ex, "Could not check or remove inactive coupon member {UserId}", userId)
            do! sendPending conn chatId
            do! conn.ExecuteAsync(
                "DELETE FROM inactivity_removal WHERE chat_id = @chat AND notified AND run_date < @day",
                {| chat = chatId; day = runDate |}) |> taskIgnore
            if failed > 0 then failwith $"Inactivity check failed for {failed} accounts"
    }
