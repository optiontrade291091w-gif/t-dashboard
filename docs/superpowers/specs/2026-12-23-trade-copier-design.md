# Our own trade copier (NT8 addon + dashboard tab) — design & phased plan

Status: **APPROVED 2026-12-24** — phase 1 (sandbox only) started.
Date: 2026-12-23

## 1. Why

Replikanto copies trades but is a black box: its state can only be read
through obfuscated private fields (proven wrong once — it reported `off`
while a trade copied), and it can only be controlled from its own window on
the trading PC. The user wants a copier we own: does what Replikanto does,
fixes the problems traders report with copiers, scales to ~100 accounts, and
is watched and controlled from a new dashboard tab.

Real money is on these accounts. **Nothing reaches production until it has
passed a sandbox and every phase gate below.**

## 2. What the user asked for (their requirements)

1. Current dashboard stays exactly as it is.
2. A **new tab** for the copier.
3. Phase by phase; not in production until thoroughly tested — all
   permutations and combinations — in a **sandbox**.
4. Handle the copier problems traders report online (catalogue in §8).
5. Feasible for **~100 accounts**.
6. Easy to use: click to add an account, click to remove it.
7. **Multiple copy groups, like Replikanto's tabs.** Example: group 1 is
   A → B, group 2 is B → C. Trading on A copies to B only — **never on to C**.
   Trading on B (by hand) copies to C. Groups are independent; no chaining.

## 3. Non-goals (v1)

- Copying between different PCs / NT8 instances (all accounts are on this PC).
- Opening positions from the dashboard. The tab never opens a trade.
  **Closing is allowed** (user decision 2026-12-24): see §7.5 flatten buttons.
- Any AI/MCP in the control path.
- Reproducing Replikanto's UI, name or code. Built from NinjaTrader's public
  NinjaScript API only.

## 4. Anti-goals (failure even if it "works")

- A follower holding a position or working order the user doesn't know about.
- A copy cascading through a chain (A → B → C).
- A duplicate order after reconnect/restart.
- A stale dashboard click taking effect long after it was pressed.
- Failing silently (CLAUDE.md rule 11): every refusal, mismatch and error
  appears on the tab, and as an urgent ntfy push when money is at risk.
- The main dashboard changing in any way.

## 5. Copy groups — the rules

- A **group** = one leader + any number of followers, each follower with its
  own size multiplier and max quantity. Each group can be on or off.
- **No chaining (hard rule):** the copier only ever copies orders a human (or
  the user's own strategy) placed. Every order the copier places is tagged
  (order name `TC|<groupId>|<leaderOrderId>`) and recorded in its own
  registry; any order found in that registry or carrying the tag is never
  treated as a leader order, in any group. So with A → B and B → C, trading A
  fills B, and B's copied fill does not reach C.
- **An account may follow several groups at once** (user requirement,
  2026-12-24). Real setup: group 1 = A → B, C (trade all three) and group 2 =
  B → C (market is poor, trade only B and C). Trading A fills B once and C
  once; B's copy is ignored by group 2, so **C is not filled twice** — which
  is exactly what goes wrong with Replikanto today. Trading B by hand fills C
  once. Hard rule: **one trade the user places reaches each account at most
  once**, however many groups overlap. (If the user places separate trades on
  A and B by hand, C gets one copy of each — those are two real trades.)
- An account *can* be a leader in one group and a follower in another (the B
  case).
- **Subtle case the builder must get right:** if B leads group 2 and also
  follows A in group 1, B's total position can be a mix of its own trades and
  copies from A. Group 2's followers mirror only **B's own trades**, so the
  reconciler's "expected position" for C is built from B's own-origin orders,
  never from B's total position. Otherwise every A trade would look like a
  C mismatch (or worse, get "corrected" into C).
- An account can lead at most one enabled group (keeps "which group did this
  trade belong to" unambiguous).
- Changing a group while a trade is open (builder must implement exactly this):
  - **Removing a follower:** it stops receiving new copies. Its open position
    and protective orders stay at the broker untouched, and the tab shows it
    as "removed — still holding 2 ES". Nothing is closed for the user.
  - **Adding a follower:** it joins from the leader's next flat→open trade;
    it does not jump into a trade already running.
  - Turning a group off: same as removing all its followers.

## 6. Approaches considered

**Keeping followers in line**

| | How | Trade-off |
|---|---|---|
| A. Position mirroring | On every leader fill, market-order the difference | Simple, but followers carry **no stops at the broker** — PC dies, followers unprotected. Rejected alone. |
| B. Order mirroring | Copy every leader order (market/limit/stop/brackets) and every modify/cancel | Followers carry their own protection at the broker. Must track a map of leader → follower orders. |
| **C. B + reconciliation (chosen)** | B, plus a checker every ~2s comparing each follower's position and working orders against the leader × multiplier | Catches anything B missed. On mismatch: disarm that follower + urgent alert. Never "guesses" a corrective trade. |

**Getting dashboard changes to NT8**

| | How | Trade-off |
|---|---|---|
| **Polling (chosen)** | Tab writes config/commands to Supabase; addon polls every ~2s, applies, writes the result back | Outbound only (PC accepts no inbound connections), uses existing Supabase. |
| Realtime WebSocket in C# | Addon subscribes | Faster, more moving parts inside NT8, failures silent. |
| Inbound HTTP to the PC | Tab calls the PC | Opens the PC to the internet. Rejected. |

## 7. Design

### 7.1 NT8 addon — two new files, separate from `AccountMonitor.cs`

- `nt8/TradeCopier.Core.cs` — **pure C#, no NinjaTrader types.** All
  decisions live here so they can be tested outside NT8:
  - `GroupConfig` + `ConfigValidator` (follower-in-one-group, leader-in-one-
    group, multiplier/max-qty bounds).
  - `CopyPlanner` — leader order event → follower actions (submit / change /
    cancel). Size = round(leader qty × multiplier), clamped to max qty;
    0 or over-cap → refused and logged, never silently dropped.
  - `OrderMap` — leader order ↔ follower orders, persisted to a local JSON
    file so restarts never duplicate.
  - `ChainGuard` — is this order ours? (tag + registry).
  - `Reconciler` — expected vs actual positions and working orders.
  - `CommandGate` — rejects commands older than 60s, unknown accounts,
    already-applied ids.
  - `IBroker` interface — what the core needs from a broker (submit, change,
    cancel, positions, orders, events).
- `nt8/TradeCopier.cs` — thin NT8 shell: implements `IBroker` on real
  `Account` objects (`OrderUpdate`, `ExecutionUpdate`, `CreateOrder`,
  `Submit`, `Change`, `Cancel`), polls Supabase, adds an NT8 menu item
  **"Copier: disarm all"** that works with no internet.

Safety rules in the shell:

- **Starts disarmed** after every NT8 start/reload/recompile. Arming needs an
  explicit action and a passing reconciliation.
- Modes per group: `off` / `shadow` (listen and log what it *would* send,
  send nothing) / `live`.
- **Phase-1 build hard-guard:** compiled-in check that refuses any account
  whose name doesn't start with `Sim`. Not a setting; removed only in the
  phase-3 build.
- Internet down → keeps copying on the last known config (cached locally);
  tab shows state as stale and config changes as "pending".

### 7.2 Supabase (migration applied and confirmed BEFORE code that uses it)

- `copier_groups` (id, name, leader_account, enabled, mode)
- `copier_members` (group_id, account_id, multiplier, max_qty, enabled)
- `copier_state` — written by the addon, per account: armed, expected vs
  actual position, working-order count, last copy latency, last error,
  updated_at.
- `copier_commands` — dashboard inserts, addon applies, writes result.
- `copier_log` — every copied order, refusal, mismatch, with latency/slippage.
- No anon access. All reads/writes through service-role API routes behind the
  existing session gate.

### 7.3 Dashboard — new "Copier" tab

- New page `/copier`. **The main page is not modified** apart from one entry
  button, and that button only exists when the feature flag is on.
- **Feature flag `COPIER_ENABLED`:** off in production. With it off, `/copier`
  and `/api/copier/*` return 404 and the main page renders byte-for-byte as
  today. Work happens on a `copier` branch; it merges to `main` only with the
  flag off and the regression gate (§9.4) green.
- Layout (text sketch):

  ```
  [ Group 1: A → B ] [ Group 2: B → C ] [ + New group ]
  ───────────────────────────────────────────────────
  Leader: [ APEX…084 ▾ ]     Mode: off | shadow | live    [ ON ]
  Followers (3)                             [ + Add accounts ]
   ● PAAPEX…005   ×1   max 4   synced 2s     [ × ]
   ● APEX…089     ×2   max 6   synced 2s     [ × ]
   ▲ LFE…003      ×1   max 2   MISMATCH      [ × ]
  [ Disarm this group ]              [ STOP COPYING ALL ]
  ```

- **+ Add accounts** opens a searchable checklist of all accounts, filterable
  by prefix (PA / APEX / LFE), with select-all-filtered — adding 40 accounts
  is a few taps. Accounts already following another enabled group are shown
  greyed with the group's name.
- **×** removes a follower (with the §5 rules shown in the confirm prompt if
  it holds a position).
- Arming, going live, and stop-all ask for Face ID. Every action shows
  pending → applied / rejected (reason). Not applied within 10s → shown as
  **not applied**, never as done.
- Built for 100 rows: list virtualized or paginated, status from one bulk
  query, not one request per account.

### 7.5 Flatten buttons (user requirement, 2026-12-24)

Pairs with the "follower has no stop" alert: the alert tells you, the button
fixes it.

- **Flatten one account** — a button on each follower row: closes that
  account's position, cancels its working orders, and **disarms it** so the
  next leader order doesn't put it straight back in.
- **Flatten all** — one button: closes **every account in every group,
  leader included** (user decision 2026-12-24), except accounts with
  "Skip in flatten all" switched on (below).
- **"Skip in flatten all" — opt-in, per account, OFF by default** (user
  decision 2026-12-24: not always on). Any account can have it, `2330283`
  included. Respected by Flatten all and Flatten PA. Skipped accounts are
  named in the confirm prompt ("Skipping: APEX…2330283") so it's never a
  surprise. The account's own flatten button always works regardless.
- **Flatten all PA accounts** — one button that closes every `PAAPEX…`
  account (uses the same PA grouping as `/summary`, `groupOf` in
  `lib/account-groups.ts`). Confirm lists each PA account it will close.
- **Real-money account `2330283`** (user decision 2026-12-24): has **its own
  flatten button pinned at the top** of the tab. Whether Flatten all skips it
  is the opt-in switch above — off unless the user turns it on.

### 7.6 "Left open" alert (user requirement, 2026-12-24)

The case: the trade is closed on every account except one, which is still in
a position. This is the most dangerous copier failure (a missed exit).

- **Rule:** in a group, the leader is flat but a follower still holds a
  position after a short grace period (~10s, to let exits fill) → urgent
  ntfy push: "APEX…089 still open: 2 ES long — all others closed". Tapping it
  opens the Copier tab on that account, where **Flatten** is one tap away.
- Also fires the other way round: followers flat, leader still open (the
  follower exits were copied but the leader's wasn't, or someone closed
  followers by hand).
- Followers removed from a group while still holding (§5) are listed on the
  tab as "removed — still holding" but do **not** fire the alert repeatedly:
  you chose to leave those open. One notice, not a stream.
- One alert per incident, sent once, never repeated (user decision
  2026-12-24). It stays on the tab's unread list until cleared.
- Sandbox tests: leader exits and one follower's exit is rejected / lost /
  partially filled → alert must fire within grace + 2s; all exits fill
  normally → no alert ever.
- The urgent ntfy alert links straight to the Copier tab, opened on the
  account in trouble.
- Both ask for Face ID plus a confirm showing what will be closed
  ("Close 2 ES on APEX…089?"). Flatten all shows the full list.
- Done by the addon with NinjaTrader's own flatten (`Account.Flatten`), then
  verified: the tab shows **flat** only after the addon sees the position at
  zero, otherwise **not flat — check NinjaTrader** in red.
- **Flatten commands expire after 15s**, not 60s. A late flatten could close a
  *new* trade you opened since.
- **Honest limit:** this needs the trading PC, NinjaTrader and internet up.
  If the PC is down the button can't work; the tab says so (state stale)
  instead of pretending. Broker-side stops are still the real protection.

### 7.7 Never miss an alert (user requirement, 2026-12-24)

No single push can be guaranteed (phone off, app muted, ntfy down, PC dead).
So the design makes a **missed alert itself impossible to miss**:

1. **No repeats** (user decision 2026-12-24): each alert is sent **once**.
   This overrides the "repeats after 2 minutes" line in §7.6. Unread alerts
   stay listed on the tab (point 3) instead of being re-sent.
1b. **Close notice for every trade close** (user requirement): whenever a
   trade closes, one push per close round lists which accounts closed —
   e.g. "Closed on 5 of 5 ✓" or "Closed on 4 of 5 — APEX…089 still open"
   (the second is urgent and is the §7.6 alert). Grouped per round like the
   existing fill alerts, so 50 accounts closing = one push, not 50. Builds on
   the existing `FlushRound` / `SendNtfyAsync` path in `AccountMonitor.cs`.
2. **ntfy only** (user decision 2026-12-24) — no second channel. Urgent
   priority for money-at-risk alerts.
3. **Every alert is also saved** in a `copier_alerts` table, shown as an
   unread list at the top of the Copier tab. A failed push never means a lost
   alert.
4. **Watchdog for when the PC itself dies.** Alerts come from the addon, so a
   dead PC/NinjaTrader/internet sends nothing. A server-side check runs every
   minute in market hours: copier heartbeat older than 2 min → alert from the
   server. (ntfy rate-limits Cloudflare's IPs — CLAUDE.md "Fill
   notifications" — so the watchdog must use a channel proven to work from
   wherever it runs; verify before relying on it.)
5. **Send retries.** A push that fails is queued and retried; failures are
   logged and shown.
6. **Daily test alert** at market open. No test alert = the
   chain is broken, and you know before trading, not during.
7. **Phone setup (user action, once):** allow the ntfy app to break through Do Not Disturb / Focus as critical alerts.

### 7.4 Scale: ~100 accounts

- One leader order fans out to up to ~99 followers. Submissions go out in
  parallel batches, not one-by-one waiting on each.
- Broker/API rate limits (Tradovate is reported to freeze orders when its
  rate limit is hit) → throttle, and measure: the sandbox runs a 100-follower
  scenario and reports copy latency; target and limit set from measurement.
- Status writes to Supabase are batched (one write per cycle for all
  accounts), same as `AccountMonitor` does today.

## 8. Reported copier problems → how we handle each

Every row becomes at least one sandbox scenario (§9.2).

| # | Problem reported by traders | Our handling |
|---|---|---|
| 1 | Two copiers on the same account → duplicate/oversized orders | Follower fill or order we didn't place while its leader traded → "possible second copier", disarm follower, alert. Cutover checklist: remove follower from Replikanto first. |
| 2 | OCO ID reuse errors (seen with Replikanto) | Fresh unique OCO id per follower per bracket; never reuse the leader's. |
| 3 | Partial fills leave stop/target qty wrong | Follower's protective orders sized to the follower's **actual filled** qty, updated on each partial fill. |
| 4 | Entry copied, stop/target rejected (max-qty, wrong side of market) → unprotected position | Detect immediately; one retry at a valid price; still unprotected → urgent alert + action per Q4. |
| 5 | Quantity blow-up (10 became 60) | Per-follower max qty, multiplier bounds; over-cap refused and alerted, never trimmed silently. |
| 6 | Ghost/orphan orders left after position closes | Leader flat → cancel all copier-owned working orders on followers; reconciler flags any leftovers. |
| 7 | "Reverse at target" ATM setting opens an unintended opposite trade | We copy real leader orders only, never ATM templates; a reversal happens on followers only if it happened on the leader. |
| 8 | Missed exits / reversed TP-SL → unmanaged positions | Modify/cancel mirrored by order map; reconciler catches position or order mismatch within ~2s. |
| 9 | Slow copies across many accounts | Parallel fan-out; latency measured per copy and shown on the tab. |
| 10 | Copies rejected in fast markets | Bounded retry (once), then disarm + alert. No retry loops. |
| 11 | Broker rate limit freezes orders | Throttle; detect rate-limit rejections; alert. |
| 12 | NT8 degrades after long uptime (~48h) | Uptime shown on tab; nudge to restart when flat. |
| 13 | Follower guard: follower drifts out of sync but keeps getting trades | Out of sync → that follower is disarmed until re-armed, so it stops piling on. |
| 14 | Broker link drop mid-trade (our own incident) | No new copies to that account; alert; reconcile on reconnect before re-arming. |
| 15 | NT8 restart mid-trade | Starts disarmed, reloads order map, reconciles, waits for user to arm. |
| 16 | Leader drags stop/target, trailing stops | Mirrored as changes on followers. |
| 17 | Leader cancels an unfilled or part-filled entry | Mirrored; part-filled follower entries keep only what filled, with protection. |
| 18 | Scale in/out, reversal on leader | Each leader order copied with its own map entry; tested explicitly. |
| 19 | Follower rejected (margin, prop daily-loss lock) | Disarm that follower only, alert, others continue. |
| 20 | Chained copying / loops between groups | §5 ChainGuard; tested with every 3- and 4-account topology. |

## 9. Sandbox & testing ("all permutations and combinations")

### 9.1 Simulated broker
A fake broker implementing `IBroker` in pure C#: accounts, positions,
working orders, fills at a scripted price path, partial fills, rejections,
latency, disconnects, restarts, rate limits. The real copier core runs against
it unchanged. This is the main sandbox — no NT8, no real accounts, no money.

### 9.2 Three layers of tests
1. **Scenario tests** — one per row of §8 and per §5 rule, written out
   step by step with expected follower orders. Flatten (§7.5): one account,
   flatten all, flatten while an order is mid-fill, flatten command arriving
   after 15s (must be refused), flatten then leader trades again (flattened
   account must stay out), flatten with partial fills pending.
2. **Exhaustive small-world tests** — every group topology over 3 and 4
   accounts (including A→B,C + B→C — C must get exactly one copy per trade —
   A→B + B→C, A→B + B→A), × each order type × each event order.
3. **Randomized stress (property-based)** — thousands of random sequences of
   leader actions and broker faults, up to 100 followers. After **every**
   step these invariants are checked:
   - no follower's position exceeds leader position × multiplier (or max qty)
   - when the leader is flat and fills settle, every armed follower is flat
     with zero copier-owned working orders
   - every follower in a position has protective orders matching its
     filled qty (or has been flagged)
   - no order is ever copied twice; no copied order is ever copied again
   - every refusal/mismatch produced a log entry and alert
   Seeds are recorded, so any failure replays exactly.
   **Mutation checks:** deliberately break each safety rule and confirm the
   tests catch it (as done for `BrokerLinkAlerts`).

### 9.3 Running the C# tests
No .NET SDK on this PC. Compile and run the core + tests with the Roslyn
already bundled with NinjaTrader (proven earlier this year for compile
checks), and also in CI via `dotnet` on GitHub's runner — the core file has
no NT8 dependency, so it builds anywhere.

### 9.4 Dashboard tests
- Existing `npm test` suite must stay green.
- **Regression gate for "dashboard intact":** with the flag off, the main
  page's rendered HTML is compared against a snapshot taken before any copier
  work, and `/copier` + `/api/copier/*` must 404.
- New integration tests in the existing mock sandbox (`npm run sandbox`,
  extended with fake copier state): add/remove followers, 100-account list,
  validation refusals, pending/applied/rejected/expired command display.

### 9.5 NT8 Sim and Playback
After the simulated broker passes: install in NT8 with the Sim-only
hard-guard, scripted checklist run on 3+ Sim accounts and Playback
(including recompile mid-trade, disconnect mid-trade).

## 10. Phases — each ends with a gate the user approves

| Phase | What | Where it runs | Gate |
|---|---|---|---|
| 0 | User: confirm Apex/Lucid allow copiers on PA/eval accounts; create 3+ Sim accounts | — | user confirms |
| 1 | Copier core + simulated broker + all tests (§9.1–9.3) | sandbox only | all scenarios, exhaustive and randomized suites pass; mutation checks caught |
| 2 | Copier tab on the dashboard, flag off in prod (§7.3, §9.4) | local sandbox | regression gate green; user clicks through it on phone via sandbox URL |
| 3 | NT8 shell, Sim-only build (§9.5) | NT8, Sim accounts | Sim checklist passes; zero duplicates/orphans |
| 4 | **Shadow mode** on real accounts alongside Replikanto — sends nothing, logs what it would have done | NT8 live, no orders | 20+ real trades match what Replikanto did exactly |
| 5 | Cutover one follower: remove it from Replikanto, our copier `live` for it, minimum size | live, 1 account | one clean week |
| 6 | Expand one follower at a time; Replikanto kept installed as fallback | live | user's call per account |
| 7 | Extras: auto-unhook at target, loss guard, reports | — | each its own small change |

## 11. Open questions (user's — they change what gets built)

1. ~~Several groups on at once?~~ Answered: yes — A→B,C and B→C both on, C
   gets one copy per trade.
2. ~~Size?~~ Answered: per-follower multiplier, default ×1.
3. ~~ATM or manual stops?~~ Answered: support both.
4. ~~Unprotected follower?~~ Answered 2026-12-24: **alert only** (urgent
   ntfy push), never auto-close. Original question — if a follower ends up **in a trade with no stop** and the retry fails:
   alert only, or alert and close that follower's position? (Replikanto
   offers auto-flatten after a timeout.)
5. ~~Unhook at target?~~ Answered: alert only; user taps to unhook.
6. ~~Accounts never copied to?~~ Answered 2026-12-24: none blocked. The
   real-money account `2330283` can be switched on/off like any other — that
   on/off control *is* the risk tool. It carries a "real money" label, and
   turning it **on** asks for one extra confirm. Turning it **off** is always
   one tap, no extra step.
7. ~~Different instruments?~~ Answered: same contract only.
8. ~~Flatten all scope?~~ Answered: everything, leader included (§7.5).
9. ~~Protecting `2330283`?~~ Answered: own pinned button, plus an opt-in
   (default off) per-account "Skip in flatten all" switch (§7.5).
10. ~~Second alert channel?~~ Answered 2026-12-24: no, ntfy is enough. The
    watchdog (§7.7 point 4) must therefore send ntfy from a host ntfy doesn't
    rate-limit (not Cloudflare) — the builder verifies which (GitHub Actions
    runner, as `health.yml` already does, or the Supabase edge function).

## 12. Left to the builder

Internal class layout, exact polling intervals within the stated bounds,
column types, UI styling consistent with `/summary`.

## Sources (reported copier problems, §8)

- NinjaTrader forum — OCO ID issues with Replikanto: https://forum.ninjatrader.com/forum/ninjatrader-8/platform-technical-support-aa/1339524-oco-id-issues-in-trade-copier-repilikanto
- NinjaTrader forum — slow copier executions: https://forum.ninjatrader.com/forum/ninjatrader-8/platform-technical-support-aa/1231250-slow-trade-copier-executions
- NinjaTrader forum — copier outcomes differ / missed exits: https://forum.ninjatrader.com/forum/ninjatrader-8/platform-technical-support-aa/1282808-trade-copier-way-different-outcomes
- NinjaTrader forum — Replikanto ghost orders: https://forum.ninjatrader.com/forum/ninjatrader-8/platform-technical-support-aa/1328978-comments-on-nt-replikanto-trade-copier-ghost-orders
- NinjaTrader forum — Replikanto with prop firms: https://forum.ninjatrader.com/forum/ninjascript-file-sharing/ninjascript-file-sharing-discussion/1317574-any-thoughts-on-using-replikanto-for-copy-trading-with-firms
- NinjaTrader forum — partial fills and OCO via Account.Submit: https://forum.ninjatrader.com/forum/ninjatrader-8/add-on-development/1061004-account-submit-for-orders-oco-and-partial-fill
- FlowBots (Replikanto) blog — Follower Guard: https://flowbots.ninja/blog
- CrossTrade — copier troubleshooting (duplicates from multiple copiers): https://crosstrade.io/docs/trade-copier/troubleshooting
- Tradecopia — bracket/stop replicating inconsistently: https://docs.tradecopia.com/en/articles/15515315-why-does-my-stop-loss-trailing-stop-or-bracket-replicate-inconsistently
- NexusFi — copier failing: https://nexusfi.com/traders-hideout/60251-trade-copier-failing.html
