namespace CouponHubBot.Services

open BotInfra
open CouponHubBot
open Dapper
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Options
open Npgsql

type CouponViewAlerts(connectionString: string, tg: ITelegramApi, options: IOptions<BotConfiguration>,
                      logger: ILogger<CouponViewAlerts>) =

    let notifyIfDue (conn: NpgsqlConnection) (userId: int64) (adminId: int64) message =
        task {
            use! tx = conn.BeginTransactionAsync()
            let args = {| userId = userId; admin = string adminId |}
            // Serialize alert senders without locking the member's account during a Telegram call.
            do! conn.ExecuteAsync("SELECT pg_advisory_xact_lock(2, hashint8(@userId))", args, tx) |> taskIgnore
            let! due = conn.QuerySingleAsync<bool>(
                """SELECT COALESCE((take_alert_sent_at ->> @admin)::timestamptz <= now() - interval '24 hours', true)
                   FROM "user" WHERE id = @userId""", args, tx)
            if due then
                do! BotHelpers.sendText tg adminId message
                do! conn.ExecuteAsync(
                    """UPDATE "user" SET take_alert_sent_at = take_alert_sent_at || jsonb_build_object(@admin, clock_timestamp())
                       WHERE id = @userId""", args, tx) |> taskIgnore
            do! tx.CommitAsync()
        }

    member _.CheckAfterTake(user: DbUser) =
        task {
            let config = options.Value
            let admins = config.FeedbackAdminIds |> Array.filter (fun id -> id > 0L) |> Array.distinct
            if admins.Length > 0 then
                try
                    use conn = new NpgsqlConnection(connectionString)
                    do! conn.OpenAsync()
                    let! count = conn.QuerySingleAsync<int>(
                        """SELECT count(DISTINCT e.coupon_id)::int
                           FROM coupon_event e JOIN coupon c ON c.id = e.coupon_id
                           WHERE e.user_id = @userId AND e.event_type = 'taken'
                             AND e.created_at > CURRENT_TIMESTAMP - interval '24 hours'
                             AND e.created_at <= CURRENT_TIMESTAMP AND c.owner_id <> e.user_id""",
                        {| userId = user.id |})
                    if count > config.CouponViewAlertThreshold then
                        let who = BotHelpers.formatUserHandle user.id user.username user.first_name
                        let message = $"За последние 24 часа у {who} (ID {user.id}) взято разных чужих купонов: {count}. Порог: {config.CouponViewAlertThreshold}."
                        for adminId in admins do
                            try do! notifyIfDue conn user.id adminId message
                            with ex -> logger.LogWarning(ex, "Coupon take alert for {UserId} could not reach admin {AdminId}", user.id, adminId)
                with ex -> logger.LogError(ex, "Could not check recent coupon takes for {UserId}", user.id)
        }
