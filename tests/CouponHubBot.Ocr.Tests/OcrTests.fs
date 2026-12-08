namespace CouponHubBot.Ocr.Tests

open System
open System.Globalization
open System.IO
open System.Net
open System.Net.Http
open System.Text
open System.Threading.Tasks
open Microsoft.Extensions.Logging
open Microsoft.Extensions.Options
open SixLabors.ImageSharp
open SixLabors.ImageSharp.PixelFormats
open SixLabors.ImageSharp.Processing
open Xunit

open CouponHubBot
open CouponHubBot.Services
open CouponHubBot.Utils
open BotInfra

module private XUnitLogging =
    type private NoopScope() =
        interface IDisposable with
            member _.Dispose() = ()

    type XUnitLogger<'T>(output: ITestOutputHelper, sink: ResizeArray<string>) =
        let category = typeof<'T>.FullName

        interface ILogger<'T>

        interface ILogger with
            member _.BeginScope<'TState>(_state: 'TState) = new NoopScope() :> IDisposable

            member _.IsEnabled(_logLevel: LogLevel) = true

            member _.Log<'TState>(logLevel: LogLevel, _eventId: EventId, state: 'TState, ex: exn, formatter: Func<'TState, exn, string>) =
                try
                    let msg =
                        if isNull formatter then
                            if isNull (box state) then "" else state.ToString()
                        else
                            formatter.Invoke(state, ex)

                    let exText =
                        if isNull ex then ""
                        else "\n" + ex.ToString()

                    let line = $"[{logLevel}] {category}: {msg}{exText}"
                    lock sink (fun () -> sink.Add(line))
                    output.WriteLine(line)
                with _ ->
                    // Never let logging break tests
                    ()

module private AzureCache =
    let private tryFindProjectRoot () =
        // Walk up from AppContext.BaseDirectory until we find the test project file.
        let mutable dir = DirectoryInfo(AppContext.BaseDirectory)
        let mutable found: DirectoryInfo option = None
        while not (isNull dir) && found.IsNone do
            let probe = Path.Combine(dir.FullName, "CouponHubBot.Ocr.Tests.fsproj")
            if File.Exists(probe) then
                found <- Some dir
            else
                dir <- dir.Parent
        found

    let getCacheDir () =
        // Prefer placing cache next to the test project (tracked in git).
        match tryFindProjectRoot () with
        | Some root -> Path.Combine(root.FullName, "AzureCache")
        | None ->
            // Fallback: put it under base directory (still works, but won't be in repo root).
            Path.Combine(AppContext.BaseDirectory, "AzureCache")

    let cachePathForImageFileName (cacheDir: string) (imageFileName: string) =
        let safeName = Path.GetFileName(imageFileName)
        Path.Combine(cacheDir, safeName + ".azure.json")

module private Replay =
    let content (json: string) =
        let stream =
            { new MemoryStream(Encoding.UTF8.GetBytes(json)) with
                override _.CanSeek = false }
        new StreamContent(stream)

type private ReplayHandler(json: string, ?initialPollRetryAfter: int) =
    inherit HttpMessageHandler()
    let mutable lastUri : Uri | null = null
    let mutable retryAfter = initialPollRetryAfter
    member _.LastUri = lastUri
    override _.SendAsync(request, _) =
        task {
            if request.Method = HttpMethod.Post then
                lastUri <- request.RequestUri
                let response = new HttpResponseMessage(HttpStatusCode.Accepted)
                response.Headers.Add("Operation-Location", Uri(lastUri, "/documentintelligence/documentModels/prebuilt-read/analyzeResults/00000000-0000-0000-0000-000000000001").AbsoluteUri)
                return response
            else
                let response = new HttpResponseMessage(HttpStatusCode.OK)
                match retryAfter with
                | Some seconds ->
                    retryAfter <- None
                    response.Headers.Add("Retry-After", string seconds)
                    response.Content <- Replay.content """{"status":"running"}"""
                | None ->
                    response.Content <- Replay.content json
                return response
        }

module private Parsing =
    // OCR test filenames may omit year (MM-dd). Make it deterministic by fixing "current year" to 2026.
    // This matches the repo's current test data and avoids dependence on real current time.
    let private fixedNowUtc = DateTime(2026, 1, 15, 0, 0, 0, DateTimeKind.Utc)

    let parseDecimalInvariant (s: string) =
        let s2 = s.Trim().Replace(',', '.')
        Decimal.Parse(s2, NumberStyles.Number, CultureInfo.InvariantCulture)

    let parseDate (s: string) =
        let raw = s.Trim()
        // Supported in filenames:
        // - yyyy-MM-dd (preferred)
        // - MM-dd (year inferred from current UTC year; screenshot-style)
        if raw.Length = 10 && raw[4] = '-' then
            DateTime.ParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None).Date
        else
            let md = DateTime.ParseExact(raw, [| "MM-dd"; "M-d" |], CultureInfo.InvariantCulture, DateTimeStyles.None)
            DateTime(fixedNowUtc.Year, md.Month, md.Day, 0, 0, 0, DateTimeKind.Utc).Date

    type Expected =
        { CouponValue: decimal
          MinCheck: decimal
          ValidFrom: DateTime
          ValidTo: DateTime
          Barcode: string }

    let parseExpectedFromFileName (fileNameNoExt: string) =
        // Format: [couponValue]_[minCheck]_[validFrom]_[validTo]_[barcode]
        let parts = fileNameNoExt.Split([| '_' |], StringSplitOptions.RemoveEmptyEntries)
        if parts.Length <> 5 then
            failwithf
                "Invalid OCR test filename '%s'. Expected 5 underscore-separated parts: value_minCheck_validFrom_validTo_barcode"
                fileNameNoExt

        { CouponValue = parseDecimalInvariant parts[0]
          MinCheck = parseDecimalInvariant parts[1]
          ValidFrom = parseDate parts[2]
          ValidTo = parseDate parts[3]
          Barcode = parts[4] }

type OcrTests(output: ITestOutputHelper) =

    let azureWithDeadline seconds (http: HttpClient) =
        let config =
            { OcrEnabled = true
              DeadlineSeconds = seconds
              OcrMaxFileSizeBytes = 1024L
              AzureOcrEndpoint = "https://example.cognitiveservices.azure.com"
              AzureOcrKey = "test-key" }
        let transport = new Azure.Core.Pipeline.HttpClientTransport(http)
        let logs = ResizeArray<string>()
        let logger = XUnitLogging.XUnitLogger<AzureBotOcr>(output, logs)
        let azure = AzureBotOcr(LiveOptions(config), logger, transport) :> IBotOcr
        azure, logs

    let buildCpuOnlyEngine () =
        let azure =
            { new IBotOcr with
                member _.AnalyzeImageBytes _ = task { return OcrResult.NoResult } }
        CouponOcrEngine(azure, Microsoft.Extensions.Logging.Abstractions.NullLogger<CouponOcrEngine>.Instance, TimeProvider.System)

    let buildEngine (imageFileName: string) =
        let logs = ResizeArray<string>()
        let endpoint = Environment.GetEnvironmentVariable("DOCUMENT_INTELLIGENCE_ENDPOINT")
        let key = Environment.GetEnvironmentVariable("DOCUMENT_INTELLIGENCE_KEY")
        let allowNetwork = (not (String.IsNullOrWhiteSpace endpoint) && not (String.IsNullOrWhiteSpace key))

        let effectiveEndpoint = if String.IsNullOrWhiteSpace endpoint then "https://example.com" else endpoint
        let effectiveKey = if String.IsNullOrWhiteSpace key then "cache-only" else key

        let cacheDir = AzureCache.getCacheDir ()
        let cachePath = AzureCache.cachePathForImageFileName cacheDir imageFileName
        let http, saveResponse =
            if File.Exists(cachePath) then
                new HttpClient(new ReplayHandler(File.ReadAllText(cachePath))), None
            elif allowNetwork then
                let save (json: string) = task {
                    Directory.CreateDirectory(cacheDir) |> ignore
                    do! File.WriteAllTextAsync(cachePath, json)
                }
                new HttpClient(), Some save
            else
                failwithf "Missing OCR fixture %s" cachePath

        let ocrOptions: IOptions<BotOcrConfig> =
            LiveOptions(
                // Keep OCR enabled so we always go through HttpClient (cache handler may short-circuit).
                { OcrEnabled = true
                  DeadlineSeconds = BotOcrConfig.DefaultDeadlineSeconds
                  OcrMaxFileSizeBytes = 50L * 1024L * 1024L
                  AzureOcrEndpoint = effectiveEndpoint
                  AzureOcrKey = effectiveKey })
        // Route the SDK through the cache-replay HttpClient via Azure.Core's transport seam.
        let transport = new Azure.Core.Pipeline.HttpClientTransport(http)
        let azure =
            AzureBotOcr(ocrOptions, XUnitLogging.XUnitLogger<AzureBotOcr>(output, logs), transport) :> IBotOcr

        // Freeze "now" to 2026 so year inference is stable.
        let timeProvider =
            BotInfra.Time.FixedTimeProvider(DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.Zero)) :> TimeProvider

        let engine: CouponOcrEngine =
            CouponOcrEngine(azure, XUnitLogging.XUnitLogger<CouponOcrEngine>(output, logs), timeProvider)
        engine, http, logs, saveResponse

    [<Theory>]
    [<InlineData("2054.jpg", "2707300564987")>]
    [<InlineData("1926.jpg", "2707333279407")>]
    member _.``Skipped guard runs yield the printed barcode without text OCR``(file: string, expected: string) =
        task {
            let path = Path.Combine(AppContext.BaseDirectory, "Images", "skipped-runs", file)
            let! result = (buildCpuOnlyEngine ()).Recognize(ReadOnlyMemory<byte>(File.ReadAllBytes(path)))
            Assert.Equal(expected, result.barcode)
        }

    [<Theory>]
    [<InlineData("1946.jpg", "2707334739757", "2707334739757")>]
    [<InlineData("1946.jpg", "2707334739758 2707334739757", "2707334739757")>]
    [<InlineData("307.jpg", "212 596 939", null)>]
    [<InlineData("307.jpg", "2707334739758", null)>]
    [<InlineData("307.jpg", "1234567890128", "1234567890128")>]
    member _.``Unexpected scan prefix uses checksum-valid printed digits``(file: string, text: string, expected: string) =
        task {
            let path = Path.Combine(AppContext.BaseDirectory, "Images", "prefix", file)
            let ocr =
                { new IBotOcr with
                    member _.AnalyzeImageBytes _ = task { return OcrResult.Completed { RawJson = "{}"; Text = text } } }
            let engine = CouponOcrEngine(ocr, Microsoft.Extensions.Logging.Abstractions.NullLogger<CouponOcrEngine>.Instance, TimeProvider.System)
            let! result = engine.Recognize(ReadOnlyMemory<byte>(File.ReadAllBytes(path)))
            Assert.Equal(expected, result.barcode)
        }

    [<Theory>]
    [<InlineData(65, "2796239259835")>]
    [<InlineData(2, "2796260259835")>]
    member _.``Middle guard repair requires corroborating scan rows``(halfHeight: int, expected: string) =
        task {
            let modules = ZXing.OneD.EAN13Writer().encode "2796239259835"
            use image = new Image<L8>(500, 220, L8(230uy))
            for y in 110 - halfHeight .. 110 + halfHeight do
                for x in 40 .. 419 do
                    let dark = modules[(x - 40) / 4] <> (x = 170 || x = 185)
                    image[x, y] <- L8(if dark then 25uy else 230uy)
            use stream = new MemoryStream()
            image.SaveAsJpeg(stream)
            let! result = (buildCpuOnlyEngine ()).Recognize(ReadOnlyMemory<byte>(stream.ToArray()))
            Assert.Equal(expected, result.barcode)
        }

    [<Theory>]
    [<InlineData(24, true, true)>]
    [<InlineData(52, true, true)>]
    [<InlineData(24, true, false)>]
    [<InlineData(24, false, true)>]
    member _.``Print streak repair requires a checksum error and corroborating print`` (firstModule: int, splitPrint: bool, checksumError: bool) =
        task {
            let value = "2700000000014"
            let modules = ZXing.OneD.EAN13Writer().encode value
            let other = ZXing.OneD.EAN13Writer().encode "2700000000021"
            let pitch = 8
            let left = 100
            let bar =
                [firstModule .. modules.Length - 3]
                |> List.find (fun i -> not modules[i - 1] && modules[i] && modules[i + 1])
            let streak = left + bar * pitch + 2
            use image = new Image<L8>(960, 540, L8(255uy))
            for y in 230 .. 330 do
                for x in left .. left + pitch * modules.Length - 1 do
                    let i = (x - left) / pitch
                    // A narrow band encodes the payload with a mismatching check digit.
                    let ink =
                        if checksumError && y < 245 then
                            if i >= 85 then other[i] else modules[i]
                        else modules[i] && (x < streak || x >= streak + pitch)
                    if ink then
                        image[x, y] <- L8(0uy)
            for top in [80; 130; 410] do
                for y in top .. top + 5 do
                    for x in streak - 24 .. streak + 24 do
                        if not splitPrint || x < streak || x >= streak + pitch then
                            image[x, y] <- L8(0uy)
            use stream = new MemoryStream()
            image.SaveAsPng(stream)
            let! result = (buildCpuOnlyEngine ()).Recognize(ReadOnlyMemory<byte>(stream.ToArray()))
            Assert.Equal(checksumError, CouponBarcodeReader.hasChecksumError(ReadOnlyMemory<byte>(stream.ToArray())))
            if splitPrint && checksumError then Assert.Equal(value, result.barcode)
            else Assert.Null result.barcode
        }

    [<Theory>]
    [<InlineData("5_25_2026-01-11_2026-01-17_2706653336241.jpg")>]
    [<InlineData("5_25_2026-01-20_2026-01-26_2706680353051.jpg")>]
    [<InlineData("5_25_2026-02-08_2026-02-14_2706726228947.jpg")>]
    [<InlineData("5_25_2026-04-05_2026-04-15_2706873139950.jpg")>]
    member _.``Barcode search handles difficult coupon images without failing``(fileName: string) =
        let bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Images", fileName))
        match CouponBarcodeReader.tryDecode(ReadOnlyMemory<byte>(bytes)) with
        | Some barcode ->
            let expected = Path.GetFileNameWithoutExtension(fileName).Split('_') |> Array.last
            Assert.Equal(expected, barcode)
        | None -> ()

    [<Theory>]
    [<InlineData(120, 80)>]
    [<InlineData(960, 1280)>]
    [<InlineData(1, 1)>]
    [<InlineData(3, 5)>]
    member _.``Barcode reader returns no result for a blank image``(width: int, height: int) =
        use image = new Image<L8>(width, height, L8(255uy))
        use stream = new MemoryStream()
        image.SaveAsPng(stream)
        Assert.Equal(None, CouponBarcodeReader.tryDecode(ReadOnlyMemory<byte>(stream.ToArray())))

    [<Theory>]
    [<InlineData(0)>]
    [<InlineData(90)>]
    [<InlineData(180)>]
    [<InlineData(270)>]
    member _.``Coupon barcode is recognized without OCR at any right angle``(angle: int) =
        task {
            let path = Path.Combine(AppContext.BaseDirectory, "Images", "10_50_01-04_01-13_2706602781191.jpg")
            use image = Image.Load<Rgba32>(path)
            image.Mutate(fun ctx -> %ctx.Rotate(float32 angle))
            use stream = new MemoryStream()
            image.SaveAsPng(stream)
            let! result = (buildCpuOnlyEngine ()).Recognize(ReadOnlyMemory<byte>(stream.ToArray()))
            Assert.Equal("2706602781191", result.barcode)
        }

    [<Theory>]
    [<InlineData(0)>]
    [<InlineData(180)>]
    member _.``Low contrast coupon is recognized without OCR upright or inverted``(angle: int) =
        task {
            let path = Path.Combine(AppContext.BaseDirectory, "Images", "5_25_2026-02-08_2026-02-14_2706726228947.jpg")
            use image = Image.Load<Rgba32>(path)
            image.Mutate(fun ctx -> %ctx.Rotate(float32 angle))
            use stream = new MemoryStream()
            image.SaveAsPng(stream)
            let! result = (buildCpuOnlyEngine ()).Recognize(ReadOnlyMemory<byte>(stream.ToArray()))
            Assert.Equal("2706726228947", result.barcode)
        }

    [<Fact>]
    member _.``Concurrent recognition keeps coupon barcodes separate``() =
        task {
            let files =
                [| "5_25_2026-02-08_2026-02-14_2706726228947.jpg"
                   "10_50_01-04_01-13_2706602781191.jpg" |]
            let engine = buildCpuOnlyEngine ()
            let inputs =
                files
                |> Array.map (fun file ->
                    let bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Images", file))
                    let expected = Path.GetFileNameWithoutExtension(file).Split('_') |> Array.last
                    bytes, expected)
            let jobs =
                Array.init 8 (fun i ->
                    Task.Run(Func<Task>(fun () ->
                        task {
                            let bytes, expected = inputs[i % inputs.Length]
                            let! result = engine.Recognize(ReadOnlyMemory<byte>(bytes))
                            Assert.Equal(expected, result.barcode)
                        } :> Task)))
            do! Task.WhenAll jobs
        }

    [<Theory>]
    [<InlineData("success")>]
    [<InlineData("empty")>]
    [<InlineData("failure")>]
    [<InlineData("canceled")>]
    [<InlineData("timeout")>]
    member _.``Recognition awaits pending OCR and preserves the local barcode``(outcome: string) =
        task {
            let bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Images", "5_25_2026-02-08_2026-02-14_2706726228947.jpg"))
            let completion = TaskCompletionSource<OcrResult>(TaskCreationOptions.RunContinuationsAsynchronously)
            let mutable requests = 0
            let azure =
                { new IBotOcr with
                    member _.AnalyzeImageBytes _ =
                        requests <- requests + 1
                        completion.Task }
            let time = BotInfra.Time.FixedTimeProvider(DateTimeOffset(2026, 2, 8, 0, 0, 0, TimeSpan.Zero))
            let engine = CouponOcrEngine(azure, Microsoft.Extensions.Logging.Abstractions.NullLogger<CouponOcrEngine>.Instance, time)
            let recognition = engine.Recognize(ReadOnlyMemory<byte>(bytes))
            Assert.Equal(1, requests)
            Assert.False(recognition.IsCompleted)

            match outcome with
            | "success" ->
                completion.SetResult(OcrResult.Completed
                    { RawJson = "{}"
                      Text = "€5 OFF €25\nValid 8 Feb - 14 Feb\n2706602781191" })
            | "empty" -> completion.SetResult(OcrResult.NoResult)
            | "timeout" -> completion.SetResult(OcrResult.TimedOut)
            | "failure" -> completion.SetException(InvalidOperationException("OCR unavailable"))
            | "canceled" -> completion.SetCanceled()
            | _ -> failwith "Unexpected OCR outcome"

            let! result = recognition
            Assert.Equal("2706726228947", result.barcode)
            let expectedFailure =
                match outcome with
                | "timeout" -> Some CouponOcrFailure.Timeout
                | "failure" | "canceled" -> Some CouponOcrFailure.Backend
                | _ -> None
            Assert.Equal(expectedFailure, result.failure)
            match outcome with
            | "success" ->
                Assert.Equal(Nullable 5m, result.couponValue)
                Assert.Equal(Nullable 25m, result.minCheck)
                Assert.Equal(Nullable(DateTime(2026, 2, 8)), result.validFrom)
                Assert.Equal(Nullable(DateTime(2026, 2, 14)), result.validTo)
            | _ ->
                Assert.False(result.couponValue.HasValue)
                Assert.False(result.minCheck.HasValue)
                Assert.False(result.validFrom.HasValue)
                Assert.False(result.validTo.HasValue)
        }

    [<Fact>]
    member _.``Immediate OCR failure preserves the local barcode``() =
        task {
            let bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Images", "5_25_2026-02-08_2026-02-14_2706726228947.jpg"))
            let azure =
                { new IBotOcr with
                    member _.AnalyzeImageBytes _ = raise (InvalidOperationException("OCR unavailable")) }
            let engine = CouponOcrEngine(azure, Microsoft.Extensions.Logging.Abstractions.NullLogger<CouponOcrEngine>.Instance, TimeProvider.System)
            let! result = engine.Recognize(ReadOnlyMemory<byte>(bytes))
            Assert.Equal("2706726228947", result.barcode)
            Assert.Equal(Some CouponOcrFailure.Backend, result.failure)
        }

    [<Theory>]
    [<InlineData(17)>]
    [<InlineData(33)>]
    [<InlineData(65)>]
    member _.``Patterned images do not invent a barcode``(width: int) =
        task {
            use image = new Image<Rgba32>(width, 49)
            image.ProcessPixelRows(fun pixels ->
                for y = 0 to pixels.Height - 1 do
                    let row = pixels.GetRowSpan y
                    for x = 0 to row.Length - 1 do
                        let value = if (x / 3 + y / 4) % 2 = 0 then 32uy else 224uy
                        row[x] <- Rgba32(value, value, value))
            use stream = new MemoryStream()
            image.SaveAsPng(stream)
            let! result = (buildCpuOnlyEngine ()).Recognize(ReadOnlyMemory<byte>(stream.ToArray()))
            Assert.Null(result.barcode)
        }

    [<Theory>]
    [<InlineData(1, 1)>]
    [<InlineData(120, 80)>]
    member _.``Blank image does not invent a barcode``(width: int, height: int) =
        task {
            use image = new Image<L8>(width, height, L8(255uy))
            use stream = new MemoryStream()
            image.SaveAsPng(stream)
            let! result = (buildCpuOnlyEngine ()).Recognize(ReadOnlyMemory<byte>(stream.ToArray()))
            Assert.Null(result.barcode)
        }

    [<Theory>]
    [<InlineData("10_50_01-04_01-13_2706602781191.jpg")>]
    [<InlineData("10_50_01-06_01-15_2706643333717.jpg")>]
    [<InlineData("10_50_01-12_01-21_2706513420233.jpg")>]
    [<InlineData("10_50_01-12_01-21_2706530490622.jpg")>]
    [<InlineData("10_50_01-14_01-23_2706658654210.jpg")>]
    [<InlineData("10_50_01-19_01-28_2706613152454.jpg")>]
    [<InlineData("10_50_01-21_01-30_2706616470579.jpg")>]
    [<InlineData("5_25_01-15_01-21_2706528422291.jpg")>]
    [<InlineData("5_25_01-15_01-21_2706666377231.jpg")>]
    [<InlineData("5_25_01-15_01-21_2706684806638.jpg")>]
    [<InlineData("5_25_2026-02-08_2026-02-14_2706726228947.jpg")>]
    [<InlineData("5_25_2026-04-05_2026-04-15_2706873139950.jpg")>]
    [<InlineData("10_50_2026-01-11_2026-01-20_2706678568818.jpg")>]
    [<InlineData("10_50_2026-01-17_2026-01-26_2706688198838.jpg")>]
    [<InlineData("10_50_2026-01-17_2026-01-26_2706688198845.jpg")>]
    [<InlineData("10_50_2026-01-17_2026-01-26_2706688198821.jpg")>]
    [<InlineData("10_50_2026-09-24_2026-10-03_2707322589159.jpg")>]
    [<InlineData("5_25_2026-09-07_2026-09-13_2707288849571.jpg")>]
    member _.``OCR engine recognizes coupon from file``(fileName: string) =
        task {
            let imagesDir = Path.Combine(AppContext.BaseDirectory, "Images")
            if not (Directory.Exists imagesDir) then
                failwithf "Images folder not found at '%s'. Place test images under tests/CouponHubBot.Ocr.Tests/Images/." imagesDir

            let path = Path.Combine(imagesDir, fileName)
            if not (File.Exists(path)) then
                failwithf "Image file not found: '%s' (looked in '%s')" fileName imagesDir

            let engine, http, logs, saveResponse = buildEngine fileName
            use _http = http

            let nameNoExt = Path.GetFileNameWithoutExtension(path)
            let expected = Parsing.parseExpectedFromFileName nameNoExt

            let bytes = File.ReadAllBytes(path)
            let! res = engine.Recognize(ReadOnlyMemory<byte>(bytes), ?saveResponse = saveResponse)

            // couponValue
            Assert.True(res.couponValue.HasValue, $"Expected couponValue from '{nameNoExt}'")
            Assert.Equal(expected.CouponValue, res.couponValue.Value)

            // minCheck
            Assert.True(res.minCheck.HasValue, $"Expected minCheck from '{nameNoExt}'")
            Assert.Equal(expected.MinCheck, res.minCheck.Value)

            // validFrom
            Assert.True(res.validFrom.HasValue, $"Expected validFrom from '{nameNoExt}'")
            Assert.Equal(expected.ValidFrom, res.validFrom.Value.Date)

            // validTo
            Assert.True(res.validTo.HasValue, $"Expected validTo from '{nameNoExt}'")
            Assert.Equal(expected.ValidTo, res.validTo.Value.Date)

            // barcode
            if String.IsNullOrWhiteSpace res.barcode then
                let dump = String.concat "\n" (Seq.toList logs)
                failwithf "Expected barcode from '%s'\n\nLogs:\n%s" nameNoExt dump
            Assert.Equal(expected.Barcode, res.barcode)
        }

    [<Theory>]
    [<InlineData("Coupon valid from 24/09/26 to 03/10", "2026-09-24", "2026-10-03")>]
    [<InlineData("upon valid from 07/09/26 to 13/09/2", "2026-09-07", "2026-09-13")>]
    [<InlineData("upon valid from 07/09/26 to 13/09/", "2026-09-07", "2026-09-13")>]
    [<InlineData("Coupon valid from 24/09/26 to 03/10/26", "2026-09-24", "2026-10-03")>]
    [<InlineData("Coupon valid from 24/09/26 to 03/10/26.", "2026-09-24", "2026-10-03")>]
    [<InlineData("Coupon valid from 24/09/26 to 03/10.", "2026-09-24", "2026-10-03")>]
    [<InlineData("Coupon valid from 24/09/2026 to 03/10/2026", "2026-09-24", "2026-10-03")>]
    [<InlineData("Coupon valid from 24.09.26 to 03.10", "2026-09-24", "2026-10-03")>]
    [<InlineData("Coupon valid from 24-09-26 to 03-10", "2026-09-24", "2026-10-03")>]
    [<InlineData("Coupon valid from 2026-09-24 to 2026-10-03", "2026-09-24", "2026-10-03")>]
    [<InlineData("Coupon valid from 01/10/26 to 03/10", "2026-10-01", "2026-10-03")>]
    [<InlineData("Coupon valid from 24/12/26 to 03/01", "2026-12-24", "2027-01-03")>]
    [<InlineData("Coupon valid from 24/12/26 to 03/01/27", "2026-12-24", "2027-01-03")>]
    [<InlineData("Coupon valid from\n24/09/26\nto\n03/10", "2026-09-24", "2026-10-03")>]
    [<InlineData("Valid 24 Sep - 3 Oct", "2030-09-24", "2030-10-03")>]
    member _.``Labelled validity range takes precedence over receipt return deadline``(range: string, startDate: string, endDate: string) =
        task {
            let azure =
                { new IBotOcr with
                    member _.AnalyzeImageBytes _ =
                        task {
                            return OcrResult.Completed
                                { RawJson = "{}"
                                  Text = $"Qualifying items can be returned up to\n21/10/26\nSAVE €10\nWhen you spend €50\n{range}" }
                        } }
            let time = BotInfra.Time.FixedTimeProvider(DateTimeOffset(2030, 1, 15, 0, 0, 0, TimeSpan.Zero))
            let engine = CouponOcrEngine(azure, Microsoft.Extensions.Logging.Abstractions.NullLogger<CouponOcrEngine>.Instance, time)
            use image = new Image<L8>(1, 1, L8(255uy))
            use stream = new MemoryStream()
            image.SaveAsPng(stream)
            let! result = engine.Recognize(ReadOnlyMemory<byte>(stream.ToArray()))
            Assert.Equal(Nullable(Parsing.parseDate startDate), result.validFrom)
            Assert.Equal(Nullable(Parsing.parseDate endDate), result.validTo)
            Assert.Equal(Nullable 10m, result.couponValue)
            Assert.Equal(Nullable 50m, result.minCheck)
        }

    [<Theory>]
    // Low-quality images: assert only fields that are reliable for this file.
    // Pass null for fields we intentionally do not assert.
    [<InlineData("5_25_2026-01-11_2026-01-17_2706653336241.jpg", "5", "25", "2026-01-11", null, null)>]
    [<InlineData("5_25_2026-01-20_2026-01-26_2706680353051.jpg", "5", "25", "2026-01-20", "2026-01-26", null)>]
    member _.``OCR engine recognizes coupon from low quality file``(
        fileName: string,
        expectedCouponValue: string,
        expectedMinCheck: string,
        expectedValidFrom: string,
        expectedValidTo: string,
        expectedBarcode: string
    ) =
        task {
            let imagesDir = Path.Combine(AppContext.BaseDirectory, "Images")
            if not (Directory.Exists imagesDir) then
                failwithf "Images folder not found at '%s'. Place test images under tests/CouponHubBot.Ocr.Tests/Images/." imagesDir

            let path = Path.Combine(imagesDir, fileName)
            if not (File.Exists(path)) then
                failwithf "Image file not found: '%s' (looked in '%s')" fileName imagesDir

            let engine, http, logs, saveResponse = buildEngine fileName
            use _http = http

            let bytes = File.ReadAllBytes(path)
            let! res = engine.Recognize(ReadOnlyMemory<byte>(bytes), ?saveResponse = saveResponse)

            let assertMoney (label: string) (expected: string) (actual: Nullable<decimal>) =
                let exp = Decimal.Parse(expected, NumberStyles.Number, CultureInfo.InvariantCulture)
                Assert.True(actual.HasValue, $"Expected {label} from '{fileName}'")
                Assert.Equal(exp, actual.Value)

            let assertDate (label: string) (expected: string) (actual: Nullable<DateTime>) =
                let exp = Parsing.parseDate expected
                Assert.True(actual.HasValue, $"Expected {label} from '{fileName}'")
                Assert.Equal(exp, actual.Value.Date)

            // couponValue + minCheck always asserted for low-quality list
            assertMoney "couponValue" expectedCouponValue res.couponValue
            assertMoney "minCheck" expectedMinCheck res.minCheck

            // validFrom/validTo: only if expected is provided (non-null)
            if not (isNull expectedValidFrom) then
                assertDate "validFrom" expectedValidFrom res.validFrom

            if not (isNull expectedValidTo) then
                assertDate "validTo" expectedValidTo res.validTo

            // barcode: only assert if expected is provided (non-null)
            if not (isNull expectedBarcode) then
                if String.IsNullOrWhiteSpace res.barcode then
                    let dump = String.concat "\n" (Seq.toList logs)
                    failwithf "Expected barcode from '%s'\n\nLogs:\n%s" fileName dump
                Assert.Equal(expectedBarcode, res.barcode)
        }

    [<Fact>]
    member _.``Full analyze-URL endpoint is normalized to the resource origin``() =
        task {
            let handler = new ReplayHandler("""{"status":"succeeded","analyzeResult":{"modelId":"prebuilt-read","content":"test content","pages":[]}}""")
            use http = new HttpClient(handler)
            let ocrOptions: IOptions<BotOcrConfig> =
                LiveOptions(
                    { OcrEnabled = true
                      DeadlineSeconds = BotOcrConfig.DefaultDeadlineSeconds
                      OcrMaxFileSizeBytes = 50L * 1024L * 1024L
                      // The exact shape prod had: full analyze URL with path + query.
                      AzureOcrEndpoint = "https://example.cognitiveservices.azure.com/computervision/imageanalysis:analyze?overload=stream&api-version=2024-02-01&features=read"
                      AzureOcrKey = "test-key" })
            let transport = new Azure.Core.Pipeline.HttpClientTransport(http)
            let azure =
                AzureBotOcr(ocrOptions, XUnitLogging.XUnitLogger<AzureBotOcr>(output, ResizeArray()), transport) :> IBotOcr

            let! result = azure.AnalyzeImageBytes(ReadOnlyMemory<byte>([| 1uy; 2uy; 3uy |]))

            match result with
            | OcrResult.Completed analysis -> Assert.Equal("test content", analysis.Text)
            | _ -> failwith "Expected completed OCR"
            match handler.LastUri with
            | null -> failwith "SDK made no request"
            | uri ->
                Assert.Equal("example.cognitiveservices.azure.com", uri.Host)
                Assert.Equal("/documentintelligence/documentModels/prebuilt-read:analyze", uri.AbsolutePath)
        }

    [<Fact>]
    member _.``Below-minimum image dimension is skipped gracefully, not logged as an error``() =
        task {
            let handler = { new HttpMessageHandler() with
                                member _.SendAsync(_req, _ct) =
                                    task {
                                        let body = """{"error":{"code":"InvalidRequest","message":"The image dimension is not allowed to be smaller than 50 and larger than 16000.","innererror":{"code":"InvalidContentDimensions","message":"The image dimension is not allowed to be smaller than 50 and larger than 16000."}}}"""
                                        let resp = new HttpResponseMessage(HttpStatusCode.BadRequest)
                                        resp.Content <- new StringContent(body, Encoding.UTF8, "application/json")
                                        return resp
                                    } }
            use http = new HttpClient(handler)
            let ocrOptions: IOptions<BotOcrConfig> =
                LiveOptions(
                    { OcrEnabled = true
                      DeadlineSeconds = BotOcrConfig.DefaultDeadlineSeconds
                      OcrMaxFileSizeBytes = 50L * 1024L * 1024L
                      AzureOcrEndpoint = "https://example.cognitiveservices.azure.com"
                      AzureOcrKey = "test-key" })
            let transport = new Azure.Core.Pipeline.HttpClientTransport(http)
            let logs = ResizeArray<string * LogLevel>()
            let logger =
                { new ILogger<AzureBotOcr> with
                    member _.BeginScope<'TState>(_state: 'TState) = { new IDisposable with member _.Dispose() = () }
                    member _.IsEnabled(_level: LogLevel) = true
                    member _.Log<'TState>(logLevel, _eventId, state: 'TState, ex: exn, formatter: Func<'TState, exn, string>) =
                        let msg = formatter.Invoke(state, ex)
                        logs.Add(msg, logLevel)
                        output.WriteLine($"[{logLevel}] {msg}") }
            let azure = AzureBotOcr(ocrOptions, logger, transport) :> IBotOcr

            let! result = azure.AnalyzeImageBytes(ReadOnlyMemory<byte>([| 1uy; 2uy; 3uy |]))

            Assert.Equal(OcrResult.NoResult, result)

            // The whole point of the fix: no Error-level noise for a foreseeable, expected condition.
            let errorLogs = logs |> Seq.filter (fun (_, lvl) -> lvl = LogLevel.Error) |> Seq.toList
            Assert.True(List.isEmpty errorLogs, $"Expected no Error-level logs, got: {errorLogs}")

            // But it must still be observable at a lower level.
            let skipLogs =
                logs
                |> Seq.filter (fun (msg, lvl) -> lvl <= LogLevel.Information && msg.Contains("skip", StringComparison.OrdinalIgnoreCase))
                |> Seq.toList
            Assert.False(List.isEmpty skipLogs, $"Expected a Debug/Information skip log, got: {logs |> Seq.toList}")
        }

    [<Theory>]
    [<InlineData(0, true)>]
    [<InlineData(30, false)>]
    member _.``Pending OCR completes if the retry interval fits within the deadline``(retryAfter: int, completes: bool) = task {
        let json = """{"status":"succeeded","analyzeResult":{"modelId":"prebuilt-read","content":"done","pages":[]}}"""
        use http = new HttpClient(new ReplayHandler(json, retryAfter))
        let azure, _ = azureWithDeadline 3 http
        let! result = azure.AnalyzeImageBytes(ReadOnlyMemory<byte>([| 1uy |])).WaitAsync(TimeSpan.FromSeconds 6.)
        if completes then
            Assert.Equal(OcrResult.Completed { Text = "done"; RawJson = json }, result)
        else
            Assert.Equal(OcrResult.TimedOut, result)
    }

    [<Theory>]
    [<InlineData(1, 1)>]
    [<InlineData(5, 2)>]
    [<InlineData(10, 2)>]
    member _.``Stalled OCR reports a timeout at the deadline or after exhausting retries``(seconds: int, expectedAttempts: int) = task {
        let mutable attempts = 0
        let handler =
            { new HttpMessageHandler() with
                member _.SendAsync(_, cancellation) = task {
                    attempts <- attempts + 1
                    do! Task.Delay(TimeSpan.FromSeconds 10., cancellation)
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                } }
        use http = new HttpClient(handler)
        let azure, logs = azureWithDeadline seconds http
        let! result = azure.AnalyzeImageBytes(ReadOnlyMemory<byte>([| 1uy |])).WaitAsync(TimeSpan.FromSeconds 12.)
        Assert.Equal(OcrResult.TimedOut, result)
        Assert.Equal(expectedAttempts, attempts)
        Assert.StartsWith("[Warning]", Assert.Single(logs))
    }
