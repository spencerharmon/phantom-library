# Intent-bounded availability probing (P0)

Probing is bounded, useful work for P10 playable-first browse and series-open
demand. It is no longer a pre-probe of every catalogue episode/movie. A 4M-row
catalogue of never-checked rows used to be permanent outstanding work. Now it
is retained as **dormant** records.

## Eligibility policy (tiers in existing columns; no schema change)

| Tier | Encoding | Probed? | Admission |
|---|---|---|---|
| user | `priority >= 100` | yes, ahead of all background buckets | playback/details refresh, materialise, favourite, **series/season open** |
| background admitted | `priority = 1`, `checked_at IS NULL` | yes | producers, only while outstanding < budget |
| checked / visible | `checked_at` set | TTL re-entry | completion of any probe |
| dormant | `next_check_at = 2147483647` (`DormantDue`) | never | producers over budget, eviction, aging |

`next_check_at` is int4 on PostgreSQL. The dormant sentinel is its maximum, and
the stored `claim_due` keeps every dormant row outside every claim range. The
claim SQL and index are unchanged from `p0-indexed-batch-availability`.

### Budgets
- `AvailabilityBackgroundBudgetPerType` (default 500) caps the **outstanding**
  background backlog per type. Outstanding means `priority=1`, `unknown`,
  never checked and not dormant. Discovery, favourite recommendations and series
  expansion count it once per transaction. Count cost is `LIMIT budget` on
  `idx_availability_priority_due`. They admit new rows until the budget is used.
  Everything else is inserted dormant.
- Series expansion admits only `AvailabilityBackgroundEpisodesPerSeries`
  representatives (default 1), and only within the budget. Other episodes are
  dormant. The old 30-day deferral re-flooded the queue and has been removed.
- A re-sighted dormant, never-checked, priority-0 row is re-admitted by exact
  primary key, still under the same budget.
- Completion resets `priority` below 50 to 0, which releases the budget slot.
  The stale-reprobe priority (50) and user priority (100) are retained.

### Interest / series open
- `PromoteForUserActivityAsync` makes a never-checked or dormant row due now.
  A checked row keeps its TTL.
- A real user (non-empty UserId, not warmup) opening a series or season folder
  calls `PromoteSeriesOpenAsync`. It promotes at most
  `AvailabilitySeriesOpenEpisodes` episodes (default 24): the opened season
  first, then real seasons, with specials last. Promotion uses an exact
  `tmdb_id` primary-key prefix.
- If a series has no episode rows yet, opening it writes a one-day
  `plugin_meta` marker and makes its expansion due (`next_expand_at=0`).
  `CompleteSeriesExpansionAsync` applies the bounded promotion in the same
  transaction.
- Favourite series promotion is now the same bounded promotion. It was
  previously an unbounded "every episode" bump.
- Interactive preemption: inside the yield window, the worker skips background
  maintenance and the background buckets. It still claims bucket 0 (user) rows,
  so user work is admitted and completed instead of waiting behind the window.

### Aging / eviction
- A background row (`priority < 100`) whose negative streak reaches
  `AvailabilityDormantNegativeStreak` (6) becomes dormant at completion.
  User rows keep bounded exponential TTL re-entry.
- A background row with `AvailabilityDormantTransientAttempts` (12) consecutive
  non-definitive attempts becomes dormant at priority 0, which releases the
  budget. User rows keep the long backoff.
- Legacy backlog eviction: the rescheduler's persisted sweep key is
  `probePolicy|intent-v1`, so a deploy runs exactly **one** resumable,
  rate-limited, 256-row primary-key sweep. Each slice evicts never-checked,
  unleased, priority-0 rows to dormant. Cursor and rows commit together, and
  cancellation rolls back both. A restart resumes. Repeated policy changes
  continue the cursor and finish with one final sweep.
- Policy invalidation applies only to **non-dormant** rows. Dormant records are
  never turned into work, so invalidation is bounded by eligible rows, not by
  catalogue size.

### Preserved
P6 oracle/magnet separation is unchanged, because the worker probe path is
untouched. Movie/episode parity is preserved through identical tiers and
alternating worker slots. TTL re-entry is kept for checked/user rows. Search
reads `tmdb_metadata`, so dormant titles remain searchable through search-sync
emission and the details view. Availability is not blanket-disabled and no
playback test is weakened. SQLite's legacy claim excludes dormant rows from its
policy-mismatch disjunct, and its rescheduler stays a no-op.

## Rollout notes
- Additive only: no DDL, no new index, no schema bump, no wipe.
- During blue/green overlap, an old-color producer can still insert priority-0
  due rows. Those rows stay claimable (bounded by that color's lifetime). The
  next intent sweep evicts them only if the sweep key changes again.
- The bulk eviction **is** an availability UPDATE. It was rehearsed on a 4M-row
  clone with predicted counts first (below). Production runs it only through
  the 256-row/s rescheduler, never as one statement. About 4.4 h at 4M rows.

## Evidence (`./scripts/tests/p0-intent-probing.test.sh`)
1. `IntentBoundedProbingPostgresTests`: real PostgreSQL, a legacy 4M-row clone
   (600k movies, 3.4M episodes):
   - Predicted eviction count, then the real sweep with mid-slice cancellation
     (held row lock) and a restart.
   - Growth past 4M (25k movies, 1,000 series × 40 episodes via the real
     producers and expansion lease). Asserts the outstanding backlog stays at
     the budget and the eligible count is unchanged by growth.
   - Opens a dormant movie, a dormant legacy series and an unexpanded series.
     Single-lease real worker batches prove per-type admission and completion
     ahead of all background rows. Visibility recovers.
   - Policy B→C change mid-sweep: dormant rows are untouched.
   - Aging, re-admission, yield preemption, repeated policy/cancel/restart.
   - EXPLAIN: no Seq Scan on budget/promote/readmit.
2. Existing claims (4M), worker and yield-wiring regressions, with exact TRX
   accounting.
3. Live rig (`isolated-playback-rig.py --suite intent`): real Jellyfin, plugin
   and PostgreSQL. Covers the discovery budget, rediscovery, search-sync and
   details for dormant titles, background tick, recommendation producer, REST
   movie open, REST series-folder open, real worker ticks with completion order,
   REST browse visibility recovery, and a REST config policy change.
4. 35/36 movie/episode PostgreSQL playback parity.
