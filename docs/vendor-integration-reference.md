# Vendor Integration Reference

**Status:** Living document — expect edits as vendor APIs evolve. Three of the
four v1 vendor APIs are beta or shipped within the last ~2 months as of this
writing; treat schemas and endpoint details as subject to change, not final.

**Last verified:** 2026-07-21 for the per-vendor sections below, except where a
dated note says otherwise. The November 2026 update immediately below was
researched and live-tested on 2026-11-19 and supersedes any older statement
in this document that it contradicts.

## Purpose

This is the single source of truth for how Meterist talks to each vendor —
endpoints, auth, granularity, and known gaps. [`README.md`](../README.md) and
[`CLAUDE.md`](../CLAUDE.md) carry a summary; this document is where sprint
tickets for a specific vendor adapter should point for implementation detail.

---

## November 2026 update (researched and live-tested 2026-11-19)

All of this came from documentation plus read-only live calls against two real
tenants. Anything marked **unverified** rests on documentation alone.

**What changed, at a glance**

| Item | Status | Date | Consequence for Meterist |
|---|---|---|---|
| Anthropic Usage and Cost Analytics API (`/v1/organizations/analytics/usage` and `/cost`) | New, beta (`anthropic-beta: analytics-usage-cost-2026-08-24`) | 2026-10-29 | Per-user requests, tokens and cost, for Enterprise and Console, grouped by up to five dimensions. Same Analytics key (Enterprise) / Admin key (Console) already stored |
| Claude Enterprise `user_cost_report` and Claude API Platform `cost_report` | Reclassified "legacy but still supported", no sunset date announced | 2026-10-29 | No forced migration. New dimensions land only on the new endpoints; plan a migration (Sprint 3) |
| "Claude API Platform has no per-human-user concept" | Out of date where personal or service-account keys are used | 2026-08-27 | Attribution is per person for those keys; workspace keys still attribute only to the key |
| ChatGPT Unified Daily Usage API | GA | 2026-09-17 | Implemented as the ChatGPT source of record (see the ChatGPT section) |
| ChatGPT admin API reference | Public OpenAPI spec (`chatgpt.com/public/admin/api-reference/openapi.json`, "OpenAI Programmatic Admin Platform"), versioned, roughly 40 revisions since July | by 2026-11-18 | The reference is no longer login-gated; the spec carries a changelog worth polling |
| ChatGPT `COSTS` billing lines | `cost.unit` can be `CREDITS` or `USD`; never add the two | documented from 2026-07-16 | The normalizer already applies the credit rate only to `CREDITS` lines. Every stored line for both tenants is `CREDITS` |
| ChatGPT Codex per-user daily usage endpoint | Deprecated, retires 2026-12-15 | 2026-12-15 | Meterist does not call it |
| Gemini Enterprise quota and pay-as-you-go model | Per-feature daily quotas pooled per edition, overage pay-as-you-go; customers moved to new overage billing controls | from 2026-08-17 | See the SKU-filter finding in the Gemini section |
| Gemini Code Assist bundled with Gemini Enterprise Standard | Ends for existing subscriptions | 2027-03-31 | Expect seat-value changes in affected tenants |

**No vendor exposes contract-level balances.** Anthropic documents no
organization credit balance, prepaid commitment or invoice endpoint; OpenAI's
spec contains no credit pool size, grant, balance or expiration; Google
exposes no per-user quota consumption or per-user overage dollars. Pool and
grant tracking stays a manually entered configuration (see the backlog).

**MCP adds no data.** Every MCP server inspected wraps an API Meterist already
reaches, with tighter limits. **OpenTelemetry** is the only channel carrying
data the admin APIs lack (per-request events, active time, tool decisions),
but it is push-only, estimate-grade, and limited to agent and CLI surfaces;
not adopted.

---

## v1 Vendors (confirmed in scope)

### Claude Enterprise (seat-based — Chat/Code/Cowork) — IMPLEMENTED (2026-07-22), MIGRATED to `/analytics/cost` (2026-11-20)

- **Current source (issue #24).** `HttpClaudeAnalyticsCostRepository` reads
  `GET /v1/organizations/analytics/cost` with `anthropic-beta: analytics-usage-cost-2026-08-24`,
  `time_bucket_width=1d`, `group_by[]=actor&group_by[]=product`, an explicit
  `ending_at`, 31-day windows and cursor pagination. It requests **every actor**,
  not only people, so the daily total counts all cost; each row keeps the actor
  type (`user_actor`, `service_account_actor`, `api_actor`, `federated_actor`).
  Rows carry `product`, `requests` (from `cost.requests`, which the spike found
  equal to `/usage` `requests`, so no second API call) and the actor's
  `email_address` and `name`. The legacy `user_cost_report` client remains behind
  `Meterist:ClaudeEnterprise:UseLegacyCostReport`, off by default; a 404 from the
  new endpoint says so and names the setting. Pagination fails loudly on a blank or
  repeated cursor in both clients rather than returning a partial month.
- **Verified end to end 2026-11-20:** a dry run over 50 days on both tenants,
  against figures first stored from the legacy report, reported every
  previously stored day unchanged (49 of 49 on each) plus the one new day; the
  legacy fallback returned the same. Row counts differ by design (the new
  grouping adds product), the totals do not.
- **Per-user storage (issue #18).** `ClaudeEnterpriseUserUsageNormalizer` turns the
  raw rows into one `UserDailyUsageRecord` per actor per day, summing dollars and
  requests across products. Dollars are **vendor-reported** (the API's own per-actor
  cost, after discounts and before credits), so rows are not estimated, unlike
  ChatGPT's credit-derived figures. `Credits` is empty.
  - **Seat-based plans:** cost is usage credits only, so a busy user can cost
    nothing. Rows with a zero amount and a request count are kept: that is an
    active user.
  - **Attribution by actor type:** `user_actor` is a `Person`;
    `service_account_actor` and `api_actor` are `ApiKey`; anything else
    (including `federated_actor`, a cloud identity not known to be a person, or an
    unknown type) is `Unrecognized` and named in a warning by type, never by person.
  - **Cost with no actor** (usage the API could not attribute) is kept in one
    synthetic bucket with user id `unattributed`, always `Unrecognized`, so per-user
    figures add up to the daily total. It is never a person; person-level views
    must filter on `Attribution`. One tenant showed a single such actor-day in the
    first 19 days of November.
  - **Restated cost, and replacing per-person rows (2026-12-23).** Anthropic's
    2026-12-22 notice (the Usage and Cost Analytics API and the Claude Enterprise
    Analytics API) says that from 2026-11-01 UTC `model`, `product` and
    `context_window` can be null, some cost now appears during the month, and
    November and December totals can be higher than saved earlier; it asks you to
    request both months again and replace your saved rows. The analytics page adds
    that data usually arrives within 4 hours and up to 24, that values can change
    later with no fixed final date, that the most recent usage can have no product
    and no user until a later refresh assigns them, and that `data_refreshed_at` is
    on every response (null, with empty `data`, when there is no data).
    - **Daily totals** needed nothing: the scheduled run asks from `2026-07-01` every
      day and the daily record is overwritten, not kept at its higher figure
      (`RequiresMonotonicUsage` is false), so restated cost reaches
      `DailySpendRecords` on the next run. An earlier report for those months may
      have shown less; a report diff showing increases is the restatement, not a bug.
    - **Per-person rows** were upserted, so a cost first stored as `unattributed`
      and later given to a person left the old row behind and counted twice. They
      are now **replaced for the days the response is known to be complete**
      (`RawVendorSpendData.CoveredDays`, see `docs/architecture.md` section 5.1).
      A day is covered when the 31-day window holding it came back whole (a `data`
      list on every page, every row's `starting_at` readable) and its
      `data_refreshed_at` is after the day ended. A day with no rows in such a
      window is covered: it was empty. Left as stored, never removed (rows for these
      days are still inserted or updated from the response, as before): a day that
      had not ended by the refresh time, a window with no data (its
      `data_refreshed_at` is null, so freshness cannot be shown), a window where a
      page had no `data` list or rows but no usable refresh time, and any day before
      the earliest the API accepts.
    - **Unknown days are left out entirely (`ClaudeCostPull.UnreliableDays`).** A row
      that cannot be read would leave its day short, and Claude's daily records are
      overwritten on every pull (`RequiresMonotonicUsage` is false), so storing the
      day would replace a real figure with less. The extractor therefore drops these
      days from the pull altogether, rows and the empty-day gap-fill alike: **nothing
      is written for them** (no raw rows, daily total, seat fee or per-person rows)
      and what is stored stays as it was until a clean pull reads them. They are a
      day with a row whose cost amount is missing (the client returns it as a
      zero-dollar row, which the extractor then discards), or, for a row whose
      `starting_at` cannot be read (so its day is unknown, and which is still left out
      of the rows as before), every day in that 31-day window. A day that was never
      stored stays absent, so `audit coverage` flags a missing seat day until a clean
      pull. It is reported loudly, not left to read as a clean run: a count-only warning
      in the log, a note in the Detail column, a yellow `HELD BACK` line with the dates
      from `extract`, exit code `2` from `extract` and `16` (a `WARNING`) from the
      scheduled run. (Both real tenants' 175-day dry runs on 2026-12-23 held back none:
      no returned row was missing its amount.) The options weighed (count it as $0, fail
      loudly, hold it back, keep the higher figure, mark it provisional), why this one
      was chosen and what would make us revisit it are in `docs/architecture.md`
      section 5.5.
    - The run output carries one note, for example `Claude Enterprise report: oldest
      window last refreshed 2026-12-23 04:10Z; per-person rows replaced for 175
      day(s), 1 day(s) left as stored`, and the per-user count gains `removed`. The
      time is the **oldest** refresh among the 31-day windows, not "refreshed
      through": a settled July window can keep an October time (both tenants showed
      2026-10-19 on 2026-12-23) while the newest window was refreshed just now, and
      each window is judged on its own. A newest day catches up on the next daily
      run, once a later refresh covers it.
    - The legacy `user_cost_report` source cannot say what is complete (it leaves
      rows with no user out altogether), so it keeps the plain upsert. Claude API
      Platform is unchanged: it groups by the same actor but the notice names the
      Enterprise reports.
  - **Older raw rows:** rows stored before the actor type was kept (from the legacy
    per-user report) have no `ActorType` key at all and are treated as people when
    they carry a user id; a row that has the key but no value is `Unrecognized`.
    They carry no request count.
  - **Backfill:** `meterist backfill user-usage` rebuilds these rows from the raw
    records already stored, with no API call (see the user guide).
  - The stored daily record is unchanged. `Source` is not set for this vendor
    (both endpoints agree, so there is nothing to disclose).
- **API:** Claude Enterprise Analytics API, verified 2026-07-22 against the
  real public reference (`platform.claude.com/docs/en/api/admin/analytics`
  and `.../manage-claude/analytics-api`, both publicly fetchable, same as
  Claude API Platform's docs). Endpoint used:
  `GET https://api.anthropic.com/v1/organizations/analytics/user_cost_report`
  — per-user cost. No organization ID in the path — the key scopes the
  request, same as Claude API Platform. Two sibling endpoints exist
  (`/cost_report` for org-wide totals without per-user breakdown,
  `/user_usage_report`/`/usage_report` for token counts instead of dollars)
  but weren't needed — `user_cost_report` alone gives both a per-day org
  total (by summing) and per-user identity to preserve in raw storage.
- **Auth:** Dedicated **Analytics API key** (`read:analytics` scope, header
  `x-api-key`), created by the org's *primary owner* only
  (`claude.ai/admin-settings/api-access`) — **a different key type from
  Claude API Platform's Admin key**, not interchangeable. Bare string
  credential, no wrapper JSON needed (no org ID or other per-tenant config).
- **⚠️ `bucket_width=1d` must be passed explicitly** — omitting it collapses
  the response to one row per user for the *entire* queried range, not one
  row per (user, day). Confirmed from the real reference: "When set, one
  actor may span multiple rows (one per time bucket)."
- **⚠️ Hard 31-day span cap per query, distinct from pagination** —
  `ending_at` "Defaults to min(now, starting_at + 31 days). Max span: 31
  days." Unlike Claude API Platform's `cost_report` (which only caps *page
  size*, with `has_more`/`next_page` handling arbitrarily long ranges), a
  multi-month extraction here requires an **outer loop stepping through
  ≤31-day windows**, each with its own inner pagination loop. New
  requirement not present in any of the other three adapters.
- **⚠️ `amount` is a decimal string in cents** — identical pitfall to Claude
  API Platform's `cost_report` ("post-discount, pre-credit... divide by
  100"). Same conversion, same unit-test discipline, this time gotten right
  from the start rather than discovered via a failing test.
- **⚠️ `starting_at`/`ending_at` are full ISO datetime strings** — the exact
  shape that broke `DateOnly.TryParse` while building
  `HttpClaudeCostReportRepository` for Claude API Platform. Built this
  adapter with the `DateTime.TryParse` + `DateOnly.FromDateTime` fix from
  the start, with a dedicated regression test using a non-midnight
  timestamp (`"2026-07-20T05:30:00Z"`) to prove it.
- **Date range limits:** `starting_at` "must be within last 365 days, no
  earlier than 2026-01-01T00:00:00Z" — clamped with a warning, mirroring
  ChatGPT's 30-day retention clamp. One rule for both cost clients
  (`ClaudeAnalyticsLookback.EarliestAllowedStart`: the later of 2026-01-01 and 365
  days ago, so it starts moving on 2027-01-02). Each pull reports its
  `EffectiveStart`, and the extractor fills in an empty day only from there on:
  days before it were never read, and filling them in as empty used to store a $0
  day (and a seat fee) over a real stored total, the same loss as ChatGPT's
  retention item. Those days get no key at all, so they never reach the upsert, and
  the run output says how many were skipped and that what is stored was left
  unchanged. A requested period entirely before the limit stores nothing.
- **Overage semantics — no code branch needed, confirmed by the real docs:**
  "The cost and usage endpoints apply to usage-based Enterprise plans; for
  seat-based Enterprise plans, they reflect usage credits only." There is
  **no API field indicating which kind of plan a tenant is on** — and none
  is needed: the endpoint naturally returns `$0` when usage credits aren't
  enabled, which the normalizer already treats as a legitimate
  `UsageOrOverage = 0` (same pattern as `SupportsOverage`-can-be-zero
  elsewhere). No new tenant-config flag was built for this.
- **Per-user:** confirmed real vendor-reported dollar `amount` per user
  (`actor.user_id`/`email`/`name`), not a derived estimate — this vendor's
  standout capability, preserved in raw storage even though the v1
  normalizer aggregates it into a daily org total.
- **Seat fee still isn't in this schema at all** — same gap as ChatGPT.
  Comes from `VendorRateConfig` via the same `IVendorRateConfigRepository`
  mechanism, reused unchanged for a second vendor (see the shared
  `VendorRateConfigExtensions.FindRateForDay`/`ProrateSeatFee` helpers in
  `Meterist.Core.Models`, extracted once this vendor needed the identical
  logic `ChatGptEnterpriseSpendNormalizer` already had).
- **Spend Limits API** (`docs.claude.com/en/manage-claude/spend-limits-api`,
  separate `read:spend_limits`/`write:spend_limits` scopes): reads/sets
  per-member spend caps — a secondary signal, not used by this adapter.
- **Compliance API** exists (audit/governance events) — confirmed irrelevant to spend.
- **Newer endpoints (2026-10-29 research, not yet used by the adapter):**
  - **Legacy designation.** `user_cost_report` is now "legacy but still
    supported" with no sunset date. Its replacement is `GET
    /v1/organizations/analytics/cost` (and `/usage` for tokens plus a
    `requests` count), which accepts up to five `group_by[]` dimensions
    (`actor`, `product`, `model`, `service_tier`, `rbac_group_id`,
    `session_id`, `workspace_id`, `api_key_id`, ...). Same 31-day span cap,
    2026-01-01 floor, 365-day lookback and cents-denominated amounts, but
    `time_bucket_width` has no default (`ending_at` becomes mandatory once it
    is set) and **buckets with no usage produce no rows**, so a client must
    zero-fill. The legacy reports silently drop groups past the top 100 per
    bucket; the new API returns every group, so its totals can run higher.
    Freshness is slower: typically within 4 hours, up to 24.
  - **Engagement endpoints** (explicitly not legacy):
    `/analytics/summaries` (daily/weekly/monthly active users,
    `assigned_seat_count`, pending invites, adoption rates; up to 366 days)
    and `/analytics/users` (per-user activity by product: message counts,
    Claude Code sessions, commits, pull requests, Cowork and Office metrics,
    `last_activity_date`). Next-day snapshot, around 13:00 UTC.
    `assigned_seat_count` gives seat-count drift detection a vendor-reported
    input.
  - **Roster:** the Admin API user-management endpoints (out of beta
    2026-08-19) return members, invites and RBAC groups. Joined to
    `last_activity_date` they identify idle seats.
  - **Spend Limits API** (needs usage credits enabled and a key with
    `read:spend_limits`): `GET /v1/organizations/spend_limits/effective`
    returns each member's effective monthly limit, where it comes from, and
    `period_to_date_spend`. Anthropic calls that figure informational (it can
    read `"0"` when unavailable), so treat it as a headroom signal, not a
    ledger.
  - **ChatGPT Spend Controls `usage_limits/users` (issue #29, 2026-11-20, read-only, both tenants, the existing admin key and workspace).**
    - **The stored admin key already works** (it carries `chatgpt.enterprise.usage_limit.read`); no second credential. The
      write endpoints are deliberately not used.
    - **Shape:** `object`, `data`, `has_more`, `cursor`, `last_id`. A row has `id`, `account_user_id`, `name`, `email`, `role`
      (`account-owner`, `account-admin`, `analytics-viewer`, `standard-user`), `seat_type` (`default`, `automation`, or null),
      `is_scim_managed`, `last_month_usage` (**null on both tenants**), `current_month_usage` plus
      `current_month_usage_amount {amount, unit}`, `override_monthly_usage_limit` (null even for members whose limit comes from
      an override), `inherited_monthly_usage_limit` (null) and `effective_monthly_usage_limit`.
    - **`effective_monthly_usage_limit` is null for no limit** (all 29 members on one tenant, 16 of 33 on the other); otherwise
      `{limit: {limit, type}, source: {kind, ...}}` with `type` `limited` seen (`unlimited` and a `limit_amount {amount, unit}` are
      documented but did not appear) and `source.kind` `group_default` (with `group_id` and `group_name`) or `individual_override`
      (no other fields). Note the nesting: the number is `effective_monthly_usage_limit.limit.limit`.
    - **Units: credits** on both tenants (`credit`, fractional usage such as 298.0161). Amounts are not converted to dollars; a
      USD-billed workspace reports `usd`.
    - **Pagination:** `limit` up to 500 (both tenants fit in one page), and the response's opaque 88-character `cursor` goes
      back as `cursor` (it is not `last_id`). Paging 5 at a time reproduced exactly the full list on both tenants.
    - **How Meterist uses it:** `HttpChatGptSpendControlsRepository` follows `has_more` and `cursor` with blank and repeated-cursor
      guards, marks its requests sensitive and registers its client without factory request logging (the cursor may encode a
      member). A null limit or `unlimited` is stored as no limit, a limit it cannot read fails the snapshot rather than being stored
      as no limit, and missing usage is stored as missing, never zero.
  - **Live test of `/analytics/users` (issue #23, 2026-11-21, read-only, both tenants, the existing Analytics key).**
    - **No beta header** is needed; the same key works.
    - **Two modes:** `date=` for one day, or `starting_date` and `ending_date` (exclusive end) for a rollup over a range, max 366
      days, not before 2026-01-01. **The rollup is exactly the sum of the single days:** for seven days, every user's chat message
      total from seven single-day calls equalled the rollup, and no user appeared in only one. So single days lose nothing.
    - **Rows exist only for people active in the period**: 5 and 6 rows for single days on one tenant, 10 users in a week and 12
      over the whole year there, 23 and 37 on the other. A response is `data` and `next_page` (`limit` up to 1000, one page was
      enough). A whole year as a rollup was about 41 KB and 128 KB.
    - **Row shape:** `user` (`type` `user`, `id`, `email_address`) beside nested per-product metrics, about 110 integer leaves:
      `chat_metrics`, `claude_code_metrics` (`core_metrics` with sessions, commits, pull requests and `lines_of_code`, and
      `tool_actions` accepted and rejected counts), `office_metrics` (`excel`, `outlook`, `powerpoint`, `word`),
      `cowork_metrics`, `design_metrics`, `science_metrics`, `chat_cowork_unified_metrics` (`chat` and `sessions`),
      `claude_tag_metrics`, `web_search_count`, `last_activity_date`, and `distinct_user_count` (null per person). A product the
      person did not touch is an object of zeros or a null, so a missing count is zero activity. `user.id` is the same id as the
      roster member id.
    - **Dates:** the newest day is yesterday (UTC); a later `date` or `ending_date` is a 400 naming it ("Latest available data
      for this query is 2026-11-20"), and a date before 2026-01-01 is a 400 ("Data is only available from 2026-01-01 onwards").
    - **The cursor is personal data.** `next_page` is base64 of a small JSON object (`last_email`, `date`, `desc`, `qh`), so it
      carries a member's **email address**. The cursors of `/spend_limits/effective` and `/analytics/cost` are opaque. Meterist
      therefore registers this client without the HTTP client factory's request logging, marks every request sensitive so
      OpenTelemetry drops it from traces, and never logs a URL.
    - **How Meterist uses it:** single-day mode, only for days the planner picks (see the user guide), the headline counts as
      columns and the whole row as JSON; a day the API does not have yet is skipped and left alone.
  - **Live test of `/spend_limits/effective` (issue #26, 2026-11-20, read-only, both tenants, the existing Analytics
    key).**
    - **One key holds all three scopes.** The Analytics key Meterist already stores for each tenant is accepted by this
      endpoint, as it is by `/analytics/*` and `/users`, so one key carries `read:analytics`, `read:members` and
      `read:spend_limits` together and no second credential is needed.
    - **No beta header** is needed (the `spend-limit-reads-2026-09-26` value exists but is not required).
    - **Works on both tenants**, including the seat-based one (where most members have no limit), so it is not limited to
      tenants that spend on usage credits in practice; the documented prerequisite is that usage credits are turned on.
    - **Shape:** `data` plus `next_page` (opaque cursor, sent back as `page`). A row has `scope` (`type` `user`, `user_id`),
      `actor` (`type` `user_actor`, `user_id`, `name`, `email_address`, `deleted`), `amount`, `currency` (`USD`), `period`
      (`monthly`), `source`, `spend_limit_id` and `period_to_date_spend`. 13 and 42 rows came back in one page each.
    - **Units: `amount` and `period_to_date_spend` are decimal strings in cents**, like `/analytics/cost`. For one tenant the
      sum of members' `period_to_date_spend` equalled the cost report's month-to-date total in cents to within a tenth of a cent;
      for the other it was about 8% higher, so the figure is the vendor's running number and not a ledger.
    - **A null `amount` means no limit.** 9 of 13 members on the seat-based tenant, 2 of 42 on the other.
    - **`source`** is `{type: seat_tier, seat_tier}`, `{type: rbac_group, rbac_group_id}` or `{type: user, user_id}` (the
      documented `organization` default did not appear). Meterist stores the type and the tier or group id.
  - **Live test of `/analytics/summaries` (issue #22, 2026-11-20, read-only, both tenants, the existing Analytics
    key).**
    - **No beta header** is needed (unlike `/usage` and `/cost`); the same key works.
    - **Shape:** `data` holds one row per day (the same rows are also under `summaries`), plus `next_page`. A row has
      `starting_at`, `ending_at`, `daily/weekly/monthly_active_user_count`, `assigned_seat_count`,
      `pending_invite_count`, `daily/weekly/monthly_adoption_rate` (a percentage, `30` means 30%), and per-product
      counts named `{product}_{daily|weekly|monthly}_active_user_count` for `chat`, `claude_code`, `cowork`,
      `chat_cowork_unified`, `office_agent`, `claude_design`, `science` (plus `science_entitled_user_count`) and
      `claude_tag`. A product the organisation lacks comes back as `null`, not `0` (`claude_tag` did on both tenants).
    - **Dates:** `starting_date` is inclusive and `ending_date` **exclusive**; `ending_date` is required (a query with
      only a start is a 400, "starting_date must be before ending_date"). Data starts **2026-01-01** (earlier is a 400,
      "Data is only available from 2026-01-01 onwards"). The newest day available is **yesterday (UTC)**; an
      `ending_date` beyond today is a 400 naming the latest day ("Latest available data for this query is
      2026-11-19"). A whole year (322 days) came back in one request, about 840 KB, with no pagination
      (`next_page` empty); the documented span cap is 366 days.
    - **Seat history:** `assigned_seat_count` is per day, so seat changes over time are recoverable from it. One tenant
      showed 0 seats on 2026-01-01 and 42 on 2026-11-18, the other 10 and 11, so it also shows when a tenant began.
    - **How Meterist uses it:** `HttpClaudeActivitySummaryRepository` asks for at most 366 days per request, clamps the
      start to 2026-01-01 and the end to yesterday, and if the API still says its latest day is earlier (before the day's
      snapshot is published) asks once more for just that. Every numeric field is kept by its API name and the products
      are found by the `{product}_{period}_active_user_count` pattern, so a new product is stored without a code change.
      Rate limit: one request per window, far inside the shared 60 per minute.
  - **Live test of `/analytics/usage` and `/analytics/cost` (spike #21, 2026-11-20,
    read-only, both tenants, one Analytics key each). Verdict: GO for migrating
    the Claude Enterprise adapter (#24).**
    - **Beta header and key:** the existing Analytics key (`read:analytics`) works
      with `anthropic-beta: analytics-usage-cost-2026-08-24`. Without the header
      the same URL returns **404 not_found_error**, so the header is mandatory,
      not an opt-in nicety. `anthropic-version: 2023-06-01` is still sent.
    - **Totals match the legacy `user_cost_report` exactly.** For a full closed
      month (October) on both tenants, the new `/cost` per day equalled the
      legacy report per day with a maximum difference of 0, both for the whole org
      and grouped by `actor` (same row counts, same distinct users). Neither tenant
      has enough users per bucket to hit the legacy top-100 truncation, so that
      documented difference was not exercised.
    - **Seat-based plan: usage counts seat-covered activity, cost does not.** One
      tenant is seat-based: in October its cost was zero on 30 of 31 days, yet
      `requests` was in the hundreds to thousands every day. So `/usage`
      `requests` (and `cost.requests`, which equals it) measure activity
      including seat-included use, while `amount` reflects usage credits only,
      exactly as Anthropic's docs say for cost. The other tenant (usage credits)
      had non-zero cost every day. Consequence: per-user **cost** on a seat plan is
      near zero by design and is not a measure of use; per-user **requests** are the
      activity signal. Reports must not read "$0" as "inactive".
    - **`ending_at` is required with `time_bucket_width`:** confirmed, HTTP 400
      ("`ending_at` is required when `time_bucket_width` is set so pagination stays
      consistent across pages").
    - **Empty buckets return no row:** confirmed. A future week returned status
      200 with zero rows, and a 12-day window reaching into tomorrow returned 11
      rows. The client must zero-fill (the existing daily path already does).
    - **Earliest date:** a window starting before 2026-01-01 is a 400 naming
      2026-01-01T00:00:00Z as the earliest.
    - **Freshness:** the response `data_refreshed_at` was about 35 minutes old at
      the time of the call and the current (partial) day already had rows. Anthropic
      documents 4 to 24 hours; that was not observed in this one sample, so keep
      treating the latest day as incomplete. A month's figures can still be revised
      until about 7 days after it ends.
    - **Row shape (confirmed):** `starting_at`, `ending_at`, `group`, and `cost`
      (`currency`, `amount`, `list_amount`, `requests`) or `usage` (`uncached_input_tokens`,
      `cache_creation`, `cache_read_input_tokens`, `output_tokens`, `total_tokens`,
      `server_tool_use`, `requests`). With `group_by[]=actor` the actor carries
      `type`, `user_id`, `email_address`, `name` and `deleted`, so the new endpoint
      has the identity (name and email) that per-user reports need. Amounts are
      cents as six-decimal strings, as before.
    - **Differences the migration must handle:** parameter `time_bucket_width` (not
      `bucket_width`), no default bucket width, `group_by[]` and `actor_types[]` as
      repeated bracketed parameters, the mandatory beta header, and the
      `email_address` field name (the legacy report used `email`). The beta label
      means the schema can still move, so keep the legacy endpoint as a fallback
      and cross-check rather than removing it.
    - **Key scopes, partly settled (2026-11-20, issue #30):** the Analytics key already stored for each tenant is
      **accepted by the member list** (`GET /v1/organizations/users`, which needs `read:members` or `read:org_audit`)
      on both tenants, so it carries more than `read:analytics` and no second credential is needed for the roster.
      It also carries `read:spend_limits`: settled by the live test of `/spend_limits/effective` (issue #26, 2026-11-20, below).
  - **Member roster (issue #30, 2026-11-20).** `HttpClaudeMemberRosterRepository` reads `GET /v1/organizations/users`
    (`limit=1000`, cursor `after_id` taken from `last_id` while `has_more`) with the stored key and
    `anthropic-version: 2023-06-01`. A member is `id`, `type`, `email`, `name`, `role` and `added_at`; there is no
    seat type or last-activity field (last activity comes from `/analytics/users`). Roles seen live: `user`,
    `managed`, `owner`, `membership_admin` and `primary_owner`. Name and email were present on every member of both
    tenants, and ids were unique. Pagination fails loudly on a blank or repeated cursor, a member with no id, or
    running out of pages, because a partial list stored as a snapshot would read as people having left; an empty
    list is also refused (an organisation always has an owner). Stored as dated snapshots by
    `meterist roster snapshot` (see the user guide).

### Claude API Platform (developer API — billed separately from Claude Enterprise) — IMPLEMENTED (2026-07-22)

- **API:** Two Admin API endpoints (Admin API key, distinct from the
  Analytics key above):
  - `GET https://api.anthropic.com/v1/organizations/cost_report` — **daily
    USD cost directly**, grouped by `workspace_id` and/or `description`
    (grouping by `description` also parses out `model`/`token_type`/
    `cost_type`/`inference_geo`). Covers token cost, web search, code
    execution. Priority Tier is billed separately and excluded from this
    endpoint — track via `usage_report`'s `service_tier` field instead. **No
    organization ID in the path at all** — the Admin API key itself scopes
    the request.
  - `GET /v1/organizations/usage_report/messages` — token counts (not
    dollars), `bucket_width` of 1m/1h/1d, filterable by
    model/workspace/api_key/service_tier/context_window/inference_geo. Not
    used by the adapter — `cost_report` alone is sufficient for v1.
  - **`cost_report` used as the sole source** — confirmed 2026-07-22 against
    the real public API reference
    (`platform.claude.com/docs/en/api/usage-cost-api` and
    `.../api/admin-api/usage-cost/get-cost-report`, both publicly fetchable,
    unlike ChatGPT's admin-console-gated docs). Eliminates maintaining a
    rate table for this vendor entirely — `ClaudeApiPlatformSpendNormalizer`
    is the simplest of the four, ignoring `applicableRates` completely (no
    seat fee, no credit conversion). Data lands ~5 min after the period; poll
    at most once/minute. Pagination via `has_more`/`next_page`, same shape
    as ChatGPT's `COSTS` list endpoint.
  - **⚠️ `amount` is a decimal string in *cents*, not dollars** — e.g.
    `"12345"` means $123.45. Confirmed directly against the docs' own
    example (`"amount": "123.78912"` for one model/token-type/day line
    item — plausible only as cents, not dollars, at that granularity). Get
    this wrong and every cost is 100x too large; `HttpClaudeCostReportRepository`
    divides by 100 explicitly and a unit test pins the conversion.
  - **⚠️ Implementation gotcha found via live test failure, not docs:**
    `starting_at`/`ending_at` are full ISO-8601 datetime strings
    (`"2026-07-20T00:00:00Z"`), and `DateOnly.TryParse` **rejects** these
    outright ("contains parts which are not specific to the DateOnly") —
    every bucket silently got skipped until caught by a WireMock-backed
    test asserting non-empty results. Fixed by parsing as `DateTime` first
    (`DateTimeStyles.AdjustToUniversal | AssumeUniversal`), then
    `DateOnly.FromDateTime(...)`. Worth remembering for any other vendor
    whose timestamps carry a time component — Gemini/ChatGPT's date fields
    were already bare `YYYY-MM-DD` strings, so this specific pitfall never
    came up until now.
  - Auth headers: `anthropic-version: 2023-06-01` and `x-api-key:
    <admin-key>`, both per-request (never as shared `HttpClient` default
    headers) — same discipline as ChatGPT's per-request `Authorization`,
    since the typed client is pooled across tenants.
- **Auth:** Admin API key — a **bare string credential**, no wrapper JSON
  record needed (unlike Gemini/ChatGPT), since there's no other per-tenant
  config (no org ID, no dataset/table).
- **Overage:** not applicable — this product is pure usage-based; the
  entire `cost_report` figure *is* the spend. `SeatFee` is always `0` for
  this vendor; the whole daily total lands in `UsageOrOverage`.
- **Per-user:** *corrected 2026-11-19.* The original finding here, that there
  is no per-human concept at all, is out of date. Since 2026-08-27 personal
  keys and service-account keys act as a user or service account, and the new
  `/analytics/*` endpoints group Console usage by `actor`. Legacy workspace
  keys still attribute only to the key (it appears as both `actor` and
  `api_key_id`). So per-person attribution exists exactly where a tenant has
  adopted personal keys or Console-authenticated Claude Code; otherwise it
  would still need a 1:1 API-key-to-person convention. The adapter does not
  read any of this yet (it uses `cost_report`, now designated legacy). Superseded 2026-11-21 (#25): see below.
- **Migrated to `/analytics/cost` (issue #25, 2026-11-21).** `HttpClaudeApiAnalyticsCostRepository` reads
  `GET /v1/organizations/analytics/cost` with the **same Admin key** (`x-api-key`), `anthropic-version: 2023-06-01` and
  `anthropic-beta: analytics-usage-cost-2026-08-24`, `time_bucket_width=1d`, an explicit exclusive `ending_at`, 31-day
  windows, `limit=1000` and `group_by[]=actor, api_key_id, workspace_id, product` (four of the five allowed), with no
  `actor_types[]` filter so the daily total counts everything. The legacy client stays behind
  `Meterist:ClaudeApiPlatform:UseLegacyCostReport`; a 404 names it. Built from Anthropic's published reference.
  - **Reconciled live 2026-11-21 (October 2026, `extract --dry-run`, against figures first stored from the legacy
    `cost_report`).** One tenant: 14 stored days totalling $10,090.52; the new endpoint returned 14 day-rows and the dry run
    reported all 14 unchanged, with one per-actor row per day to be inserted. The other tenant had no stored October days
    and the new endpoint returned none, consistent with no API usage that month. Only one tenant had data, so this is one
    month and one account, not a broad test; a month with several actors, personal keys or a workspace key would exercise
    more of the attribution.
  - **Documented behaviour the adapter relies on:** the Admin key (or an `org:admin` OAuth token) authenticates both
    analytics endpoints; `amount` is a six-decimal string in **cents** (post-discount, pre-credit); actors are `user_actor`
    (`user_id`, `email_address`, `name`, `deleted`), `service_account_actor` (`service_account_id`), `api_actor`
    (`api_key_id`) and `federated_actor` (`provider`, `subject`); a personal or service-account key reports its person or
    service account as the actor and the key in `api_key_id`, while a legacy workspace key is linked to no identity so the
    key appears as both `actor` and `api_key_id`; `actor` is null for usage that cannot be attributed; combinations with no
    usage return no row; `starting_at` must be on or after 2026-01-01 and within 365 days; data refreshes within about 4
    hours and can take up to 24, and a month can be revised until about 7 days after it ends; an expired cursor is HTTP 410.
  - **Rows kept:** per actor, key, workspace and product per day, with `requests` (`cost.requests`, which is null whenever
    `cost_type` or `token_type` is a grouping, so those are not requested). Model and token type are therefore **not**
    kept, unlike `cost_report`'s `description` grouping, which no longer exists on this endpoint.
  - **Per-actor storage:** `ClaudeApiPlatformUserUsageNormalizer` writes one `UserDailyUsageRecord` per actor per day:
    `user_actor` is a `Person`; `service_account_actor` and `api_actor` (a workspace key, reported at key level) are
    `ApiKey`; a federated actor or an unknown type is `Unrecognized`, named in a warning by type only. Cost with no actor
    goes in a synthetic `unattributed` bucket so per-actor figures add up to the daily total. Legacy rows carry no actor and
    produce no per-user rows.
  - **Unverified:** which `product` values make up Console API usage (`messages_api`, `message_batches_api`,
    `managed_agents_api`, `claude_console` are candidates; the reference does not say), so no product filter is applied.
- **Legacy designation:** `/v1/organizations/cost_report` was reclassified
  "legacy but still supported" on 2026-10-29, no sunset date. It keeps roughly
  5-minute freshness; the new `/analytics/cost` is the migration target.
- **Current rate card** (verified live at
  `platform.claude.com/docs/en/about-claude/pricing`):

  | Model | Input | 5m cache write | 1h cache write | Cache read | Output |
  |---|---|---|---|---|---|
  | Sonnet 5 (through Aug 31, 2026) | $2/MTok | $2.50 | $4 | $0.20 | $10/MTok |
  | Sonnet 5 (from Sep 1, 2026) | $3/MTok | $3.75 | $6 | $0.30 | $15/MTok |
  | Opus 4.8 | $5/MTok | $6.25 | $10 | $0.50 | $25/MTok |
  | Haiku 4.5 | $1/MTok | $1.25 | $2 | $0.10 | $5/MTok |

  Web search: $10/1,000 searches, billed on top of token cost. Web fetch:
  no extra charge.
- Only one workspace seen so far ("Ecosync Universal Sandbox") — still
  confirm whether other workspaces/API keys exist in production, and across
  other tenants.

### ChatGPT Enterprise

- **COSTS cross-check cost, and the settings that bound it (issue #70, 2026-11-22).** Observed before the change: over a
  30-day window the export is hundreds of file downloads made one after another, and one dry run took about **12 minutes per
  tenant** (no timeouts or retries, so the cost is the number of sequential requests). Now: files are downloaded with a bounded
  degree of parallelism (default 4, `Meterist:ChatGpt:CostsCrossCheck:MaxParallelDownloads`), read back in listing order so the
  rows and the first-listed duplicate are exactly what the sequential loop gave; `RecentDays` limits the window to the last N
  days; `Enabled` turns it off. The scheduled run uses the last 7 days. Every run reports `COSTS cross-check: N file(s) in
  Ns (up to P at a time)`.
  - **Before (measured 2026-11-22, one tenant, `extract --dry-run` over 2026-10-24 to 2026-11-21, 29 days):** listing the
    files took 10 pages of up to 100; **912 files were downloaded one at a time in 615 s (about 0.67 s per file)**,
    giving 3,479 deduplicated events and 2,433 billing-line rows. That is the 12 minutes the issue reported; the
    cost is the number of requests.
  - **After, default of 4 at a time (measured 2026-11-22, same tenant and window as above):** the same **912 files in 143 s**
    (142.6 s), **4.3 times faster** than the 615 s sequential run, with an identical result: the same 3,479 deduplicated events and
    2,433 billing-line rows, the same four days where Daily Usage and `COSTS` disagree on credits, the same 15 days that
    kept their higher stored usage, the same new day and the same per-user rows. No 429 or retry was logged, so four at a
    time looks acceptable to the endpoint on this tenant, though only one run at this level has been made.
  - **After, `RecentDays=7` with 4 at a time (measured 2026-11-22, same tenant and window):** the cross-check read
    **274 files in 42 s** (905 deduplicated events, 764 billing-line rows, for 2026-11-15 to 2026-11-21), about 39 files a day
    against 31 across the whole window (the recent days are busier than my estimate of 220 files and 35 s assumed). The
    daily records and the "days that would change" table were **identical** to the whole-window run: the same 15 days kept their
    higher stored usage with their `costs-export` source untouched, the same new day, the same per-user rows. Only the
    comparison warning changed, as intended: one disagreement day (Nov 16) instead of four, the other three being before the
    window and so not compared. That is the never-lower rule and the `Source` labels holding with a narrow window.
  - **Summary per tenant for a 29-day extraction:** 615 s sequential, 143 s at four at a time, 42 s with the last 7 days
    as well. The scheduled run uses the last 7 days.
  - Concurrency is a guess at what the endpoint tolerates (no rate limit is documented for the file download), so 4 is a
    conservative start, and the shared resilience handler still retries a 429 or 5xx.
- **Daily Usage API — the source of record, IMPLEMENTED (2026-11).** `GET
  https://api.chatgpt.com/v1/analytics/workspaces/{workspace_id}/usage`,
  the Unified Daily Usage API (GA 2026-09-17), queried with
  `group=workspace`, `start_time`/`end_time` as Unix seconds, and
  `limit=1000` (paginated by `next_page`). It needs the tenant's workspace
  ID (stored as the optional `WorkspaceId` in the ChatGPT credential) and an
  Admin key with **Enterprise analytics API: Read** (scope
  `enterprise.analytics.usage.read`). A key used against another tenant's
  workspace returns HTTP 403. Each row is one user on one day: `start_time`,
  `end_time`, `user_id`, `actor`, `totals` (`chats`, `messages`, `credits`,
  `cost_usd`, `estimated_cost_usd`, token counts), and `clients[]` /
  `models[]` breakdowns. A row exists only for a user-day with usage, so
  active users are derived by counting distinct users.
  - **Why it is the source of record:** it is a query API, not an expiring
    file export, so it sidesteps the 29-day `COSTS` retention that lost data
    (see the retention notes below). In live tests its history reached back to
    April and May 2026 for the two tenants, months beyond `COSTS`, which let
    the days lost to the overwrite bug and to a missed-run gap be recovered.
    See "Daily Usage history depth" below for what the live probe found (issue #10).
  - **Money semantics:** `credits` is credit-priced usage; `cost_usd` is
    natively USD-priced usage (`null` on every row for credit-billed
    workspaces, which both tenants are); `estimated_cost_usd` estimates the
    credit-priced portion at the workspace's current overage rate. A
    contracted rate still comes from Meterist's rate configuration.
  - **How the adapter uses it:** with a `WorkspaceId`, `ChatGptEnterpriseSpendExtractor`
    uses the Daily Usage API for the usage figures and the `COSTS` export as a
    best-effort cross-check; a Daily Usage failure fails the extraction loudly
    rather than falling back silently. Without a `WorkspaceId` it falls back to
    `COSTS` alone. Each stored day records which source supplied it
    (`DailySpendRecords.Source`).
  - **Daily Usage history depth and reliability (spike #10, live-probed 2026-11-20, read-only).**
    - **History is a fixed start date per workspace, not a rolling window.**
      Requesting from 2026-01-01 returned data from a different first day for
      each tenant (2026-04-19 and 2026-05-25), the same first days as the
      probe a day earlier (so no day-over-day creep), and the two spans (216
      and 180 days) are not one fixed length. The start date looks like when
      the workspace's analytics began. It is a property of each workspace, so
      check it per tenant; it is not documented by the vendor.
    - **A row exists only for a day with usage.** One tenant had a single
      day without a row in its whole history; the other had 19, all of them
      weekend days. Meterist writes such a day as no usage, which is correct, but
      it means a missing row cannot be told apart from a day the API does not
      cover. Only a day before the tenant's first day is outside coverage.
    - **Per-user and workspace grouping agree exactly** (one tenant's May:
      identical credit totals either way), so the daily workspace row can be
      trusted as the sum of its users.
    - **The earliest weeks are real but tiny, not truncated.** The first days
      of history carry a handful of credits and ramp up over weeks, with no
      abrupt cutoff, which looks like a workspace still being rolled out
      rather than the API under-reporting.
    - **Unexplained early-month gap, still open.** For one tenant, May credits
      from the API are about 55% of the console Workspace Analytics CSV for the
      same month (the CSV downloaded in July), while June matches to one credit.
      Both groupings of the API agree with each other, and May is dominated by
      Codex clients (about three quarters of that month's credits), so a
      difference in whether the CSV counts some Codex or other usage that the
      unified API did not record in its first weeks is the leading but unproven
      explanation. Resolving it needs the CSV broken down by client and day.
    - **Trust boundary, provisional:** treat the API as authoritative from the
      first full month after a tenant's first day, and the first month as
      unconfirmed against the console.
  - **COSTS vs Daily Usage, explained (spike #10, 2026-11-20).** Compared per
    day over the last 29 days for both tenants; the two sources agree to within
    a small fraction of a percent overall, and the differences have three
    separate causes:
    - **`COSTS` lines with no user attached.** On one tenant, Mondays carried
      `COSTS` lines with an empty `user_id` (model usage with no person
      behind it). The Daily Usage API returns per-user rows only, so those
      lines never appear in it. On the two Mondays checked in detail, the
      unattributed lines equalled the day's whole difference to the cent. The
      other tenant showed none. Why the lines recur on Mondays is not known
      (a weekly scheduled or system job is the obvious candidate).
    - **Non-token SKUs.** `COSTS` also carries lines such as `site hosting | ...`
      (a few cents a day) that the API's per-model totals do not include. This
      is the steady small gap on most days of the same tenant.
    - **`COSTS` missing events, and unfinished days.** On the other tenant the
      API was sometimes higher, by multiples of about ten credits, so a few
      `COSTS` events were absent on some days of any weekday. The most recent
      day in the data was far lower in `COSTS` (about 14%), consistent with the
      export not having received that day's events yet, which is another
      reason it is only a cross-check.
    - **Consequence:** stored ChatGPT usage, taken from the Daily Usage API,
      understates the invoice-relevant total by the unattributed and non-token
      lines, around one percent or less for the tenant affected. If that ever
      matters, the fix is to add the `COSTS`-only residual (lines with no user,
      and non-token SKUs) as a separate reconciling amount, not to switch source.
    - Reproduce with `scripts/QueryChatGptSourceComparison.sql` (per-day
      totals) and `scripts/QueryChatGptMondayDetail.sql` (per user and SKU).
  - **Workspace member roster (issue #28, 2026-11-20).** `HttpChatGptWorkspaceUserRepository` reads
    `GET /v1/manage/workspaces/{workspace_id}/users` (`limit=1000`, `after=` the previous page's `last_id` while
    `has_more`) with the admin key and workspace ID already stored for the tenant. **The key Meterist already stores is
    accepted** on both tenants, so no second credential is needed. A member is `object` (`workspace.user`), `id`,
    `email`, `name`, `role`, `seat_type` and `is_scim_managed`; there is **no join date and no last-active field**
    (so `AddedAt` is empty, and idle seats are roster members with no Daily Usage rows in the period, a later join).
    Seen live: roles `owner`, `admin`, `member` and `analytics_viewer`; `seat_type` `chatgpt` on every member (the
    documented other value is `codex`); `is_scim_managed` false on every member; name and email on every member; ids
    unique. The list is **active members only**, excludes service accounts and is eventually consistent, so a removed
    member drops out of the next snapshot. The pagination parameter is `after`: a `page` parameter is silently ignored
    and returns the first page again, which a naive client would loop on (the client also refuses a cursor it has
    already seen). Failures are loud: a blank or repeated cursor, a member with no id, or running out of pages throws,
    because a partial list stored as a snapshot would read as people having left. A 401, 403 or 404 names the
    `chatgpt.enterprise.user.read` scope and the workspace ID (a key for another workspace gets the same answer).
    Stored by `meterist roster snapshot`, and by the scheduled run's `roster snapshot-all`.
  - **Per-user rows are stored (issue #17).** With a `WorkspaceId`, each
    extraction also queries the API with the default (per-user) grouping and
    keeps those rows in raw storage tagged `DailyUsageUser`, with the vendor's
    client and model breakdowns as sent. They are normalized into
    `UserDailyUsageRecords` by `ChatGptEnterpriseUserUsageNormalizer`:
    - **Identity:** `UserId` is the vendor's user id and `UserEmail` the actor's
      email. The actor has **no display name**, so `UserName` is empty.
    - **Amount:** priced exactly like the daily total (native USD as it is, plus
      credits times the configured credit-to-USD rate), so per-user dollars add
      up to the day's `UsageOrOverage`. Only when no rate is configured does a
      row use the vendor's own estimate. **Any amount that includes converted
      credits is marked `IsEstimated`**: a per-user dollar figure derived from
      credits is not a billed amount, even at the contracted rate. Only native USD
      (`cost_usd`, null on both tenants' credit-billed workspaces) is
      vendor-reported, so in practice every ChatGPT per-user row is estimated and
      reports must say so.
    - **Requests** is the API's message count; **Credits** is stored as sent.
    - **Reconciliation:** each completed day's per-user credits are compared with
      its workspace row (tolerance 5 credits or 2%). A mismatch logs a warning
      naming the date and the two figures, never a person. The per-user
      grouping omits users who have since been deleted, so a shortfall is
      expected now and then; users summing to more than the workspace is not.
    - **Best effort:** if the per-user query fails, the extraction still succeeds
      on the workspace totals (the source of record), logs a warning, and stores
      no per-user rows for that run; the next run that covers the period fills
      them in.
    - Rows with no user id are skipped and counted in a warning.
    - **Actor type:** only `ACCOUNT_USER` (the one value seen live) is stored as
      `Person`. Any other type, or none, is stored as `Unrecognized` so totals still
      reconcile, left out of person-level reporting, and named in a warning (type
      names and counts only), so it gets classified rather than assumed.
    - Not yet done: the COSTS-only fallback (no `WorkspaceId`) stores no per-user rows.
- **Other documented surfaces (2026-11-19 research, not used yet):** the
  **Spend Controls** API under `/v1/manage/workspaces/{workspace_id}/usage_limits/`
  (scope `chatgpt.enterprise.usage_limit.read`) lists every user with
  `current_month_usage`, `last_month_usage`, the effective monthly limit and
  its source, and `seat_type`; it is month-to-date only and has no pool size or
  balance. `GET /v1/manage/workspaces/{workspace_id}/users` (added 2026-08-21)
  returns active members with `role` and `seat_type`, but **no last-active
  field**, so idle seats are computed as roster minus users with Daily Usage
  rows. **Built and live-tested 2026-11-20 (issue #28):** see "Workspace member
  roster" under the Daily Usage notes above. Other Compliance Logs event types (`CODEX_TURN`, `CONVERSATION_MESSAGE`,
  and others) exist; `CONVERSATION_MESSAGE` exposes message content and is not
  needed for spend. Availability of each endpoint is per workspace and plan,
  so confirm per tenant.
- **⚠️ Schema spiked 2026-07-22 against the real, authenticated OpenAI
  Programmatic Admin Platform reference** (`chatgpt.com/admin/api-reference`,
  v2.5.3 as of that date — it was login-gated then, which is why it wasn't
  visible in the 2026-07-21 research pass; **as of 2026-11-18 the same
  reference is public as an OpenAPI spec**, see the November 2026 update). The
  marketing "unified Cost API" turns out to be a `COSTS` event type inside
  the **Compliance Logs Platform** (immutable JSONL file export), not a
  simple REST reporting endpoint — see below for the concrete shape. Not yet
  tested against a live pull (that's the next step — zelleri Admin key is
  being provisioned); everything below is transcribed from the official
  reference, not yet verified against real response bytes.
- **Base URL:** `https://api.chatgpt.com/v1/`. Auth: `Authorization: Bearer
  <admin_api_key>`, an Admin key created in the OpenAI Admin Console
  (Billing → Create admin key in the UI seen 2026-07-22; the reference doc
  says "Credentials > Admin keys"). Scope needed: `chatgpt.enterprise.compliance_logs_platform.costs.read`
  (shown in the console as **Compliance logging platform → Costs → Read**),
  or the broader `chatgpt.enterprise.compliance_logs_platform.read`. Read is
  the only permission level offered for this scope — there is no write
  variant, consistent with it being a reporting-only surface.
- **⚠️ Org-scoped, not workspace-scoped** — a doc correction landed the same
  day we spiked this (v2.5.3, 2026-07-21): COSTS files are listed via
  `GET /compliance/organizations/{organization_id}/logs?event_type=COSTS`
  using the **API Platform Organization ID** (`org-...`, found in workspace
  Settings → General → "Organization ID" — NOT the Workspace ID). The
  workspace-scoped logs route (`/compliance/workspaces/{workspace_id}/logs`)
  does not carry `COSTS`.
- **Two-step fetch, like Gemini's BigQuery export** (confirmed against the
  OpenAPI spec directly, `docs/chatgpt/openapi.json` — a user-supplied
  download of the same v2.5.3 reference, not just the rendered HTML page):
  (1) **list files** — `after`/`before` are ISO 8601 timestamps bounding
  `end_time`, `limit` ≤ 100, response is `{ data: ComplianceLogFileMetadata[],
  has_more, last_end_time }`; paginate by feeding `last_end_time` back in as
  `after`. Each `ComplianceLogFileMetadata` item has `id` (pass as
  `log_file_id` to the download call), `event_type`, `end_time`, `file_name`,
  `file_size`, `file_sha256` (hex SHA-256 — worth verifying downloaded bytes
  against this before parsing). (2) **download a file** —
  `GET /compliance/organizations/{organization_id}/logs/{log_file_id}`
  responds `307` with a `Location` header holding a **short-lived signed
  URL** and no body on the redirect itself — follow it immediately, then
  parse the fetched body as JSONL. Files expire after a **30-day retention
  window** — this is a forward-sync design (`after`/`before` paging), not a
  full historical export; there's no self-service backfill beyond 30 days
  (OpenAI support can do a manual "rehydration" for `CONVERSATION_MESSAGE`
  specifically, but that offer wasn't stated to cover `COSTS`).
  - **⚠️ Confirmed 2026-08-21, fixed 2026-08-21: this retention window
    actively destroyed already-correct historical data on re-extraction —
    it doesn't just limit how far back a *first* pull can reach.** The
    window is 29 days from whenever extraction actually *runs*, not from
    the requested period start. `ExtractAllThroughToday.ps1` always
    re-pulls from a fixed `2026-07-01`, and extraction upserts by
    `(TenantId, VendorId, Date)` — so a day that was correctly captured in
    an earlier pull got **silently overwritten with `$0`** once it aged
    past 29 days old, because the vendor legitimately returns nothing for
    it and nothing distinguished "vendor confirms zero" from "vendor can no
    longer tell us." One pull erased ~$2,374 of real usage across two
    tenants this way before it was caught by manually diffing against the
    prior report — `RawDailyExtractionRecords` is also latest-pull-only
    (see `docs/database-schema.md`), so there was no backup copy anywhere
    in the database. **Fix:** `IChatGptCostLogRepository.QueryCostRowsAsync`
    now returns a `ChatGptCostQueryResult` carrying the *actual* effective
    start date the query used (already computed internally for the clamp,
    previously discarded before reaching the caller) alongside the rows.
    `ChatGptEnterpriseSpendExtractor` gap-fills only from that
    `EffectiveStart` forward — a day older than it never gets a key in
    `RecordsByDate` at all, so it never reaches the upsert and any existing
    row for it is left completely untouched. Note this fix stops *further*
    damage; it doesn't resurrect data already overwritten by pulls before
    2026-08-21 — those days' real figures survive only in the report
    history/chat transcript, not the live database.
  - **⚠️ New, found 2026-08-29, unresolved: a subtler erosion pattern
    survives the fix.** A week still nominally *inside* the 29-day window
    (not yet clamped away entirely) can lose usage across successive pulls,
    monotonically — never gains it back. zelleri's Jul 22–28 week read
    $337.43 usage (pull of 2026-08-05) → $325.35 (2026-08-20) → $319.97
    (2026-08-29), each pull strictly lower than the last, while the fix
    above was already deployed and active for the later two pulls. This is
    consistent with OpenAI trimming a day's rows before the full 29 days
    are up (event-level or file-level retention, not a clean day boundary),
    not with the `EffectiveStart` fix failing — the fix only prevents the
    complete overwrite-with-`$0` case once a day is *fully* outside the
    window; it does nothing to stop a day still nominally inside the
    window from returning fewer real rows on a later pull than an earlier
    one did. Until this is addressed, the reconciliation report keeps using
    the *earliest* captured figure for each ChatGPT week as the most
    complete one on record, on the empirically-observed rule that these
    figures only ever shrink pull-over-pull, never grow. A possible future
    fix: extend the extractor to never let a re-pull's `UsageOrOverage`
    replace an existing `DailySpendRecord` with a *lower* value — only ever
    increase it — as a second safeguard layered on top of the
    `EffectiveStart` gap-fill.
    **Resolved 2026-11:** the never-lower rule was implemented (with a
    0.005 noise tolerance), and the Daily Usage API replaced `COSTS` as the
    source of record, so the erosion no longer reaches the stored figures.
    A multi-week extraction gap longer than the window still loses `COSTS`
    data, which is what `audit coverage` and the scheduled daily run exist to
    prevent.
- **Latency:** OpenAI states 3–5 hours for `COSTS` specifically (other log
  types target a p99 <30min SLA — costs are explicitly slower). Events use
  an "at least once" contract — **de-duplicate on `event_id`** before
  aggregating.
- **Grain: hourly, per-user, per-model, per-workspace-group-combination** —
  finer than we need. Each `COSTS` record is one `(day, hour, identity,
  group-membership-combination, product, surface, client, model,
  service_tier, reasoning)` row; a user in two workspace groups can produce
  two rows for the same hour. Our extractor needs to aggregate hour→day and
  drop the per-user/group dimensions for the v1 canonical `DailySpendRecord`
  (the per-user breakdown remains available from the raw JSONL later if the
  future "per-employee spend" feature needs it — this is exactly the kind of
  case `IRawExtractionRepository` exists for).
- **Per-user:** confirmed, richer than expected — `payload.identity` carries
  `user_id`, `email`, `name`, `groups[]` (workspace group id/name), and
  optionally `agent` (Workspace Agent id/name) when the usage came from an
  agent rather than a direct chat.
- **⚠️ Dollar cost — `estimated_cost_usd` did NOT reliably appear in July,
  corrected 2026-07-22 against a real pull. *Superseded 2026-11-19: the field
  is now populated on every credit line since August, and its implied rate
  exactly matched the configured credit-to-USD rate for both tenants, so the
  configured rate is now only a fallback.* The normalizer still prefers the
  vendor estimate when present and applies the configured rate only to
  `CREDITS` lines. The July observation:** a real row (2026-07-13) had four `billing[]` entries,
  all `cost.unit = "CREDITS"` (values like `3.3408`, `6.09925`), and **none**
  carried `estimated_cost_usd` — despite the doc's claim that it's
  "populated only when the SKU has a cost in CREDITS" (i.e., exactly this
  case). So the field is real but evidently conditional on something the doc
  doesn't state (an overage-rate/contract configuration on the org, maybe,
  or a rollout that hasn't reached this tenant/plan) — **don't assume it
  will be present; treat it as opportunistic, not load-bearing.** Practical
  effect: the credit→USD conversion the manual reconstruction used to do
  (console `estimated overage` ÷ cumulative credits → per-credit rate) is
  **still needed** in the general case, same as before this spike — model it
  as a per-tenant configurable rate (fits the existing `VendorRateConfig`
  versioned-config story), and treat `estimated_cost_usd` as a bonus
  shortcut to use *when present*, falling back to the configured rate ×
  `cost.value` (in credits) otherwise. Each `billing[]` entry also has
  `sku` (free-form string, e.g. `"GPT-5.6 Sol - Cached Input"`) and
  `quantity` (`value`+`unit`, e.g. tokens) alongside `cost`. The credit
  **pool size** and **contracted overage rate** remain
  console/contract-only, unchanged from the original assessment.
- **Other real-data notes from the same pull:** `payload.product` was
  `"Work"` in the real row vs. `"chatgpt"` in the doc's illustrative example
  — confirms these are free-form strings, not a fixed enum; don't hardcode
  expected values. A file's write-time can lag its contained events by
  hours (a file named `COSTS_2026-07-14T00:44:02...` contained an event with
  `day: "2026-07-13", hour: 19`) — consistent with the documented 3–5h
  latency. File volume is high relative to the 30-day retention window (10
  files covered well under a day of activity for one small tenant) — the
  real extractor needs a proper `after`/`last_end_time` pagination loop from
  the first call, not a single fetch. `payload.identity` carries real PII
  (name, email) — fine for internal cost tracking, but worth being
  deliberate later about where it surfaces (dashboards, logs) if the future
  per-employee breakdown feature is built on top of this.
- **Seat fee is still not in this schema at all** — `COSTS` is a usage/credit
  ledger, not a subscription invoice. The flat per-seat license fee
  (Ecosync: 50 purchased / 12 active seats) still has to come from
  `VendorRateConfig`/contract terms, same as before.
- **⚠️ Confirmed 2026-07-22: there is no Billing API — the credit pool/grant/
  expiration side is genuinely absent from every documented surface, not
  just the ones checked so far.** Cross-checked two independent sources
  against a real zelleri question ("credits are added monthly, the amount
  dropped from 50,000 to 30,000, and credits appear to expire — where can we
  get this programmatically?"):
  - Exhaustively searched all 74 paths and the full text of
    `docs/chatgpt/openapi.json` for `credit_pool`, `grant`, `balance`,
    `expir*`, `top_up`, `renewal` — zero hits for anything credit-grant- or
    expiration-related. The only `grant`/`expir` hits are unrelated (access
    grants in `AUDIT_LOG` actions; token/signed-URL/file expiration).
  - Cross-checked the legacy **"Credit Usage Report" CSV** (still downloadable
    from the Admin Console UI — the same export the original 2026-07-21
    research flagged as "not removed") against a real zelleri download
    (Jan 1–Jul 17, 2026, 1,477 rows). Its columns —
    `date_partition, account_id, account_user_id, email, name, public_id,
    usage_type, usage_credits, usage_quantity, usage_units` — are the same
    underlying per-user/day/usage-type consumption ledger `COSTS` now serves
    (`usage_type` values like `codex`, `chat.completion.5.pro`,
    `chat_tool.imagegen`, `deep_research.completion`, `voice.audio.4o`, and
    the `api.gpt_5_x`/`codex_fast` model families all match what `COSTS`
    returns under different, customer-facing SKU names). **But the CSV only
    has consumption rows** — no negative values, no lump-sum rows that would
    represent a monthly credit grant. Confirms the grant/pool/expiration
    mechanics aren't exposed via *either* the old CSV path or the new API
    path — this isn't a gap specific to `COSTS`, it's not published anywhere
    OpenAI ships programmatically today.
  - Real public pricing-model change found (not zelleri-specific, but
    plausibly explains the timing of the observed grant change): **April 2,
    2026**, OpenAI moved Codex and other advanced features (Deep Research,
    Thinking models, Image Gen, Advanced Voice) to usage-based/credit
    pricing, funded from "a shared credit pool purchased at the contract
    level rather than per-seat caps" ([Flexible pricing for ChatGPT
    Enterprise plans](https://help.openai.com/en/articles/11487671-flexible-pricing-for-chatgpt-enterprise-plans)).
    Zelleri's monthly consumed-credit total (from the CSV) roughly doubled
    right after: Jan 5,648 → Feb 12,831 → Mar 12,126 → Apr 15,913 → **May
    29,830 → Jun 29,167** → Jul (17 days) 16,508 (≈30,090 if the pace holds
    for the full month). May/June landing right at ~29–30k rather than
    continuing the prior growth trend looks like a plateau-at-a-cap pattern,
    not organic leveling off — plausible evidence zelleri is already at or
    near a 30,000/month ceiling, though the specific grant number is a
    contract fact that needs confirming with the OpenAI account team, not
    something derivable from usage data alone.
  - **Practical conclusion:** don't build a pool-size lookup against any
    vendor API — there isn't one. If pool tracking is wanted, it has to be a
    manually-entered config value (see the backlog item in
    `product-design-document.md` §7), compared against the cumulative
    `COSTS`-derived credit consumption Meterist already extracts.
  - **Addendum, 2026-08-05:** weekly reconciliation-report work surfaced
    further, still-**unconfirmed** observational evidence of a recurring
    monthly grant for both tenants: possibly ~day 30 / ~25,000 credits for
    ecosync, and ~day 14 / ~30,000 credits for zelleri. Neither the exact
    day, the exact amount, nor whether this genuinely differs by tenant is
    confirmed — there simply isn't enough billing history yet to be sure,
    and (per the conclusion above) no API can confirm it directly either
    way. Recorded here so the next session building the credit-grant
    manual-config backlog item doesn't have to re-derive this from the
    report or chat history; treat both figures as a starting point to
    refine once each account team confirms the real contract terms.
  - **Decision 2026-11-22 (issue #84): the manual credit-grant config is not built.** The two figures above are still
    unconfirmed observations that differ by tenant, no API exposes a pool, grant or expiry (rechecked when the Spend Controls
    API was read for #29: it reports per-user usage and caps, not the pool), and nothing downstream needs the number now. It
    is worth building only if the account team confirms real contract terms or credit-pool overage tracking is wanted; the
    reasoning and the revisit triggers are in `product-design-document.md` section 7, under "Deferred by choice".
- **Do not confuse with** the pre-existing `/v1/organization/costs`
  developer-platform Admin API — different product (api.openai.com token
  spend, project-scoped), confirmed to NOT cover ChatGPT/Codex workspace
  credits.
- A separate **Spend Controls** surface (scopes
  `chatgpt.enterprise.usage_limit.read`/`.write`) manages and reads monthly
  hard-cap limits at workspace/group/user level. The read side is described
  under "Other documented surfaces" above (the path given in the July notes,
  `/v1/usage`, was superseded by `/v1/manage/workspaces/{workspace_id}/usage_limits/`).
  Write access would suit a possible future "set spend alerts from Meterist"
  feature but is out of scope for the read-only extraction this tool needs.

### Gemini Enterprise

- **API:** Cloud Billing export to **BigQuery** — the strongest automation
  candidate of the four v1 vendors.
- **Setup:** one-time, per-billing-account console step (needs Billing
  Account Costs Manager/Administrator + BigQuery Admin roles). Once
  enabled, ongoing queries run via a normal **service account** with
  standard BigQuery IAM (`BigQuery User`/`Data Viewer`) — fully automatable
  after that one manual step.
- **Granularity:** **hourly** (finer than daily), SKU-level. Confirmed to
  include both the subscription SKU and overage SKU(s) for Gemini
  Enterprise specifically.
- **⚠️ Service/SKU naming — corrected 2026-07-22 against a live test account
  (originally guessed from documentation, and the guess was wrong):**
  - The subscription and overage lines are billed under
    `service.description = "Vertex AI Search"` — **not** a service literally
    named "Gemini Enterprise." That string only appears at the SKU level:
    `"Gemini Enterprise Plus: Subscription - one month term"` (the seat fee)
    and `"Vertex AI Search: Search API Request Count - Enterprise"` (the
    overage/usage line — the "Gemini Enterprise Overage" SKU name guessed
    earlier doesn't exist; this is the real one).
  - A sibling SKU, `"Vertex AI Search and Conversation: Data Index"`, is
    **not** Enterprise-plan-specific and must be excluded — the working
    filter is `service.description = "Vertex AI Search" AND sku.description
    LIKE "%Enterprise%"` (implemented in `BigQueryGeminiBillingRepository`).
  - Plain `service.description = "Vertex AI"` (no "Search") carries raw
    Gemini model token usage (input/output/thinking tokens, grounding tool
    calls, ReasoningEngine fees) — this is pay-as-you-go API consumption, a
    **different product/billing surface** than the seat-licensed Gemini
    Enterprise product, structurally closer to what this project calls
    "Claude API Platform" than "Gemini Enterprise." Deliberately excluded
    from this adapter, not a gap.
- **Per-user:** available for *activity*, not *cost* — the key gap for this vendor:
  - The standard/detailed/FOCUS BigQuery billing export schemas have **no
    user-identity column at all**, at any tier — cost stays aggregated at
    project/SKU level.
  - A *separate* path exists for per-user activity: a restricted,
    allowlist-only "User-Level metrics" view, and a BigQuery telemetry
    export table (`discoveryengine_googleapis_com_gemini_enterprise_user_activity`)
    capturing IAM email identity plus message/interaction counts.
  - Any per-user *dollar* figure would have to be a derived approximation
    (e.g., allocate overage proportionally to message-count share) — never
    a value the vendor reports directly. **Label this clearly as estimated
    in any UI/report if built.**
- **Seat/license counts:** Discovery Engine API confirmed — subscription-details
  GET plus `distributeLicenseConfig`/`retractLicenseConfig`, callable via
  service account. Response includes `licenseCount`.
- **Billing model change (2026-08-17) and SKU-filter finding (live-tested
  2026-11-19).** Gemini Enterprise now runs on per-feature daily quotas pooled
  per edition (for example 160 Assistant queries per user per day on
  Standard, 200 on Plus), with usage above the pool billed pay-as-you-go,
  Claude models billed only pay-as-you-go, a no-license pay-as-you-go edition
  (GA 2026-08-01), monthly spend limits, and prepaid credits for self-serve
  accounts (GA 2026-11-05). A `SELECT DISTINCT service.description,
  sku.description` over each tenant's export since 2026-07-01 found: the
  **only Gemini Enterprise charge for either tenant is the subscription SKU**,
  which the current filter captures, and no overage SKU has posted since
  July. One tenant has `Vertex AI | Agent Platform Compute` and `Agent
  Platform Memory` rows since 2026-09-11 (the Agent Gateway / Memory Bank
  family) at a negligible total, which sit **outside** the filter. The export
  also contains `Invoice | Tax` for both tenants and `Support | ...` fees for
  one, which Meterist leaves out by design (decided 2026-11-20, issue #35, see
  `docs/architecture.md` §5.2), so Meterist totals will not match the Google invoice.
  Sized over 2026-07-01 to 2026-11-19: tax about 9% and 10% of the Gemini figure for
  the two tenants, and one tenant's Enhanced Support (a minimum plus a variable fee)
  about 16%, so its total sits about 26% below the invoice. Above-quota and
  Claude-model SKUs have never been observed. **Implemented (issue #34):** the
  included service/SKU rules are now configuration (Meterist:Gemini:BillingFilter),
  and every extraction warns about non-zero Gemini-looking lines the rules leave
  out. Decision (revised 2026-11-20): Agent Platform compute and memory, raw Gemini model usage (Predictions SKUs) and pay-as-you-go lines are all counted by default, as usage-priced spend; only Data Index storage is ignored. Each is a configurable Include rule that can be moved to Ignore. The pay-as-you-go SKU names are unverified guesses, and watch terms still flag any such line the rules miss. All of it lands in UsageOrOverage in the daily record. **Update (issue #53, 2026-11-20):** the split by kind is now stored in a per-kind breakdown table (seat, overage, Agent Platform, model usage, pay-as-you-go), classified by a configured Category on each billing rule, and tax, support and rounding are recorded in it as non-usage rows that enter no total. See `docs/architecture.md` section 5.1a and the user guide.
- **Newer per-user and licence paths (documented 2026-07 to 2026-11, not
  used yet):**
  - A Cloud Logging **log sink** to BigQuery (Google blog, 2026-07-15) lands
    the `discoveryengine.googleapis.com` user-activity log with the user
    identity in `useriamprincipal`. Its column schema is **unverified**, and setting it up
    creates a sink in the client's cloud project, which needs the client's
    agreement. **Superseded as the primary path (2026-12-16, issue #36):** Meterist reads the log and
    Cloud Trace directly instead, with no change to the client's project; see
    "User-activity log and Cloud Trace" below. The sink is kept only as an optional fallback for history
    older than the 30-day retention (issue #132).
  - `analytics:exportMetrics` (v1alpha) writes aggregate adoption and seat
    metrics to a BigQuery table; quota is 5 calls per day per project. Without
    a start date an export covers the last 30 days, which would mean calling it
    daily and accumulating, the same hazard as `COSTS`. **Qualified 2026-12-25:**
    the REST reference also takes an optional `startDate` of up to 180 days back,
    which may remove that hazard. Untested; see "Gemini analytics: the console
    CSV and the Classic metrics export" below.
  - `userStores.userLicenses.list` (GA v1) enumerates per-user licence records
    filterable by `licenseAssignmentState` (`ASSIGNED`, `NO_LICENSE`,
    `NO_LICENSE_ATTEMPTED_LOGIN`); joined to the activity table it yields
    licensed-but-inactive users and an unmet-demand signal. Whether the
    object carries a last-login field: **yes, `lastLoginTime`** (see below).
  - **Licence roster implemented (issue #37, 2026-11-22) and read live on two test tenants (2026-12-19).**
    `HttpGeminiUserLicenseRepository` reads `GET /v1/projects/{project}/locations/{location}/userStores/{userStore}/userLicenses`
    with the tenant's service account (`cloud-platform` scope), `pageSize=1000` and `nextPageToken`; a blank or repeated token,
    a record with no `userPrincipal` or a malformed body fails the snapshot instead of storing a partial roster. A record is
    `userPrincipal` (the email, and the only identifier, so it becomes the member id), `userProfile` (full name),
    `licenseAssignmentState` (`ASSIGNED`, `NO_LICENSE`, `NO_LICENSE_ATTEMPTED_LOGIN`, `BLOCKED`, deprecated `UNASSIGNED`,
    and the unspecified zero value, which protobuf JSON leaves out), `licenseConfig`, `createTime`, `updateTime` and
    **`lastLoginTime`** (empty until the first login). So the last-login field **does exist**; the roster stores no
    last-login column yet, a follow-up if idle-seat dating wants it. There is no seat type or edition field: the licence
    state is stored as the member's seat type. `NO_LICENSE_ATTEMPTED_LOGIN` applies only to a person's first refused sign-in
    (someone who had a licence and lost it is `NO_LICENSE`), so it is an unmet-demand signal.
    Settings beyond billing live in the stored credential: `DiscoveryEngineProjectId` (required; without it the roster is
    *Skipped*, not failed), `DiscoveryEngineLocation` (default `global`), `UserStoreId` (default `default_user_store`).
    **Confirmed on the first live dry runs (2026-12-19, two test tenants, location `us`):** the default user store id `default_user_store` works;
    the project id (not the number) is accepted; the regional host `https://us-discoveryengine.googleapis.com/` is right for `us`; and no
    `X-Goog-User-Project` header is needed. Before the permission was granted the list returned `403`. **The permission needs a custom role:** reading every
    predefined role's permissions in one call (Google's IAM `roles.list` with `view=FULL`) found `discoveryengine.userStores.listUserLicenses` only in the
    admin and editor roles (`roles/discoveryengine.admin`, `roles/discoveryengine.editor`, `roles/discoveryengine.agentspaceAdmin`,
    `roles/discoveryengine.agentspaceEditor`), none of them read-only, and `roles/discoveryengine.viewer` is not among them. Meterist's setup scripts
    (`scripts/Grant-GeminiRosterPermission.ps1` and `scripts/grant-gemini-roster-permission.sh`) create a one-permission custom role,
    `meteristLicenceRosterReader`, and bind the service account to it (see the user guide). The roster summary groups members by role and a licence
    record has none, so for Gemini it groups by licence state. Not yet done: comparing the roster's counts with the console.
    People with no licence are in the roster but are not seats: `RosterSeatTypes` keeps them out of the seat count and the idle
    list, and `audit seats` notes how many tried to sign in without a licence.
  - Per-user Gemini *dollars* remain unavailable from any documented source:
    no billing export schema has a user column, and per-user quota counters
    are internal.
- **New SKU lines** confirmed on Google's own pricing page: **Agent
  Gateway** billing started **Jul 13, 2026** ($0.085/vCPU-hour, billed as
  Agent Compute); **Memory Bank/Sessions** billing starts **Sep 1, 2026**
  (Agent Storage $0.30/GiB-month + read/write compute).

#### User-activity log and Cloud Trace (researched 2026-12-16, issues #36 and #120)

This is the data behind the model-selection evaluation epic (#120): which prompt a person sent, which model the engine
ran (including when the Auto model picker chooses), and the tokens each model call used. It is evaluation data, not
billing: it does not change any spend figure, and no token-driven per-user Gemini charge has been identified. Findings below
came from the owner's manual spike on a test tenant with **content logging on** and the **owner's own identity**, not a
least-privilege service account. Nothing here has been run from Meterist yet, so statements about what Meterist "will" do describe the plan in epic #120.

**Turning it on (Meterist never does this; it is a client-side setting).** A Discovery Engine v1alpha Engine PATCH with
`?updateMask=observabilityConfig` and a body that sends both `observabilityEnabled` and `sensitiveLoggingEnabled`. The
host is `<location>-discoveryengine.googleapis.com`, or `discoveryengine.googleapis.com` for `global`. Per Google's
reference, `observabilityEnabled=false` makes the other flags ignored, and `sensitiveLoggingEnabled=false` sanitizes the
sensitive fields (prompts and responses). Meterist is a read-only consumer and, by rule, will never send a PATCH.

**The audit log.** `projects/<project>/logs/discoveryengine.googleapis.com%2Fgemini_enterprise_user_activity`. Each
assistant turn is one entry whose `jsonPayload.logMetadata.methodName` is `StreamAssist`.

| Needed | Where it is read |
|---|---|
| App | `jsonPayload.request.name`, `.../engines/<ID>/assistants/default_assistant` |
| User | `jsonPayload.userIamPrincipal`, the person's email (`request.userInfo.userId` and `userPseudoId` were missing) |
| Selection mode | `jsonPayload.response.modelInfo.modelSelectionMode`: `MODEL_SELECTION_MODE_AUTO` or `MODEL_SELECTION_MODE_EXPLICIT` |
| Model that ran | `jsonPayload.response.modelInfo.model`; `requestedModel` appears only on Explicit turns |
| Trace | the entry's top-level `trace` (with `insertId` and `timestamp`), observed as a bare trace ID; Cloud Logging normally returns `projects/<project>/traces/<id>`, so the join must accept both forms |
| Span join key | `assistToken` (equals the span label `gemini_enterprise.assist_token`); Meterist joins on the trace ID and does not read it |
| Prompt | `jsonPayload.request.query.parts[].text` (also `query.text`), present only with content logging on |
| Answer state | `jsonPayload.response.answer.state` (read by the spike's verify script) |
| Response text | `serviceTextReply`; **Meterist reads only its length (from 2026-12-18) and never stores, logs or prints the text** |

The spike's verify script confirms the locations: `timestamp`, `insertId` and `trace` are top-level `LogEntry` fields and the rest are under `jsonPayload`. With content logging off the prompt reads as the placeholder `<elided>`. That the user, model and trace fields
survive in that state is **unverified**; every spike finding was made with content logging on.

**Token usage.** Cloud Logging and Cloud Monitoring do not carry it: Monitoring has no token metric, its `model_id` is
wrong for Auto turns, and its counts do not reconcile with the log, so it is unusable for attribution. Tokens come from
**Cloud Trace v1** `traces.list` with `filter=span:generate_content`, `view=COMPLETE` and `pageSize=100`. A turn's spans
are `AssistantService/StreamAssist` (root), then `invoke_agent core_assistant`, then `generate_content <model>` once per
model call, plus `execute_tool`, `invoke_connector` and `DiscoverySearchService/Search`. A `generate_content <model>` span
has the labels `gen_ai.request.model`, `gen_ai.usage.input_tokens`, `gen_ai.usage.output_tokens`,
`gemini_enterprise.assist_token` and `cloud.resource.id` (which contains the engine and agent, so the app is matched
client-side). Span labels can contain raw control characters, which must be cleaned before JSON parsing; the v1 `spanId`
is decimal.

**Evidence from a full extract (a second tenant, 168 turns in 30 days, 2026-12-18).** The audit entries were exported with only derived
fields (no user, prompt or reply), and Cloud Monitoring's request counts by `model_id` for the same app and days were read.
- *Monitoring is not a third opinion on the answering model.* For Explicit turns its `model_id` is the model the person picked (17 requests, matching the
  audit entries day by day). For Auto turns it says `gemini-2.5-pro` (about 95%) or `gemini-2.5-flash`, names that appear in neither the audit log nor the traces,
  so it looks like an Auto routing label. Its 7 error requests (5 client, 2 server) equal the 7 audit entries that have no `modelInfo`, answer state or agent
  info (failed turns, stored with mode Unknown). It counts about one request a day more than the audit log has entries (background or health requests).
- *Nothing else in the entry varies with the audit-log model.* Every entry has the same data-source shape (`dataStores`, `selectionMode`), no `agentsSpec` and
  `agentInfo` of only `coreAssistant: true`; every Auto turn used the connector.
- *The recorded calls look too small to have written the answer exactly where the two records disagree.* The reply's size was estimated as its length in
  characters divided by 4 and compared with the output tokens of the recorded calls: where the audit-log model and the traced model agreed, the recorded output was at least the
  reply's estimated size in 81% (flash), 86% (one model) and 100% (another) of turns; where the audit log said `gemini-3.5-flash` and the one recorded model was different, only 16%
  of 69 turns, with a median recorded output of about half the reply's size, and those turns also spent about a third of their time in recorded calls against about three quarters.
On this tenant that is consistent with the answer being written by a call the trace does not record, possibly the model the audit log names (Google's page says
`model_info.model` is "the model that the assistant ran for the turn"); **an estimate on one tenant, not proof**, and the next block shows a second tenant does not
settle it. A controlled test (the same prompt in Explicit mode on the audit-log model, against an Auto turn) would still help. Meterist therefore keeps the reply's
**length** (never the text) and shows, per turn and per model pair, whether the recorded output is below the reply's estimated size.

**Evidence from a second tenant (far more turns than the first, 30 days, 2026-12-18).** The same two extracts were read, the audit entries one UTC day at a time so no read is
cut off by a limit, and joined to the stored turns by trace id.
- *Monitoring again gives nothing on the answering model* (`gemini-2.5-pro` or `gemini-2.5-flash` for every Auto turn), and its error requests again matched the entries
  with no `modelInfo`. The audit entries were identical in shape on every Auto turn: no field beyond `model` and `modelSelectionMode` in `modelInfo`, `agentInfo` of only
  `coreAssistant: true`, one data source, an empty `agentsSpec`. Nothing in the entry says how the model was chosen.
- *Most turns where the two records disagreed came from one group of accounts whose traces held a single recorded step* (one `generate_content` span and no other
  step), in a few days of bursty traffic; other accounts on the same days had no such trace. In those single-step traces the recorded output was below the reply's size
  far more often than in traces with two or more steps, and the share of single-step traces rose with load. After that burst nearly every turn named the same model in both
  records, which says little because the audit log named mostly one model in that period.
- *Which model pairs had too little recorded output was mixed.* For two flash models the audit log named one and the recorded call the other, the recorded output was
  mostly too small in one direction and mostly enough in the other, and turns the audit log attributed to an image model had plenty of recorded output. So on turns where
  the two records disagree, **neither can be taken as the model that wrote the answer.**
- On the first tenant none of the turns had a single-step trace, so its disagreements are not explained by thin traces.
Meterist marks a single-step trace as a **thin trace**, gives it a tile and a filter, and leaves it out of the table of recorded output against reply size. A turn whose
answer did not succeed is left out of the reply-length indicator altogether.

**What the audit entry's model field is (checked by hand on one turn, 2026-12-18).** The `StreamAssist` entry's `response` holds `agentInfo`
(on the checked turn only `coreAssistant: true`, so no specialized-agent handoff), `answer`, `assistToken`, `dataSourceInfo` and `modelInfo`; the request holds
`agentsSpec`, `name` and `query`. `modelInfo` held only `model` and `modelSelectionMode` (no `requestedModel` on an Auto turn). Google's usage-audit-log
page defines `model_info.model` as "the model that the assistant ran for the turn", says a specialized-agent handoff is not reported by it, and says
nothing about what the value is in Auto mode or how the log relates to traces. For the checked turn the trace had exactly four spans and one model call,
on a different model, 5.5 seconds and 67 output tokens inside a 102-second turn whose answer was thousands of tokens, and the audit entry's own
timestamp was the trace's start plus its length (the log is written when the turn ends). Across one tenant's 30-day sample of Auto turns the audit-log
model agreed with the traced model every time it named one of two models but in about a quarter of the turns where it named the third, and those
disagreeing turns had far fewer output tokens and a smaller share of their time in recorded calls (a median of about a third against about three quarters).
Consistent with the answer being written by a model call the trace does not record, or with the audit-log value being a default label; **not
established**. The reports therefore call the two "audit-log model" and "models in recorded calls".

**Live check of the span labels (2026-12-18, a test tenant, label names only, 5 traces).** A `generate_content` span carries
`cloud.account.id`, `cloud.platform`, `cloud.provider`, `cloud.region`, `cloud.resource.id`, `gcp.project_id`,
`gemini_enterprise.assist_token`, `gen_ai.conversation.id`, `gen_ai.operation.name`, `gen_ai.request.model`,
`gen_ai.response.finish_reasons`, `gen_ai.usage.input_tokens` and `gen_ai.usage.output_tokens`. It does **not** carry
`gen_ai.usage.cache_read.input_tokens` or `gen_ai.usage.reasoning.output_tokens` (the spike saw those on the `gen_ai` log only), so cache-read
and reasoning tokens are not available from Cloud Trace; getting them needs the `gen_ai` log (issue #133, and whether its `fields` partial
response can leave the message content out is unverified). Meterist reads two of the labels that are there: `gen_ai.response.finish_reasons`
per call (reduced to a short plain word, or words joined by a comma, whether the label is a word or a JSON list; anything else is dropped) and
`gen_ai.conversation.id` per turn (from the model calls; the earliest call's if they ever differ; kept only if it is a plain id). The
conversation id is expected to be the same for every turn of one conversation, which would give the multi-turn grouping (issue #131): that
is **unverified**, as is whether it equals the session id in the audit entry's answer name.

**Join and quirks.** The trace ID joins the audit entry, the (unread) `gen_ai` log and the spans. On one Auto turn the
audit entry's model (`gemini-3.6-flash`) differed from its spans' `gen_ai.request.model` (`gemini-3.5-flash`), so
Meterist will keep both and overwrite neither. One 24-hour sample on a test tenant had 36 turns, 141 model calls and about
10.2 million input tokens. Cache-read and reasoning tokens appear only in the `gen_ai` log, which Meterist does not read
(it holds full prompts and tool, email and document content); reconsidering that is issue #133.

**Retention: 30 days** for traces and for default-bucket logs, the same hazard as the ChatGPT `COSTS` export. Pulls must
run at least monthly, and rows already stored are never degraded by a later, thinner read.

**Roles.** Google's usage-audit page says reading the log needs Logs Viewer (`roles/logging.viewer`) and enabling it needs
a Discovery Engine admin role. **Confirmed live (2026-12-18):** a service account holding `roles/logging.viewer`, `roles/cloudtrace.user` and `roles/discoveryengine.viewer` read the audit log,
the traces and the Engine settings on a test tenant (the same account also held the BigQuery roles). Whether `roles/logging.privateLogViewer` would ever be needed was
not tested, because the reads succeeded without it.

**User identity under workforce identity federation.** Google's IAM audit examples show the workforce principal as
`principal://iam.googleapis.com/locations/global/workforcePools/<pool>/subject/<id>`, and `principalEmail` as an email.
Meterist will parse the part after `/subject/`, lowercase it, and fall back to the whole value. Whether `userIamPrincipal`
in this log has that form, and whether the parsed subject equals the roster's `userPrincipal` email, is **unverified**
(issue #131).

**The read client (issue #123).** `HttpGeminiAuditLogRepository` POSTs `https://logging.googleapis.com/v2/entries:list` with
`resourceNames` of the project, `orderBy` `timestamp asc`, `pageSize` 100 (small, because each entry can carry the prompt and the response) and a filter of the log name, `methodName="StreamAssist"`,
`jsonPayload.request.name:"/engines/<app>/"` and the window, over at most 30 days, following `nextPageToken` and refusing a
repeated or blank token, an unreadable body or any error status rather than return a partial window. It copies out an allowlist
(time, entry ID, trace, app, user principal, selection mode, model, requested model, answer state, session ID read from
`response.answer.name`'s `/sessions/<id>` segment, which is unverified) and the prompt only when `PromptCapture` is on; it reads
only the **length** of `serviceTextReply` (kept as a number, never the text). An entry without a usable trace ID or time is counted and skipped; with capture on, the placeholder
`<elided>` (exactly) sets a flag, and an entry with no text at all is a null prompt, not flagged. Retries and timeouts come from the
standard resilience handler in ServiceDefaults, and on top of that the read paces itself (see **Request quota** below). Whether
Cloud Logging's `fields` partial-response parameter could keep `serviceTextReply` off the wire is **unverified** (to look at in issue #131).
A one-day window was read live (2026-12-17) with the join to traces and no problems.

**Request quota (found on the first live 30-day pull, 2026-12-17).** Reading a 30-day window of a sparsely logged app took more than 64
pages in a row (Cloud Logging often returns short pages that still carry a `nextPageToken`), and page 65 was refused with **HTTP 429**;
the standard handler's three quick retries failed too, so the pull stopped and stored nothing. This is probably Cloud Logging's
per-minute read quota (about 60 requests a minute per project by default, as remembered; **not confirmed** against Google's
quota page or the project's quota console). So `GeminiReadPacing` spaces the requests of a read (1.5 seconds between Cloud Logging
pages, 2 between Cloud Trace pages) and, on a 429, waits for the response's `Retry-After` (a number of seconds or a date; at most
2 minutes) or, when it names no time, 65 seconds, then asks for the same page again, up to 5 times per page before it gives up with a
message that nothing was stored. Whether Google sends `Retry-After` on these 429s is unobserved (the waits seen on the live run were
the 65-second default).

*Live result, 2026-12-17, a test tenant, 30-day window (`turns pull --since 30d`):* about 9,100 audit entries over 92 pages read with
the 1.5-second spacing and **no 429**, so that spacing holds for Cloud Logging. The Cloud Trace read at 0.5 seconds hit 429 at pages 21,
53 and 70 (page 21 twice), each a 65-second wait, then finished; the quick retries of the standard handler succeeded on some pages.
So Cloud Trace's limit is lower than Cloud Logging's and the gap was widened to 2 seconds. About 98% of the turns joined to a
trace and about 2% were stored as having no model-call data (cause then unconfirmed), and two traces
with no turn in the window were ignored.

**What "no model-call data" means (checked on a second tenant, 2026-12-18).** Every one of that tenant's 168 turns in 30 days had a trace in Cloud
Trace; 5 of them (about 3%, all in the first two days of data, four of them Explicit turns on one model) had a trace **with no `generate_content` span**,
which is the only place token counts live, and all 5 answered successfully. Meterist's trace read filters on `span:generate_content`, so it never
returned those traces, and the turns were stored with unknown calls and tokens. So "untraced" meant "no trace with a model-call span", not
"Google recorded no trace"; reports and the console now say **no model-call data**. Whether the other tenant's untraced turns are the same is
likely but unchecked, and the cause (an instrumentation gap early in the data, or turns that make no model call) is unconfirmed. Reading such
traces would need a different filter (for example on the root span), which would also give their duration and non-model steps; that is not done. The standard handler still
makes its own quick retries first, which cost a few more requests against the quota each time it is hit; they are not disabled. A
30-day pull is now slow by design (a minute or two for the log alone).

**The Trace read client (issue #124).** `HttpGeminiTraceRepository` GETs `https://cloudtrace.googleapis.com/v1/projects/<project>/traces`
with `view=COMPLETE`, `pageSize=100`, `filter=span:generate_content`, the window as `startTime` and `endTime` (UTC, at most 30
days), following `nextPageToken` with the same query and refusing a repeated or blank token, an unreadable body or any error
status rather than return a partial window. Raw control characters in the body (they occur in span labels) are replaced by spaces
before parsing. Each trace is reduced to its start (the root `AssistantService/StreamAssist` span, else the earliest span), the
root's duration, and its steps in start order (ties broken by kind, name, duration and tokens, so a re-read never reorders them): a `generate_content` span is a model call (model from `gen_ai.request.model`, else the
span name, with `gen_ai.usage.input_tokens` and `gen_ai.usage.output_tokens`, a missing or non-whole count being null and not zero),
and `execute_tool`, `invoke_connector` and `DiscoverySearchService/Search` spans are tool, connector and search steps named by their
span name. The root and `invoke_agent` spans only frame the turn and are not steps, and spans this version does not recognise are dropped (the `Other` step kind is reserved); no span end or span id is kept. Trace IDs must be plain ids (at most 128 of letters, digits and `_ . : -`) or the trace is skipped and counted. Cloud Trace treats `startTime` and `endTime` as inclusive and matches overlapping traces, so a trace can recur across windows; the reader returns each once and the store upserts by trace ID. A page of 100 complete traces may be slow; whether it fits the standard resilience handler's attempt timeout is untested. No other label is read, except `cloud.resource.id`,
which is used only to drop traces of another app in the project (a trace that names no app is kept for the join to decide). The
`X-Goog-User-Project` header the spike sent is not sent: it was for a person's credentials, and a service account in the project does
not need it. The Cloud Trace read is paced and waits out a 429 the same way as the audit-log read (see **Request quota** above); its own
quota is not known. A one-day window was read live (2026-12-17): six traces for six log entries, all joined.

**The join (issue #125).** `GeminiTurnJoiner.Join` is a pure function from audit entries and traces to the turns to store, and gives the same
turns for the same inputs in any order. It is an **inner join on the audit log**: an entry with no trace (that has a model-call span) is stored as an **untraced** turn, shown as "no model-call data" (calls,
tokens and steps unknown, not zero), and a trace with no audit entry is counted and never stored, which is what keeps another app's turns out when
a trace names no app. Trace IDs are lowercased, so one turn is one key however a source cased it. Several entries for one trace are combined field
by field (the earliest time, the first usable value of each field, the more complete entries first); of several traces for one ID the one with more
steps wins, then the earlier start. The turn's facts come from the entry and its steps, call count (model-call steps only), token totals (a missing or
negative count adds nothing, sums saturate, and the step still shows it missing), start and duration come from the trace; the audit model and the step
models are both kept. The user principal becomes a lowercased user id of at most 256 characters: a `user:` prefix is dropped, an email is its own id, a
workforce principal is everything after its first `/subject/`, and anything else (a `serviceAccount:` principal, a group) is kept whole; the email is set
only when the id looks like one. A blank principal is the user `(unknown)` (counted); a turn first stored under it keeps it, because a stored user is
never replaced. Every text field is cut to its column (a blank one is left out), and an entry whose trace or app ID is blank or too long is counted as
invalid and skipped, so one odd value cannot fail a pull (a test runs worst-case values through the real repository). The prompt's character count is in
UTF-16 units and is 0 when the prompt was not read. The result carries counts only, never a prompt or a user. It has not seen a live entry.

**The observability read (issue #126).** `HttpGeminiEngineSettingsRepository` sends one **GET** of the Discovery Engine v1alpha Engine
(`/v1alpha/projects/<project>/locations/<location>/collections/default_collection/engines/<app>`, the host from the location as for
the licence roster) and reads only `observabilityConfig.observabilityEnabled` and `observabilityConfig.sensitiveLoggingEnabled`. It can
never write: the client is registered behind a handler that refuses any method but GET before a network call is made (tested through the
real registration), and the class itself names no other method. Protobuf JSON omits a false boolean, so
inside a present `observabilityConfig` a missing flag is off; a response with no `observabilityConfig` at all is **unknown**, not off,
because whether a GET returns the field is unconfirmed. When observability is off the content setting is reported off too, as the
vendor ignores it then. `TurnCaptureWarnings` turns the state into plain warnings (observability off, unknown, or capture on with
content logging off) that name no user, prompt or id; a pull that cannot read the settings continues with a warning. The role needed
(a Discovery Engine viewer role) is unconfirmed. It has not run against a live project.

**Console links (issue #128).** `GeminiConsoleLinks` builds, at the moment a file is written and never stored, a link from a turn to its raw
records: `https://console.cloud.google.com/traces/explorer;traceId=<trace>?project=<project>` for Cloud Trace, and
`https://console.cloud.google.com/logs/query;query=insertId%3D%22<id>%22;timeRange=<start>%2F<end>?project=<project>` for Logs Explorer (an
hour either side of the entry). The project comes from the tenant's credential, since a turn does not carry it. **Both URL forms are
unverified**: they follow the forms the console is known to use and have not been opened against a real console. An input that is not a
plain id gives no link, never a malformed one. A BigQuery link needs a log sink or linked dataset and is the optional issue #132.

**Credential settings (issue #122).** Turn capture reads `DiscoveryEngineProjectId` and `DiscoveryEngineLocation` (shared with the
licence roster) plus two optional fields in the stored credential: `AppId` (the engine id; absent means no turn capture) and
`PromptCapture` (default `false`; test tenants only; see the user guide). The licence roster already checks its ids with `GeminiIdentifiers.RequireSafe`, and the turn clients (#123, #124) will do the
same before an id reaches a URL or a log filter.

**Open questions (all unverified).**
1. The IAM roles above, on a least-privilege service account.
2. The `userIamPrincipal` format under the tenant's workforce pool.
3. Whether the audit entry carries a session ID (`answer.name` may embed one), whether the diagnostic link shown per
   prompt and response can be derived from logged fields, and whether thumbs feedback is logged (issue #131).
4. Trace sampling: what share of turns have spans, and the resulting audit-to-trace join rate.
5. Logging and Trace read quotas at a larger tenant (Logging reads are limited per minute).
6. The Cloud Trace and Logs Explorer deep-link URL formats.
7. Whether a GET on the Engine returns `observabilityConfig` (Google's pages show the PATCH).
8. Whether custom agents log through `StreamAssist`; v1 covers `default_assistant` only.
9. Which fields survive with content logging off.

Sources: Google's [observability settings](https://docs.cloud.google.com/gemini/enterprise/docs/manage-observability-settings),
[ObservabilityConfig reference](https://docs.cloud.google.com/gemini/enterprise/docs/reference/rest/v1alpha/ObservabilityConfig),
[usage audit logs](https://docs.cloud.google.com/gemini/enterprise/docs/set-up-usage-audit-logs) and
[workforce identity audit log examples](https://docs.cloud.google.com/iam/docs/audit-logging/examples-workforce-identity).

#### Gemini analytics: the console CSV and the Classic metrics export (researched 2026-12-25, issue #38)

Two ways to get adoption and activity numbers (not spend) out of Gemini Enterprise. Everything here is read from Google's
documentation on 2026-12-25. **No call was made and no file was downloaded**, so none of it is confirmed against a tenant yet.
Neither source is billed spend. Keep three streams apart: the Cloud Billing export for money, these analytics numbers for
adoption and aggregate activity, and the audit log and trace data for individual turns. Never turn tokens into dollars, and
never share an organization's bill among its users and call that reported cost.

**1. The console CSV download (the new Gemini Enterprise administration experience).**
- **Where:** the Analytics page of the admin console has a "Download CSV" action on its *Adoption* tab and on its
  *User-level agent usage* tab. The page documents the dashboard columns; it does not say the file has all of them.
- **Windows:** the last 7, 28 (the default) or 90 complete UTC days. A window ends at the most recent UTC midnight, so today's
  partial day is never in it.
- **Files:** `gemini_analytics_adoption_last_7_days.csv` and `gemini_analytics_user_usage_last_7_days.csv`, with
  `last_28_days` and `last_90_days` for the other windows.
- **Tokens:** the user-level tab has one "token consumption" column, the total LLM tokens consumed by that user's tasks in the
  window. It is one number per user: no model, input/output or cache split is documented.
- **No header contract.** The page gives no CSV column list, so any parser would be written against a real file.
- **Limits stated on the page:** the user table holds up to 1,000 users seen in telemetry plus up to 150 non-deleted
  directory users (guests excluded); the agent table up to 500 telemetry agents plus 50 recently updated organization agents.
  Default log retention is 30 days, so 28-day comparisons and the 90-day window can be incomplete unless retention is
  extended. A dash means zero **or** unavailable (the page does not separate them), and also appears when a filter matches nothing.
- **No programmatic route is documented.** The page mentions no API, scheduled export or BigQuery export (it does not say
  none exists). As documented, this is a manual download.

**2. The Classic export (`analytics:exportMetrics`).**
- **Request:** `POST /v1alpha/projects/{project}/locations/{location}/collections/{collection}/engines/{engine}/analytics:exportMetrics`
  (the reference lists the `global` and `us` hosts). Body: `outputConfig.bigqueryDestination` (required, with `datasetId` and
  `tableId`) and `startDate` (optional: the earliest date, inclusive, read as UTC).
- **Range:** `startDate` cannot be in the future or more than 180 days back (otherwise `INVALID_ARGUMENT`); the reference
  calls 180 days the source data retention window. Left out, it defaults to 30 days before the current UTC date.
- **Asynchronous:** the call returns a long-running operation, checked with `engines.operations.get` until it is done.
- **Permissions:** the Classic guide asks for the Discovery Engine Viewer role plus permission to create the BigQuery dataset
  and table; the OAuth scope can be `cloud-platform`.
- **Quota:** 5 calls a day per project and 25 a day per organization (Classic guide).
- **Append or replace:** not stated. The guide says to use a new table to keep earlier exports.
- **Refresh:** the Classic guide says the metrics refresh about every six hours.
- **Output schema: not described.** The guide's metric definitions are aggregates (total users, DAU, WAU, MAU, 7- and 28-day
  retention, answer and action counts, search and answer success rates, sessions) plus a "User Level" group (user id, total
  messages, messages to Google-made and to the organization's own agents) that is allowlist-only. Whether the export holds any
  per-user rows is not said. These are message counts, not the token and task totals of the new console.
- **How supported it is:** documented, with a REST reference and a worked example, but the guide reads as a one-time manual
  procedure and says nothing about scheduled use, and the reference is `v1alpha`.

**Not known (all of it to be tested):**
1. Which administration experience each tenant is on, and whether the CSV exists there. The pages do not say how the new
   console and the Classic app relate, whether the Classic export covers the same data as the console CSV, or whether the
   Discovery Engine project credentials Meterist already uses for the roster reach the new Analytics page.
2. The CSV header, row types, number and date formats, encoding, and whether chart data is exported.
3. Whether `startDate` really returns every metric for up to 180 days or only some, and how that squares with the 30-day
   logging retention stated for the new console (the two pages do not reconcile them).
4. Whether the Classic output carries per-user fields, and whether a second export into the same table appends or replaces.
5. A stable join key from a user or an agent to Cloud Billing: none is documented.

**What it changes.** Issue #38 and the bullet above assumed an export covers only a rolling 30 days, so it would have to run
daily and accumulate. If `startDate` returns 180 days of real metrics, that hazard shrinks a lot and a much less frequent
run, or a one-off backfill, could be enough. That is the first thing to test.

**How it would fit Meterist (proposed, nothing built).**
- **Window snapshots, not day rows.** `ActivitySummaryRecord` and `UserActivityRecord` are day-grained, so a 7-, 28- or 90-day
  total is never stored as one day, and overlapping windows are never summed. Reuse those models only for metrics an export
  turns out to give per day (a Classic export might). Keep null apart from zero, and keep each vendor's own meaning of active
  user, task, message and session: they are not the same across vendors.
- **Snapshot metadata and integrity.** Record the source edition, report type, window start and end, product surface, any user
  filter, a file hash, row counts, the parser version and the import time. Importing the same file twice must add nothing; a
  filtered export must never replace an unfiltered organization total; a malformed or truncated file must fail and leave earlier
  data alone; a window that may be incomplete because of retention is marked, not read as zero use.
- **The Classic export is a write.** It is a POST that creates a table in the client's BigQuery project, so it falls under the
  rule that Meterist only reads from Google and changes nothing in a client's project. The roster client is wrapped in
  `GetOnlyHandler`, which refuses anything but a GET; that guard stays, and any export call would use a separate, narrowly
  scoped client. A first test needs an explicit go-ahead, a test tenant, an isolated dataset and a new table for each export,
  and the person who owns the project, not Meterist, grants the permissions.
- **Privacy.** The user-level file holds names and emails. Real files stay in restricted local storage outside Git, fixtures
  use synthetic identities, and nothing permanent is keyed by an email alone.
- **Reports it could feed:** seat use (active licensed people over assigned seats, same scope and period; possible unused seats
  flagged for review, never for removal), like-for-like adoption trends, agent activity, and cost per successful task only
  where the definitions line up.

**First-acquisition checklist.**
1. Confirm the edition and that the admin can open the Analytics page.
2. Download both reports for a 7-day, all-surfaces, unfiltered window and note the filters and totals on screen. Repeat for one
   surface and for one selected test user, then a 28-day file, and look at what the 90-day file covers.
3. Inspect the headers, row types, dates, ids, number formats, encoding, missing values and whether chart rows are exported.
   Build sanitized fixtures before writing any parser; accept added columns, reject missing required ones.
4. For `exportMetrics`: one export into an isolated dataset with a `startDate` of about 29, 90 and 179 days back (one table
   each). Compare the dates and columns returned with the console, look for per-user rows, and check one repeat into an
   existing table to see whether it appends.

**Questions for Google (open).** Does the CSV apply to an app on Entra workforce federation, or only to the new administration
experience? Is there a supported service-account route (an API, a scheduled export or a BigQuery view)? Which fields, ids,
units and granularity are in the file, and are the row caps applied before or after a filter? Can the underlying analytics
retention be extended, and what are the refresh delay and the correction policy? Do the tokens cover the underlying model
and tool calls and partner models? Is there a documented per-user or per-agent billing dimension? Does `startDate` return every
metric for the full 180 days?

Sources: Google's [view analytics and export CSV](https://docs.cloud.google.com/gemini-enterprise/client/enterprise/admin/view-analytics)
(new console), [Classic view analytics and export](https://docs.cloud.google.com/gemini/enterprise/docs/view-analytics) and the
[`exportMetrics` REST reference](https://docs.cloud.google.com/gemini/enterprise/docs/reference/rest/v1alpha/projects.locations.collections.engines.analytics/exportMetrics).

---

## Assumptions that rest on data not yet seen (issue #72)

Each of these rules was built on a best guess because the real data did not exist yet. Each is documented and fails safe
(an unexpected value is stored as unrecognized or named in a warning, never silently counted as something it might not
be), and each should be confirmed the first time real data appears. This is a triage list, not a build task: check, tick it
off in issue #72, and fix the rule if the guess was wrong. The queries are read-only; run them yourself (they read
the live database and name no one). Replace `$db` with `"$env:LOCALAPPDATA\Meterist\meterist.db"`.

| Assumption | Status (2026-11-22) | How to check |
|---|---|---|
| Claude key also carries `read:spend_limits` | **Confirmed** by the live test of `/spend_limits/effective` (issue #26, 2026-11-20), both tenants | n/a |
| Claude actor types: `user_actor` is a person; `service_account_actor` and `api_actor` are API keys; `federated_actor` and unknown types are unrecognized | Open: confirm each against a real row when it appears, especially `federated_actor` | Query A, and the warning "actor type other than user_actor, service_account_actor or api_actor" in `extract` |
| ChatGPT actor types: only `ACCOUNT_USER` is a person; anything else is unrecognized | Open: only `ACCOUNT_USER` has been seen | Query A, and the warning that names unrecognized types |
| Gemini pay-as-you-go SKU names (`%Pay as you go%` and `%Pay-as-you-go%` under Vertex AI Search) | Open: no such line seen in a live export | Query B, and the "not counted" warning in `extract` |
| Gemini above-quota and enterprise-overage SKUs | Open: not seen for either tenant | Query B, and `audit gemini-breakdown` |

**Query A: which actor types exist, per vendor** (an unfamiliar value, or a `null`, is what to classify):

```
sqlite3 $db "SELECT r.VendorId, json_extract(j.value,'$.ActorType') AS actor_type, COUNT(*) FROM RawDailyExtractionRecords r, json_each(r.RecordsJson) j WHERE json_type(j.value,'$.ActorType') IS NOT NULL GROUP BY 1,2 ORDER BY 1,2;"
sqlite3 $db "SELECT VendorId, Attribution, COUNT(*) FROM UserDailyUsageRecords GROUP BY 1,2 ORDER BY 1,2;"
```

The vendor ids (the database prints them in upper case; a blank actor type is a `null`) are Claude Enterprise `8f14e45f-ceea-467e-adde-3f82edcd1a11`, Claude API Platform `c9e1a1a0-3b1e-4b8a-9d9e-2f6a1b0c9d22`
and ChatGPT Enterprise `3d6f1c2e-8a4b-4e3a-8b2f-7c5e9a1d4f33`. The second query shows how many per-user rows landed as `Person`,
`ApiKey` or `Unrecognized`: any `Unrecognized` row other than the `unattributed` bucket is a type to classify.

**Query B: which Gemini lines are stored, by kind of charge** (Gemini Enterprise is `a27b6d3c-1f9e-4a7d-9c3b-6e2d8f0a5b44`):

```
sqlite3 $db "SELECT json_extract(j.value,'$.Category') AS category, json_extract(j.value,'$.ServiceDescription') AS service, json_extract(j.value,'$.SkuDescription') AS sku, COUNT(*) FROM RawDailyExtractionRecords r, json_each(r.RecordsJson) j WHERE lower(r.VendorId)='a27b6d3c-1f9e-4a7d-9c3b-6e2d8f0a5b44' GROUP BY 1,2,3 ORDER BY 1,2,3;"
dotnet run --project src/Meterist.Cli -- audit gemini-breakdown --tenant <tenant> --from 2026-07-01 --to 2026-11-21
```

A `PayAsYouGo` category, or any SKU that reads like an above-quota or overage line, is the first sighting: confirm the
service and SKU pattern against Google's own wording and correct the rule in `Meterist:Gemini:BillingFilter`. Lines the
rules do not match at all are not in this table: they are named in the "not counted" warning each extraction prints.

---

## Cross-Vendor Overage & Per-User Matrix

| Vendor | Overage extractable? | Per-user usage? | Per-user $ cost? |
|---|---|---|---|
| Claude Enterprise (seat-based) | Yes, but only if tenant has "usage credits" enabled — otherwise no overage concept exists | Yes | Yes (native) |
| Claude API Platform | N/A — no seat/overage concept, it's all usage-priced | Only where personal or service-account keys are used (otherwise workspace/API-key granularity) | Same: per actor via the new analytics endpoints, per key otherwise |
| ChatGPT Enterprise | Partial — credits via the Daily Usage API; pool size/overage rate still console/contract-only | Yes (Daily Usage API, per user per day) | Credits natively, dollars via the vendor estimate or the configured rate |
| Gemini Enterprise | Yes, at aggregate SKU level via BigQuery | Yes (separate telemetry path, permission-gated) | No — derived/allocated only |

**Implication:** per-employee spend comparison is cleanly supportable today
for Claude Enterprise and ChatGPT Enterprise, partially for Gemini (usage
counts real, cost estimated), and not meaningful for Claude API Platform.
See the Product Design Document's backlog section (§7) for how this
should be sequenced. *Updated 2026-11-19:* per-user data is now documented for
Claude (both products, via the analytics endpoints) and ChatGPT (Daily Usage);
none of it is stored per user yet (Sprint 2).

## Per-Tenant Credential Types Required (v1 vendors)

| Vendor | Credential type | Who provisions it | Notes |
|---|---|---|---|
| Claude Enterprise | Analytics API key | Org primary owner only | `read:analytics` scope, and (live-tested 2026-11-20) the member list and the spend-limit read (`read:spend_limits`) work with the same key |
| Claude API Platform | Admin API key | Org admin | Separate key from Analytics API |
| ChatGPT Enterprise | Workspace Admin key plus the organization ID and, for the Daily Usage API, the workspace ID | Workspace owner/admin | Global Admin Console → Credentials. Scopes: Compliance logging platform → Costs (Read), and Enterprise analytics API (Read) for Daily Usage |
| Gemini Enterprise | GCP service account (JSON key or workload identity) | GCP project owner/IAM admin | Needs BigQuery IAM roles; billing export enabled once per billing account |

Four distinct credential *shapes* per tenant, not one uniform type — the
credential storage design needs to accommodate this from day one.

---

## Deferred / Future Vendor Candidates (not in v1 scope)

Researched 2026-07-21 at the user's request, then explicitly deferred from
v1 — retained here so the groundwork isn't lost if priorities change.

### Microsoft Copilot family

Microsoft has several distinct products under the "Copilot" name with
different billing models — they are not one integration.

- **GitHub Copilot (Business/Enterprise) — the easy candidate if this is ever added.**
  All plans moved to usage-based (token) billing June 1, 2026. The
  **Billing Usage REST API is GA** and returns real dollar amounts:
  `GET /organizations/{org}/settings/billing/usage` (also
  `/ai_credit/usage`, `/usage/summary`), filterable by `year`/`month`/`day`,
  `user`, `model`, `product`, `sku`. Daily, per-user, in dollars. 24-month
  retention. Auth: PAT (classic) or GitHub App with `manage_billing:copilot`
  or `read:org` scope, org-admin permission required. A separate metrics API
  gives engagement stats (active users/repos), not cost. Structurally the
  closest analog to the four v1 vendors — GA, dollar-denominated, simple
  token auth.
- **Microsoft 365 Copilot — a heavier lift, mixed API surface.**
  Usage/activity API is GA via Microsoft Graph
  (`copilot/reports/getMicrosoft365CopilotUsageUserDetail`, v1.0 GA, v2 beta
  adds prompt counts), but it's **activity only** — no dollar cost. Real
  dollar cost for the usage-based "Copilot Credits" components (Cowork,
  Copilot Chat pay-as-you-go, Copilot Retrieval API, SharePoint agents)
  comes from the **Azure Cost Management API** (GA, daily, real dollars, via
  Azure service principal + Cost Management Reader RBAC role), filterable
  by meter/tag. The traditional flat per-seat license fee has **no API at
  all** — console/CSV-export only, same limitation as the products this
  tool is trying to replace.
- **Copilot Studio** — now billed in the same "Copilot Credit" currency as
  M365, via the connected Azure subscription. No Copilot-Studio-specific
  REST cost API; same Azure Cost Management API path as M365 Copilot
  applies, with console-only CSV drill-down for per-environment/agent detail.
- **Security Copilot** — billed via Security Compute Units (Azure meter,
  hourly provisioned + overage); same Azure Cost Management API path. No
  dedicated billing API; granular usage is console-dashboard-only.
- **Copilot for Sales/Service** — no billing API found; deprioritize.

**If this is picked up later:** integrate GitHub Copilot first (GA,
dollar-denominated, structurally identical to the existing four vendors —
just another adapter, no new connector type needed). M365 Copilot / Copilot
Studio / Security Copilot would share one new **Azure Cost Management
connector type** (not a vendor-specific REST adapter like the others), plus
accept that the M365 flat seat-license fee stays a manual figure — it
doesn't fully escape the CSV-export problem this tool exists to solve.

**Decision (2026-07-21):** left out of v1 scope. Revisit only if a real
GitHub Copilot Business/Enterprise or M365 Copilot seat is actually in
paid use for Ecosync or another client — this was speculative
future-proofing, not a confirmed need.
