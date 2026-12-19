# Agent workflows

## Product

`product.yml` runs on Tuesdays and Fridays at 10:15 UTC or by manual dispatch.
The `product` role in `.github/bots.yml` selects VahterBanBot and CouponHubBot.

`scripts/gather/product.sh` gathers feedback, chat messages and metrics for each bot.
A failed required probe skips only that bot and records an evidence-pipeline issue.

The workflow checks for a summary on each orchestration issue.
The retry workflow retries a failed run once and the canary reports failures or stalls to PagerDuty.

## SRE

`_bot-deploy.yml` calls `_sre-agent.yml` on deployment or verification failure when SRE is enabled.
`sre-manual.yml` accepts the same incident context for manual investigations.

The caller supplies bot identity, the image, commit, run URL and optional incident issue.
The reusable workflow uploads the investigation report and restores Argo CD auto-sync during cleanup.
