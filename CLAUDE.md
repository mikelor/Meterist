# Claude Code Context: AI Vendor Spend Extraction Tool

## Project Goal

Build and maintain a .NET 11 C# application (Meterist) that programmatically
extracts spend data from four AI vendor platforms (Claude, Claude API Platform,
ChatGPT Enterprise, Gemini Enterprise), so spend tracking never depends on
manual console exports.

The application is built and in use: all four vendor adapters, the database,
reporting and scheduled extraction exist (see the Sprint 1 status item near the
end of this file, `README.md` and `docs/`). Treat this file as onboarding
context; the docs carry the detail and are more current for anything
vendor-technical.

## Background

The user is an IT/systems administrator who manages multiple AI vendor
platforms, and also administers AI vendor spend tracking for **multiple client
organizations** as part of a consulting practice. See `README.md` in this repo
for an overview of the tool and a map of the docs — read that first.

## Project Docs

As of 2026-07-21, a `docs/` folder holds the working design docs — read
these before making architectural decisions, since they carry more current
detail than this file for anything vendor-technical:

- [`docs/product-design-document.md`](docs/product-design-document.md) —
  problem statement, v1 scope, future features/backlog, open questions.
  Source of truth for what's in v1 vs. deferred.
- [`docs/architecture.md`](docs/architecture.md) — system shape, data model,
  multi-tenancy, vendor adapter pattern, and an explicit list of open
  architectural decisions (output target, credential storage, deployment
  model) with their current status.
- [`docs/vendor-integration-reference.md`](docs/vendor-integration-reference.md) —
  living technical reference for each vendor's API (endpoints, auth,
  granularity, overage/per-user feasibility matrix, per-tenant credential
  shapes), plus deferred future-vendor research (Microsoft Copilot family).
  Update that file, not this one, when a vendor API detail changes.
- [`docs/vnext-contract-model.md`](docs/vnext-contract-model.md) —
  design note for the vNext Design Sprint (#89): the seat and contract
  accrual model, four gaps sized against the code, and a ranked recommendation.
  Nothing in it is built.

## Confirmed Requirements

1. **Self-contained.** Extraction, storage, aggregation, projections and
   reporting all live in Meterist. Design accordingly: don't assume any
   external file or manual step stays in the loop.
2. **Multi-tenant.** The application must support multiple customer
   organizations, each with their own vendor accounts, credentials, and spend
   data. The user administers this across multiple clients as a consultant and
   wants cross-tenant cost-projection capability as a consulting deliverable.
   Design implications:
   - Tenant isolation for credentials and data
   - Per-tenant vendor configuration (a tenant may not use all four vendors,
     may have different seat counts/rates, different billing cycles, etc.)
   - Likely need for cross-tenant reporting/benchmarking for the consultant's
     own use (e.g., "how does Client A's per-seat spend compare to Client B's")
3. **Support Changing Pricing Models.** This space is moving fast — vendors
   have changed billing structures mid-year already during this project (e.g.,
   Claude Enterprise seat-based → usage-based transition; new Gemini SKUs like
   Agent Gateway and Memory Bank appearing mid-2026). Pricing/rate data for
   every vendor must be modeled as **versioned, updatable configuration**, not
   hardcoded constants. Assume today's pricing model for any vendor could
   change again during this project's lifetime.
4. **Interface: start CLI, evolve toward a dashboard.** Build the core
   extraction/aggregation logic as a reusable library or service layer, not
   tightly coupled to a CLI presentation, so a dashboard can be layered on
   later without a rewrite.
5. **Research spike — COMPLETE (2026-07-21).** All four vendors were
   re-verified against current official docs. Bottom line: **all four now
   have a real, documented API path** — no vendor requires browser automation
   (Playwright/CoWork-driven) as a primary extraction path for MVP. Details
   below are the verified findings, not hypotheses. Re-check periodically —
   three of the four APIs are labeled beta/recently-shipped (May–Jun 2026)
   and schemas may still shift.

## What we know about each vendor's data access (VERIFIED 2026-07-21)

Full per-vendor detail (exact endpoints, auth, schemas, rate cards, and the
overage/per-user feasibility matrix) now lives in
[`docs/vendor-integration-reference.md`](docs/vendor-integration-reference.md)
— read that before implementing any vendor adapter. Headline summary:

- **All four v1 vendors have a real, documented API** — no vendor requires
  browser automation (Playwright/CoWork-driven) as a primary extraction
  path. Three of the four APIs are beta/recently-shipped (May–Jun 2026);
  re-check the reference doc periodically for schema drift.
- **Claude Enterprise** (Analytics API) returns native per-user dollar cost.
  **ChatGPT Enterprise**: the **Daily Usage API** (per user, per day, credits)
  is the source of record since 2026-11; the `COSTS` compliance-log export
  (29-day retention) is a best-effort cross-check. In July `estimated_cost_usd`
  was not reliably present; as of 2026-11-19 it is populated on every credit
  line and matched the configured credit-to-USD rates exactly, so the
  configured rate is now only a fallback. **Gemini Enterprise** gives
  per-user activity (via a log sink, not yet set up) but not per-user dollars
  (would be a derived estimate). **Claude API Platform** attributes usage
  per person only where personal or service-account keys are used (since
  2026-08-27); legacy workspace keys attribute only to the key. **Both Claude
  endpoints Meterist uses were reclassified "legacy but still supported" on
  2026-10-29** (no sunset date); a newer analytics API with per-user requests
  and cost exists. See the November 2026 update at the top of the vendor
  reference.
- **Overage is not uniformly available**: Claude Enterprise only has an
  overage concept if the tenant has "usage credits" enabled; ChatGPT
  Enterprise's credit-pool size/overage rate remain console/contract-only
  even with the new API; Claude API Platform has no overage concept (pure
  usage pricing); Gemini Enterprise's is available at the aggregate SKU
  level via BigQuery.
- **Microsoft Copilot family** (GitHub Copilot, M365 Copilot, Copilot
  Studio, Security Copilot) was researched 2026-07-21 and **explicitly
  deferred from v1 scope** at the user's decision — GitHub Copilot has a
  clean GA dollar-denominated API if this is revisited later; findings are
  retained in the reference doc, not acted on now.

## Target Data Model

Full data model (`DailySpendRecord`, `VendorRateConfig`, and the future
`UserSpendRecord`) plus the vendor adapter pattern now live in
[`docs/architecture.md`](docs/architecture.md) — that is the source of
truth going forward. Key point carried over: **overage semantics vary by
vendor/plan and the model must represent that explicitly** (e.g. `SeatFee`
is legitimately `0` for Claude API Platform always — it's pure usage-based
with no seat concept, so the entire daily spend lands in `UsageOrOverage`
instead — and `UsageOrOverage` itself is `0` for Claude Enterprise whenever
"usage credits" isn't enabled for that tenant/vendor pairing) — that's
expected behavior, not a data gap to investigate.

## Constraints & Unknowns — resolve these before/during build

1. **Output target — DECIDED 2026-07-21.** Database + reporting layer,
   SQLite for v1 (one file, `TenantId`-scoped tables), migrating to a
   server-based RDBMS once hosted (specific engine intentionally left
   open) — see `docs/architecture.md` §7. No longer blocking implementation.
2. **Credential storage — DECIDED 2026-07-21, and multi-tenant.** Confirmed
   credential types needed per tenant: a Claude Enterprise **Analytics API
   key**, a Claude API Platform **Admin API key**, an OpenAI **workspace
   Admin key**, and a Google Cloud **service account** (JSON key or
   workload identity) — four distinct shapes per tenant, not one. v1 uses
   DPAPI-encrypted local files per tenant behind an `ISecretStore`
   interface; the future cloud secrets manager (post-hosting) is
   intentionally left open, not pre-committed to Azure Key Vault — see
   `docs/architecture.md` §6. No longer blocking implementation.
3. **ChatGPT Enterprise Cost API schema spiked 2026-07-22 against the real
   OpenAI Programmatic Admin Platform reference** (login-gated then; a public
   OpenAPI spec has existed since at least 2026-11-18). Full
   shape now in `docs/vendor-integration-reference.md`: it's a `COSTS` event
   type inside the Compliance Logs Platform (JSONL file export via
   org-scoped `/compliance/organizations/{organization_id}/logs`), hourly +
   per-user grain, with a vendor-computed `estimated_cost_usd` per SKU line
   that may substantially close the overage-dollar gap (though it's an
   estimate at current rates, not an authoritative invoice figure). **Verified against live
   pulls** for two tenants since then. Credit pool size / true
   contracted overage rate remain contract/console-only regardless.
4. **Pricing data changes over time and per tenant.** Any hardcoded rate table
   will go stale and won't generalize across clients. Design for updatability
   and per-tenant overrides from the start — this is a first-class requirement,
   not an afterthought. This now also applies to **API response schemas**
   (three of the four vendor APIs are beta/recently-shipped as of Jul 2026)
   — don't assume today's field names are permanent either.
5. **Deployment model, scheduling, observability, and testing strategy are
   now decided (2026-07-21)** — see `docs/architecture.md` §§9–11: local
   deployment for v1, staged .NET Aspire adoption (ServiceDefaults/OpenTelemetry
   now, full AppHost deferred to the dashboard/worker phase), and a
   mocking environment split by vendor shape (WireMock.Net for HTTP vendors,
   an in-memory fake for Gemini/BigQuery). Client-facing auth direction also
   set (Entra ID + Microsoft.Identity.Web over Duende) for the future
   client-login phase — see `docs/architecture.md` §12.
6. **Microsoft Copilot family was researched and explicitly deferred from v1**
   (2026-07-21) — do not add it speculatively; revisit only if a real paid
   GitHub Copilot or M365 Copilot seat is confirmed in use for a tenant. See
   `docs/vendor-integration-reference.md`'s "Deferred / Future Vendor
   Candidates" section.

## Suggested First Steps for This Claude Code Session

1. ~~Run the research spike~~ — **done 2026-07-21**, see
   `docs/vendor-integration-reference.md`.
2. ~~Draft Product Design Document and Architecture Document~~ — **done
   2026-07-21**, see `docs/`. Use these (not this file) as the working
   source of truth for scope and system design going forward; keep this
   file as onboarding/session context only.
3. ~~Confirm the output target and credential-storage approach~~ — **decided
   2026-07-21**, see `docs/architecture.md` §§6–7.
4. ~~Design the multi-tenant data model and the pricing-config abstraction~~
   — **done**, see `docs/architecture.md` §§3, 5, 8.
5. ~~Prioritize Gemini Enterprise via BigQuery export first for a working
   end-to-end proof of concept~~ — **done**, built and verified live against
   the zelleri tenant (2026-07-22).
6. ~~Spike the ChatGPT Enterprise Cost API's actual schema~~ — **done
   2026-07-22**, against both the real OpenAPI spec and a live zelleri pull;
   see `docs/vendor-integration-reference.md`. **Adapter built** the same
   day: the `COSTS` compliance-log export has no seat line and no reliable
   dollar figure, which made this the first real consumer of
   `IVendorRateConfigRepository` (now wired up, see `docs/architecture.md`
   §8) and the `rates set`/`rates list` CLI commands.
6a. ~~Build Claude API Platform~~ — **done 2026-07-22**, against the real
   public Admin API reference (`platform.claude.com/docs/en/api/usage-cost-api`)
   — no admin-console spelunking needed, unlike ChatGPT. The simplest of the
   four adapters: `cost_report` returns real dollar cost directly, so it
   never touches `IVendorRateConfigRepository` at all — `SeatFee` is always
   `0`, the whole daily total is `UsageOrOverage`. One non-obvious bug found
   via a failing WireMock test rather than docs: `DateOnly.TryParse` rejects
   the API's full ISO-datetime timestamps outright — fixed by parsing as
   `DateTime` first.
6b. ~~Build Claude Enterprise~~ — **done 2026-07-22**, against the real
   public Analytics API reference (`platform.claude.com/docs/en/api/admin/analytics`)
   — a *different* key type from Claude API Platform's Admin key (Analytics
   API key, created only by the org's primary owner). Needed the seat-fee
   mechanism ChatGPT already used, which prompted extracting shared
   `VendorRateConfigExtensions.FindRateForDay`/`ProrateSeatFee` helpers
   (`Meterist.Core.Models`) instead of duplicating that logic a second time.
   Also introduced a new constraint none of the other three adapters had: a
   hard 31-day span cap per query (`user_cost_report`'s `ending_at`), requiring
   an outer loop chunking the requested period into windows, on top of the
   usual `has_more`/`next_page` pagination inside each window. Applied the
   cents→dollars and `DateOnly.TryParse`-rejects-full-timestamps fixes from
   the start this time, having already hit both while building Claude API
   Platform. **All four v1 vendors are now implemented** — this closes out
   the vendor-adapter scope from the original research spike; remaining work
   is the backlog in `docs/product-design-document.md` §7 (dashboard,
   cross-tenant benchmarking, ChatGPT credit-pool tracking, etc.) and any
   future vendor.
7. ~~Decide deployment model and scheduling approach~~ — **decided
   2026-07-21**, see `docs/architecture.md` §9.
8. Revisit CLI vs. dashboard sequencing once the core library/service layer
   is in place — the interface should be a thin layer on top, not something
   the core logic depends on.
9. ~~Reconcile the reporting against an independent reference~~ — **done
   2026-08-05**: built weekly-spend and annual-projection reporting sections,
   then compared them line-by-line against an independent reference
   calculation. That exposed gaps in Meterist itself: every
   reconciliation-report number was hand-computed from ad-hoc SQL scripts and
   manually edited into HTML, the same category of risk (manual arithmetic,
   human transcription) this project exists to remove from the vendor side.
   Reprioritized
   `docs/product-design-document.md` §7 accordingly — leading items now:
   anomalous-period flagging (a stored reason code for "don't trend this
   week," e.g. retention-clamped or credit-grant-affected), a ChatGPT
   credit-grant manual config (unconfirmed day/amount estimates recorded in
   `docs/vendor-integration-reference.md`'s ChatGPT Enterprise section),
   automated report generation, the already-planned `meterist audit`
   command (now scoped to optionally diff against an exported CSV baseline
   too), seat-count drift detection, and CLI support for backdating rates.
10. ~~CLI support for backdating rates~~ — **done 2026-08-06**. The backlog
    item's premise didn't hold up on inspection: `rates set` already had an
    `--effective-to` flag, so a single command could already insert a
    historical rate next to an existing later one without the manual
    `sqlite3 DELETE` + chronologically-ordered re-insertion this session had
    used. The real gaps were (1) having to hand-compute the boundary date,
    and (2) no validation at all against overlapping rate windows (the
    schema's index is intentionally non-unique, so nothing else catches a
    bad boundary). Added `IVendorRateConfigRepository.FindNextEffectiveFromAsync`
    (auto-caps a backdated rate's `EffectiveTo` to the day before whatever
    already exists in that scope, printing a confirmation message the same
    way the existing renewal auto-close does) and `FindOverlappingRatesAsync`
    (a general guard, run after `CloseOpenEndedRateAsync`, that rejects any
    `rates set` whose resolved date range collides with an existing row —
    not just backfills). See `docs/architecture.md` §8 and
    `docs/user-guide.md`'s rate-configuration section for the resulting
    behavior.
11. ~~Fix: ChatGPT extractor overwrites aged-out days with `$0`~~ — **done
    2026-08-21**, same day it was found. OpenAI's `COSTS` export retains 29
    days *from whenever extraction runs*, not from the requested `--from`
    date; since `ExtractAllThroughToday.ps1` always re-pulls from a fixed
    `2026-07-01` and extraction upserted by day, a day that aged past 29
    days old got overwritten with `$0` on every subsequent run, even though
    it was correctly captured before. One pull erased ~$2,374 of real usage
    across both tenants before it was caught by manually diffing the report
    against the prior pull. **Fix:** `IChatGptCostLogRepository.QueryCostRowsAsync`
    now returns a `ChatGptCostQueryResult` carrying the actual
    `EffectiveStart` the query used (already computed for the clamp
    warning, previously discarded) alongside the rows;
    `ChatGptEnterpriseSpendExtractor` gap-fills only from that date
    forward, so a day older than it never gets a key in `RecordsByDate` at
    all and never reaches the upsert. Verified live against zelleri: days
    right at the retention boundary that still held real usage survived a
    re-extraction unchanged. Note this only stops *further* damage — days
    already overwritten before this fix don't get resurrected; see
    `docs/vendor-integration-reference.md`'s ChatGPT Enterprise section.
12. **✅ Mitigated 2026-11-21, not reproducible (found 2026-08-22, issue #64):** while live-verifying
    item 11's fix, discovered that a day being extracted **for the first
    time** may not actually get persisted, even though `extract` reports
    `Succeeded` with the correct record count. Reproduced 3 times for
    zelleri/ChatGPT Enterprise across different `--to` dates — each time
    the newest, never-before-seen trailing day(s) were simply absent from
    both `DailySpendRecords` and `RawDailyExtractionRecords` afterward,
    while every already-existing day updated normally. Ruled out: the day
    being incomplete/in-progress, anything specific to it being
    `period.End`, and a stale process holding a file lock (inspected all 7
    `dotnet` processes running on the machine via full command lines —
    none were connected to this database). Not yet tested against any
    other tenant or vendor. **Until root-caused, don't trust `extract`'s
    success message as proof a new day's data was actually saved** — always
    spot-check via `sqlite3` after extracting a genuinely new date range.
    See `docs/product-design-document.md` §7 (now marked mitigated). Not
    fixed — recommend a dedicated debugging session (ideally with a
    debugger attached) rather than more live `extract` runs against real
    tenant data, since each attempt risks another accidental write.
    **Update 2026-08-29:** re-tested via a normal `ExtractAllThroughToday.ps1`
    run (not a rapid debugging loop) — four consecutive brand-new days
    (Aug 26–29) persisted correctly across all 8 tenant/vendor
    combinations. This specific failure did not recur, but one clean run
    doesn't close it: still unresolved, still worth a dedicated debugging
    session before trusting `extract`'s success message unconditionally.
    **Update 2026-11:** later runs, including the November catch-up of both
    tenants across all vendors, persisted new days correctly, and `audit
    coverage` now flags any seat-priced day that is missing. Still not
    root-caused at that point.
    **Update 2026-11-21 (issue #64):** investigated against a throwaway database *file* (never the live one). The real
    extraction service over the real EF repositories, read back through a separate raw-SQL connection, persists new
    trailing days in every case tried: a window widened by several days, one new day per run for a week (as the scheduled
    run does), two vendors sharing one context, two tenants on one vendor, ChatGPT's never-lower mode on and off, and
    another connection holding the file open. No path in the current code can report success without storing. The
    August upsert code has since changed a lot, so this cannot prove what happened then. **Most likely cause (unproven):**
    the August checks were `sqlite3` reads made through a sandboxed tool, which can return a stale view of the live
    database file (documented in `docs/client-report-generation.md`), and later runs checked normally persisted fine.
    **Change:** after every real (non-dry-run) write, extraction now reads back every daily record and raw day it wrote
    and **fails the vendor, naming the dates, if any is missing**, so the success message now means the days were
    read back. It runs inside the extracting process, so it proves the write landed in the database that process uses,
    not what some other tool can see. Keep `audit coverage` as the independent check.
13. **✅ Resolved 2026-11 (found 2026-08-29):** while re-verifying item 11's
    fix stayed solid, found a subtler, related problem it doesn't cover.
    A ChatGPT week still nominally *inside* the 29-day retention window
    (not yet clamped away entirely) can lose usage across successive
    pulls — monotonically, never gaining it back. zelleri's Jul 22–28 week
    read $337.43 → $325.35 → $319.97 usage across three pulls (2026-08-05,
    -20, -29), the last two both taken with item 11's fix already deployed
    and active. Consistent with OpenAI trimming a day's rows before the
    full 29 days are up (event/file-level retention, not a clean day
    cutoff) — not with the fix failing; the fix only guards against a day
    *fully* outside the window, not one still nominally inside it
    returning fewer real rows on a later pull. See the dated addendum in
    `docs/vendor-integration-reference.md` and the new row in
    `docs/product-design-document.md` §7. Current mitigation (in the
    reconciliation report, not in code yet): always use the *earliest*
    captured figure per ChatGPT week, since these figures only ever shrink
    pull-over-pull. Possible real fix: never let a re-pull replace an
    existing day's `UsageOrOverage` with a lower value.
    **Resolution (2026-11):** the never-lower rule was implemented (with a
    0.005 noise tolerance, so sub-cent float noise isn't reported), and the
    ChatGPT Daily Usage API replaced `COSTS` as the source of record, so
    erosion of in-window days no longer reaches the stored figures. See
    `docs/vendor-integration-reference.md`.
14. **Sprint 1 status (2026-11-20).** Work is tracked in GitHub issues #5–#39
    (milestones Sprint 1–4); the plan and rationale are in the research
    report kept locally under `reports/` (untracked, contains client data,
    never commit it). Done: .NET 11 and central package management; ChatGPT
    Daily Usage client and adapter with a `Source` column, change-reporting
    upserts and `extract --dry-run`; the report's ChatGPT first-week fix and
    source footnote; `audit coverage`; `extract --configured-only`, a
    non-zero exit code when a vendor fails, and the scheduled daily run
    (`scripts/RunScheduledExtraction.ps1`,
    `scripts/Register-DailyExtractionTask.ps1`). **Sprints 1 and 2 are
    complete and every issue in them is closed**: the ChatGPT Daily Usage API as source of record, the coverage
    check and scheduled extraction, per-user usage storage and query for ChatGPT and Claude Enterprise, the Claude
    migration to `/analytics/cost` (with a legacy fallback setting), the decision that tax and support are never
    counted, and the per-kind Gemini breakdown that also records them as non-usage rows. Findings are in
    `docs/vendor-integration-reference.md`. **Sprint 3 is under way:** the Claude Enterprise roster (#30) and
    the scheduled roster snapshots (#67) and the ChatGPT roster (#28) are merged, and Claude Enterprise active users and
    seat counts (#22, `ActivitySummaryRecords`) are merged, and the Claude spend-limit snapshots (#26, `SpendLimitRecords`,
    `limits snapshot`/`limits show`) and the ChatGPT spend controls (#29) are merged; seat drift and idle seats (#31, `audit seats`) are merged; the report's per-user and active-user sections (#32) and the partial-week projection rule (#69) are merged; the scheduled spend-limit snapshots (#83, `limits snapshot-all`, exit bit 8) are merged; Claude per-person activity (#23, `UserActivityRecords`, `users activity`) is merged; idle seats dated from that activity (#91) are merged; Claude API Platform on the new analytics API with per-actor attribution (#25) is merged; the report-to-report diff (#85) is merged; the Gemini licence roster (#37) is merged and has been read live on two tenants (2026-12-19; it needs a custom IAM role, created by `scripts/Grant-GeminiRosterPermission.ps1` or `scripts/grant-gemini-roster-permission.sh`, see the user guide); the ChatGPT COSTS cross-check speed-up (#70) and the assumptions checking guide (#72) are merged; Claude Enterprise per-person rows are replaced, not merged, for the days the report is known to be complete and fresh (Anthropic's 2026-12-22 restatement; `RawVendorSpendData.CoveredDays`, `IUserDailyUsageRepository.ReplaceDaysAsync`; every other vendor, Claude API Platform included, keeps the plain upsert), and the Claude Enterprise cost clients report where a pull really started so days before the API's limit are no longer stored as empty days, and a day with a cost row that cannot be read is treated as unknown (nothing written for it, reported as `HELD BACK`, `extract` exit code 2, scheduled-run code 16; the options and reasoning are in `docs/architecture.md` section 5.5); the decision on anomalous-period flagging and the ChatGPT credit-grant config (#84: neither is built for now, see `docs/product-design-document.md` section 7) is merged; the vNext contract-model design note (#89, `docs/vnext-contract-model.md`) is merged, and its first build, the seat projection from the contract in force (#101), is merged (#89 stays open for the unbuilt gaps); the empty-week projection fix (#104), the report's `--period week|month|quarter|year` grouping (#108) and the report restructure that separates committed seat charges from variable usage (#111: a "Committed charges and contract terms" section, a Committed row in the period tables, committed and variable projections) are merged; the per-vendor seat rows in the period tables (one "seats" row per vendor with a seat charge above a Total committed row; PR #118, no issue) are merged; the Gemini model-selection evaluation epic (#120, for test tenants only: per-turn prompt, model and trace capture from the Gemini Enterprise user-activity log and Cloud Trace, `turns pull|label|list|export|report|purge`, an opt-in "Model usage" report section, prompt text stored only when the tenant credential's `PromptCapture` is on; see `docs/vendor-integration-reference.md` and `docs/user-guide.md`) is built and merged but has not been run against a live project: #131 (a read-only spike on the audit-log fields), #132 (optional BigQuery sink) and #133 (re-evaluate reading the gen_ai log) stay open. Planned next, none started: `rates update`/`rates delete` (#110, vNext Design Sprint), contract term start and end on the rate data (#113), an invoice audit that compares vendor invoices with stored spend and rates (#114), an `invoices download` command that fetches vendor invoice PDFs (#116) and a spike on Claude Enterprise's new Projects analytics endpoint (#117). The user reviews every pull request and says when to merge.