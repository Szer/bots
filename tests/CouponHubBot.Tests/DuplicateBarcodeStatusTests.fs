namespace CouponHubBot.Tests

open System.Net.Http
open System.Threading.Tasks
open BotInfra
open BotTestInfra
open Xunit
open FakeCallHelpers
open BatchTestHelpers

type DuplicateBarcodeStatusTests(fixture: OcrCouponHubTestContainers) =
    let fileName = "10_50_2026-01-17_2026-01-26_2706688198845.jpg"
    let barcode = "2706688198845"

    let prepare userId fileId = task {
        do! fixture.SetChatMemberStatus(userId, "member")
        do! fixture.SetTelegramFile(fileId, readImageBytes fileName)
        do! fixture.SetAzureOcrResponse(200, readAzureCacheJson fileName)
    }

    let seed status (ageMonths: int) (expiry: string) = task {
        do! fixture.TruncateCoupons()
        let! _ = fixture.Execute(
            """INSERT INTO "user" (id, first_name) VALUES (98001, 'Owner') ON CONFLICT DO NOTHING""", null)
        return! fixture.QuerySingle<int>(
            """INSERT INTO coupon(owner_id, photo_file_id, value, min_check, expires_at, barcode_text, status, created_at)
               VALUES (98001, 'prior-photo', 10, 50, @expiry::date, @barcode, @status, now() - make_interval(months => @ageMonths))
               RETURNING id""", {| expiry = expiry; barcode = barcode; status = status; ageMonths = ageMonths |})
    }

    let upload (userId: int64) fileId expiry = task {
        let user = Tg.user(id = userId)
        use! response = fixture.SendUpdate(Tg.dmPhotoWithCaption($"/add 10 50 {expiry}", user, fileId = fileId))
        %response.EnsureSuccessStatusCode()
    }

    [<Theory>]
    [<InlineData("used", 11, "2025-01-01", true)>]
    [<InlineData("voided", 11, "2025-01-01", true)>]
    [<InlineData("available", 11, "2025-01-01", true)>]
    [<InlineData("reported", 11, "2025-01-01", true)>]
    [<InlineData("used", 12, "2025-01-01", false)>]
    [<InlineData("voided", 13, "2025-01-01", false)>]
    [<InlineData("available", 13, "2026-06-01", true)>]
    [<InlineData("taken", 13, "2026-06-01", true)>]
    [<InlineData("reported", 13, "2026-06-01", true)>]
    member _.``Barcode reuse follows upload age and protects outstanding coupons``(status: string, ageMonths: int, expiry: string, blocked: bool) = task {
        let! prior = seed status ageMonths expiry
        do! prepare 6901L "new-photo"
        do! fixture.ClearFakeCalls()
        do! upload 6901L "new-photo" "2026-02-01"
        let! calls = fixture.GetFakeCalls("sendMessage")
        let! count = fixture.QuerySingle<int>("SELECT count(*)::int FROM coupon", null)
        if blocked then
            Assert.Equal(1, count)
            Assert.True(findCallWithText calls 6901L $"/undo {prior}")
        else
            Assert.Equal(2, count)
            Assert.True(findCallWithText calls 6901L "Добавлен купон")
    }

    [<Fact>]
    member _.``Changing the barcode window takes effect on reload``() = task {
        let setMonths (months: int) = task {
            let! _ = fixture.Execute("UPDATE bot_setting SET value=@value WHERE key='COUPON_BARCODE_REUSE_MONTHS'", {| value = string months |})
            use body = new StringContent("")
            use! response = fixture.Bot.PostAsync("/reload-settings", body)
            %response.EnsureSuccessStatusCode()
        }
        let! prior = seed "used" 3 "2025-01-01"
        do! prepare 6902L "window-photo"
        do! fixture.ClearFakeCalls()
        do! upload 6902L "window-photo" "2026-02-01"
        let! before = fixture.GetFakeCalls("sendMessage")
        Assert.True(findCallWithText before 6902L $"/undo {prior}")
        do! setMonths 1
        try
            do! upload 6902L "window-photo" "2026-02-01"
            let! after = fixture.GetFakeCalls("sendMessage")
            Assert.True(findCallWithText after 6902L "Добавлен купон")
        with error ->
            do! setMonths 12
            return raise error
        do! setMonths 12
    }

    [<Fact>]
    member _.``Concurrent uploads of one barcode with different expiry dates grant one addition``() = task {
        do! fixture.TruncateCoupons()
        do! prepare 6903L "first-photo"
        do! prepare 6904L "second-photo"
        do! fixture.ClearFakeCalls()
        do! Task.WhenAll(upload 6903L "first-photo" "2026-02-01", upload 6904L "second-photo" "2026-03-01") |> taskIgnore
        let! id = fixture.QuerySingle<int>("SELECT id FROM coupon WHERE barcode_text=@barcode", {| barcode = barcode |})
        let! adds = fixture.QuerySingle<int>("SELECT count(*)::int FROM coupon_event WHERE event_type='added'", null)
        Assert.Equal(1, adds)
        let! calls = fixture.GetFakeCalls("sendMessage")
        Assert.True(findCallWithText calls 6903L $"/undo {id}" || findCallWithText calls 6904L $"/undo {id}")
    }
