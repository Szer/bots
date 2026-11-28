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
            | Some parsed when parsed.Text |> Option.exists (fun text -> text.Contains($"(ID {viewerId}) взято разных чужих купонов")) ->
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
    member _.``Eleventh distinct peer take alerts admins even if the photo fails`` () = task {
        let viewer = Tg.user(id = 98860L, username = "viewer")
        let command text = send (Tg.dmMessage(text, viewer))
        do! prepare viewer
        let! mine = coupon viewer.Id null
        do! command $"/take {mine}"
        do! command $"/return {mine}"
        for _ in 1..10 do
            let! id = coupon owner.Id null
            do! command $"/take {id}"
            do! command $"/return {id}"
            do! command $"/take {id}"
            do! command $"/return {id}"
        let! before = recipients viewer.Id
        Assert.Empty before

        let! last = coupon owner.Id "2000000000015"
        do! fixture.SetMethodError("sendPhoto", true)
        try do! command $"/take {last}"
        with error ->
            do! fixture.SetMethodError("sendPhoto", false)
            return raise error
        do! fixture.SetMethodError("sendPhoto", false)
        let! after = recipients viewer.Id
        Assert.Equal<int64>([| 900L; 901L |], after)

        do! command "/my"
        do! send (Tg.dmCallback($"barcode:{last}", viewer))
        do! command $"/take {last}"
        let! afterReread = recipients viewer.Id
        Assert.Equal<int64>(after, afterReread)
    }

    [<Fact>]
    member _.``Rolling take history and concurrent reservations respect each admin cooldown`` () = task {
        let viewer = Tg.user(id = 98862L, username = "viewer")
        let command text = send (Tg.dmMessage(text, viewer))
        do! prepare viewer
        do! setThreshold 1
        try
            let! old = coupon owner.Id null
            do! command $"/take {old}"
            do! command $"/return {old}"
            let! _ = fixture.Execute(
                """UPDATE coupon_event SET created_at = now() - interval '24 hours'
                   WHERE coupon_id=@old AND event_type='taken'""", {| old = old |})
            let! first = coupon owner.Id null
            do! command $"/take {first}"
            let! before = recipients viewer.Id
            Assert.Empty before
            let! second = coupon owner.Id null
            let! third = coupon owner.Id null
            do! Task.WhenAll(send (Tg.dmCallback($"take:{second}", viewer)), command $"/take {third}") |> taskIgnore
            let! after = recipients viewer.Id
            Assert.Equal<int64>([| 900L; 901L |], after)

            let! _ = fixture.Execute(
                """UPDATE "user" SET take_alert_sent_at = take_alert_sent_at || jsonb_build_object('900', now() - interval '24 hours')
                   WHERE id=@id""", {| id = viewer.Id |})
            do! command "/my"
            let! afterReread = recipients viewer.Id
            Assert.Equal<int64>(after, afterReread)
            do! command $"/take {second}"
            let! afterFailedTake = recipients viewer.Id
            Assert.Equal<int64>(after, afterFailedTake)
            do! command $"/return {second}"
            do! command $"/take {second}"
            let! next = recipients viewer.Id
            Assert.Equal<int64>([| 900L; 900L; 901L |], next)
        with error ->
            do! setThreshold 10
            return raise error
        do! setThreshold 10
    }

    [<Fact>]
    member _.``Failed admin DMs remain eligible at the next take`` () = task {
        let viewer = Tg.user(id = 98863L, username = "viewer")
        let command text = send (Tg.dmMessage(text, viewer))
        do! prepare viewer
        do! setThreshold 1
        try
            let! first = coupon owner.Id null
            do! command $"/take {first}"
            let! second = coupon owner.Id null
            do! fixture.SetMethodError("sendMessage", true)
            do! command $"/take {second}"
            do! fixture.SetMethodError("sendMessage", false)
            let! failed = recipients viewer.Id
            Assert.Equal<int64>([| 900L; 901L |], failed)
            do! fixture.ClearFakeCalls()
            let! third = coupon owner.Id null
            do! command $"/take {third}"
            let! retried = recipients viewer.Id
            Assert.Equal<int64>([| 900L; 901L |], retried)
        with error ->
            do! fixture.SetMethodError("sendMessage", false)
            do! setThreshold 10
            return raise error
        do! setThreshold 10
    }
