# Trade Copier — Phase 1 (core + sandbox) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build the copier's decision-making core in pure C#, a simulated broker to run it against, and a test suite (scenarios, exhaustive topologies, randomized stress, mutation checks) — with no NinjaTrader, no real accounts, no money.

**Architecture:** All copier logic lives in NT8-free C# files under `nt8/copier/core/`, talking to the outside world only through small interfaces (`IBroker`, `IClock`, `IAlertSink`, `ICopierStore`). Tests drive that core against `SimBroker`, a deterministic fake broker. Phase 3 will later add a thin NT8 shell implementing `IBroker` on real accounts; nothing in this phase is installed in NinjaTrader or deployed anywhere.

**Tech Stack:** C# 7.3 (NT8's language level), .NET Framework 4.8 runtime, compiled locally with the Roslyn that ships with NinjaTrader (`C:\Program Files\NinjaTrader 8\bin\Microsoft.CodeAnalysis.CSharp.dll`); in CI with `dotnet` on ubuntu. A ~100-line home-made test runner (no NuGet, no NUnit).

**Spec:** `docs/superpowers/specs/2026-12-23-trade-copier-design.md` (approved 2026-12-24). Read §5, §7.1, §7.5–7.7, §8, §9 before starting.

## Global Constraints

- **C# 7.3 only** — both runners compile with `LanguageVersion.CSharp7_3`. No nullable refs, switch expressions, `using` declarations, default interface methods, ranges.
- Core files reference only `mscorlib`, `System`, `System.Core`. **No NinjaTrader types, no I/O, no `DateTime.Now`, no `Random` without a seed, no threads** in `nt8/copier/core/`. Time comes from `IClock`.
- Namespace for everything: `NinjaTrader.NinjaScript.AddOns.Copier` (sim/tests: `...Copier.Sim`, `...Copier.Tests`).
- Nothing in this phase touches `nt8/AccountMonitor.cs`, the dashboard, Supabase, or any deploy. `SimBroker` and tests are never copied into NT8.
- **Existing workflow stays untouched (user rule, 2026-12-24): create new files only, never edit existing ones.** No edits to `package.json`, `.github/workflows/ci.yml`, `deploy.yml`, `health.yml`, or any existing file. Everything new lives under `nt8/copier/`, plus one new workflow file `.github/workflows/copier.yml`. Before Task 1, tag the starting point: `git tag rollback/before-copier-phase1 origin/main`, so the project can go back to it any time.
- Multipliers are **integers 1–10** in v1 (spec "per-follower multiplier, default ×1"). Fractional multipliers are deferred: they make reconciliation inexact. Default 1.
- Max qty per follower: integer 1–100, default 10. An order whose `qty × multiplier` exceeds it is **refused and alerted, never trimmed** (spec §8 row 5).
- Timing values (all ms, all constants in `CopierTimings`): grace for left-open / close round **10_000**; reconcile settle **3_000**; command expiry **60_000**, flatten command expiry **15_000**; flatten verify **5_000**; second-copier window **1_000**; stop retry delay **500**.
- Alerts are sent **once per key, never repeated** (spec §7.7.1). ntfy is the only channel (not in this phase — alerts go to `IAlertSink`).
- Every refusal, mismatch or error produces a `CopierLog` entry **and** (if money is at risk) an urgent alert. No silent `return`/`continue` on any decision path (CLAUDE.md rule 11).
- Copier-placed orders are named `TC|<groupId>|<leaderOrderId>`; anything carrying the `TC|` prefix or present in the registry is never treated as a leader order.
- PA account = id starts with `PAAPEX` (case-insensitive), matching `groupOf` in `lib/account-groups.ts`.

## Review Focus

1. **A follower in two groups (A→B,C and B→C), user trades A** — C must get exactly one copy, and B's copied fill must not reach C. → Task 6 test `TwoGroups_TradeOnA_CGetsOneCopy`.
2. **Leader exit after a follower's entry was refused (over max qty)** — the follower must receive no exit order (an exit there would *open* a position). → Task 4 test `Reducing_FollowerWithNoCopiedPosition_Skipped`.
3. **Order events delivered twice / out of order** (NT8 does this on reconnect) — no duplicate follower order. → Task 6 test `DuplicateLeaderEvent_NoDuplicateCopy`.
4. **Flatten command that arrives late** (phone was slow) — must be refused after 15s, never close a newer trade. → Task 8 test `Flatten_After15s_Refused`.
5. **Process restart mid-trade** — starts disarmed, map restored, re-delivered events don't duplicate. → Task 9 test `Restart_MidTrade_DisarmedAndNoDuplicates`.

---

## File Structure

```
nt8/copier/
  build.ps1               — compiles given .cs files to an exe with NT8's Roslyn (C# 7.3)
  run-tests.ps1           — builds core+sim+tests, runs them, exits non-zero on failure
  mutate.ps1              — mutation checks (Task 13)
  core/
    Model.cs              — enums, OrderInfo, Execution, OrderRequest, Alert, LogEntry, CopierTimings
    Interfaces.cs         — IBroker, IClock, IAlertSink, ICopierStore
    Config.cs             — CopierConfig, GroupConfig, MemberConfig, ConfigValidator
    OrderMap.cs           — OrderMap (leader↔follower), ChainGuard, serialization
    Planner.cs            — CopyPlanner: leader event → follower actions; ProtectionSizer
    Ledger.cs             — PositionLedger: own-origin vs copied positions per group
    Engine.cs             — CopierEngine: wiring, arming, modes, dedupe, events
    Reconciler.cs         — mismatch, left-open, no-stop, second-copier, close round
    Commands.cs           — Command, CommandResult, CommandGate, flatten handling
  sim/
    SimBroker.cs          — deterministic fake broker implementing IBroker
    SimClock.cs           — settable IClock
    Recorders.cs          — ListAlertSink, MemoryStore
  tests/
    TestFramework.cs      — [Test] attribute, Assert, runner Main
    *Tests.cs             — one file per task
    CopierTests.csproj    — for CI (dotnet), compiles the same files
.github/workflows/copier.yml — NEW workflow, runs only the copier tests (existing ci.yml untouched)
```

---

### Task 1: Test harness

**Files:**
- Create: `nt8/copier/build.ps1`, `nt8/copier/run-tests.ps1`, `nt8/copier/tests/TestFramework.cs`, `nt8/copier/tests/HarnessTests.cs`

**Interfaces:**
- Produces: `[Test]` attribute (`TestAttribute`, method-level); static `Assert` with `Equal<T>(T expected, T actual, string msg = null)`, `True(bool, string msg = null)`, `False(bool, string msg = null)`, `Throws<TEx>(Action)`, `Contains(string needle, string hay)`. Run command (used everywhere below as **RUN**): `powershell -NoProfile -ExecutionPolicy Bypass -File nt8/copier/run-tests.ps1`.

- [ ] **Step 1: Write `build.ps1`** — params `-Out <exe path> -Src <file[]>`. Compiles with Roslyn from NT8's bin folder. Proven approach (spike 2026-12-24): a small C# helper class loaded with `Add-Type -ReferencedAssemblies <Roslyn dlls, System.Collections.Immutable, System.Runtime.dll, netstandard.dll> -IgnoreWarnings`; the helper installs its own `AppDomain.AssemblyResolve` (resolving from NT8's bin) and runs the compile on a `new Thread(..., 256*1024*1024)`. **Do not** use a PowerShell scriptblock as resolve handler or thread body — both crash with StackOverflowException. References: `mscorlib.dll`, `System.dll`, `System.Core.dll` from `C:\Windows\Microsoft.NET\Framework64\v4.0.30319`. `OutputKind.ConsoleApplication`, `LanguageVersion.CSharp7_3`. Prints each error diagnostic; exit 1 on any error.
- [ ] **Step 2: Write `run-tests.ps1`** — collects `core/*.cs`, `sim/*.cs`, `tests/*.cs` (excluding nothing else), builds to `$env:TEMP\copier-tests.exe`, runs it, propagates exit code. Optional `-Filter <substring>` passed to the exe.
- [ ] **Step 3: Write `TestFramework.cs`** — `Main(string[] args)` finds every public method with `[Test]` in the assembly, instantiates its class, runs it (filtered by `args[0]` substring of `Class.Method` if given), prints `PASS`/`FAIL <name>: <message>` and a final `N passed, M failed`, returns 1 if any failed or zero tests ran.
- [ ] **Step 4: Write `HarnessTests.cs`** with `Passes()` (`Assert.True(true)`) and `ThrowsCatches()` (`Assert.Throws<InvalidOperationException>(() => { throw new InvalidOperationException(); })`).
- [ ] **Step 5: Run** RUN → Expected: `2 passed, 0 failed`, exit 0.
- [ ] **Step 6: Prove failure is detected** — temporarily change `Passes` to `Assert.True(false)`, run → Expected: exit 1 and `FAIL HarnessTests.Passes`. Revert.
- [ ] **Step 7: Commit** `git add nt8/copier && git commit -m "Add copier test harness built with NinjaTrader's Roslyn"`

---

### Task 2: Model, interfaces, config validation

**Files:**
- Create: `core/Model.cs`, `core/Interfaces.cs`, `core/Config.cs`, `tests/ConfigTests.cs`

**Interfaces:**
- Produces (Model.cs):
  - `enum Side { Buy, Sell }`, `enum OrdType { Market, Limit, StopMarket, StopLimit }`, `enum OrdState { Submitted, Working, PartFilled, Filled, Cancelled, Rejected }`, `enum Mode { Off, Shadow, Live }`
  - `class OrderInfo { string Id, Account, Instrument, Name, Oco; Side Side; OrdType Type; int Qty, Filled; double LimitPrice, StopPrice; OrdState State; }`
  - `class OrderRequest { string Account, Instrument, Name, Oco; Side Side; OrdType Type; int Qty; double LimitPrice, StopPrice; }`
  - `class Execution { string Account, OrderId, Instrument; Side Side; int Qty; double Price; long TimeMs; }`
  - `enum AlertKind { NoStop, LeftOpen, LeaderLeftOpen, Mismatch, SecondCopier, Refused, Rejected, Disconnected, CloseRound, FlattenFailed }`
  - `class Alert { AlertKind Kind; bool Urgent; string Key, Account, Message; }`
  - `class LogEntry { long TimeMs; string Kind, Account, Detail; }`
  - `static class CopierTimings` with the constants from Global Constraints.
- Produces (Interfaces.cs):
  - `interface IClock { long NowMs { get; } }`
  - `interface IAlertSink { void Raise(Alert a); }`
  - `interface ICopierStore { string Load(); void Save(string data); }`
  - `interface IBroker { IEnumerable<string> Accounts { get; } bool IsConnected(string account); string Submit(OrderRequest r); void Change(string orderId, int qty, double limit, double stop); void Cancel(string orderId); void Flatten(string account); int Position(string account, string instrument); IEnumerable<OrderInfo> Orders(string account); event Action<OrderInfo> OrderUpdated; event Action<Execution> Executed; event Action<string, bool> ConnectionChanged; }`
- Produces (Config.cs):
  - `class MemberConfig { string Account; int Multiplier = 1; int MaxQty = 10; bool Enabled = true; }`
  - `class GroupConfig { string Id, Name, Leader; bool Enabled; Mode Mode = Mode.Off; List<MemberConfig> Followers; }`
  - `class CopierConfig { List<GroupConfig> Groups; HashSet<string> SkipFlattenAll; }` (account ids compared case-insensitively everywhere)
  - `static class ConfigValidator { List<string> Validate(CopierConfig c); }` — empty list = valid; each string a plain-English reason.

- [ ] **Step 1: Write failing tests in `ConfigTests.cs`:**
  - `Valid_TwoGroups_FollowerInBoth` — groups `g1: A→[B,C]`, `g2: B→[C]`, both enabled → `Validate` returns empty.
  - `Invalid_LeaderLeadsTwoEnabledGroups` — `g1: A→[B]`, `g2: A→[C]` both enabled → one error containing `"A leads more than one"`.
  - `Valid_LeaderLeadsTwo_OneDisabled` — same but `g2.Enabled=false` → empty.
  - `Invalid_LeaderFollowsItself` — `A→[A]` → error containing `"follow itself"`.
  - `Invalid_DuplicateFollowerInGroup` — `A→[B,B]` → error containing `"twice"`.
  - `Invalid_Multiplier` — multipliers 0 and 11 → two errors containing `"multiplier"`.
  - `Invalid_MaxQty` — 0 and 101 → two errors containing `"max qty"`.
  - `Invalid_EmptyLeader` and `Invalid_DuplicateGroupId`.
  - `CaseInsensitive_Accounts` — `a→[A]` is treated as follow-itself.
- [ ] **Step 2: Run** RUN → Expected: compile errors (types missing).
- [ ] **Step 3: Implement** Model.cs, Interfaces.cs, Config.cs per the Interfaces block. A follower *may* appear in several enabled groups (spec §5) — the validator must not reject that.
- [ ] **Step 4: Run** → Expected: all pass.
- [ ] **Step 5: Commit** `"Add copier model, interfaces and config validation"`

---

### Task 3: OrderMap, ChainGuard, persistence format

**Files:**
- Create: `core/OrderMap.cs`, `tests/OrderMapTests.cs`

**Interfaces:**
- Produces:
  - `static class ChainGuard { string Tag(string groupId, string leaderOrderId); bool IsCopierName(string orderName); bool TryParse(string name, out string groupId, out string leaderOrderId); }` — tag format `TC|<groupId>|<leaderOrderId>`.
  - `class FollowerLink { string GroupId, LeaderOrderId, Follower, FollowerOrderId, FollowerOco; }`
  - `class OrderMap { void Add(FollowerLink l); IList<FollowerLink> ByLeader(string groupId, string leaderOrderId); FollowerLink ByFollowerOrder(string followerOrderId); bool IsCopierOrder(string orderId); bool Seen(string groupId, string leaderOrderId, string follower); string FreshOco(string follower, string groupId, string leaderOco); string Serialize(); static OrderMap Deserialize(string data); }`
  - `FreshOco` returns the same value for the same `(follower, groupId, leaderOco)` and a different value for any other triple; never equal to `leaderOco`; empty/null `leaderOco` → null.

- [ ] **Step 1: Write failing tests:**
  - `Tag_RoundTrips` — `TryParse(Tag("g1","L7"))` gives `g1`, `L7`; `IsCopierName("TC|g1|L7")` true; `IsCopierName("Entry")` false; `IsCopierName(null)` false.
  - `Tag_LeaderIdContainingPipe` — leader id `"a|b"` round-trips (split on first two pipes only).
  - `Seen_AfterAdd` — after `Add` for `(g1, L1, B)`, `Seen(g1,L1,B)` true, `Seen(g1,L1,C)` false, `Seen(g2,L1,B)` false.
  - `IsCopierOrder` — true for an added follower order id, false otherwise.
  - `FreshOco_StablePerTriple_DistinctAcrossFollowers` — same triple twice equal; `(B,g1,X)` ≠ `(C,g1,X)` ≠ `X`.
  - `Serialize_RoundTrip` — map with 3 links incl. ids containing `|`, `,`, newline-free unicode → `Deserialize(Serialize())` yields equal links and equal `FreshOco` results.
  - `Deserialize_Garbage_Throws` — `"not a map"` → `Assert.Throws<FormatException>`. (Corrupt persisted state must fail loudly, never load as empty.)
  - `Deserialize_EmptyString_EmptyMap` — `""` is a fresh start, not an error.
- [ ] **Step 2: Run** → fail.
- [ ] **Step 3: Implement.** Serialization: first line `TCMAP1`, then one line per link and per OCO entry, fields escaped (`\` → `\\`, `|` → `\p`, newline → `\n`). No JSON library (none available in core).
- [ ] **Step 4: Run** → pass.
- [ ] **Step 5: Commit** `"Add copier order map, chain guard and persistence format"`

---

### Task 4: CopyPlanner and ProtectionSizer

**Files:**
- Create: `core/Ledger.cs`, `core/Planner.cs`, `tests/PlannerTests.cs`

**Interfaces:**
- Consumes: Model, Config, OrderMap (Tasks 2–3).
- Produces:
  - `class PositionLedger { int Own(string account, string instrument); int Copied(string account, string groupId, string instrument); void ApplyFill(Execution e, string groupIdOrNull); }` — `groupIdOrNull == null` means an own-origin fill. Signed: buy +, sell −.
  - `enum ActionKind { Submit, Change, Cancel }`
  - `class FollowerAction { ActionKind Kind; string Follower, GroupId, LeaderOrderId, FollowerOrderId; OrderRequest Request; int NewQty; double NewLimit, NewStop; }`
  - `class Refusal { string Follower, GroupId, LeaderOrderId, Reason; }`
  - `class Plan { List<FollowerAction> Actions; List<Refusal> Refusals; }`
  - `class CopyPlanner { Plan OnLeaderOrder(GroupConfig g, OrderInfo leaderOrder, PositionLedger ledger, OrderMap map, Func<string,bool> followerActive); }`
  - `static class ProtectionSizer { int ReducingQty(int leaderQty, int multiplier, int copiedPosition); }` = `min(leaderQty × multiplier, |copiedPosition|)`.

Rules (the planner decides, not the shell):
- An order is **opening** if it increases `|Own(leader)|` or flips it; **reducing** otherwise (judged against leader's own position when the order is first seen).
- Opening: follower qty = `leaderQty × multiplier`; if `> MaxQty` → `Refusal("over max qty")`, no action.
- Reducing: follower qty = `ProtectionSizer.ReducingQty(...)`; `0` → no action, logged as `Refusal("no copied position")` (not alerted).
- Order type, side, prices copied verbatim; `Name = ChainGuard.Tag(...)`; `Oco = map.FreshOco(...)`.
- Skips followers where `followerActive(follower)` is false, or where `map.Seen(g, leaderOrderId, follower)` (dedupe).
- `leaderOrder.Name` that `IsCopierName` → empty plan (never copy a copy).
- State `Cancelled` → `Cancel` actions for every mapped follower order still working. `Rejected` → same. Price/qty change on a known leader order → `Change` actions (qty recomputed by the same rules).

- [ ] **Step 1: Write failing tests:**
  - `Opening_Market_CopiesWithMultiplier` — leader buys 2 ES, followers B×1, C×3 → submits Buy 2 for B, Buy 6 for C, names `TC|g1|L1`.
  - `Opening_OverMaxQty_Refused` — C×3 maxQty 5, leader 2 → C refused `"over max qty"`, B still submitted.
  - `Reducing_SizedToCopiedPosition` — B copied +3, leader stop Sell 2 ×1 → Sell 2; leader stop Sell 5 ×1 → Sell 3.
  - `Reducing_FollowerWithNoCopiedPosition_Skipped` — C copied 0 (entry refused earlier), leader exit Sell 2 → no action for C, refusal `"no copied position"` (Review Focus 2).
  - `CopierNamedOrder_NotCopied` — leader order named `TC|g9|X` → empty plan.
  - `Oco_FreshPerFollower` — leader bracket OCO `"X"` → B and C get different OCO ids, neither `"X"`.
  - `Cancel_CancelsMappedWorking` / `Rejected_CancelsMapped` / `Change_PriceAndQty`.
  - `Inactive_Follower_Skipped` and `AlreadySeen_Skipped`.
  - `ProtectionSizer_Table` — `(2,1,5)→2`, `(2,3,5)→5`, `(2,1,0)→0`, `(2,1,-3)→2`.
- [ ] **Step 2: Run** → fail.
- [ ] **Step 3: Implement** Ledger.cs and Planner.cs.
- [ ] **Step 4: Run** → pass.
- [ ] **Step 5: Commit** `"Add copy planner, position ledger and protection sizing"`

---

### Task 5: SimBroker (the sandbox)

**Files:**
- Create: `sim/SimBroker.cs`, `sim/SimClock.cs`, `sim/Recorders.cs`, `tests/SimBrokerTests.cs`

**Interfaces:**
- Produces:
  - `class SimClock : IClock { long NowMs { get; set; } void Advance(long ms); }`
  - `class ListAlertSink : IAlertSink { List<Alert> Alerts; }`, `class MemoryStore : ICopierStore { string Data; }`
  - `class SimBroker : IBroker` plus test controls:
    `SimBroker(SimClock clock, params string[] accounts)`;
    `void SetPrice(string instrument, double price)` — fills working limit/stop orders the price crosses, in submit order;
    `void FillMarketNow` default true (market orders fill at current price on submit); `bool AutoFillMarket { get; set; }`;
    `void PartialFill(string orderId, int qty)`;
    `void RejectNext(string account, string reason)` — next Submit on that account is rejected;
    `void Disconnect(string account)` / `void Reconnect(string account)` (raises `ConnectionChanged`);
    `void ReplayOrderEvents(string account)` — re-raises the latest `OrderUpdated` for every order on that account (simulates NT8 reconnect duplicates);
    `int RateLimitPerSecond { get; set; }` (0 = off) — excess submits rejected with reason `"rate limit"`;
    `string PlaceManual(string account, OrderRequest r)` — a "human" order (fires the same events as `Submit`).
  - Events fire synchronously, in this order per fill: `OrderUpdated` (PartFilled/Filled), then `Executed`.
  - `Flatten(account)` cancels all working orders on the account, then market-closes every non-zero position.

- [ ] **Step 1: Write failing tests:** `Market_FillsAtPrice`, `Limit_FillsWhenCrossed`, `Stop_FillsWhenCrossed`, `Oco_FillCancelsSibling`, `PartialFill_UpdatesFilledAndPosition`, `RejectNext_RaisesRejected`, `Disconnect_RaisesEventAndRejectsSubmits`, `RateLimit_RejectsExcess`, `Flatten_CancelsAndCloses`, `Replay_ReRaisesEvents`, `EventOrder_UpdateBeforeExecution`.
- [ ] **Step 2: Run** → fail.
- [ ] **Step 3: Implement.** Order ids `"<account>-<n>"`; fully deterministic (no `Random`, no wall clock).
- [ ] **Step 4: Run** → pass.
- [ ] **Step 5: Commit** `"Add deterministic simulated broker for the copier sandbox"`

---

### Task 6: CopierEngine — wiring, arming, modes, dedupe, groups

**Files:**
- Create: `core/Engine.cs`, `tests/EngineTests.cs`

**Interfaces:**
- Consumes: everything above.
- Produces:
  - `class CopierEngine { CopierEngine(IBroker b, IClock c, IAlertSink a, ICopierStore s); IList<string> ApplyConfig(CopierConfig cfg); void ArmGroup(string groupId); void DisarmGroup(string groupId); void DisarmAll(); bool IsArmed(string groupId, string follower); void Tick(); IReadOnlyList<LogEntry> Log { get; } IReadOnlyList<FollowerAction> ShadowLog { get; } PositionLedger Ledger { get; } }`
  - `ApplyConfig` returns validator errors and keeps the old config if any.
  - Engine starts with **every group disarmed** (spec §7.1).
  - `ArmGroup` arms its enabled followers that are connected; a follower whose leader has a non-zero own position for any instrument is armed as **pending-join** and only receives copies from the leader's next flat→open (spec §5).
  - Mode `Off`: nothing. `Shadow`: planned actions appended to `ShadowLog`, broker never called. `Live`: actions sent to broker; resulting follower order ids recorded in `OrderMap` and persisted via `ICopierStore` after every change.
  - Fills of copier orders go to `Ledger.ApplyFill(e, groupId)`; all other fills are own-origin.
  - Removing a follower or disabling a group (via a new `ApplyConfig`) cancels **nothing** and closes **nothing** (spec §5); that follower just stops receiving copies.

- [ ] **Step 1: Write failing tests:**
  - `StartsDisarmed_NoCopies` — config live, not armed, leader trades → no follower orders.
  - `Live_Armed_Copies` — arm, leader buys 1 → B position 1.
  - `Shadow_LogsButSendsNothing` — shadow mode → `ShadowLog` has B's buy, B position 0, broker submit count unchanged.
  - `OneGroup_AtoB_BtoC_TradeOnA_COnlyIfInGroup` — `g1: A→B`, `g2: B→C`, trade A → B=1, C=0.
  - `TwoGroups_TradeOnA_CGetsOneCopy` — `g1: A→[B,C]`, `g2: B→[C]`, trade A 1 → B=1, **C=1** (Review Focus 1).
  - `TwoGroups_TradeOnB_CGetsOne` — same config, manual trade on B → C=1, A=0.
  - `TwoGroups_ManualOnAandB_CGetsTwo` — both manual → C=2 (two real trades).
  - `DuplicateLeaderEvent_NoDuplicateCopy` — `ReplayOrderEvents(A)` after copy → B still 1 (Review Focus 3).
  - `RemoveFollowerMidTrade_KeepsPosition` — B holding 1, new config without B → B still 1, B's stop still working, leader exit → B unchanged.
  - `AddFollowerMidTrade_JoinsNextTrade` — leader long, add C, arm → C stays 0; leader exits and re-enters → C copies.
  - `InvalidConfig_Rejected_OldKept`.
  - `ManualTradeOnFollower_NotCopiedAnywhere` — manual on B in `g1: A→B` only → nothing else moves.
- [ ] **Step 2: Run** → fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** → pass.
- [ ] **Step 5: Commit** `"Add copier engine with groups, arming, shadow mode and dedupe"`

---

### Task 7: Reconciler and alerts

**Files:**
- Create: `core/Reconciler.cs`, `tests/ReconcilerTests.cs`
- Modify: `core/Engine.cs` (call reconciler from `Tick` and from fill/order events)

**Interfaces:**
- Produces: `class Reconciler { void Check(...) }` — internal to the engine; tests go through `CopierEngine.Tick()` + `ListAlertSink`.

Rules (each alert raised once per `Key`, never repeated):
- **Mismatch** — for each armed follower/group/instrument with no working copier orders ("settled") for `3_000` ms: `Copied(f,g,i) ≠ Own(leader,i) × m` → disarm that follower in that group, urgent `Mismatch`. Also `broker.Position(f,i) ≠ Own(f,i) + Σg Copied(f,g,i)` → urgent `Mismatch` ("position changed outside the copier").
- **No stop** — leader has an own position with a working reducing stop order, follower has `Copied ≠ 0` and no working mapped stop: on a rejected follower stop, retry once after `500` ms with identical params; if that also fails (or no stop exists after the retry) → urgent `NoStop`, follower **stays in the trade** (user decision: alert only).
- **Left open** — leader own position for instrument goes to 0; after `10_000` ms any follower in that group with `Copied ≠ 0` → one urgent `LeftOpen` per follower, message `"<acct> still open: <qty> <instr> <long|short> — all others closed"`.
- **Close round** — same moment: one `CloseRound` alert listing `"Closed on X of Y"`, `Urgent = (X < Y)`. Followers removed from the group mid-trade are excluded from Y and don't fire LeftOpen.
- **Leader left open** — every armed follower that had copied the trade is back to `Copied == 0` while leader own ≠ 0 for `10_000` ms → urgent `LeaderLeftOpen`.
- **Second copier** — an untagged order appears on an armed follower within `1_000` ms of a leader own-origin order on the same instrument and side → disarm follower, urgent `SecondCopier`.
- **Rejected** (non-stop copy rejected, incl. rate limit / fast market / margin / prop lock) → disarm that follower only, urgent `Rejected`, others continue.
- **Refused** (over max qty) → non-urgent `Refused` alert + log.

- [ ] **Step 1: Write failing tests** (each asserts the exact alert kind, urgency, count == 1, and that a second `Tick` 5 minutes later adds no alert):
  `Mismatch_PartialFillRace_DisarmsAndAlerts`, `Mismatch_ExternalPositionChange`, `NoStop_RetryOnceThenAlert_PositionKept`, `NoStop_RetrySucceeds_NoAlert`, `LeftOpen_AfterGrace`, `LeftOpen_NotBeforeGrace`, `CloseRound_AllClosed_NotUrgent`, `CloseRound_OneOpen_Urgent`, `RemovedFollower_NoLeftOpen`, `LeaderLeftOpen_AfterGrace`, `SecondCopier_Detected`, `ManualFollowerTradeLater_NotSecondCopier` (untagged order 2s after → no alert), `Rejected_DisarmsOnlyThatFollower`, `Refused_NotUrgent`, `NormalTrade_NoAlertsAtAll`.
- [ ] **Step 2: Run** → fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** → pass.
- [ ] **Step 5: Commit** `"Add copier reconciler and one-shot alerts"`

---

### Task 8: Commands and flatten

**Files:**
- Create: `core/Commands.cs`, `tests/CommandTests.cs`
- Modify: `core/Engine.cs` (add `Execute`)

**Interfaces:**
- Produces:
  - `enum CommandKind { ArmGroup, DisarmGroup, DisarmAll, ArmFollower, DisarmFollower, Flatten, FlattenAll, FlattenPA }`
  - `class Command { string Id; CommandKind Kind; string GroupId, Account; long CreatedMs; }`
  - `class CommandResult { string Id; bool Applied; string Reason; }`
  - `CommandResult CopierEngine.Execute(Command c)`
  - `enum FlattenStatus { None, Pending, Flat, NotFlat }`; `FlattenStatus CopierEngine.FlattenState(string account)`

Rules:
- Expired (`now − CreatedMs > 60_000`, or `> 15_000` for any Flatten kind) → `Applied=false, Reason="expired"`. Duplicate `Id` → `"already applied"`. Unknown account/group → `"unknown account"` / `"unknown group"`.
- `Flatten(acct)`: disarm that account as follower in **all** groups, then `broker.Flatten(acct)`; state `Pending` → after `5_000` ms `Flat` if every position is 0, else `NotFlat` + urgent `FlattenFailed`.
- `FlattenAll`: `DisarmAll()` first, then flatten every leader and follower of every enabled group, **skipping accounts in `SkipFlattenAll`**.
- `FlattenPA`: every broker account starting `PAAPEX` (case-insensitive), skipping `SkipFlattenAll`. Disarms those accounts first.
- The account's own `Flatten` ignores `SkipFlattenAll`.

- [ ] **Step 1: Write failing tests:** `Flatten_One_ClosesAndDisarms`, `Flatten_ThenLeaderTrades_StaysOut`, `Flatten_After15s_Refused` (Review Focus 4), `Arm_After60s_Refused`, `Arm_At59s_Applied`, `DuplicateId_Refused`, `UnknownAccount_Refused`, `FlattenAll_IncludesLeader`, `FlattenAll_SkipsOptedIn`, `FlattenAll_SkipListEmptyByDefault_ClosesEverything`, `FlattenPA_OnlyPA_RespectsSkip`, `FlattenOwnButton_IgnoresSkip`, `Flatten_MidFill_EndsFlat`, `Flatten_StillOpenAfter5s_NotFlatAlert`.
- [ ] **Step 2: Run** → fail.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** → pass.
- [ ] **Step 5: Commit** `"Add copier commands, expiry and flatten buttons logic"`

---

### Task 9: Restart, persistence, disconnects

**Files:**
- Create: `tests/RestartTests.cs`
- Modify: `core/Engine.cs`

Rules:
- On construction the engine loads `ICopierStore`; a `FormatException` from `OrderMap.Deserialize` → engine stays fully disarmed, logs and raises urgent `Mismatch` "copier state unreadable" (never silently starts empty).
- Follower `ConnectionChanged(false)` → disarm that follower everywhere; urgent `Disconnected` if it holds a copied position, otherwise non-urgent. Leader disconnected → no copies for that group (followers stay armed). Re-arming after reconnect only succeeds if the mismatch check passes for that follower (else `ArmFollower` result `"positions don't match"`).

- [ ] **Step 1: Write failing tests:** `Restart_MidTrade_DisarmedAndNoDuplicates` (Review Focus 5 — new engine on same store + broker, `ReplayOrderEvents` for all accounts → no new follower orders; arm → leader exit copies correctly), `CorruptStore_StaysDisarmedAndAlerts`, `FollowerDisconnect_DisarmsAndAlerts`, `LeaderDisconnect_NoCopies`, `Rearm_AfterReconnect_RequiresMatch`.
- [ ] **Step 2–4: Run fail → implement → run pass.**
- [ ] **Step 5: Commit** `"Handle copier restart, persisted state and disconnects"`

---

### Task 10: Reported-problems scenario catalogue

**Files:**
- Create: `tests/ScenarioTests.cs`, `nt8/copier/SCENARIOS.md`

`SCENARIOS.md` is a table: spec §8 row number → problem → test name(s). Every one of the 20 rows must name at least one test; rows already covered earlier reference those tests. Add the missing ones here, at minimum:
`Atm_BracketAfterEntryFill_Copied` (row 3/7), `PartialFillEntry_StopsResizedOnEachFill` (row 3), `LeaderDragsStop_FollowerChanged` (row 16), `TrailingStop_SeriesOfChanges` (row 16), `CancelPartFilledEntry_FollowerKeepsFilledWithStop` (row 17), `ScaleIn_ScaleOut_Reverse` (row 18), `GhostOrders_CancelledWhenLeaderFlat` (row 6), `FastMarket_RejectNoRetryLoop` (row 10 — exactly one retry for stops, zero for others), `RateLimit_Alerted` (row 11), `MarginReject_OthersContinue` (row 19), `ChainLoop_AtoB_BtoA` (row 20 — trade A: B=1, A not re-copied).

- [ ] **Step 1: Write the table and failing tests. Step 2: Run → fail. Step 3: Fix engine gaps they expose. Step 4: Run → pass.**
- [ ] **Step 5: Check** every row in `SCENARIOS.md` names a test that exists: `grep -o '`[A-Za-z_]*`' nt8/copier/SCENARIOS.md` vs test method names — none missing.
- [ ] **Step 6: Commit** `"Add scenario tests for every reported copier problem"`

---

### Task 11: Exhaustive small-world tests

**Files:**
- Create: `tests/ExhaustiveTests.cs`

- [ ] **Step 1: Write `AllTopologies_3and4Accounts`:** enumerate every config over accounts {A,B,C} and {A,B,C,D} where each group has one leader and a non-empty follower set, 1–2 enabled groups, valid per `ConfigValidator` (skip invalid ones, but also assert the validator rejects exactly the "leader in two enabled groups" / "follows itself" cases). For each config × each starting account that trades × each order script in {market in/out, limit entry + bracket + target fill, bracket + stop fill, partial entry + cancel}: run on a fresh SimBroker/engine (live, armed), then assert the invariants from Task 12's `Invariants.CheckAll`. Print the number of cases run; expected > 1,000.
- [ ] **Step 2: Expected-copies oracle:** for each case compute the expected final position of every account independently (follower gets `qty × m` once per group where the trading account is leader, never transitively) and compare.
- [ ] **Step 3: Run** → pass; record the case count in the commit message.
- [ ] **Step 4: Commit** `"Add exhaustive group-topology tests (N cases)"`

---

### Task 12: Randomized stress with invariants

**Files:**
- Create: `tests/Invariants.cs`, `tests/StressTests.cs`

**Interfaces:**
- Produces: `static class Invariants { void CheckAll(CopierEngine e, SimBroker b, CopierConfig cfg); }` — throws with a readable message on the first violation:
  1. no follower `|Copied(f,g,i)| > |Own(leader,i)| × m` (outside the settle window), nor > MaxQty
  2. leader flat and settled → every armed follower `Copied == 0` and zero working copier orders
  3. follower with `Copied ≠ 0` has a working stop of matching qty, or a `NoStop` alert exists
  4. no `(group, leaderOrder, follower)` appears twice in the map; no copier order was ever used as a leader order
  5. every `Refusal`/mismatch/rejection has a `LogEntry`; every money-at-risk one has an alert

- [ ] **Step 1: Write `Random_1000Sequences`:** seeded `System.Random(seed)` per sequence (seed printed on failure), random config (2–6 accounts, 1–3 groups), 50 random steps from: manual market/limit/stop/bracket orders, price moves, partial fills, cancels, stop drags, rejects, disconnect/reconnect, replay events, restart engine, flatten commands, config changes, `Tick`/`Advance`. `CheckAll` after **every** step.
- [ ] **Step 2: Write `Scale_100Followers`:** one leader, 99 followers ×1, 20 trades; assert all 99 end flat, invariants hold, and the engine's handling of one leader event (planning + submitting to SimBroker) averages **< 50 ms**; print the measured average.
- [ ] **Step 3: Write `Replay(int seed)` helper** so a failing seed reruns alone via `RUN -Filter Replay` with the seed constant edited.
- [ ] **Step 4: Run** → pass. Fix any engine bug found (add a named regression test for each).
- [ ] **Step 5: Commit** `"Add randomized copier stress tests and 100-follower scale test"`

---

### Task 13: Mutation checks

**Files:**
- Create: `nt8/copier/mutate.ps1`

- [ ] **Step 1: Write `mutate.ps1`:** copies `core/` to a temp dir, applies one mutation at a time (exact string replace; script fails if the target string isn't found, so mutations can't silently rot), builds + runs the suite against the mutated core, and expects **failure**. Prints `KILLED` / `SURVIVED` per mutation; exits 1 if any survived. Mutations (one per safety rule):
  1. ChainGuard: `IsCopierName` always false (chaining allowed)
  2. Planner: remove the `Seen` dedupe check
  3. Planner: over-max-qty → clamp instead of refuse
  4. ProtectionSizer: drop the `min` with copied position
  5. Engine: start armed
  6. Commands: flatten expiry 15_000 → 60_000
  7. Commands: FlattenAll ignores `SkipFlattenAll`
  8. Reconciler: left-open grace check removed
  9. Reconciler: alerts not de-duplicated by key (repeat)
  10. Engine: removing a follower cancels its orders
  11. OrderMap: corrupt data deserializes as empty
  12. Shadow mode calls broker
- [ ] **Step 2: Run** `powershell -NoProfile -ExecutionPolicy Bypass -File nt8/copier/mutate.ps1` → Expected: 12 KILLED, exit 0. Any SURVIVED → add the missing test, rerun.
- [ ] **Step 3: Commit** `"Add copier mutation checks (12/12 killed)"`

---

### Task 14: CI workflow (new file only)

**Files:**
- Create: `nt8/copier/tests/CopierTests.csproj`, `.github/workflows/copier.yml`

- [ ] **Step 1: Write the csproj** — `net8.0`, `OutputType Exe`, `LangVersion 7.3`, `Nullable disable`, `ImplicitUsings disable`, compiles `../core/*.cs`, `../sim/*.cs`, `*.cs`.
- [ ] **Step 2: Write `.github/workflows/copier.yml`** — new standalone workflow: runs on `push` and `pull_request` **only when** `nt8/copier/**` or the workflow file changes; one job on ubuntu-latest: checkout, `actions/setup-dotnet` 8.0.x, `dotnet run --project nt8/copier/tests/CopierTests.csproj -c Release`. No deploy, no secrets. `ci.yml`/`deploy.yml`/`health.yml` are not edited.
- [ ] **Step 3: Local check** — `dotnet` isn't installed here (2026-12-24); check by inspection that the csproj globs match `run-tests.ps1`'s file set. The first PR run is the real check.
- [ ] **Step 4: Commit** `"Run copier core tests in their own CI workflow"`

---

## Done when

- RUN passes locally; mutation script 12/12 killed; the new `copier.yml` workflow green on the PR.
- `nt8/copier/SCENARIOS.md` maps all 20 reported problems to passing tests.
- Only **added** files, under `nt8/copier/`, `.github/workflows/copier.yml`, `docs/superpowers/` — zero modified existing files (`git diff origin/main --diff-filter=M --name-only` prints nothing). Nothing in `app/`, `components/`, `lib/`, `supabase/`, `nt8/AccountMonitor.cs`.
- Nothing installed in NinjaTrader, nothing deployed.
