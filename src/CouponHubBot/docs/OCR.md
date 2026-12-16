# OCR Pipeline

## Overview

`CouponOcrEngine` combines barcode scanning (ZXing) with Azure Vision Image Analysis Read to extract coupon data from photos.

CouponHubBot allows 10 seconds for the Azure read and any retry. A timeout preserves any locally decoded barcode and counts as `outcome="timeout"` in `couponhubbot_ocr_read_total` for single photos, captions and albums.

## Components

- **ZXingCpp** + ImageSharp — EAN-13 scanning on grayscale images, followed by horizontal crops
- **ZXing.Net** + ImageSharp bindings — fallback with rotation, contrast and resizing; luminance is shared across crops
- **VisionOcr** — both bots register this BotInfra implementation of `IBotOcr` at startup. One Image Analysis request returns the recognized lines.
- **DocumentIntelligenceOcr** — an alternative registration that submits to `prebuilt-read` and polls for completion using `DOCUMENT_INTELLIGENCE_ENDPOINT` and `DOCUMENT_INTELLIGENCE_KEY`.
- **CouponOcrEngine** — orchestrates both, returns `CouponOCR` record

After ordinary scans miss, an explicit EAN-13 checksum error from ZXing enables print-streak repair. The repair reconnects a split bar when multiple rows agree on one EAN-13 and two separate areas of surrounding print show the same gap. If the evidence is insufficient, the managed decoder retries at other image sizes.

A checksum-valid managed scan also triggers repair if its accepted row skips one black–white pair before the end guard. The repaired number must decode on that same row after filling one gap, with both guard positions preserved.

A managed scan that skips one or two pairs before the middle guard can recover from narrow breaks in bars or spaces. The corrected row must yield one number between the same guards, and at least four nearby rows must agree after single-pixel noise filtering.

When a managed scan disagrees with the printed digits, the same checksum-gated repair can confirm the printed value. The bot keeps the scan value if repair cannot confirm the digits.

ZXing reads starting with 22 or 27 are eligible for automatic acceptance. An unexpected scan prefix is logged and the bot falls back to the text OCR already running for the photo. The fallback accepts the first checksum-valid EAN-13 regardless of prefix. If it finds none, the bot asks for another photo. When the scan had an unexpected prefix, the retry message mentions the usual Dunnes prefixes.

Native library load or decode failures fall back to the managed decoder. The Linux native binaries require glibc 2.38 and libstdc++ with GLIBCXX_3.4.31; the Noble runtime image provides both.

## OCR Result

`CouponOCR` contains optional fields: `value`, `min_check`, `expires_at`, `barcode_text`. Any combination may be present. The result is **always a pre-fill suggestion** — the user confirms final values in the wizard.

For wallet screenshots, a validity range takes its end year from the range itself or from an `Expires` date with the same day and month.
A December–January range without a printed year starts this year when scanned in December and ends this year otherwise.

## Barcode images

The individual coupon menu’s «Сгенерировать баркод» button sends a lossless Dunnes-style coupon card with stored amounts and validity dates, a spending condition and an EAN-13 barcode with quiet zones and readable digits.
Generation checks the number’s format and checksum and decodes the image back to the same number; owner/holder access is required, while expiry and redemption status are not checked and an unknown start date is omitted.

## Caching (for tests)

`tests/CouponHubBot.Ocr.Tests/AzureCache/` stores the responses for each test image in separate `Vision` and `DocumentIntelligence` directories. These are git-tracked so tests can run without Azure API keys (cache-only mode).

## Configuration

Env vars:
- `OCR_ENABLED` — enable/disable OCR (default: false)
- `OCR_MAX_FILE_SIZE_BYTES` — max photo size for OCR processing
- `AZURE_OCR_ENDPOINT` — Azure Vision endpoint URL
- `AZURE_OCR_KEY` — Azure Vision API key
