# Client Spend & Benchmark Report — how it's built

This documents the Client Spend & Benchmark Report: what it contains, how it is
generated, and the design conventions it follows. The report is produced by the
`report generate` command from the data Meterist has already extracted; the
populated HTML is **intentionally excluded from version control** — see the
privacy rule below.

## Generating a report

```powershell
dotnet run --project src/Meterist.Cli -- report generate --tenant <tenant-id> --tenant <another-tenant-id> --from 2026-07-01 --to 2026-11-18 --out artifacts/<name>.html
```

- `--tenant` is repeatable; each tenant becomes a column or row group in the report.
- `--from` / `--to` are inclusive. `--out` defaults to
  `artifacts/client-spend-benchmark-report.html`, and the folder is created if
  needed. Use a dated file name so earlier reports are kept for comparison.
- `--period week|month|quarter|year` (default `week`) chooses what the spend table is grouped by; see
  [Grouping the spend table](#grouping-the-spend-table).
- **`report generate` only reads the database; it never calls a vendor.** Run
  `extract` first (see the [user guide](user-guide.md)) or the report reflects
  whatever was last stored. Before trusting a report, run
  `audit coverage` over the same window: a missing day on a seat-priced vendor
  silently understates the totals.
- The aggregation lives in `Meterist.Core.Reporting` (`ReportDataAggregator`),
  and the HTML is rendered by `ClientBenchmarkReportRenderer`. All figures,
  including the weekly buckets and projections, are computed in code, not by
  hand.

### Generating the whole set with one command

```powershell
./scripts/Generate-ClientReports.ps1
```

For each tenant (default `zelleri` and `ecosync`) this writes, under `artifacts/`:

| File | What it is |
| --- | --- |
| `<tenant>-<to>.html` | the weekly report, from `-From` (default 2026-07-01) to `<to>` |
| `<tenant>-<to>-monthly.html` | the same window with the spend table grouped by calendar month (`--period month`) |
| `model-usage/<tenant>-<to>-model-usage-mtd.html` | the **month so far** (the month `<to>` is in, from its first day to `<to>`) with the opt-in [Model usage](#model-usage-opt-in) section |
| `evaluation/turns-<tenant>-<to>-mtd.html` | **only with `-EvaluatorReports`**: the prompt-level evaluator report (`turns report`) for the same month so far |

`<to>` is `-To`, which defaults to **yesterday**, the last complete day. The reports only read the database, so let the
[daily run](user-guide.md#running-extraction-on-a-schedule) (or `RunScheduledExtraction.ps1`) store the days first. The script builds once, runs
`audit coverage` over the window and prints any missing day (a gap on a seat-priced vendor understates the totals; the reports are still generated),
generates the reports, and ends with a table of what was written. Options: `-Tenants`, `-From`, `-To`, `-OutDir`, `-PullTurns`, `-EvaluatorReports`,
`-SkipModelUsage`, `-FailOnDecrease` and `-DryRun` (print the commands and run nothing).

- **The comparison with the last report is pinned.** Before it generates anything, the script picks each tenant's newest earlier manifest (the one
  Meterist itself would choose, for that tenant alone) and passes it as `--compare-to` to both that tenant's weekly and monthly report. Left to
  the default, the monthly report would be compared with the weekly one written seconds earlier and show nothing changed.
- **The month-to-date reports live in their own `model-usage` folder** so that their short windows never become the baseline of the full reports
  (the baseline is the newest manifest in the output folder). Their own comparison chain is the previous month-to-date reports.
- **The Model usage section and the evaluator reports read the assistant turns already stored**, which the daily run does not refresh. `-PullTurns` first runs `turns pull`
  for each tenant from the start of the month (never earlier than Google's 30 days). It reads Google's logs and traces, which is slow for a tenant with
  many turns and waits out Google's read quota, so it is off by default; a tenant with no turn capture set up fails the pull, which is reported but does not stop the reports.
  The month-to-date file is a complete report of the month so far with that section added.
- **`-EvaluatorReports` adds the prompt-level evaluator report** (`turns report`, see the [user guide](user-guide.md)) for each tenant, for the same days as the
  month-to-date reports, to an `evaluation` folder beside them, overwriting an earlier run's file of the same name. **It holds user identities and prompt text: it is for the evaluation
  team only and must never be sent to a client.** A report of more than about 3,000 turns is large and slow to open (the dashboard at its top still covers every turn). With
  `-PullTurns` the turns are refreshed first, even when `-SkipModelUsage` leaves the model-usage reports out.
- **Exit code:** `0` when every report was written, `1` when one could not be generated, `2` when all were written but `-FailOnDecrease` found a figure that fell since
  the last report.
- The files hold client data (and the model-usage ones counts of a client's assistant use): they stay under the git-ignored `artifacts/` folder.

### Grouping the spend table

With months of data the weekly table gets wide, so `--period` groups the **spend table** (section 7 below) by calendar
**month**, **quarter** (Jan–Mar, Apr–Jun, Jul–Sep, Oct–Dec) or **year** instead of by week:

```powershell
dotnet run --project src/Meterist.Cli -- report generate --tenant <tenant-id> --from 2026-07-01 --to 2026-11-21 --period month --out artifacts/<name>.html
```

- Each column is the sum of the stored days in that calendar period, and the section heading and total row take the period's
  name ("Monthly spend by vendor", "Total monthly spend"). A column cut short by where the report starts or ends is marked
  with an asterisk. A column with no stored record for a vendor shows a dash, not $0, as an empty week does.
- **Only the spend table changes.** The annualized projections stay weekly whatever the period is, because a week gives the
  most points to average and trend over (a trend over five monthly points means little, and a year has none), and so the
  projection figures are identical across `--period` values. The manifest and the report-to-report comparison also stay
  weekly, so a monthly report can be compared with a weekly one. A footnote says so.
- The vendor rows show **variable** spend. The seat licence charges follow as one row per vendor that has them
  (for example "Claude Enterprise seats") and a **Total committed (seat licences)** row (see section 7 below); the
  grouping applies to all of them.
- Seat charges are accrued daily, and a note under the table says so. An annual seat charge is its annual price divided by
  the days in the year, so a shorter period shows a slightly lower seat figure (a 30-day month against a 31-day month); a
  monthly seat charge is its monthly price divided by the days in that month, so every full month shows the same figure.
- A year column is a single partial column until a full calendar year is covered.
- An unknown value is rejected with a message naming the four choices.

### Model usage (opt-in)

`--include-model-usage` adds a **Model usage** section after the per-user sections: for each tenant with captured Gemini assistant turns
in the report period (the model-selection evaluation, epic #120), counts of how the model was chosen (Auto or Explicit), which model the
vendor's audit log recorded for each turn, and which models appear in the recorded model calls, with their turns, calls and input and output tokens, plus how many
turns had no model-call data and how often the audit-log model was not one in the recorded calls. **Counts only:** no prompt, no person, no trace ID and no price
(the only Gemini Enterprise charge seen for current tenants is the seat subscription, so this is evaluation data, not spend). It is **off by default** because the report goes to the
client and evaluation traffic may not belong in it, it sits outside every spend figure and projection, and it is built after the
manifest, so it never changes a report diff. The prompt-level evaluator report is a different report (`turns report`, see the user
guide), which holds prompts and users and must never be sent to a client.

### Comparing with the previous report

Each run also writes a **manifest** beside the report: `<report name>.manifest.<UTC timestamp>.json`,
holding the report's period and, per tenant, vendor and week, the seat fee, usage or overage, gross total and
days stored. It is client financial data like the report, so it lives under the git-ignored `artifacts/` and
is never committed. A manifest is never overwritten by a later run, even one in the same second (it is created
exclusively and takes a `-002`, `-003` suffix if the name is taken), so the figures that last looked right
survive a run that shows them gone.

On the next run Meterist finds the newest manifest **in the output folder for the same set of tenants**
(whatever the earlier report was called) and compares the weeks both reports cover. The result appears in the
report as "What changed since the last report" and in the command output.

- A figure counts as moved only past a tolerance (default **$0.50**, `--diff-tolerance`), so cent-level noise
  does not alarm. Seat fee, usage and gross are each checked.
- A **decrease** is marked most strongly and listed first. Stored usage is not supposed to fall (the
  never-lower rule and the post-write read-back guard two causes), so a fall in any vendor week needs an
  explanation. This is the independent check that caught the ChatGPT retention overwrite.
- **A whole week that disappears is a decrease.** If the previous report showed a week with money in it, the new
  report's own period covers that week in full, and it is no longer there, that is data that went away and is marked
  "week missing" (its figure now $0). Only a week that sticks out of the new period (a later `--from`) can
  legitimately be absent.
- **Not changes:** a week that is new in this report, or aged out of its period; and a week the two reports count over different
  days. If the new report covers every day the old one did and more (a trailing partial week that has since
  completed), a rise is expected and only a fall is reported; if it covers fewer or different days (a later
  `--from`) the week is counted as not comparable, not flagged.
- **Not compared at all**, with the reason shown in the report: the previous report covered a different set
  of tenants, the manifest is a version this build does not read, or it is corrupt, incomplete or unreadable (every
  tenant, vendor and week entry must be present and well formed).
- `--compare-to <manifest>` names the baseline (it must exist). Use it to pin a known-good report after a run
  that moved something, since the default baseline is the newest one, which may by then include the change.
- `--fail-on-decrease` makes the command exit non-zero when any figure fell. Without it a decrease only warns
  and exits 0, because the report is still written and a person has to judge whether the drop is real.

The diff compares weekly totals, not the projections, which move legitimately with the choice of weeks.

## Privacy rule — read this first

`artifacts/` is gitignored on purpose (see `.gitignore`). Anything placed
there can contain real per-tenant financial data pulled live from vendor
APIs. Treat it exactly like `env/`:

- Generate reports locally under `artifacts/` and stop there.
- Never `git add` or otherwise stage a populated report.
- If a report needs to be shared outside this repo, that's a manual,
  deliberate action by the user — not something a coding session does on
  its own.

## What the report covers

The current version is the "Client Spend & Benchmark Report" — insights #1
(TCO rollup), #2 (cross-tenant benchmarking), #3 (concentration risk), and #9
(audit/reconciliation status) from `docs/project-status-summary.md` §2,
bundled into one page:

1. **Masthead** — title, tracked date range, tenants/vendors covered, a
   DRAFT status chip if the report isn't ready for client eyes yet.
   The report separates the **committed** part of the spend (seat licence
   charges, which are predictable) from the **variable** part (usage, and
   overage beyond what the seats include). Claude API Platform has no seat
   charge, so it is variable only. The stored columns stay `SeatFee` and
   `UsageOrOverage`; only the presentation changed, and committed + variable is
   always the gross figure. The report manifest and the report-to-report
   comparison are unaffected.
2. **KPI cards** — total tracked Gross Spend per tenant, vendor count, date
   range, average $/day, and the committed and variable parts with the
   variable share.
3. **Vendor ledger table** — per-vendor $ comparison across tenants, with
   the committed and variable parts and the variable share called out.
4. **Headline finding callout** — one genuinely interesting cross-tenant
   fact worth surfacing prominently (e.g., identical seat cost but a large
   usage-intensity gap between two tenants). Pick this from whatever the
   data actually shows — don't force one if nothing stands out.
5. **Concentration risk** — a segmented bar per tenant showing vendor mix
   %, with a risk flag if any single vendor exceeds roughly 70–75% of that
   tenant's tracked spend, or a "diversified" flag if not.
6. **Committed charges and contract terms** (the former rate card) — per
   tenant/vendor pairing: the currently-active rate lines (rate type, SKU,
   rate, cadence, seat count, effective-from date), the **seat history**
   (every seat row that applied during the report period, so a seat added in
   steps shows each step), the **committed cost per year** (seat count × rate,
   × 12 for a monthly rate, from the rate in force on the last day) and the
   **committed charges in the period** (the accrued seat fees). This is
   deliberately **not** a per-vendor table — the same vendor can have a
   different seat rate and a different overage rate per tenant (confirmed
   real-world case: zelleri and ecosync both run ChatGPT Enterprise at 50
   seats but different seat rates and different credit-to-USD rates), so
   rows are one per (vendor, tenant) pair, labeled `Vendor (tenant)` to
   match the row-label convention already used in the audit table below.
   Not every vendor has a seat rate to show. **Claude API Platform** is
   pure usage-based pricing and says "No seat charge — usage only".
   **Gemini Enterprise's** seat charge arrives prorated in the BigQuery
   billing export rather than from a configured `VendorRateConfig` row, so
   the card shows the seat charge Meterist **observed** (period total, days
   and average per day), labelled as not a contract rate, and has no
   committed-per-year figure. A vendor with spend but no seat rate yet says so.
   There is no term-end or renewal date, because the rate rows do not carry
   one (see `docs/vnext-contract-model.md`).
7. **Weekly spend by vendor** — per tenant, Wednesday-to-Tuesday weekly
   buckets. The vendor rows show **variable** spend (usage and overage); the
   seat licence charges are listed per vendor below them (one "… seats" row for
   each vendor that has a seat charge; Claude API Platform, which is usage
   only, has none) and summed into a **Total committed (seat licences)** row,
   and the total row is the two added, so it still equals the gross spend. A week cut short by where the report starts or ends (a short first
   week, or a trailing week that hasn't fully elapsed) is marked with an asterisk and explained beneath the table.
   With `--period month`, `quarter` or `year` the table is grouped by that calendar period instead (see
   [Grouping the spend table](#grouping-the-spend-table)).
8. **Annualized cost projection** — per tenant and vendor, a **committed**
   figure per year plus three scenarios for the **variable** part
   (flat, trend-adjusted, latest-week annualized), with a total row that adds
   the committed figure to each scenario. The committed figure has no trend
   scenarios, since it changes only when the contract does. The scenarios are computed only from weeks
   that lie **fully inside the report period**, the same rule for every vendor
   (`ProjectionEligibility`). A report that starts or ends mid-week has a short
   first or last week; it stays in the weekly table and in the actual totals but
   is left out of all three projections, because a short week averaged in with
   full ones drags the average and the trend down even when every requested day
   is stored. Any ChatGPT Enterprise week with missing days is left out as well
   (a separate rule, see the footnote rules below). Start a report on a
   Wednesday to include its first week. Fewer than one full week gives no
   projection (shown as a dash). **The seat part comes from the contract:** where a
   `seat` rate is configured with a seat count and an annual or monthly cadence
   (Claude Enterprise, ChatGPT Enterprise), the committed figure is
   `SeatCount × Rate` of the rate in force on the report's last day (× 12 for a
   monthly rate), because projecting past weekly seat fees lags every seat
   change. Only the variable part is projected from the weekly series. Without a usable rate (none configured,
   no seat count, a one-time cadence, or Gemini Enterprise, whose seat fee comes
   prorated from the billing export) the committed figure is the weekly seat
   average × 52, and it is shown as one figure, not three scenarios. This also removes a small standing bias: weeks × 52 is 364
   days, so a constant annual charge used to project at 364/365 of its price. The
   footnote names the vendors it applied to. **Quiet weeks count as zero for a
   usage-priced vendor:** Claude API Platform stores nothing on a day without
   usage, so a week with no record at all is a week of no usage. Each such week
   that lies fully inside the report period is included at $0 in the three
   scenarios (`ProjectionEligibility.ProjectionWeeks`), so a vendor whose usage
   has stopped does not keep projecting its earlier busy weeks. A leading or
   trailing partial week is still left out, empty or not; a vendor with no record
   in the whole period still shows dashes; seat-priced vendors are unchanged (a
   missing day is a gap that `audit coverage` flags). The weekly table and the
   manifest still show only weeks with a record. The Trend-adjusted figure is
   floored at $0, since a falling series can otherwise fit a negative projection.
9. **Audit & reconciliation status** — per vendor, how the numbers were
   verified (currently: manual comparison against the vendor's own console
   at build time, not yet automated) and a forward-looking note on the
   planned `meterist audit` command (insight #9).
9a. **Spend by kind of charge** — for a vendor with anything beyond a seat fee, or any not-counted charge
   (tax, support), a table of the stored per-kind breakdown: the usage kinds the figures count, and the not-counted
   kinds that are on the vendor's invoice but in no figure or projection. Omitted for a tenant where nothing
   is notable. A kind under half a cent (invoice rounding) is not listed, though it stays in the
   subtotals, and does not by itself make the section appear. Informational: the weekly figures and
   projections do not use it.
9b. **People sections** — four sections that sit between the spend sections and the projections, each left out when
   the stored data has nothing for it. They **name people** (name and email), by operator decision, so a populated
   report is personal data (see the privacy rule above). Per-user dollars are **usage only**: a seat fee is a flat
   charge and is not attributed to individuals.
   - **Active users and seat utilization** — per tenant and vendor: billed seats (from the rate configuration), the
     vendor-reported seats (its assigned-seat count where it gives one, otherwise the roster size), roster members,
     people active and idle in the 30 days ending on the last day of the report, utilization against billed seats and
     against the roster, and the vendor's own daily, weekly and monthly active users where it reports them (Claude
     Enterprise). Seat drift, unused billed seats and any data caveat (no roster, usage stored only from part-way
     through the window, usage that ends early) are noted beneath, with the same rules as `audit seats`. A vendor with
     no assessable idle data shows a dash, never a zero.
   - **Top consumers by spend** — per tenant, the ten people with the most usage dollars across all vendors, matched by
     email (case-insensitive) where a vendor gives one, with each vendor's share. Usage attributed to an API key or left
     unattributed is not a person's spend and is left out, and so is anyone with no usage dollars (on a seat-based plan
     cost is zero by design, so use shows in requests, in the next section).
   - **Usage by person** — beneath each vendor's aggregate: each person (named) with spend, credits, requests and days
     active, the first 25 rows then the rest summed in one line, and a total. Each table says where its figures come
     from and ends with a reconciliation line comparing the per-user total with the vendor's aggregate usage for the
     same days (`Reconciles`, or `Does not reconcile` with the difference), and how many usage days have no per-user
     rows. Rows are labelled: **(est.)** for a price estimated from credits (ChatGPT) or an allocation, **API key
     (key-level)** for usage the vendor attributes to a key (Claude API Platform workspace keys), and **Unattributed** for
     usage the vendor did not tie to anyone.
   - **Idle seats** — per tenant and vendor, the rostered people with no activity in the 30 days, longest idle first, with
     role, seat type and last active day before the window (`none stored` means no earlier activity is on file, not that
     there was none; for Claude Enterprise it is the later of the last spend row and the last activity row). Up to 40 are listed.
     Where a seat rate is configured, a line puts a dollar figure on them: the idle seats × the per-seat annual cost, as
     committed seat charges a year at the contract rate.
10. **Footnote** — methodology and caveats: what "Gross Spend" means, that tax
   and support fees are not included (so a figure can differ from an invoice;
   see `docs/architecture.md` §5.2), why
   date ranges can differ by vendor within a tenant, which vendors are
   excluded and why, and any zero-activity vendor explained (new account vs.
   missing pull).
   Two ChatGPT Enterprise notes are built from the data rather than fixed
   text: how many days each tenant has from the Daily Usage API versus the
   `COSTS` export (from `DailySpendRecords.Source`), and which weeks, if any,
   were left out of the trend projections. A ChatGPT week is left out only
   when a day inside the report period has no stored record (the vendor is
   seat-priced, so every real day has a record). A week that is short only
   because the report starts or ends midweek is not treated as missing data
   (it is handled by the partial-week rule above), and a complete first week
   is real data and is included.
   A general **partial-week note** is built from the data for every vendor: it
   says what day of the week the report starts and ends on, which first or last
   week was left out of the projections, and, per tenant, which vendors were
   affected. When the report starts on a Wednesday it says so and that no first
   week was left out.

## Data sourcing

The report is built from Meterist's own SQLite store
(`%LOCALAPPDATA%\Meterist\meterist.db`), specifically `DailySpendRecords`
and, for the rate card, `VendorRateConfigs`; the people sections also read `UserDailyUsageRecords`,
`MemberRosterRecords` and `ActivitySummaryRecords` (all stored by `extract` and `roster snapshot`, so `report generate`
still never calls a vendor). The queries below are what the
aggregator is equivalent to. They are kept as a way to **spot-check a report
against the database**, not as a process to follow by hand. Per-tenant
aggregate:

```sql
SELECT TenantId, VendorId, COUNT(*), MIN(Date), MAX(Date),
       ROUND(SUM(GrossSpend), 2), ROUND(SUM(SeatFee), 2), ROUND(SUM(UsageOrOverage), 2)
FROM DailySpendRecords
WHERE TenantId = '<tenant>'
GROUP BY TenantId, VendorId;
```

Map the `VendorId` GUIDs to names via
[`VendorCatalog`](../src/Meterist.Core/Vendors/VendorCatalog.cs) — don't
assume a mapping from memory, the four vendor GUIDs aren't in any obviously
memorable order.

The **rate card** section pulls from a different table — `VendorRateConfigs`,
not `DailySpendRecords` — since it shows configured contract terms, not
extracted spend. Only the currently-active row per tenant/vendor/rate-type
matters (`EffectiveTo IS NULL`):

```sql
SELECT TenantId, VendorId, RateType, ModelOrSku, Rate, SeatCount,
       BillingCadence, EffectiveFrom, EffectiveTo
FROM VendorRateConfigs
WHERE EffectiveTo IS NULL
ORDER BY TenantId, VendorId, RateType;
```

`BillingCadence` is stored as an int (`0` = Monthly, `1` = Annual, `2` =
OneTime) — map it before display. Normalize seat fees to $/seat/month for
the table (`Rate / 12` for Annual, `Rate` as-is for Monthly) but keep the
actual cadence and raw contracted rate visible alongside (e.g. "$200.00/mo
· Annual · $2,400/seat/yr") — don't silently discard the real contract
terms in favor of the normalized figure.

**Tooling note:** a sandboxed Bash tool reading paths under
`%LOCALAPPDATA%` (outside this repo's working directory) can return a
stale/cached view of this database file that never updates, even after
real writes from the user's own terminal. If aggregate numbers look wrong,
zero, or frozen across repeated queries, don't trust it — ask the user to
run the query themselves in their own PowerShell session and paste back the
result.

## Design system

Established for this report; reuse it for consistency rather than
re-deriving a design plan from scratch each time.

- **Concept:** a ledger / instrument-panel register — fitting a metering
  tool's own subject matter — rather than a generic SaaS dashboard look.
- **Palette (light):** `--bg #f1f2ed` (cool sage-tinted paper), `--text
  #1c2027`, `--accent #b8863b` (brass — used once, for the headline
  finding callout), `--good #3f7a5c`, `--risk #b14a3d`. Dark-mode tokens
  mirror these, brightened for contrast — see the `<style>` block in the
  HTML for the full token set and `@media (prefers-color-scheme: dark)` /
  `data-theme` overrides.
- **Vendor identity colors** (for the concentration bar legend only, kept
  distinct from the accent/semantic colors above): ChatGPT Enterprise
  teal-blue, Gemini Enterprise muted violet, Claude API Platform muted
  olive.
- **Type:** serif display face (Georgia/Iowan Old Style stack) for
  headings, plain utility sans (Segoe UI/Helvetica Neue stack) for body
  copy and labels, monospace (SF Mono/Consolas stack) for every dollar
  figure and table column — the numbers read like a meter's digital
  readout, tying back to the product name.
- **Layout:** single-column report, ~840px max width, section-by-section
  top to bottom in the order listed above. No large hero — this is a
  polished memo, not a landing page.

## Regeneration checklist

1. Confirm which tenants and date range to cover.
2. Extract through the end of the range (`extract`, or the scheduled run
   described in the user guide), and take a roster snapshot (`roster snapshot-all`), so the people sections have a
   roster to compare with and per-user usage to read.
3. Run `audit coverage` for the same tenants and range, and resolve any gaps
   on seat-priced vendors before generating.
4. Run `report generate` with a dated `--out` file, or `scripts/Generate-ClientReports.ps1` for the usual set (a weekly and a monthly report per
   tenant, plus the month-to-date model usage) in one go.
5. Read the "What changed since the last report" section (and the command output): resolve any decrease before
   trusting the report. Spot-check a few figures against the aggregate query above, and compare
   against the previous report for large unexplained changes.
6. Stop there — do not stage or commit the populated file.

Changing the report's layout or design belongs in `ClientBenchmarkReportRenderer`
(and its tests), following the design system above.
