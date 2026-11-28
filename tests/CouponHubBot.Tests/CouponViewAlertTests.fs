namespace CouponHubBot.Tests

open System
open System.Net.Http
open System.Threading.Tasks
open BotInfra
open BotTestInfra
open Xunit
open FakeCallHelpers

type CouponViewAlertTests(fixture: DefaultCouponHubTestContainers) =
    let owner = Tg.user(id = 98861L, username = "owner")

    let send update = task {
        use! response = fixture.SendUpdate update
        %response.EnsureSuccessStatusCode()
    }

    let prepare viewer = task {
        do! fixture.TruncateCoupons()
        for user in [ owner; viewer ] do
            do! fixture.SetChatMemberStatus(user.Id, "member")
            do! send (Tg.dmMessage("/start", user))
        do! fixture.ClearFakeCalls()
    }

    let coupon (ownerId: int64) (barcode: string | null) =
        fixture.QuerySingle<int>(
            """INSERT INTO coupon(owner_id, photo_file_id, value, min_check, expires_at, barcode_text)
               VALUES (@ownerId, @photo, 5, 25, '2099-01-01', @barcode) RETURNING id""",
            {| ownerId = ownerId; photo = Guid.NewGuid().ToString(); barcode = barcode |})

    let recipients (viewerId: int64) = task {
        let! calls = fixture.GetFakeCalls("sendMessage")
        return calls |> Array.choose (fun call ->
            match parseCallBody call.Body with
            | Some parsed when parsed.Text |> Option.exists (fun text -> text.Contains($"(ID {viewerId}) отправлены чужие купоны")) ->
                parsed.ChatId
            | _ -> None) |> Array.sort
    }

    let setThreshold (value: int) = task {
        do! fixture.Execute("UPDATE bot_setting SET value=@value WHERE key='COUPON_VIEW_ALERT_THRESHOLD'", {| value = string value |}) |> taskIgnore
        use content = new StringContent("")
        use! response = fixture.Bot.PostAsync("/reload-settings", content)
        %response.EnsureSuccessStatusCode()
    }

    [<Fact>]
    member _.``Eleventh distinct peer delivery alerts both admins privately even if the take photo failed`` () = task {
        let viewer = Tg.user(id = 98860L, username = "viewer")
        let command text = send (Tg.dmMessage(text, viewer))
        do! prepare viewer
        let! mine = coupon viewer.Id null
        do! command $"/take {mine}"
        do! command $"/return {mine}"
        for _ in 1..10 do
            let! id = coupon owner.Id null
            do! command $"/take {id}"
            do! command "/my"
            do! command $"/return {id}"
        let! last = coupon owner.Id "2000000000015"
        do! command "/list"
        do! fixture.SetMethodError("sendPhoto", true)
        try do! command $"/take {last}"
        with error ->
            do! fixture.SetMethodError("sendPhoto", false)
            return raise error
        do! fixture.SetMethodError("sendPhoto", false)
        let! before = recipients viewer.Id
        Assert.Empty before

        do! send (Tg.dmCallback($"barcode:{last}", viewer))
        let! afterBarcode = recipients viewer.Id
        Assert.Equal<int64>([| 900L; 901L |], afterBarcode)
        do! command $"/return {last}"
        do! command $"/take {last}"
        let! after = recipients viewer.Id
        Assert.Equal<int64>([| 900L; 901L |], after)
    }

    [<Fact>]
    member _.``Album delivery counts the rolling window and concurrent views send one alert per admin`` () = task {
        let viewer = Tg.user(id = 98862L, username = "album_viewer")
        let command text = send (Tg.dmMessage(text, viewer))
        do! prepare viewer
        do! setThreshold 1
        try
            let! older = coupon owner.Id null
            do! command $"/take {older}"
            do! command $"/return {older}"
            let! _ = fixture.Execute("UPDATE coupon_view SET seen_at = seen_at - interval '24 hours' WHERE user_id=@id", {| id = viewer.Id |})
            let! first = coupon owner.Id null
            do! command $"/take {first}"
            let! second = coupon owner.Id null
            let! _ = fixture.Execute("UPDATE coupon SET status='taken', taken_by=@viewer WHERE id=@id", {| viewer = viewer.Id; id = second |})
            let! before = recipients viewer.Id
            Assert.Empty before
            do! Task.WhenAll(command "/my", command "/my") |> taskIgnore
            let! after = recipients viewer.Id
            Assert.Equal<int64>([| 900L; 901L |], after)
            let! _ = fixture.Execute(
                "UPDATE coupon_view_alert SET sent_at = sent_at - interval '24 hours' WHERE user_id=@id AND admin_id=900",
                {| id = viewer.Id |})
            do! command "/my"
            let! next = recipients viewer.Id
            Assert.Equal<int64>([| 900L; 900L; 901L |], next)
        with error ->
            do! setThreshold 10
            return raise error
        do! setThreshold 10
    }
