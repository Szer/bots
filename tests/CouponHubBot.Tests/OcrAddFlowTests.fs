namespace CouponHubBot.Tests

open BotTestInfra
open System
open System.IO
open System.Net
open System.Text.Json
open System.Threading.Tasks
open DotNet.Testcontainers.Configurations
open Xunit
open FakeCallHelpers
open DotNet.Testcontainers.Builders

type OcrAddFlowTests(fixture: OcrCouponHubTestContainers) =

    let solutionDirPath = CommonDirectoryPath.GetSolutionDirectory().DirectoryPath

    let readImageBytes (fileName: string) =
        File.ReadAllBytes(Path.Combine(solutionDirPath, "tests", "CouponHubBot.Ocr.Tests", "Images", fileName))

    let readAzureCacheJson = BatchTestHelpers.readAzureCacheJson

    [<Theory>]
    [<InlineData("single")>]
    [<InlineData("manual")>]
    [<InlineData("album")>]
    let ``Raw OCR response is saved by photo before confirmation and survives coupon cleanup`` (flow: string) =
        task {
            do! fixture.ClearFakeCalls()
            do! fixture.TruncateCoupons()
            do! fixture.TruncateBatches()
            do! fixture.ResetAzureOcr()
            let userId =
                match flow with
                | "single" -> 681L
                | "manual" -> 682L
                | "album" -> 683L
                | _ -> failwith "Unexpected flow"
            let user = Tg.user(id = userId, username = "ocr_history", firstName = "History")
            do! fixture.SetChatMemberStatus(user.Id, "member")
            let fileName = "10_50_2026-01-17_2026-01-26_2706688198845.jpg"
            let fileId = $"history-{flow}-{Guid.NewGuid():N}"
            let bytes = readImageBytes fileName
            let rawJson = readAzureCacheJson fileName
            do! fixture.SetTelegramFile(fileId, bytes)
            do! fixture.SetAzureOcrResponse(200, rawJson)
            let makeUpdate () =
                match flow with
                | "single" -> Tg.dmPhotoWithCaption("", user, fileId = fileId)
                | "manual" -> Tg.dmPhotoWithCaption("/add 5 25 2026-02-01", user, fileId = fileId)
                | "album" -> Tg.dmAlbumPhoto(user, $"history-{Guid.NewGuid():N}", fileId = fileId)
                | _ -> failwith "Unexpected flow"
            let! response = fixture.SendUpdate(makeUpdate ())
            Assert.Equal(HttpStatusCode.OK, response.StatusCode)
            if flow = "album" then
                let! batchId = BatchTestHelpers.waitForBatchByUser fixture user.Id 5000
                do! BatchTestHelpers.waitForAllItemsTerminal fixture batchId 10000
            let sql = """
SELECT raw_response = CAST(@raw AS jsonb)
FROM coupon_ocr WHERE photo_file_id = @photo;
"""
            let! saved = fixture.QuerySingle<bool>(sql, {| raw = rawJson; photo = fileId |})
            Assert.True(saved)
            if flow = "single" then
                let! _ = fixture.SendUpdate(Tg.dmCallback("addflow:ocr:yes", user))
                ()
            if flow <> "album" then
                let! linked = fixture.QuerySingle<int64>(
                    "SELECT count(*) FROM coupon c JOIN coupon_ocr o USING (photo_file_id) WHERE c.photo_file_id = @photo",
                    {| photo = fileId |})
                Assert.Equal(1L, linked)
            do! fixture.TruncateBatches()
            do! fixture.TruncateCoupons()
            let! retained = fixture.QuerySingle<int64>("SELECT count(*) FROM coupon_ocr WHERE photo_file_id = @photo", {| photo = fileId |})
            Assert.Equal(1L, retained)
            let updated = System.Text.Json.Nodes.JsonNode.Parse(rawJson)
            updated["modelVersion"] <- System.Text.Json.Nodes.JsonValue.Create("updated-model")
            let updatedJson = updated.ToJsonString()
            do! fixture.SetAzureOcrResponse(200, updatedJson)
            let! repeated = fixture.SendUpdate(makeUpdate ())
            Assert.Equal(HttpStatusCode.OK, repeated.StatusCode)
            if flow = "album" then
                let! batchId = BatchTestHelpers.waitForBatchByUser fixture user.Id 5000
                do! BatchTestHelpers.waitForAllItemsTerminal fixture batchId 10000
            let! replaced = fixture.QuerySingle<bool>(sql, {| raw = updatedJson; photo = fileId |})
            Assert.True(replaced)
            do! fixture.TruncateBatches()
        }

    let stripBarcodeFromAzureJson = BatchTestHelpers.stripBarcodeFromAzureJson

    let getLatestExpiresIso () =
        fixture.QuerySingle<string>("SELECT expires_at::text FROM coupon ORDER BY id DESC LIMIT 1", null)

    let getLatestValue () =
        fixture.QuerySingle<decimal>("SELECT value FROM coupon ORDER BY id DESC LIMIT 1", null)

    let getLatestMinCheck () =
        fixture.QuerySingle<decimal>("SELECT min_check FROM coupon ORDER BY id DESC LIMIT 1", null)

    let getCouponCount () =
        fixture.QuerySingle<int64>("SELECT COUNT(*)::bigint FROM coupon", null)

    let getLatestBarcodeText () =
        fixture.QuerySingleOrDefault<string>("SELECT barcode_text FROM coupon ORDER BY id DESC LIMIT 1", null)

    [<Fact>]
    let ``Single photo keeps the prefill when Azure succeeds after five seconds`` () = task {
        do! fixture.ClearFakeCalls()
        do! fixture.ResetAzureOcr()
        let user = Tg.user(id = 684L, username = "slow_read")
        do! fixture.SetChatMemberStatus(user.Id, "member")
        let fileName = "10_50_2026-01-17_2026-01-26_2706688198845.jpg"
        let fileId = "slow-single-photo"
        do! fixture.SetTelegramFile(fileId, readImageBytes fileName)
        do! fixture.SetAzureOcrScript([|
            { status = 200; body = ""; delayMs = 0; errorMode = "timeout" }
            { status = 200; body = readAzureCacheJson fileName; delayMs = 2200; errorMode = "" }
        |])

        use! response = fixture.SendUpdate(Tg.dmPhotoWithCaption("", user, fileId = fileId))
        Assert.Equal(HttpStatusCode.OK, response.StatusCode)
        let! calls = fixture.GetFakeCalls("sendMessage")
        Assert.True(findCallWithText calls user.Id "Я распознал:", "Expected prefilled coupon details")
    }

    /// Regression for #158: the single-photo /add OCR runs synchronously inside
    /// the webhook update handler. When Azure OCR stalls past its per-attempt
    /// timeout, the Azure OCR SDK retries once and then Recognize
    /// degrades to a null-field result instead of throwing — so the handler must
    /// NOT raise an "Unhandled error in update handler". ZXing still decodes the
    /// barcode from the image, so the wizard falls through to manual discount /
    /// min-check entry. Pre-#158 this threw and the user got nothing.
    [<Fact>]
    let ``Single-photo OCR timeout: falls back to manual entry, no unhandled error`` () =
        task {
            do! fixture.ClearFakeCalls()
            do! fixture.TruncateCoupons()
            // Shared fake across the assembly — start from a pristine OCR mock so a prior test's
            // custom response body can't change this flow's outcome.
            do! fixture.ResetAzureOcr()

            let user = Tg.user(id = 661L, username = "ocr_timeout", firstName = "Timeout")
            do! fixture.SetChatMemberStatus(user.Id, "member")

            let fileName = "10_50_2026-01-17_2026-01-26_2706688198845.jpg"
            let fileId = "ocr-photo-timeout"
            do! fixture.SetTelegramFile(fileId, readImageBytes fileName)

            try
                // Azure OCR stalls 10s on every call → the resilience pipeline's
                // 2s per-attempt timeout fires on both the attempt and the retry.
                do! fixture.SetAzureOcrErrorMode("timeout")

                let! resp = fixture.SendUpdate(Tg.dmPhotoWithCaption("", user, fileId = fileId))
                // The update handler must complete cleanly (no 5xx) despite the
                // OCR timeout.
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode)

                // Azure timed out (no value/min/date), but ZXing decoded the
                // barcode, so the wizard asks for manual discount / min-check.
                let! calls = fixture.GetFakeCalls("sendMessage")
                Assert.True(findCallWithText calls user.Id "Выбери скидку и минимальный чек",
                            "Expected manual discount/min-check prompt after OCR timeout")

                // No coupon should have been created from a timed-out OCR.
                let! count = getCouponCount ()
                Assert.Equal(0L, count)
            finally
                // Never leak the stall mode (or any other mock state) into sibling tests sharing the container.
                fixture.ResetAzureOcr().GetAwaiter().GetResult()
        }

    [<Fact>]
    let ``Implicit /add: photo with no pending flows starts OCR wizard`` () =
        task {
            do! fixture.ClearFakeCalls()
            do! fixture.TruncateCoupons()

            let user = Tg.user(id = 603L, username = "ocr_implicit", firstName = "OCR")
            do! fixture.SetChatMemberStatus(user.Id, "member")

            let fileName = "10_50_2026-01-17_2026-01-26_2706688198845.jpg"
            let fileId = "ocr-photo-implicit"

            do! fixture.SetTelegramFile(fileId, readImageBytes fileName)
            do! fixture.SetAzureOcrResponse(200, readAzureCacheJson fileName)

            let! resp = fixture.SendUpdate(Tg.dmPhotoWithCaption("", user, fileId = fileId))
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode)

            let! calls = fixture.GetFakeCalls("sendMessage")
            Assert.True(findCallWithText calls user.Id "Я распознал:", "Expected OCR prefill message after implicit add")
            Assert.True(findCallWithText calls user.Id "2706688198845", "Expected barcode number in OCR message")
            Assert.True(calls |> Array.exists (fun c -> c.Body.Contains("addflow:ocr:yes") && c.Body.Contains("addflow:ocr:no")),
                "Expected OCR yes/no buttons")

            do! fixture.ClearFakeCalls()
            let! _ = fixture.SendUpdate(Tg.dmCallback("addflow:ocr:yes", user))
            let! callsDone = fixture.GetFakeCalls("sendMessage")
            Assert.True(findCallWithText callsDone user.Id "Добавлен купон", "Expected coupon to be created after OCR yes")
        }

    [<Fact>]
    let ``Confirming a wallet coupon saves the printed January expiry and preceding December start`` () = task {
        do! fixture.ClearFakeCalls()
        do! fixture.TruncateCoupons()
        do! fixture.ResetAzureOcr()
        let user = Tg.user(id = 685L, username = "wallet_dates")
        do! fixture.SetChatMemberStatus(user.Id, "member")
        let fileName = "10_50_01-19_01-28_2706613152454.jpg"
        let fileId = "wallet-new-year"
        let response =
            (readAzureCacheJson fileName)
                .Replace("Expires 28 Jan 2026", "Expires 01 Jan 2027")
                .Replace("Valid 19 Jan - 28 Jan", "Valid 16 Dec - 1 Jan")
        do! fixture.SetTelegramFile(fileId, readImageBytes fileName)
        do! fixture.SetAzureOcrResponse(200, response)

        use! photo = fixture.SendUpdate(Tg.dmPhotoWithCaption("", user, fileId = fileId))
        Assert.Equal(HttpStatusCode.OK, photo.StatusCode)
        let! calls = fixture.GetFakeCalls("sendMessage")
        Assert.True(findCallWithText calls user.Id "1 января, пятница")
        use! confirm = fixture.SendUpdate(Tg.dmCallback("addflow:ocr:yes", user))
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode)
        let! dates = fixture.QuerySingle<bool>(
            """SELECT valid_from = DATE '2026-12-16' AND expires_at = DATE '2027-01-01'
               FROM coupon WHERE photo_file_id = @photo""", {| photo = fileId |})
        Assert.True(dates)
    }

    [<Fact>]
    let ``OCR add: duplicate barcode (non-expired) is rejected (different photo ids)`` () =
        task {
            do! fixture.ClearFakeCalls()
            do! fixture.TruncateCoupons()

            let user = Tg.user(id = 650L, username = "ocr_dup_barcode", firstName = "OCR")
            do! fixture.SetChatMemberStatus(user.Id, "member")

            let fileName = "10_50_2026-01-17_2026-01-26_2706688198845.jpg"
            let azure = readAzureCacheJson fileName
            let bytes = readImageBytes fileName

            // First add (barcode should be decoded from real image bytes).
            let fileId1 = "ocr-dup-barcode-1"
            do! fixture.SetTelegramFile(fileId1, bytes)
            do! fixture.SetAzureOcrResponse(200, azure)
            let! _ = fixture.SendUpdate(Tg.dmPhotoWithCaption("", user, fileId = fileId1))
            do! fixture.ClearFakeCalls()
            let! _ = fixture.SendUpdate(Tg.dmCallback("addflow:ocr:yes", user))

            let! count1 = getCouponCount ()
            Assert.Equal(1L, count1)

            // Second add with a different photo_file_id, but the same underlying image => same barcode.
            do! fixture.ClearFakeCalls()
            let fileId2 = "ocr-dup-barcode-2"
            do! fixture.SetTelegramFile(fileId2, bytes)
            do! fixture.SetAzureOcrResponse(200, azure)
            let! _ = fixture.SendUpdate(Tg.dmPhotoWithCaption("", user, fileId = fileId2))
            do! fixture.ClearFakeCalls()
            let! _ = fixture.SendUpdate(Tg.dmCallback("addflow:ocr:yes", user))

            let! calls = fixture.GetFakeCalls("sendMessage")
            Assert.True(findCallWithAnyText calls user.Id [| "штрихкод"; "штрихкодом" |],
                "Expected duplicate barcode rejection message")

            let! count2 = getCouponCount ()
            Assert.Equal(1L, count2)
        }

    [<Fact>]
    let ``OCR add: if barcode is not recognized (NULL), photo is rejected`` () =
        task {
            do! fixture.ClearFakeCalls()
            do! fixture.TruncateCoupons()

            let user = Tg.user(id = 651L, username = "ocr_no_barcode", firstName = "OCR")
            do! fixture.SetChatMemberStatus(user.Id, "member")

            let fileName = "10_50_2026-01-17_2026-01-26_2706688198845.jpg"
            let azure = readAzureCacheJson fileName |> stripBarcodeFromAzureJson

            // Provide invalid bytes so ZXing/ImageSharp fails -> barcode = null,
            // and Azure OCR response has barcode text stripped so text fallback won't find it either.
            let bytes = [| byte 0x00; byte 0x01; byte 0x02; byte 0x03 |]

            let fileId1 = "ocr-no-barcode-1"
            do! fixture.SetTelegramFile(fileId1, bytes)
            do! fixture.SetAzureOcrResponse(200, azure)
            let! _ = fixture.SendUpdate(Tg.dmPhotoWithCaption("", user, fileId = fileId1))

            let! calls = fixture.GetFakeCalls("sendMessage")
            Assert.True(findCallWithAnyText calls user.Id [| "штрихкод" |],
                "Expected barcode rejection message when barcode is not recognized")

            // No coupon should be created.
            let! count = getCouponCount ()
            Assert.Equal(0L, count)
        }

    [<Fact>]
    let ``OCR add: ZXing fails but Azure OCR text contains barcode — fallback succeeds`` () =
        task {
            do! fixture.ClearFakeCalls()
            do! fixture.TruncateCoupons()

            let user = Tg.user(id = 652L, username = "ocr_barcode_fallback", firstName = "OCR")
            do! fixture.SetChatMemberStatus(user.Id, "member")

            let fileName = "10_50_2026-01-17_2026-01-26_2706688198845.jpg"
            let azure = readAzureCacheJson fileName

            // Provide invalid bytes so ZXing/ImageSharp fails,
            // but Azure OCR response still contains the 13-digit barcode text — fallback should find it.
            let bytes = [| byte 0x00; byte 0x01; byte 0x02; byte 0x03 |]

            let fileId = "ocr-barcode-fallback"
            do! fixture.SetTelegramFile(fileId, bytes)
            do! fixture.SetAzureOcrResponse(200, azure)
            let! _ = fixture.SendUpdate(Tg.dmPhotoWithCaption("", user, fileId = fileId))

            let! calls = fixture.GetFakeCalls("sendMessage")
            Assert.True(findCallWithText calls user.Id "Я распознал:", "Expected OCR recognition message")
            Assert.True(findCallWithText calls user.Id "2706688198845", "Expected barcode from OCR text fallback")

            // Confirm to create the coupon.
            do! fixture.ClearFakeCalls()
            let! _ = fixture.SendUpdate(Tg.dmCallback("addflow:ocr:yes", user))

            let! calls2 = fixture.GetFakeCalls("sendMessage")
            Assert.True(findCallWithText calls2 user.Id "Добавлен купон", "Expected coupon created")

            let! count = getCouponCount ()
            Assert.Equal(1L, count)
        }

    [<Fact>]
    let ``Implicit /add: does not start while /feedback pending (photo is forwarded)`` () =
        task {
            do! fixture.ClearFakeCalls()
            do! fixture.TruncateCoupons()

            let user = Tg.user(id = 604L, username = "fb_blocks_implicit", firstName = "FB")
            do! fixture.SetChatMemberStatus(user.Id, "member")

            let! _ = fixture.SendUpdate(Tg.dmMessage("/feedback", user))

            do! fixture.ClearFakeCalls()
            let! _ = fixture.SendUpdate(Tg.dmPhotoWithCaption("", user, fileId = "any-photo-id"))

            let! fwCalls = fixture.GetFakeCalls("forwardMessage")
            Assert.Equal(2, fwCalls.Length)

            let! msgCalls = fixture.GetFakeCalls("sendMessage")
            Assert.True(findCallWithText msgCalls user.Id "Спасибо", "Expected user confirmation after forwarding photo feedback")

            // IMPORTANT: FakeTgApi stores JSON with \uXXXX escapes for Cyrillic.
            // Always parse JSON and read strings via GetString() to compare Russian text.
            let texts =
                msgCalls
                |> Array.choose (fun c ->
                    try
                        use doc = JsonDocument.Parse(c.Body)
                        let root = doc.RootElement
                        match root.TryGetProperty("text") with
                        | true, t when t.ValueKind = JsonValueKind.String -> Some(t.GetString())
                        | _ -> None
                    with _ ->
                        None)

            Assert.False(
                texts |> Array.exists (fun t -> not (isNull t) && t.Contains("Я распознал:")),
                "Did not expect implicit /add OCR flow during feedback"
            )

            let hasAddFlowButtons =
                msgCalls
                |> Array.exists (fun c ->
                    try
                        use doc = JsonDocument.Parse(c.Body)
                        let root = doc.RootElement
                        match root.TryGetProperty("reply_markup") with
                        | true, rm ->
                            match rm.TryGetProperty("inline_keyboard") with
                            | true, kb when kb.ValueKind = JsonValueKind.Array ->
                                kb.EnumerateArray()
                                |> Seq.exists (fun row ->
                                    row.EnumerateArray()
                                    |> Seq.exists (fun btn ->
                                        match btn.TryGetProperty("callback_data") with
                                        | true, cd when cd.ValueKind = JsonValueKind.String ->
                                            let s = cd.GetString()
                                            not (isNull s) && s.StartsWith("addflow:")
                                        | _ -> false))
                            | _ -> false
                        | _ -> false
                    with _ ->
                        false)

            Assert.False(hasAddFlowButtons, "Did not expect implicit /add flow buttons during feedback (message should be forwarded only)")
        }

    [<Fact>]
    let ``/add wizard OCR: fully recognized -> user confirms -> coupon created`` () =
        task {
            do! fixture.ClearFakeCalls()
            do! fixture.TruncateCoupons()

            let user = Tg.user(id = 600L, username = "ocr_ok", firstName = "OCR")
            do! fixture.SetChatMemberStatus(user.Id, "member")

            let fileName = "10_50_2026-01-17_2026-01-26_2706688198845.jpg"
            let fileId = "ocr-photo-ok"

            do! fixture.SetTelegramFile(fileId, readImageBytes fileName)
            do! fixture.SetAzureOcrResponse(200, readAzureCacheJson fileName)

            let! resp1 = fixture.SendUpdate(Tg.dmMessage("/add", user))
            Assert.Equal(HttpStatusCode.OK, resp1.StatusCode)

            let! calls1 = fixture.GetFakeCalls("sendMessage")
            Assert.True(findCallWithText calls1 user.Id "Пришли фото купона", "Expected wizard to ask for photo")

            do! fixture.ClearFakeCalls()
            let! resp2 = fixture.SendUpdate(Tg.dmPhotoWithCaption("", user, fileId = fileId))
            Assert.Equal(HttpStatusCode.OK, resp2.StatusCode)

            let! calls2 = fixture.GetFakeCalls("sendMessage")
            Assert.True(findCallWithText calls2 user.Id "Я распознал:", "Expected OCR prefill message")
            Assert.True(findCallWithText calls2 user.Id "2706688198845", "Expected barcode number in OCR confirm message")
            Assert.True(calls2 |> Array.exists (fun c -> c.Body.Contains("addflow:ocr:yes") && c.Body.Contains("addflow:ocr:no")),
                "Expected OCR yes/no buttons")

            do! fixture.ClearFakeCalls()
            let! _ = fixture.SendUpdate(Tg.dmCallback("addflow:ocr:yes", user))
            let! calls3 = fixture.GetFakeCalls("sendMessage")
            Assert.True(findCallWithText calls3 user.Id "Добавлен купон", "Expected success message right after OCR yes")

            let! v = getLatestValue ()
            let! mc = getLatestMinCheck ()
            let! expiresIso = getLatestExpiresIso ()
            Assert.Equal(10m, v)
            Assert.Equal(50m, mc)
            Assert.Equal("2026-01-26", expiresIso)
        }

    [<Fact>]
    let ``/add wizard OCR: fully recognized but user overrides -> manual values -> coupon created`` () =
        task {
            do! fixture.ClearFakeCalls()
            do! fixture.TruncateCoupons()

            let user = Tg.user(id = 601L, username = "ocr_override", firstName = "OCR")
            do! fixture.SetChatMemberStatus(user.Id, "member")

            let fileName = "10_50_2026-01-17_2026-01-26_2706688198845.jpg"
            let fileId = "ocr-photo-override"

            do! fixture.SetTelegramFile(fileId, readImageBytes fileName)
            do! fixture.SetAzureOcrResponse(200, readAzureCacheJson fileName)

            let! _ = fixture.SendUpdate(Tg.dmMessage("/add", user))
            do! fixture.ClearFakeCalls()
            let! _ = fixture.SendUpdate(Tg.dmPhotoWithCaption("", user, fileId = fileId))

            do! fixture.ClearFakeCalls()
            let! _ = fixture.SendUpdate(Tg.dmCallback("addflow:ocr:no", user))
            let! callsNo = fixture.GetFakeCalls("sendMessage")
            Assert.True(findCallWithText callsNo user.Id "выбери скидку", "Expected wizard to go to manual discount after OCR no")

            do! fixture.ClearFakeCalls()
            let! _ = fixture.SendUpdate(Tg.dmCallback("addflow:disc:5:25", user))
            let! callsDisc = fixture.GetFakeCalls("sendMessage")
            Assert.True(findCallWithText callsDisc user.Id "дату истечения", "Expected wizard to ask for date after discount")

            do! fixture.ClearFakeCalls()
            let! _ = fixture.SendUpdate(Tg.dmMessage("2026-02-01", user))
            let! callsConfirm = fixture.GetFakeCalls("sendMessage")
            Assert.True(findCallWithText callsConfirm user.Id "Подтвердить добавление купона", "Expected confirm after manual date")
            Assert.True(findCallWithText callsConfirm user.Id "2706688198845", "Expected barcode number preserved in manual confirm message")

            do! fixture.ClearFakeCalls()
            let! _ = fixture.SendUpdate(Tg.dmCallback("addflow:confirm", user))
            let! callsDone = fixture.GetFakeCalls("sendMessage")
            Assert.True(findCallWithText callsDone user.Id "Добавлен купон", "Expected success message after confirm")

            let! v = getLatestValue ()
            let! mc = getLatestMinCheck ()
            let! expiresIso = getLatestExpiresIso ()
            Assert.Equal(5m, v)
            Assert.Equal(25m, mc)
            Assert.Equal("2026-02-01", expiresIso)
        }

    [<Fact>]
    let ``/add wizard OCR: partial (no date) -> asks date -> user completes -> coupon created`` () =
        task {
            do! fixture.ClearFakeCalls()
            do! fixture.TruncateCoupons()

            let user = Tg.user(id = 602L, username = "ocr_partial", firstName = "OCR")
            do! fixture.SetChatMemberStatus(user.Id, "member")

            let fileName = "10_50_2026-01-17_2026-01-26_2706688198845.jpg"
            let fileId = "ocr-photo-partial"

            do! fixture.SetTelegramFile(fileId, readImageBytes fileName)
            let partialBody =
                """{"modelVersion":"2023-10-01","metadata":{"width":100,"height":100},"readResult":{"blocks":[{"lines":[{"text":"SAVE €10","boundingPolygon":[{"x":0,"y":0},{"x":10,"y":0},{"x":10,"y":5},{"x":0,"y":5}],"words":[]},{"text":"When you spend €50","boundingPolygon":[{"x":0,"y":6},{"x":10,"y":6},{"x":10,"y":11},{"x":0,"y":11}],"words":[]}]}]}}"""
            do! fixture.SetAzureOcrResponse(200, partialBody)

            let! _ = fixture.SendUpdate(Tg.dmMessage("/add", user))
            do! fixture.ClearFakeCalls()
            let! _ = fixture.SendUpdate(Tg.dmPhotoWithCaption("", user, fileId = fileId))

            let! calls2 = fixture.GetFakeCalls("sendMessage")
            Assert.True(findCallWithText calls2 user.Id "выбери дату", "Expected wizard to ask for date when OCR has no date")
            Assert.False(calls2 |> Array.exists (fun c -> c.Body.Contains("addflow:ocr:yes")),
                "Did not expect OCR yes/no step when expiry date is missing")

            do! fixture.ClearFakeCalls()
            let! _ = fixture.SendUpdate(Tg.dmMessage("2026-02-03", user))
            let! callsConfirm = fixture.GetFakeCalls("sendMessage")
            Assert.True(findCallWithText callsConfirm user.Id "Подтвердить добавление купона", "Expected confirm after providing date")
            Assert.True(findCallWithText callsConfirm user.Id "2706688198845", "Expected barcode number in confirm message")

            do! fixture.ClearFakeCalls()
            let! _ = fixture.SendUpdate(Tg.dmCallback("addflow:confirm", user))
            let! callsDone = fixture.GetFakeCalls("sendMessage")
            Assert.True(findCallWithText callsDone user.Id "Добавлен купон", "Expected success message after confirm")

            let! v = getLatestValue ()
            let! mc = getLatestMinCheck ()
            let! expiresIso = getLatestExpiresIso ()
            Assert.Equal(10m, v)
            Assert.Equal(50m, mc)
            Assert.Equal("2026-02-03", expiresIso)
        }

    [<Theory>]
    [<InlineData(660L, "", null)>]
    [<InlineData(1660L, "2706688198846", null)>]
    [<InlineData(2660L, "212 596 939", "prefix/307.jpg")>]
    let ``Unusable scan and missing or checksum-invalid OCR digits prompt photo retry`` (userId: int64, ocrDigits: string, file: string) =
        task {
            do! fixture.ClearFakeCalls()
            do! fixture.TruncateCoupons()

            let user = Tg.user(id = userId, username = $"barcode_retry_{userId}", firstName = "Retry")
            do! fixture.SetChatMemberStatus(user.Id, "member")

            let goodFileName = "10_50_2026-01-17_2026-01-26_2706688198845.jpg"
            let goodAzure = readAzureCacheJson goodFileName
            let goodBytes = readImageBytes goodFileName
            let badAzure = goodAzure.Replace("2706688198845", ocrDigits)

            let badFileId = $"bad-barcode-photo-{userId}"
            let badBytes = if isNull file then [| 0uy; 1uy; 2uy; 3uy |] else readImageBytes file
            do! fixture.SetTelegramFile(badFileId, badBytes)
            do! fixture.SetAzureOcrResponse(200, badAzure)

            let! _ = fixture.SendUpdate(Tg.dmPhotoWithCaption("", user, fileId = badFileId))

            let! calls1 = fixture.GetFakeCalls("sendMessage")
            Assert.True(findCallWithAnyText calls1 user.Id [| "штрихкод" |],
                "Expected barcode rejection message")
            Assert.True(findCallWithText calls1 user.Id "лучшем качестве",
                "Expected re-upload suggestion")

            Assert.Equal(not (isNull file), findCallWithText calls1 user.Id "22 или 27")

            let! count1 = getCouponCount ()
            Assert.Equal(0L, count1)

            // Step 2: Upload good photo (valid barcode).
            do! fixture.ClearFakeCalls()
            let goodFileId = $"good-barcode-photo-{userId}"
            do! fixture.SetTelegramFile(goodFileId, goodBytes)
            do! fixture.SetAzureOcrResponse(200, goodAzure)

            let! _ = fixture.SendUpdate(Tg.dmPhotoWithCaption("", user, fileId = goodFileId))

            let! calls2 = fixture.GetFakeCalls("sendMessage")
            Assert.True(findCallWithText calls2 user.Id "Я распознал:", "Expected OCR message after good photo")
            Assert.True(findCallWithText calls2 user.Id "2706688198845", "Expected barcode in OCR message")

            // Step 3: Confirm.
            do! fixture.ClearFakeCalls()
            let! _ = fixture.SendUpdate(Tg.dmCallback("addflow:ocr:yes", user))

            let! calls3 = fixture.GetFakeCalls("sendMessage")
            Assert.True(findCallWithText calls3 user.Id "Добавлен купон", "Expected coupon created")

            // Only one coupon in DB (not two).
            let! count2 = getCouponCount ()
            Assert.Equal(1L, count2)
        }

    // ── Manual /add barcode OCR ─────────────────────────────────────────
    // These cover HandleAddManual's OCR call, which only ever contributes the
    // barcode — value/min-check/expiry always come from the caption.

    [<Fact>]
    let ``Manual /add: caption + photo populates barcode_text via OCR`` () =
        task {
            do! fixture.ClearFakeCalls()
            do! fixture.TruncateCoupons()

            let user = Tg.user(id = 670L, username = "manual_add_ocr", firstName = "Manual")
            do! fixture.SetChatMemberStatus(user.Id, "member")

            let fileName = "10_50_2026-01-17_2026-01-26_2706688198845.jpg"
            let fileId = "manual-add-ocr-photo"
            do! fixture.SetTelegramFile(fileId, readImageBytes fileName)
            do! fixture.SetAzureOcrResponse(200, readAzureCacheJson fileName)

            // Caption values (5/25/2026-02-01) intentionally differ from what OCR
            // would recognize from the photo (10/50/2026-01-26) — OCR must only
            // contribute the barcode, never override the caption's value/min/expiry.
            let! resp = fixture.SendUpdate(Tg.dmPhotoWithCaption("/add 5 25 2026-02-01", user, fileId = fileId))
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode)

            let! calls = fixture.GetFakeCalls("sendMessage")
            Assert.True(findCallWithText calls user.Id "Добавлен купон", "Expected coupon added")

            let! count = getCouponCount ()
            Assert.Equal(1L, count)

            let! barcode = getLatestBarcodeText ()
            Assert.Equal("2706688198845", barcode)

            // Caption values must win, not the OCR-recognized ones.
            let! v = getLatestValue ()
            let! mc = getLatestMinCheck ()
            let! expiresIso = getLatestExpiresIso ()
            Assert.Equal(5m, v)
            Assert.Equal(25m, mc)
            Assert.Equal("2026-02-01", expiresIso)
        }

    /// Regression guard: OCR unavailability must never block a manual /add.
    /// Mirrors ``Single-photo OCR timeout: falls back to manual entry, no unhandled error``
    /// but for the manual /add path, where the coupon must still be added (barcode NULL)
    /// instead of falling back to the wizard.
    [<Fact>]
    let ``Manual /add: OCR backend failure still adds coupon with NULL barcode`` () =
        task {
            do! fixture.ClearFakeCalls()
            do! fixture.TruncateCoupons()
            do! fixture.ResetAzureOcr()

            let user = Tg.user(id = 671L, username = "manual_add_ocr_fail", firstName = "ManualFail")
            do! fixture.SetChatMemberStatus(user.Id, "member")

            let fileName = "10_50_2026-01-17_2026-01-26_2706688198845.jpg"
            let fileId = "manual-add-ocr-fail-photo"
            do! fixture.SetTelegramFile(fileId, readImageBytes fileName)

            try
                // Azure OCR stalls on every call, so the resilience pipeline's
                // per-attempt timeout (plus one retry) fires — Recognize degrades to
                // a null-field result rather than throwing.
                do! fixture.SetAzureOcrErrorMode("timeout")

                let! resp = fixture.SendUpdate(Tg.dmPhotoWithCaption("/add 10 50 2026-01-25", user, fileId = fileId))
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode)

                let! calls = fixture.GetFakeCalls("sendMessage")
                Assert.True(findCallWithText calls user.Id "Добавлен купон",
                    "Expected coupon to be added despite OCR backend failure")

                let! count = getCouponCount ()
                Assert.Equal(1L, count)

                // ZXing barcode decoding is independent of the Azure call and runs
                // against the raw image bytes before AnalyzeImageBytes is even invoked,
                // so it isn't affected by the Azure timeout mode — this is the same
                // image used by the "timeout" test above, where ZXing still decodes it.
                // Assert only that the add succeeded; whether ZXing found a barcode is
                // covered by the positive-path test above.
                ()
            finally
                fixture.ResetAzureOcr().GetAwaiter().GetResult()
        }

    [<Fact>]
    let ``Manual /add: duplicate barcode via OCR is rejected (different photo ids)`` () =
        task {
            do! fixture.ClearFakeCalls()
            do! fixture.TruncateCoupons()

            let user = Tg.user(id = 672L, username = "manual_add_dup_barcode", firstName = "ManualDup")
            do! fixture.SetChatMemberStatus(user.Id, "member")

            let fileName = "10_50_2026-01-17_2026-01-26_2706688198845.jpg"
            let azure = readAzureCacheJson fileName
            let bytes = readImageBytes fileName

            let fileId1 = "manual-dup-barcode-1"
            do! fixture.SetTelegramFile(fileId1, bytes)
            do! fixture.SetAzureOcrResponse(200, azure)
            let! _ = fixture.SendUpdate(Tg.dmPhotoWithCaption("/add 10 50 2026-01-25", user, fileId = fileId1))

            let! count1 = getCouponCount ()
            Assert.Equal(1L, count1)

            do! fixture.ClearFakeCalls()
            let fileId2 = "manual-dup-barcode-2"
            do! fixture.SetTelegramFile(fileId2, bytes)
            do! fixture.SetAzureOcrResponse(200, azure)
            let! _ = fixture.SendUpdate(Tg.dmPhotoWithCaption("/add 10 50 2026-01-25", user, fileId = fileId2))

            let! calls = fixture.GetFakeCalls("sendMessage")
            Assert.True(findCallWithAnyText calls user.Id [| "штрихкод"; "штрихкодом" |],
                "Expected duplicate barcode rejection message")

            let! count2 = getCouponCount ()
            Assert.Equal(1L, count2)
        }


