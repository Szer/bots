namespace CouponHubBot.Services

open System
open BotInfra
open CouponHubBot
open Dapper
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Options
open Npgsql

type CouponViewAlerts(connectionString: string, tg: ITelegramApi, options: IOptions<BotConfiguration>,
                      time: TimeProvider, logger: ILogger<CouponViewAlerts>) =

    let recordViews (conn: NpgsqlConnection) (userId: int64) (couponIds: int array) =
        task {
            use! tx = conn.BeginTransactionAsync()
            do! conn.ExecuteAsync("""SELECT id FROM "user" WHERE id = @userId FOR UPDATE""", {| userId = userId |}, tx) |> taskIgnore
            let now = time.GetUtcNow().UtcDateTime
            let args = {| userId = userId; couponIds = couponIds; now = now; cutoff = now.AddHours(-24) |}
            do! conn.ExecuteAsync(
                """DELETE FROM coupon_view WHERE user_id = @userId AND seen_at <= @cutoff;
                   INSERT INTO coupon_view (user_id, coupon_id, seen_at)
                   SELECT @userId, unnest(@couponIds), @now
                   ON CONFLICT (user_id, coupon_id) DO UPDATE SET seen_at = GREATEST(coupon_view.seen_at, EXCLUDED.seen_at)""",
                args, tx) |> taskIgnore
            let! count = conn.QuerySingleAsync<int>(
                "SELECT count(*)::int FROM coupon_view WHERE user_id = @userId", args, tx)
            do! tx.CommitAsync()
            return count
        }

    let notifyIfDue (conn: NpgsqlConnection) (userId: int64) (adminId: int64) message =
        task {
            use! tx = conn.BeginTransactionAsync()
            let now = time.GetUtcNow().UtcDateTime
            let! due = conn.ExecuteAsync(
                """INSERT INTO coupon_view_alert (user_id, admin_id, sent_at) VALUES (@userId, @adminId, @now)
                   ON CONFLICT (user_id, admin_id) DO UPDATE SET sent_at = EXCLUDED.sent_at
                   WHERE coupon_view_alert.sent_at <= @cutoff""",
                {| userId = userId; adminId = adminId; now = now; cutoff = now.AddHours(-24) |}, tx)
            if due = 1 then do! BotHelpers.sendText tg adminId message
            do! tx.CommitAsync()
        }

    member _.RecordDelivery(user: DbUser, peerCouponIds: int array) =
        task {
            if peerCouponIds.Length > 0 then
                try
                    use conn = new NpgsqlConnection(connectionString)
                    do! conn.OpenAsync()
                    let! count = recordViews conn user.id peerCouponIds
                    let config = options.Value
                    if count > config.CouponViewAlertThreshold then
                        let who = BotHelpers.formatUserHandle user.id user.username user.first_name
                        let message = $"За последние 24 часа пользователю {who} (ID {user.id}) отправлены чужие купоны: {count} разных. Порог: {config.CouponViewAlertThreshold}."
                        for adminId in config.FeedbackAdminIds |> Array.filter (fun id -> id > 0L) |> Array.distinct do
                            try do! notifyIfDue conn user.id adminId message
                            with ex -> logger.LogWarning(ex, "Coupon view alert for {UserId} could not reach admin {AdminId}", user.id, adminId)
                with ex -> logger.LogError(ex, "Could not record delivered coupons for {UserId}", user.id)
        }
