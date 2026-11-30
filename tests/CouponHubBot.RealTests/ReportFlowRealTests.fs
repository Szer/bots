namespace CouponHubBot.RealTests

open System
open Dapper
open Npgsql
open Xunit

/// The same Telegram account receives both the holder confirmation and the owner notification.
type ReportFlowRealTests(fx: RealAssemblyFixture) =

    [<Fact>]
    member _.``report command removes the coupon from the pool and DMs the adder``() =
        TestRetry.withTimeoutRetry (fun () -> task {
            fx.SkipUnlessUserClient()

            let! couponId =
                RealTestHelpers.addCouponViaCaptionAsync
                    fx
                    "10_50_01-14_01-23_2706658654210.jpg"
                    "10"
                    "50"
                    (Some(RealTestHelpers.futureExpiry 200.))

            use conn = new NpgsqlConnection(fx.DbConnectionString)

            let! takeSentId = fx.UserClient.SendText(fx.BotChatId, $"/take {couponId}")
            let! _taken = fx.UserClient.AwaitPhotoCaptionContaining(fx.BotChatId, takeSentId, "теперь твой", TimeSpan.FromSeconds 60.)

            let! reportSentId = fx.UserClient.SendText(fx.BotChatId, $"/report {couponId}")

            let! confirmReply =
                fx.UserClient.AwaitTextContaining(fx.BotChatId, reportSentId, "отправлен владельцу", TimeSpan.FromSeconds 60.)
            Assert.Contains($"ID:{couponId}", confirmReply.message)

            let! adderDm =
                fx.UserClient.AwaitTextContaining(fx.BotChatId, reportSentId, "уже был использован", TimeSpan.FromSeconds 60.)
            Assert.Contains($"ID:{couponId}", adderDm.message)

            let! status = conn.QuerySingleAsync<string>("SELECT status FROM coupon WHERE id=@id", {| id = couponId |})
            Assert.Equal("reported", status)
        })
