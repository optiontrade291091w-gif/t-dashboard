# Trade copier — Phase 1 report (sandbox core)

Branch `copier-phase1`. Sandbox only: a fake broker, no NinjaTrader, no real accounts.
Nothing here is live, and no existing file was changed.

## Results

| Check | Result |
|---|---|
| Unit + scenario tests | 151 passed, 0 failed |
| Every group layout over 3–4 accounts | 5,584 cases pass; 1,703 bad layouts correctly refused |
| Random trading sequences (safety rules checked after every step) | 1,000 in the suite; another 200,000 run once by hand, all pass |
| 99 followers, speed per leader event | about 3 ms (limit 50 ms) |
| Mutation checks (break a safety rule, a test must catch it) | 15 / 15 caught |
| CI | new `.github/workflows/copier.yml`, runs only when `nt8/copier/**` changes. Not yet run: there is no dotnet on this machine, so the first PR run is the real check. |

Run locally:

```
powershell -NoProfile -ExecutionPolicy Bypass -File nt8/copier/run-tests.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File nt8/copier/mutate.ps1
```

## Bugs found by the stress tests (all fixed, each with its own test)

1. After a restart the copier forgot which instruments it held, so its safety checks skipped them.
2. After a restart, NinjaTrader's replay of old finished orders was copied as new trades.
3. After a restart, working orders (such as the leader's stop) were unknown, so re-armed followers got no stop.
4. Flattening a leader also stopped its cancels from reaching followers.
5. A follower offline during a leader's cancel kept its copied order working.
6–9. Max qty could be passed by OCO part-fills, by scale-ins, by working entries, or by stacked exits flipping a follower.
10. A max-qty refusal hid later mismatches for the rest of that trade.
11. Stop retry could raise a false "no stop" alert on a follower that was already flat.
12. (review) The flatten check could say "flat" for a position opened while the copier was off.
13. (review) Making a working entry bigger skipped the max-qty check.

## Decisions I made (with what each costs if wrong)

- - T7 Reconciler.Check(...) unspecified signature — internal to engine; tests go via Tick(). Ruling: signature is builder's call — internal only — cost: none outside core.
- - T12 Invariants consumed by T11 (written after) — Ruling: write Invariants.cs at start of T11 — T11 needs it — cost: none.
- Task 3: Ruling: OrderMap gains Count, All, SetFollowerOrder beyond the plan's interface — tests and engine need them — cost: none (additive).
- Task 4: Ruling: CopyPlanner.OnLeaderOrder takes an extra 'previous' OrderInfo — change detection needs the last seen version; engine stores it — cost: none.
- Task 4: Ruling: flip orders (leader reverses) size follower as |copied| + (|q|-|own|)×m, max-qty checked on the opening part only — keeps a follower whose entry was refused from over-opening — cost: if wrong, flip sizes differ from Replikanto; covered by Flip_SizedToCopiedPlusNew.
- Task 4: Ruling: FollowerLink.Reducing added and persisted (map format now 7 fields) — Change on a stop/target must re-size by copied position — cost: none (no persisted maps exist yet).
- Task 4: Ruling: Refusal.Alert flag — over max qty alerts, "no copied position" logs only (plan rule) — cost: none.
- Task 4: Ruling: Cancel actions emitted for every sent link; engine skips ones not working at the broker — planner has no broker view — cost: a redundant cancel call on a finished order.
- Task 5: Ruling: SimBroker queues events for a disconnected account and delivers them on reconnect; rejects stops on the wrong side of the market; adds FillNow/Order/Price/SubmitCount helpers — realism the scenario tests need — cost: none (sandbox only).
- Task 6: Ruling: "disarmed" = no NEW trades copied; cancels/changes of already-copied orders still mirror for current members. Removed followers get nothing (spec §5) — leaving a copied entry order working on a disarmed follower would risk an unexpected fill — cost: a disarmed follower's stop still follows leader drags.
- Task 6: Ruling: planner never copies a leader order that already finished before the follower became active (prev != null && !working) — prevents late copies at stale prices — cost: none.
- Task 6: Ruling: engine identifies copier orders by the TC| name in cached OrderUpdated events (not only by id), since fills can arrive synchronously inside Submit — cost: none.
- Task 6: Ruling: re-arming an already armed follower changes nothing (no demotion to pending-join).
- Task 7: Ruling: protective-order sync on follower fills (plan Task 10's "stops resized on each fill") moved here — the no-stop check depends on it; a follower that fills after the leader's stop was placed now gets its stop immediately instead of an alert — cost: none.
- Task 7: Ruling: test NoStop_FollowerHasPositionLeaderHasStop_Alerted replaced by LateFollowerFill_GetsStopPlaced + NoStop_FollowerStopCancelledByHand_Alerted, matching the better behaviour above.
- Task 7: Ruling: left-open, close-round and leader-left-open use the follower's REAL broker position, not the ledger — a follower flattened by hand is flat in reality — cost: a follower's own manual position counts as "still open" (true exposure).
- Task 7: Ruling: an exit copied to a follower is capped by what it really holds at the broker (skipped if flat) — prevents an exit flipping a hand-flattened follower short — test FollowerFlattenedByHand_LeaderExit_DoesNotFlipFollower.
- Task 7: Ruling: "settled" = no order activity in that group/instrument for 3s (not "no working copier orders", which is never true while stops sit working) — cost: a slow-filling follower limit entry is flagged as mismatch after 3s quiet.
- Task 7: Ruling: close round counts the leader ("Closed on 3 of 3" = leader + 2 followers); NormalTrade_NoAlertsAtAll allows exactly the non-urgent close notice (spec 7.7.1b requires it).
- Task 7: Ruling: mismatch skipped for followers refused by max qty in the current trade (already told; avoids a second, urgent alert for the same thing).
- Task 8: Ruling: Flatten on a leader closes that account only — its closing orders are not copied while its flatten is pending (test Flatten_Leader_OnlyThatAccount). Flatten all disarms everything first, so nothing is copied there either — cost: if the user expected "flatten leader" to close followers too, they must use Flatten all.
- Task 8: Ruling: Flatten all covers leaders+followers of enabled groups only; an account in no group (e.g. 2330283 when not grouped) is untouched and has its own button — spec "closes every account in every group" — cost: none.
- Task 8: Ruling: a refused ArmGroup/ArmFollower (group off, follower not connected/mismatch) does not consume the command id, so the user can retry it.
- Task 9: Ruling: the ledger (own vs copied positions) is persisted with the order map (state format TCSTATE1) — after a restart the copier must know which positions are copies — cost: none (no deployed state exists).
- Task 9: Ruling: arming mid-trade: a follower already in line with the leader is fully armed (restart case); a flat one joins next trade; anything else is refused "positions don't match". LeftOpen_AfterGrace test now disarms without re-arming.
- Task 9: Ruling: when arming, if the broker says a follower is flat but the copier's books don't, the books for that account/instrument are reset (closed by hand / missed events) — cost: if the broker's position report were wrong, books would be wrongly cleared; mismatch check would catch the next divergence.
- Task 9: Ruling: CopierEngine.Detach() added so a replaced engine stops listening (restart test, and the future NT8 shell's shutdown).
- Task 10: Ruling: real bug found — when a follower filled inside its own exit Submit, protection-sync also sent an exit → double exit, follower flipped short. Fixed with an in-flight set (links whose Submit hasn't returned are skipped) — test ScaleIn_ScaleOut_Reverse.
- Task 10: Ruling: ghost orders — when a follower goes flat, its working copier exits/stops are cancelled (spec §8 row 6) — test GhostOrders_CancelledWhenFollowerFlat — cost: none; the leader's matching orders would have been cancelled or filled anyway.
- Task 10: Ruling: RateLimit test rewritten: SimBroker's limit is per account, so the test burns B's quota with a manual order first; one urgent Rejected alert for B, C copies fine.
- Task 10: Ruling: SCENARIOS.md names AllTopologies_3and4Accounts and Scale_100Followers, which Tasks 11 and 12 add; the name check is re-run at Task 12.
- Task 11: Ruling: Invariants.CheckAll takes (World, bool settled) instead of (engine, broker, cfg) — the rules need alerts too, and "settled" must be explicit; rule 5 narrowed to "every urgent alert has a log entry" (refusal-specific logs already covered by PlannerTests).
- Task 11: Ruling: exhaustive cases also assert no urgent alert in clean flows and zero working orders at the end — stricter than the plan.
- Task 12: Ruling: performance — state is saved once per outermost broker event (nested fills inside a Submit only mark it dirty); orders and map indexed by id/leader. 99 followers: 84 ms -> 3 ms per leader event — cost: a crash mid-event loses that event's state; startup snapshot + arm checks recover.
- Task 12: Ruling: on restart the engine snapshots every existing broker order (no copying) and reloads held instruments from the saved ledger — otherwise checks skip pre-restart positions (Restart_FollowerAheadOfLeader_ArmRefused, Restart_MidTrade_RearmedFollowerHasStop).
- Task 12: Ruling: REVERSES Task 6 ruling — a leader order seen for the first time already finished is history (NT8 startup replay) and is never copied (Restart_ReplayOfOldFinishedOrders_NeverCopied; PlannerTests.FinishedOrder_NotCopiedLate updated) — cost: if NT8 ever reported a market order first as Filled, that copy is missed; mismatch check alerts within 3 s.
- Task 12: Ruling: arming a follower in line mid-trade places the leader's working stops/targets on it at once, re-placing cancelled ones (Rearm_MidTrade_GetsStop).
- Task 12: Ruling: leader Flatten button still mirrors its cancels to followers; only its closing orders are not copied (Flatten_Leader_CancelsFollowerCopiesOfItsOrders).
- Task 12: Ruling: periodic orphan sweep cancels copied orders whose leader order was cancelled/rejected (offline follower missed the cancel).
- Task 12: Ruling: max qty is a hard cap on the WORST-CASE position: held + this order + working copied entries (buys and sells counted separately, OCO legs once); after any follower fill, remaining entries are shrunk to fit — cost: some legitimate adds refused (alerted, not silent).
- Task 12: Ruling: follower exits are trimmed after each fill so they never close more than the copy (stacked non-OCO exits); copied exit never adds exposure — a follower holding its own opposite position keeps it and gets a mismatch alert instead of a "restoring" buy (MixedOwnAndCopied_ExitNeverAddsExposure) — cost: own+copied on one follower/instrument may need a hand fix.
- Task 12: Ruling: a max-qty refusal only exempts the follower from mismatch while it is UNDER-sized in the same direction; leader flat with follower open is a mismatch (Refused_ThenLeaderFlattenedAlone_FollowerStillChecked).
- Task 12: Ruling: stop retry dropped if the follower is already flat (no false NoStop alarm).
- Task 12: Ruling: stress harness "settled" step = long tick + one settle-length tick, so engine-made activity on the first tick (due retries) has settled too.
- Task 12: Ruling: beyond the plan's 1000 seeds, 200,000 extra seeds were run once (not committed — 25 s); all pass. ReplaySeed left at 59234 (a former failure).
- Task 13: Ruling: 15 mutations, not 12 — added 13 (replayed history copied), 14 (exits not trimmed), 15 (working entries ignored by max qty) to guard Task 12's fixes. "Start armed" is done as "config load arms everyone" (engine has no config at construction). A mutant that fails to compile is reported BROKEN (exit 2), never counted as killed.
- Task 14: Ruling: added nt8/copier/.gitignore (new file) for tests/bin and tests/obj; the workflow has read-only permissions and a 15-min timeout. No dotnet here, so the csproj was checked by inspection (globs core/*.cs, sim/*.cs and tests/*.cs match run-tests.ps1); the first PR run is the real check.

## Small issues left for later

- SweepOrphans re-sends Cancel every tick for an orphan that stays working (e.g. cancel pending in NT8) — log once already; throttle in the NT8 shell phase.
- a reducing Change (leader drags a stop's qty) is sized by copied position but not capped by the follower's real broker holding, unlike new exits.
- store.Load() errors other than bad format (I/O) propagate out of the engine constructor — the NT8 shell (phase 3) must catch and keep the copier off.
- for 5 s after a leader's own Flatten button, new orders on that leader are not copied (followers then get a mismatch alert).
- 2nd-copier check can flag a follower traded by hand on the same instrument and side within 1 s of the leader (known trade-off, spec §8 row 1).
