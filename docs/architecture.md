# Meterist — Architecture Document (Initial)

**Status:** Draft/beginning — no code exists yet. This captures the shape
the implementation should take based on confirmed requirements and research
to date, and flags what's still an open decision rather than asserting
answers that haven't been agreed on.
**Last updated:** 2026-07-21

## 1. Guiding Constraints

These come directly from confirmed product requirements
([`product-design-document.md`](product-design-document.md)) and shape
every layer below:

- **Multi-tenant from day one** — not retrofitted after a single-tenant MVP.
- **Pricing/rate data is versioned config, not code** — two of four vendors
  have already changed billing structure mid-project.
- **Core logic must not depend on the CLI** — a dashboard layer comes later
  without a rewrite of extraction/aggregation logic.
- **Vendor integrations are asymmetric** — four very different native data
  shapes (Analytics API JSON, Admin API JSON, unified Cost API JSON,
  BigQuery SQL rows) must normalize into one internal model.

## 2. High-Level Shape

```
┌─────────────────────────────────────────────┐
│  Presentation layer (CLI today; dashboard    │
│  layered on later — thin, no business logic) │
└───────────────────┬───────────────────────────┘
                     │
┌────────────────────▼───────────────────────────┐
│  Core Library / Service Layer                   │
│  - SpendExtractionService: orchestration (per-   │
│    tenant, arbitrary date range — not locked to  │
│    one week at a time)                           │
│  - Pricing/rate resolution engine                │
│  - Raw persistence (day-grouped, latest-pull-per-│
│    day), then normalization into DailySpendRecord│
│  - Multi-tenant credential resolution            │
└───────┬───────────┬───────────┬───────────┬─────┘
        │           │           │           │
   ┌────▼───┐  ┌────▼────┐ ┌────▼────┐ ┌────▼─────┐
   │ Claude │  │Claude API│ │ ChatGPT │ │  Gemini   │
   │Enterprise│ │ Platform │ │Enterprise│ │Enterprise │
   │ adapter │  │ adapter  │ │ adapter │ │ adapter   │
   └────────┘  └──────────┘ └─────────┘ └───────────┘
```

Each vendor adapter implements a common interface (see §4) so adding a
future vendor (e.g. GitHub Copilot, per
[`vendor-integration-reference.md`](vendor-integration-reference.md)) means
writing one new adapter, not touching the core.

## 3. Multi-Tenancy Model

- `TenantId` is the top-level partition key across data and credentials —
  present on every persisted record (see §5 data model).
- Per-tenant vendor configuration: a tenant may use any subset of the
  supported vendors, with its own seat counts, negotiated rates
  (`VendorRateConfig` with a non-null `TenantId` overriding the public
  default), and billing-cycle alignment.
- Per-tenant credential isolation: four distinct credential *shapes* are
  required per tenant (Claude Analytics API key, Claude API Platform Admin
  API key, OpenAI workspace Admin key, GCP service account) — see §6.
- Cross-tenant reporting (the consulting benchmarking use case) reads
  *across* tenant partitions for the operator's own use, but per-tenant data
  must never be reachable by another tenant's credentials/access path if a
  client-facing view is ever added (see PRD §9 open question).

## 4. Vendor Adapter Pattern

A single interface every vendor integration implements, so the aggregation
engine and everything above it is vendor-agnostic:

```
IVendorSpendExtractor
├── VendorId: Guid   — stable identity; see §3.1 Vendor Identity. Matched to
│                       its normalizer by VendorId, not a display-name string.
├── ExtractAsync(TenantId, DateRange) → RawVendorSpendData
└── SupportsOverage / SupportsPerUserBreakdown (capability flags —
    see the cross-vendor matrix in vendor-integration-reference.md;
    these genuinely vary per vendor, not a gap to paper over)
```

A separate `IVendorSpendNormalizer` (or equivalent mapping step) turns each
vendor's `RawVendorSpendData` into one or more `DailySpendRecord`s, applying
the resolved `VendorRateConfig` (via `IVendorRateConfigRepository`, §8) where
the vendor's own API doesn't already return a usable dollar figure — either
because it returns raw usage instead of dollars (Claude API Platform's
`usage_report`, if used instead of `cost_report`), or because it has no seat
line and no reliable dollar figure at all (ChatGPT Enterprise's `COSTS`
export — see vendor reference). Gemini Enterprise's normalizer is the
counter-example: its BigQuery export already carries dollar cost directly and
ignores `applicableRates` entirely.

### 4.1 Vendor Identity — DECIDED (2026-07-21)

Vendor identity is a stable `Guid` (`VendorId`) plus a CLI-friendly
`VendorShortName` (e.g. `gemini-enterprise`), not the display name — a
rebrand or merger shouldn't orphan historical data or break credential
lookups. The vendor set is small and fixed in code (not tenant-created), so
this is a compile-time `VendorCatalog` (one `VendorIdentity` constant per
vendor: `Id`, `ShortName`, `DisplayName`), not a database table. `ISecretStore`,
`VendorRateConfig`, `DailySpendRecord`, and the CLI's `--vendor` argument all
key off `VendorId`/`VendorShortName`; `DisplayName` is resolved from the
catalog only where shown to a human, and can change freely since nothing is
keyed on it.

**Capability flags matter architecturally, not just descriptively:** e.g.
`SupportsOverage` is `false` for Claude API Platform by design (no seat
concept), and conditionally true for Claude Enterprise (depends on whether
"usage credits" is enabled for that tenant/vendor pairing) — the aggregation
engine must treat "no overage" as a valid, expected outcome for some
vendor/tenant combinations, not an extraction failure.

## 5. Data Model — REVISED (2026-07-22): daily grain, not weekly

For the actual live SQLite schema (exact column types, keys, indexes) rather
than this section's conceptual view, see
[`docs/database-schema.md`](database-schema.md).

Stakeholders confirmed a need for timespan-based extraction (e.g. "backfill
the last 4 months") rather than one-week-at-a-time, so **daily is the
canonical stored grain**. Weekly, monthly, and annual views (including the annual
projection) are query-time
aggregations over daily records, not a separately stored table. Overlapping
extraction timespans need no special handling: the natural key
`(TenantId, VendorId, Date)` means re-extracting an already-stored day is
just another upsert against that same key — identical code path to a new day.

```
DailySpendRecord
├── TenantId (string/guid)
├── VendorId (guid)                  — see §4.1, not a display-name string
├── Date (date)                      — the grain; no WeekStart/WeekEnd
├── SeatFee (decimal)
├── UsageOrOverage (decimal)         — legitimately 0 for some vendor/tenant
│                                       combinations, see §4
├── GrossSpend (decimal)
├── CreditsApplied (decimal)
├── NetSpend (decimal)
└── Source (string, nullable)        — which data source supplied the day, for
                                       vendors with more than one (ChatGPT
                                       Enterprise: costs-export or
                                       daily-usage-api); null otherwise.
                                       Added 2026-11-19.
```

```
VendorRateConfig
├── TenantId (nullable — null = default/public rate applies to all tenants)
├── VendorId (guid)
├── RateType (e.g. "per-seat", "per-million-tokens-input", "per-credit-overage")
├── ModelOrSku (nullable — for token/SKU-level rates)
├── Rate (decimal)
├── SeatCount (nullable int)         — the *billed* seat count (e.g. committed,
│                                       not necessarily active — see the ChatGPT
│                                       Enterprise 50-purchased/12-active
│                                       example in vendor-integration-reference.md)
├── BillingCadence (nullable enum: Monthly/Annual/OneTime)
├── EffectiveFrom (date)
└── EffectiveTo (nullable date)
```

`SeatCount`/`BillingCadence` were added 2026-07-22 alongside the `VendorId`
migration: a seat/license contract term (rate × seat count, billed monthly
or annually) is the same *kind* of versioned tenant+vendor+date-scoped fact
`VendorRateConfig` already models, so it reuses the same
`EffectiveFrom`/`EffectiveTo` versioning rather than a parallel table — a
rate-card change correctly leaves already-computed historical
`DailySpendRecord`s alone. **Not consumed by anything yet**: no v1 vendor
needs it (three return dollars directly; Gemini's seat fee arrives
pre-prorated from BigQuery) — these fields sit defined-but-unused until
Claude Enterprise or ChatGPT Enterprise needs to derive a seat fee from
contract terms rather than a vendor API (the same deferred
`IPricingRateResolver` implementation below).

### 5.1 Raw Data — structurally daily, not a convention

`RawVendorSpendData` groups records by calendar day
(`IReadOnlyDictionary<DateOnly, ...>`) rather than a flat list, so "daily is
the raw grain" is a property of the type itself — every vendor extractor is
required to satisfy this shape, not just encouraged to via a naming
convention. Gemini's BigQuery query aggregates to `(date, sku)` at the SQL
level for exactly this reason, rather than returning hourly rows for later
bucketing in C#.

Raw data is persisted (one row per `(TenantId, VendorId, Date)`, that day's
records as a JSON blob) **before** normalization runs, so a normalization bug
found later can be fixed and replayed against the original pull — this
matters because some vendors have limited retention (Claude Enterprise
Analytics API only goes back to Jan 1, 2026; ChatGPT Enterprise ~120 days),
so the vendor API may no longer have the historical window by the time a bug
is found. **Scope cut:** this keeps only the *latest* pull per day (an
upsert, same semantics as the canonical layer) — not a full audit log of
every historical extraction attempt. A true append-only history is a larger,
separate feature (unbounded growth, different retention story) and is
deliberately not built.

**Per-user usage — table and repository built (2026-11-20, issue #16);
ChatGPT Enterprise (issue #17) and Claude Enterprise (issue #18) populate it, the
other vendors do not yet:**

```
UserDailyUsageRecord              (Meterist.Core.Models; table UserDailyUsageRecords)
├── TenantId, VendorId, Date, UserId   — natural key; UserId is the vendor's
│                                        stable id (or the API key's), not an email
├── UserEmail, UserName           — nullable; personal data, never logged
├── Amount (decimal, USD)
├── Credits (decimal?)            — null where the vendor has no credits
├── Requests (long?)              — requests or messages, whichever the vendor reports
├── IsEstimated (bool)            — true when Amount is derived rather than vendor-
│                                   reported: Gemini would be an allocation, and
│                                   ChatGPT's credit-billed dollars (credits x rate)
│                                   are estimates even at the contracted rate
└── Attribution                   — Person | ApiKey | Allocated | Unrecognized. Claude
                                    API Platform is Person only for personal or
                                    service-account keys, ApiKey for legacy workspace
                                    keys; an actor type Meterist does not know is
                                    Unrecognized and kept out of person-level views
```

A vendor opts in by registering an `IVendorUserUsageNormalizer`
(`Meterist.Core.Vendors`), which turns its raw rows into `UserDailyUsageRecord`s.
`SpendExtractionService` runs it after the daily totals are written (or, for a
dry run, plans it) and adds the counts to the result detail; a vendor with none
registered is simply skipped. `UserUsageBackfill` runs the same normalizer over the
raw records already stored (`backfill user-usage`), so history can be populated
without calling the vendor again.

`IUserDailyUsageRepository` (`Meterist.Core.Persistence`) offers `UpsertAsync`,
`PlanUpsertAsync` (a dry run that writes nothing), `ReplaceDaysAsync` and
`PlanReplaceDaysAsync`, and `GetAsync(tenant, vendor, period)`. An upsert replaces
every field of an existing user-day and never deletes rows missing from the input,
because the vendors return only users with usage. A row exists only for a user-day
with usage, so active users are the distinct `UserId`s on a day. Per-user views must
reconcile to the daily totals; the adapters that populate this table (later issues)
are where that is checked.

**Replacing days (Claude Enterprise, 2026-12-23).** Anthropic revises recent cost
after the fact: usage first reported with no actor or product is later given one,
and November and December 2026 were restated. A stored `unattributed` row then
outlives the report that produced it and the same cost is counted twice. A vendor
that revises days says so by setting `RawVendorSpendData.CoveredDays`, the days its
response is the complete, current answer for (a day with no rows can be one). For
those days `ReplaceDaysAsync` makes the stored rows exactly the response's rows and
removes the rest, in one save; rows on any other day are only inserted or updated.
`CoveredDays` null (the default, and every other vendor) keeps the plain upsert, so
**nothing is ever removed unless the vendor said the day was complete**. The Claude
Enterprise client decides that per 31-day window from `data_refreshed_at`; see
`docs/vendor-integration-reference.md`. The opposite case is a day with a row that
could not be read: it would come out short, and Claude's daily records are overwritten
on every pull, so the Claude Enterprise extractor treats it as unknown and leaves it out
of the pull entirely (no raw rows, daily total, seat fee or per-person rows), keeping
what is stored and reporting it loudly; the options weighed and why are in section 5.5.
The seat fee lives in `DailySpendRecords`, so replacing per-person rows never touches it.

Flagging `IsEstimated` at the schema level (rather than a documentation
footnote) matters — any report/UI built on this later must not present an
estimate with the same confidence as vendor-reported data.

### 5.1a The per-kind breakdown — BUILT (2026-11-20, issue #53)

`DailySpendRecord` separates only the seat fee from usage, so the kinds of charge inside a day (seat,
overage, Agent Platform, model usage, pay-as-you-go, and tax and support) needed somewhere to live.

**Decision: a child table, `DailySpendBreakdownRecords`, of (tenant, vendor, day, category, detail, amount,
`IsUsage`), rather than more columns on the daily record.** The two real tenants showed why: non-seat usage was
about 0.01% of spend on one and absent on the other, so fixed columns would have been almost all zeros, and each
new Google SKU family would have meant a migration. Rows exist only where a charge exists and the category is a
configured label, so a new kind of charge is a configuration change.

- **Classification is configuration.** Each billing rule carries a `Category`; the first matching rule decides it,
  in SQL, by the same rule order that decides inclusion, so the two cannot disagree. A rule with no category falls
  back to classifying the SKU text, so an older configuration and raw rows stored before categories existed keep
  working. The seat fee is now "the rows categorised as Seat" rather than "a SKU containing Subscription".
- **`IsUsage` separates what is counted from what is not.** Usage rows sum to the day's `GrossSpend`; tax, support
  and rounding (a separate `NonUsage` rule list) are stored with `IsUsage` false and enter no total. This is the
  deferred path section 5.2 anticipated, built now at the user's request, so the gap to an invoice is visible.
- **Written by replacing the covered days**, not upserting, so a line a vendor revises or drops does not linger and
  make the breakdown disagree with the total.
- **Optional per vendor.** A vendor opts in by registering an `IVendorSpendBreakdownNormalizer`, the same seam as
  the per-user rows; only Gemini does. Whether ChatGPT credit types or Claude per-model cost deserve the same
  treatment is left open: the table is vendor-agnostic, so nothing here prevents it, but nothing needs it yet.
- **Backfill** rebuilds the rows from raw records already stored (`backfill spend-breakdown`), with no API call;
  tax and support exist only for days pulled since the query learned to return them.
- **Reporting.** `audit gemini-breakdown` reads the table; the client report gains a "Spend by kind of charge"
  section for a vendor with anything beyond a seat fee or any not-counted charge. Weekly totals and projections
  still run on the daily records, untouched.

### 5.2 What counts as spend: tax and support fees — DECIDED (2026-11-20, issue #35)

**Decision: Meterist's figures are usage and seat charges only. Tax and support
fees are excluded everywhere, and the client report says so in its footnote. No
separate non-usage category is built now.**

What was found. Only the Gemini billing export carries these lines (the other three
vendors' APIs report usage or seat cost and no tax or support), and they are not
small. Over 2026-07-01 to 2026-11-19, for the two real tenants:

| Tenant | `Invoice \| Tax` | `Support \| ...` | As a share of the Gemini figure |
|---|---|---|---|
| One | about 9% | none | about 9% |
| The other | about 10% | about 16% (Enhanced Support, a minimum fee plus a variable fee) | about 26% |

Both tenants also have an `Invoice | Rounding Error` line of a cent or two. Tax lands
only on the first of each month; support accrues daily. So a Meterist total can sit
well below the Google invoice, by more than a quarter for the tenant with a support
plan.

Why exclude them:
- **They are not what the report measures.** The product tracks what AI usage and
  seats cost, to compare tenants, vendors and users and to project forward. Tax
  depends on the client's jurisdiction and whether it is recoverable (VAT often is),
  and varies with the invoice, not with anyone's usage.
- **Support is account-level, not Gemini-level.** A Google Cloud support plan is
  priced on the whole billing account and covers everything on it. Charging it to
  Gemini Enterprise would inflate that vendor's per-seat and per-user figures and make
  it incomparable with the other three, whose APIs carry no support fee at all.
- **One definition across vendors.** Excluding both keeps "spend" meaning the same
  thing for every vendor, which the cross-tenant benchmarking depends on.
- **Counting them would corrupt the projections.** Tax is a monthly spike and the
  support fee scales with total account spend, so both would distort the weekly trend
  and annual projections.

How it is disclosed. The report footnote states that tax and support fees are not
included and that a figure can therefore differ from an invoice. The Gemini billing
filter leaves them out of the figures (they match no Include rule), so the numbers are
unchanged; this decision records that it is deliberate. The "not counted" warning does not
mention them: they are recorded as non-usage lines (below) and so count as handled.
Update, same day (issue #53): the non-usage category this section deferred was built, at the
user's request, as rows of the per-kind breakdown (section 5.1a). Tax, support and rounding
are now **recorded** with `IsUsage` false, shown in the report's "Spend by kind of charge"
section and in `audit gemini-breakdown`, and still enter **no total or projection**: the
decision to exclude them from the figures stands, only the invisibility is gone. They are
never inside `UsageOrOverage`.

### 5.3 Rosters: who holds a seat — BUILT for Claude Enterprise (2026-11-20, issue #30)

Spend and usage say what people did; seat counts, idle seats and "who is near their cap" also need to know who
*has* a seat. A **roster** is a vendor's member list, stored as dated snapshots in `MemberRosterRecords` (tenant,
vendor, snapshot date, member id, email, name, role, seat type, added date).

- **Snapshots, because the vendors keep no history.** Each run records who was on the list that day; retaking one
  the same day replaces it, and other days are never touched. The scheduled daily run takes them
  (`meterist roster snapshot-all`, after extraction and the coverage check), so the history is daily;
  `ConfiguredRosterSnapshots` snapshots every vendor that has a roster source and that the tenant has a credential for,
  skips the rest, and keeps going if one fails. Its failure is its own exit-code bit in the wrapper (4), independent of
  extraction and coverage.
- **Opt-in per vendor** through `IVendorRosterSource` (`Meterist.Core.Vendors`), the same seam style as the per-user
  and breakdown normalizers. `RosterSnapshotService` fetches, builds the dated records and stores them, with a dry
  run. Claude Enterprise registers one (the member list works with the key already stored for spend); the ChatGPT
  roster (#28) plugs into the same seam, which is why the table has a nullable `SeatType`.
- **Complete or nothing.** A source must return the whole list or throw, and an empty list is refused: a partial or
  empty snapshot would read as people having left, which would then wrongly mark seats as freed.
- **Personal data.** Names and emails are stored and shown (operator decision) but never logged.
- **Not yet joined to anything.** Seat counts, idle seats and spend-cap views (issues #22, #26, #29) are the
  consumers; this issue only captures the list.

### 5.4 Assistant turns: the model-selection evaluation — PLANNED (2026-12-16, epic #120)

Nothing here is built yet. It is evaluation tooling for test tenants, separate from billing, and it is deliberately
kept out of `SpendExtractionService` so the daily scheduled extraction is untouched.

- **Sources, read-only.** For Gemini Enterprise: the Cloud Logging `gemini_enterprise_user_activity` audit log (one
  entry per assistant turn) and Cloud Trace `generate_content` spans (tokens per model call), joined by trace ID, using
  the tenant's existing service account. No sink or other change in the client's project. Field paths and open
  questions: `docs/vendor-integration-reference.md`, "User-activity log and Cloud Trace".
- **Two tables.** `AssistantTurns` is one row per turn: UTC time, user, selection mode (Auto, Explicit, Unknown), the
  model the audit log recorded, call and token totals, duration, a run label, the trace and log-entry IDs and, only when
  capture is on, the prompt text. `AssistantTurnSteps` holds the ordered model calls, tools and connectors of a turn
  (the model name is stored as seen, with no tiers and no prices). Rows are keyed by trace ID and **upserted without ever
  degrading** a stored row (fewer steps, a placeholder in place of a prompt, or losing the trace never overwrite what is
  there), so they outlive the 30-day source retention.
- **A new seam (built, issue #127).** `IVendorTurnSource` returns turns for a UTC range, and a `TurnPullService` stores them
  (upsert by trace ID, then a read-back that fails naming how many turns are missing, as extraction does for daily records).
  `GeminiEnterpriseTurnSource` is the Gemini implementation: it reads the app's observability settings for warnings, then the
  audit log and Cloud Trace, and joins them. It is
  separate from `IVendorUserActivitySource`, which returns per-day activity counts and has a "covered days"
  replace-the-day contract that does not suit a 30-day-retention, per-turn source.
- **Commands.** A `turns` group: `pull` and `label` (built, issue #127), `list` and `export` (built, issue #128), `purge` (built, issue #130) and `report` (built, issue #129), the separate evaluator HTML report. The standard client report only gets a text-free "Model usage" section when asked for with `report generate --include-model-usage`, because that report is client-facing.
- **Privacy rules.** Prompt text is stored only when the per-tenant `PromptCapture` credential setting is on (off by
  default, test tenants only). It never reaches console output, logs, exception messages, extraction notes, raw-extraction
  blobs, the client spend report, committed fixtures or docs. Responses are never stored, and the `gen_ai` log, which
  holds full prompts and tool content, is not read. The SQLite file holds prompt text in plain form (DPAPI protects only
  the credential), so `turns purge` and careful handling of the file and exports matter.

### 5.5 A day whose cost rows cannot be read — DECIDED (2026-12-23): treat it as unknown, write nothing, and say so loudly

**Decision: a day with a cost row Meterist cannot read is unknown, not empty and not zero. Nothing is written for it (no raw
rows, daily total, seat fee or per-person rows), what is stored for it stays exactly as it was, and the run reports it
prominently instead of looking clean.** Built for Claude Enterprise, where it came up; the rule is general.

**The problem.** Claude Enterprise's daily record is overwritten on every pull (`RequiresMonotonicUsage` is false, because
Anthropic revises recent cost). Two things can leave a day short or empty with no way to tell from the data alone:

- a row whose `cost.amount` is missing, which the client turned into a zero-dollar row (`ParseAmountCentsToDollars(null)` is
  `0`); and
- a row whose `starting_at` cannot be read, which the client already skipped. Its day is unknown, so any day in that 31-day
  window may be short of it, and an empty-looking day in the window may not be empty.

Storing either overwrites a real figure with less, silently, and the run still says `Succeeded`.

**The question that decides it, and that we cannot answer: does a missing amount mean zero, or does it mean something is
broken?** If it means zero, counting it as $0 is exactly right and holding the day back is wrong. If it means broken, $0 silently
corrupts the figure. Evidence: Anthropic's analytics reference says combinations with no usage or cost have no row, so a row that
exists with no amount would be unusual; zero-cost people on a seat plan do appear as rows. On 2026-12-23 a 175-day dry run on each
of the two real tenants (about 3,400 rows) held back no day, so every returned row, zero-cost ones included, carried an amount.
It is rare either way; the choice is about the failure mode, not the frequency.

**Options considered.**

| # | Method | Good | Bad |
|---|---|---|---|
| 1 | **Count it as $0**: the row flows into the daily total as before | Simplest; extraction never stalls; exactly right if a missing amount really means zero; heals on the next clean pull | If the row is broken, a real day is silently understated and reads as `Succeeded`; a client report generated in between carries the low figure; nothing flags it |
| 2 | **Fail loudly**: throw, as pagination already does for a bad cursor | Nothing wrong can be stored; cannot be missed | Coarse: one bad row stops all 175 days for that tenant, including new days and their seat fees, until a code change; if a missing amount can occur legitimately, extraction is broken for good |
| 3 | **Unknown day: write nothing for it** (chosen) | Only the affected days are untouched; a stored figure is never overwritten with less; the rest of the data keeps flowing; heals when a clean pull arrives | Quiet by default (the run still says `Succeeded`), so it has to be made loud (below); a never-stored day is a gap until a clean pull; an unreadable `starting_at` holds back a whole 31-day window; if the omission is systematic those days never fill in; more code |
| 4 | **Keep the higher figure** (like ChatGPT's never-lower rule) | Never loses data | Wrong tool: a new day would store the short figure as if true, and it hides the problem. ChatGPT's rule exists for a different case, a vendor trimming old data |
| 5 | **Store the figure but mark the day provisional** | Keeps the data and labels it; reports could footnote it | A schema change and report changes; #84 already decided not to build anomalous-period flagging for now |

**What we tried, in order.**

1. Per-person replacement (the Anthropic restatement, #168) first kept an unreadable-amount day out of the per-person rows only
   (a $0 row there would have overwritten a real per-person figure), and left the daily total as it was, counting a missing
   amount as $0 (option 1 for the daily total). That was a deliberate decision at the time, for these reasons: the trigger is
   rare, the change is small, and failing could break extraction if a real response ever omitted an amount.
2. A review of #169 pointed out that this was inconsistent: the same days still reached daily normalization as a $0 row, and a
   window with an unreadable day was gap-filled as empty, so a real daily total could still be overwritten with less or with zero.
   The daily total was brought into the same rule: option 3, written into the extractor so a held-back day never reaches the
   normalizer or the upsert, rows and gap-fill alike.
3. Option 3 on its own was quiet. It was then made loud (below). Option 2 stays the defensible alternative if "it can never be
   missed" is ever valued above "it keeps running".

**Why option 3.** Meterist exists to remove silent manual errors, and a quietly understated number in a client deliverable is the
worst outcome here. Option 2 is safe but turns one odd row into a full outage. Option 3 limits the damage to the affected days,
and its one weakness, being quiet, can be fixed by reporting it.

**How it is made visible.** A day that is held back is reported at every level a person or a schedule looks:

- the `extract` output prints a yellow `HELD BACK` line per vendor with a count and the dates (also in `--dry-run`), and the
  vendor's Detail note says what was left unchanged;
- `extract` exits `2` when nothing failed but days were held back (`3` with a failure), so it is not mistaken for a failure and
  not for success. A vendor that fails after its data was read (a later write or the read-back) keeps its held-back days on the
  failed result, so the `HELD BACK` line and the `3` survive the failure; one that fails before that has none;
- the scheduled run folds that into its own code, `16`, with a `WARNING` summary line when it is the only thing wrong (see the
  user guide's table), so Task Scheduler's "Last Run Result" is not `0`;
- `audit coverage` still flags a seat-priced day that was never stored, which is what a held-back first-time day is.

**What would make us revisit.** If a `HELD BACK` line ever appears on a real tenant, find out which case it is (a missing amount
or an unreadable date) from the vendor's raw response, without personal data. If the API legitimately omits `amount` on zero-cost
rows, count a missing amount as $0 again (option 1) and keep the hold-back for an unreadable date. If held-back days become routine
noise rather than a signal, reconsider failing (option 2) instead.

Code: `ClaudeCostPull.UnreliableDays` (the client's finding), `ClaudeEnterpriseSpendExtractor` (drops those days),
`RawVendorSpendData.HeldBackDays` and `VendorExtractionResult.HeldBackDays` (the report), `ExtractionExitCode`.

## 6. Credentials — DECIDED (2026-07-21)

**Reading and writing differ when a file cannot be decrypted (2026-11-20).** An undecryptable or damaged tenant file
is `UnreadableCredentialException` on a **read**, never `null`. `null` means "no credential stored", and callers
treat it as "this tenant does not use that vendor": a read that returned `null` for an unreadable file made extraction
and roster snapshots mark every vendor `Skipped` and a scheduled run exit 0 having collected nothing (the case being
a task running as a different Windows account, which DPAPI cannot decrypt for). A **write** still recovers (treats the
file as empty, with a warning) so an operator can always reset a tenant. `ConfiguredVendorExtraction` and
`ConfiguredRosterSnapshots` report such a failure for that vendor and carry on with the others.
**Decision: DPAPI-encrypted local files for v1, behind an `ISecretStore`
interface, with the specific future cloud backend left open.** Confirmed
requirement: four distinct credential shapes per tenant (Claude Analytics
API key, Claude API Platform Admin API key, OpenAI workspace Admin key, GCP
service account JSON), so whatever storage mechanism is chosen needs to
handle heterogeneous secret shapes, not just uniform API-key strings.

- **v1: one DPAPI-encrypted file per tenant** (via .NET's Data Protection
  APIs / `ProtectedData`), holding whichever of the four credential shapes
  that tenant actually uses as a small JSON payload. Chosen over Windows
  Credential Manager specifically because Credential Manager's per-entry
  size limit (~2.5KB for generic credentials) is tight for a GCP service
  account JSON key — DPAPI-encrypted files handle all four shapes uniformly
  with one mechanism instead of needing two different stores for "short API
  keys" vs. "JSON blobs."
- **Access goes through `ISecretStore`** regardless of backend, so the v1
  choice is swappable later without touching adapter code.
- **DPAPI is intentionally user/machine-scoped** — decryption only works
  under the same Windows user profile on the same machine it was encrypted
  on. This is a feature, not a limitation to work around: it means DPAPI
  **cannot** silently follow this tool into a hosted deployment. The moment
  Meterist runs somewhere other than the operator's own machine, this
  breaks loudly and forces a deliberate migration to a real cloud secrets
  manager, rather than a local-security-model secret store quietly ending
  up in a hosted, multi-tenant-facing environment.
- **Which cloud secrets manager to migrate to is explicitly left open** —
  not pre-committed to Azure Key Vault just because §9/§12 lean toward
  Azure for hosting/auth. Revisit when the deployment model actually
  changes, informed by whatever hosting decision is made at that time.

## 7. Output / Persistence Target — DECIDED (2026-07-21)

**Decision: database + reporting layer, using SQLite for v1.** Of the three
options considered, this was reinforced by the vendor research: three of
the four v1 vendors (Claude Enterprise, Claude API Platform, ChatGPT
Enterprise) already return dollar cost directly from their APIs, so a
database isn't gated on rate-table computation — it's storing what the
API already gives us. Combined with the multi-tenant cross-tenant-query
requirement and the planned dashboard evolution, a database is the only
option that doesn't need bolting-on later.

- **SQLite specifically for v1**, not a server-based RDBMS — this follows
  from the §9 Aspire decision to keep v1 dependency-light (no Docker, no
  AppHost). Introducing a containerized database now would mean running a
  container just to ship v1, undercutting that reasoning. SQLite is a
  single file, zero-config, fully queryable via EF Core.
- **One database file with `TenantId`-scoped tables** — not one file per
  tenant. Per-tenant files would fight the cross-tenant benchmarking use
  case that's the point of multi-tenancy here.
- **Migration path**: "SQLite locally → a server-based RDBMS (e.g.
  Postgres) once hosted" is a well-worn EF Core pattern, left open which
  specific engine rather than pre-committing — same reasoning as §6.
  Requires discipline now: avoid SQLite-specific type-affinity behavior
  (particularly around decimals and dates) so that later migration is a
  provider swap, not a rewrite.
- **CSV/xlsx stays a possible future export view** generated from this database
  (the "xlsx export bridge" backlog item in the PRD), not the primary store.

Regardless of backend, the aggregation engine (§2) depends on a repository
abstraction, not a concrete store, so this decision doesn't leak into
vendor adapter or pricing-engine code.

## 8. Pricing / Rate Resolution Engine — WIRED UP (2026-07-22)

- `IVendorRateConfigRepository` (`Meterist.Core.Persistence`), implemented by
  `EfVendorRateConfigRepository` — replaces an earlier, unconsumed
  `IPricingRateResolver` interface whose single-date, single-`modelOrSku`
  signature didn't compose with `IVendorSpendNormalizer.Normalize`'s
  whole-period `applicableRates` list. `SpendExtractionService` now calls
  `GetApplicableRatesAsync(tenantId, vendorId, period, ct)` once per vendor
  per extraction and passes the real result into `Normalize` — no longer
  "not consumed yet."
- `GetApplicableRatesAsync` returns rows whose `[EffectiveFrom, EffectiveTo]`
  window overlaps the period, for this vendor, where `TenantId` is either the
  requested tenant or `null` (the public default). **v1 policy:** a
  tenant-specific row fully replaces the public default for the same
  `ModelOrSku` — simpler than day-by-day interval merging between an
  override and a default that both partially cover the period. A
  `ModelOrSku` can still have multiple time-versions within what's returned
  (a rate change mid-period, e.g. the confirmed Sonnet 5 rate step-up on Sep
  1, 2026) — callers (normalizers) pick, per day, whichever row's window
  actually covers that day.
- **`CloseOpenEndedRateAsync`** — called by the CLI's `rates set` before
  `AddAsync`, closes out any existing open-ended (`EffectiveTo == null`) row
  in the same scope (same `TenantId`-or-public, `VendorId`, `ModelOrSku`) by
  setting its `EffectiveTo` to the day before the new row's
  `EffectiveFrom`. This is what makes a contract renewal a single `rates
  set` call rather than a manual two-step "close the old row, then add the
  new one" — without it, two open-ended rows for the same scope would leave
  `GetApplicableRatesAsync`'s per-day lookup with an undefined tie-break.
- **`FindNextEffectiveFromAsync`/`FindOverlappingRatesAsync` — added
  2026-08-06** to support backdating a rate without hand-computing its
  boundary date. `FindNextEffectiveFromAsync` returns the earliest
  `EffectiveFrom` already on file for the scope that's later than a given
  date; `rates set` uses it to auto-cap a backdated row's `EffectiveTo` to
  the day before, when `--effective-to` is omitted — the same kind of
  derivation `CloseOpenEndedRateAsync` already does for the forward-renewal
  case, just running the other direction. `FindOverlappingRatesAsync` is a
  general safety net run right before `AddAsync` (after
  `CloseOpenEndedRateAsync`, so a legitimate renewal's freshly-closed
  predecessor doesn't false-positive against itself): the schema has no
  unique constraint preventing two rows in the same scope from overlapping
  (the index at `MeteristDbContext.OnModelCreating` is intentionally
  non-unique, to support the public-default-null-`TenantId` semantics), so
  this is the only thing that stops a bad boundary date from silently
  producing two ambiguous rows.
- **Corrected claim:** this was originally scoped as "not in the critical
  path for vendors whose API returns dollar cost directly," listing ChatGPT
  Enterprise Cost API among them. That assumption didn't survive contact
  with the real schema (see `docs/vendor-integration-reference.md`): the
  `COSTS` compliance-log export has **no seat/subscription line at all** and
  **no reliably-present dollar figure** (`estimated_cost_usd` was absent in
  a real sample). ChatGPT Enterprise is the first real consumer of this
  engine — `ChatGptEnterpriseSpendNormalizer` resolves both a `per-seat`
  rate (prorated daily by `BillingCadence`) and a `credit-to-usd` rate (used
  only when the vendor's own estimate isn't present) from this list, using
  fixed `ModelOrSku` string keys (`ChatGptRateKeys` in
  `Meterist.Vendors.ChatGptEnterprise`) so code and the `rates set` CLI
  command can't silently drift apart. Claude Enterprise/API Platform still
  return dollar cost directly and are expected to remain out of this
  engine's critical path once built.

## 9. Deployment Model & Scheduling — DECIDED (2026-07-21)

**Decision: local deployment for v1, with .NET Aspire adopted in two stages
rather than all at once.**

- **v1 runs locally**, operator-triggered via CLI
  (`meterist extract --tenant X --from 2026-07-01 --to 2026-07-31`). No
  hosted service, no container orchestration required to ship v1.
- **Aspire's `ServiceDefaults` pattern is adopted now**, decoupled from the
  full Aspire AppHost — this is just a shared project wiring up
  OpenTelemetry, health checks, and Polly-based resilience into the CLI/core
  library. It requires no container runtime and no orchestration; it's the
  mechanism behind the observability decision in §10.
- **The full Aspire AppHost (multi-project orchestration, container
  resources, `azd` deployment) is deferred** until the dashboard + scheduled
  worker + database triad actually exists as separate processes (PRD §7,
  v1.x/v2) — that's where Aspire's service-discovery and local-orchestration
  value actually shows up. Adopting it for a single CLI process today would
  add ceremony (AppHost project, Docker Desktop dependency for any
  containerized local resources) without a payoff yet.
- **Implication for §7 (Output/Persistence Target) and eventual hosting:**
  Aspire's turnkey deployment path (`azd up`) targets Azure Container
  Apps/AKS specifically — it is not a cross-cloud abstraction, though the
  container images it produces are portable OCI images. Given Entra ID is
  also the planned direction for future client auth (§12), defaulting
  toward **Azure as the eventual cloud target** is a reasonable, consistent
  choice — flagged here as an implicit commitment worth being deliberate
  about, not an accident of tooling choice.
- **Idempotency requirement carries over regardless of deployment model:**
  re-running extraction for an already-pulled day must be safe — the
  `TenantId + VendorId + Date` natural key (§5) makes this an upsert by
  construction — since at least two vendors' APIs (Claude Enterprise
  Analytics API, Claude API Platform cost/usage reports) explicitly document
  revision windows (data can change for up to 30 days / ~5 minutes after
  initial availability).

## 10. Error Handling & Observability — DECIDED (2026-07-21)

**Decision: adopt OpenTelemetry from day one**, via the Aspire
`ServiceDefaults` pattern described in §9 — traces, metrics, and structured
logs wired into the CLI/core library as NuGet packages, with no dependency
on the full Aspire AppHost. Locally this exports to the Aspire dashboard;
later (once hosted) it can export to Azure Monitor/Application Insights or
any OTel-compatible backend without changing instrumentation code.

This directly addresses the risk that three of the four v1 vendor APIs are
beta or shipped within the last ~2 months — schema drift and transient
failures should be expected, not treated as exceptional. At minimum, v1
needs:

- Per-tenant, per-vendor extraction status (succeeded / failed / partial)
  surfaced somewhere the operator will actually see it — a silent failure
  in a billing tool used for client-facing consulting deliverables is a
  real business risk, not just a bug.
- A clear distinction in logs/output between "vendor returned zero because
  there's genuinely nothing to report" (e.g. Claude Enterprise seat-based
  without usage credits enabled) and "extraction failed" — §4's capability
  flags exist partly to make this distinction mechanical rather than
  something a human has to remember per vendor.

**Activity summaries (2026-11-20, issue #22).** A vendor's own daily active-user and seat counts are a fourth opt-in
seam, `IVendorActivitySummarySource`, stored by `IActivitySummaryRepository` in `ActivitySummaryRecords` (one row per
tenant, vendor, day and product). `SpendExtractionService` calls it after the daily totals, per-user rows and breakdown
are written, so a failure marks the vendor failed without losing spend. Only Claude Enterprise has one so far.

**Spend limits (2026-11-20, issue #26).** Per-member spend limits are current state, not a date range, so like the roster
they are a dated snapshot taken on demand rather than part of `extract`: `IVendorSpendLimitSource`,
`SpendLimitSnapshotService` and `ISpendLimitRepository` storing `SpendLimitRecords` (replace-whole-snapshot, empty list
refused). Claude Enterprise (#26) and ChatGPT Enterprise (#29) have sources, sharing the one model (amounts are in the vendor's own
unit, recorded in `Currency`, and credits are not converted). `ConfiguredSpendLimitSnapshots` takes them for every vendor a tenant
has a credential for (same shape as the roster's), and the scheduled run calls it as `limits snapshot-all` with exit bit 8; a key the
vendor rejects is a failure, not a skip, because the figures cannot be backfilled (#83).

**Per-person activity (2026-11-21, issue #23).** What each person did by product (messages, Claude Code, Cowork, Office) is a fifth
opt-in seam, `IVendorUserActivitySource`, stored by `IUserActivityRepository` in `UserActivityRecords` (one row per tenant, vendor,
day and user; the headline counts as columns and the vendor's whole row as JSON). It is activity, not cost, and sits beside the
per-user spend rows. The vendor serves one day per request, so `UserActivityDayPlanner` picks the days worth asking about
(the newest three, which are revised, and any day with no stored rows where the organisation's own active-user count says
someone was active), and each fetched day is replaced as a whole. Only Claude Enterprise has a source so far.

**Client identifiers stay out of logs (2026-11-21).** The ChatGPT organisation ID and workspace ID identify a client, and the
debug log (on by default for the `Meterist` categories) gets pasted into chats and issues. No ChatGPT log line carries either: the
extractor says only whether each is set, and the Daily Usage and `COSTS` clients log the window and page number, not a URL
(their paths contain the IDs). `ChatGptLogRedactionTests` uses distinctive IDs and fails if one reappears in a line.

**Member-id cursors stay out of logs and traces (2026-11-20).** The roster
endpoints paginate with a cursor that is a member id (`after=<last_id>`), so
their URLs are treated as sensitive. The two roster HTTP clients are registered
through `RosterHttpClients` with `.RemoveAllLoggers()` (no HttpClient-factory
request logging), their requests are marked with `SensitiveRequest.MarkSensitive()`,
and the OpenTelemetry HTTP instrumentation in ServiceDefaults filters marked
requests out of traces entirely. .NET 11 already redacts the query string in
`url.full` and factory logs by default, but that is a switchable framework
default, so this does not depend on it; tests cover both channels.

## 11. Testing Strategy — DECIDED (2026-07-21)

**Decision: a mocking environment, split by vendor integration shape**, since
three of four vendor APIs are beta and one (Claude Enterprise Analytics API)
is explicitly rate-limited (60 req/min org-wide):

- **HTTP/REST vendors** (Claude Enterprise, Claude API Platform, ChatGPT
  Enterprise) — mock via recorded response fixtures (e.g. WireMock.Net),
  captured from real API responses where possible so fixtures reflect actual
  vendor schemas rather than assumed ones.
- **Gemini Enterprise (BigQuery)** — a different shape; not a simple HTTP
  mock target. Wrap BigQuery access behind a repository interface and
  provide an in-memory fake implementation for tests, rather than mocking
  the SQL/gRPC client directly.
- **Live-contract verification, separate from the automated suite:**
  because mocks can silently drift from real vendor behavior as these beta
  APIs evolve, maintain a periodic (not per-commit) check against a real
  sandbox tenant per vendor to catch drift the mocks wouldn't surface.

## 12. Client-Facing Authentication (Future Phase) — Direction Set (2026-07-21)

Not a v1 requirement (see PRD §6/§9 — v1 is operator-only, clients receive
output rather than logging in), but a direction has been set so future work
doesn't have to re-litigate it:

- **Tentative default: Entra ID as the identity provider, via
  Microsoft.Identity.Web** (Microsoft's own ASP.NET Core library for Entra
  ID integration), rather than standing up a separate authorization-server
  product in front of it. Microsoft.Identity.Web supports multi-tenant
  sign-in directly — relevant here since each client organization would
  likely authenticate against *their own* Entra ID tenant, not a shared one.
- **Duende IdentityServer was considered and deliberately not chosen as the
  default**, for two reasons worth remembering if this is revisited:
  1. **Licensing**: Duende IdentityServer is a commercial product (since
     2022) — its free tier is scoped to dev/test or small-business revenue
     thresholds. This is a consulting business tool, so production use would
     likely require a paid license.
  2. **Not clearly needed**: Duende's value is being your *own* token-issuing
     authorization server — worthwhile when federating multiple upstream
     IdPs, or when multiple first-party apps/APIs need one centralized
     issuer. The concrete need here ("let a client org's own Entra ID users
     see only their org's data") doesn't require that extra layer.
- **Revisit Duende only if a concrete gap appears** — e.g. a client without
  an Entra ID tenant needs to log in some other way, or multiple internal
  services need one centralized token issuer beyond what Entra ID's app
  registration model provides directly.
- Note the incidental synergy with §9: an Entra ID app registration would
  likely already be needed for Graph/Azure Cost Management auth if Microsoft
  365 Copilot is ever added as a vendor (see
  [`vendor-integration-reference.md`](vendor-integration-reference.md)) —
  the same tenant app registration could plausibly serve both purposes.

## 13. Open Decisions Summary (for sprint planning)

| Decision | Status | Blocks |
|---|---|---|
| Output/persistence target | **Decided 2026-07-21** — database + reporting layer, SQLite for v1, migrate to a server-based RDBMS (engine TBD) once hosted (§7) | Repository layer implementation can now start |
| Credential storage backend | **Decided 2026-07-21** — DPAPI-encrypted local files behind `ISecretStore` for v1; future cloud secrets manager product intentionally left open, not pre-committed to Key Vault (§6) | `ISecretStore` implementation can now start |
| Deployment model & scheduling | **Decided 2026-07-21** — local v1, Aspire ServiceDefaults now, full AppHost deferred to dashboard/worker phase (§9) | Unblocked now that output target is also decided |
| Observability | **Decided 2026-07-21** — OpenTelemetry via Aspire ServiceDefaults, decoupled from full Aspire (§10) | Unblocks day-one instrumentation of vendor adapters |
| Testing strategy | **Decided 2026-07-21** — WireMock.Net for HTTP vendors, in-memory fake for Gemini/BigQuery, periodic live-contract checks (§11) | Unblocks writing the first vendor adapter tests |
| Client-facing auth (future phase) | **Direction set 2026-07-21** — Entra ID + Microsoft.Identity.Web tentative default over Duende (§12) | Not a current blocker; informs future auth work only |
| Eventual server-based DB engine (post-SQLite) | Open, intentionally deferred (§7) | Only matters once hosted; no v1 impact |
| Eventual cloud secrets manager product (post-DPAPI) | Open, intentionally deferred (§6) | Only matters once hosted; no v1 impact |
| Eventual cloud hosting target | Implicit lean toward Azure (via Aspire + Entra ID choices, §9) — not explicitly confirmed | Worth an explicit sign-off before any cloud-specific code is written |
| ChatGPT Enterprise Cost API exact schema | Needs a spike with a real Admin key | ChatGPT Enterprise adapter implementation |
| Tax and support fees in the totals | **Decided 2026-11-20** — excluded from every total and projection, disclosed in the report footnote, and recorded as non-usage breakdown rows (§5.1a, §5.2) | Nothing |
| Per-kind breakdown shape (issue #53) | **Built 2026-11-20** — a child table of (day, category, detail, amount, `IsUsage`), configured categories, Gemini only for now (§5.1a) | Whether ChatGPT credit types or Claude per-model cost want the same, not needed yet |
| Ecosync Claude Enterprise "usage credits enabled?" status | Needs confirmation | Whether the Claude Enterprise adapter should expect any overage data for that tenant |
