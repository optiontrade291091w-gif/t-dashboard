# Reported copier problems → sandbox tests

Each row of spec §8 (`docs/superpowers/specs/2026-12-23-trade-copier-design.md`)
and the test(s) that prove the copier handles it. Run them all with:

```
powershell -NoProfile -ExecutionPolicy Bypass -File nt8/copier/run-tests.ps1
```

| # | Problem traders report | Test(s) |
|---|---|---|
| 1 | Two copiers on the same account → duplicate orders | `SecondCopier_Detected`, `DuplicateCopierScenario_SecondCopierCaught`, `ManualFollowerTradeLater_NotSecondCopier` |
| 2 | OCO ID reuse errors | `Oco_FreshPerFollower`, `Atm_BracketAfterEntryFill_Copied` |
| 3 | Partial fills leave stop/target qty wrong | `PartialFillEntry_StopsResizedOnEachFill`, `LateFollowerFill_GetsStopPlaced`, `Reducing_SizedToCopiedPosition` |
| 4 | Entry copied, stop rejected → unprotected | `NoStop_RetryOnceThenAlert_PositionKept`, `NoStop_RetrySucceeds_NoAlert`, `NoStop_FollowerStopCancelledByHand_Alerted` |
| 5 | Quantity blow-up | `Opening_OverMaxQty_Refused`, `Change_OverMaxQty_RefusedNotTrimmed`, `Refused_NotUrgent`, `ScaleIn_WouldPassMaxQty_AddRefusedAndAlerted`, `WorkingEntries_CountTowardMaxQty_OcoLegsCountOnce`, `OppositeWorkingEntry_NotCountedAsSafety`, `OcoStraddle_PartialThenOtherLeg_NeverOverMaxQty` |
| 6 | Ghost/orphan orders after close | `GhostOrders_CancelledWhenFollowerFlat`, `NormalTrade_NoAlertsAtAll`, `FollowerClosedByHand_ItsCopiedStopCancelled`, `FollowerOffline_LeaderCancels_CopyCancelledAfterReconnect`, `StackedExits_FollowerNeverFlipsPastFlat`, `StackedExits_FollowerWithOwnPosition_KeepsOwnPart` |
| 7 | "Reverse at target" opens an unintended trade | `Reverse_OnlyIfLeaderReverses`, `ScaleIn_ScaleOut_Reverse` |
| 8 | Missed exits / unmanaged positions | `LeftOpen_AfterGrace`, `CloseRound_OneOpen_Urgent`, `Mismatch_PartialFillRace_DisarmsAndAlerts`, `FollowerFlattenedByHand_LeaderExit_DoesNotFlipFollower` |
| 9 | Slow copies across many accounts | `ManyFollowers_AllCopiedInOneEvent`, `Scale_100Followers` |
| 10 | Rejections in fast markets, retry loops | `FastMarket_RejectNoRetryLoop` |
| 11 | Broker rate limit | `RateLimit_Alerted` |
| 12 | NT8 degrades after long uptime | Not core logic — uptime display belongs to the NT8 shell / dashboard (phases 2–3). |
| 13 | Out-of-sync follower keeps getting trades | `Mismatch_PartialFillRace_DisarmsAndAlerts`, `Rearm_AfterReconnect_RequiresMatch` |
| 14 | Broker link drop mid-trade | `FollowerDisconnect_DisarmsAndAlerts`, `LeaderDisconnect_NoCopies`, `LeaderDisconnect_StopFillsWhileDown_FollowersGetExitOnReconnect` |
| 15 | NT8 restart mid-trade | `Restart_MidTrade_DisarmedAndNoDuplicates`, `Restart_LedgerPersisted`, `CorruptStore_StaysDisarmedAndAlerts`, `Restart_ReplayOfOldFinishedOrders_NeverCopied`, `Restart_FollowerAheadOfLeader_ArmRefused`, `Restart_MidTrade_RearmedFollowerHasStop` |
| 16 | Leader drags stop / trailing stop | `LeaderDragsStop_FollowerChanged`, `TrailingStop_SeriesOfChanges`, `Change_PriceAndQty` |
| 17 | Leader cancels a part-filled entry | `CancelPartFilledEntry_FollowerKeepsFilledWithStop`, `Cancel_CancelsMapped` |
| 18 | Scale in/out, reversal | `ScaleIn_ScaleOut_Reverse`, `Flip_SizedToCopiedPlusNew` |
| 19 | Follower rejected (margin, prop lock) | `MarginReject_OthersContinue`, `Rejected_DisarmsOnlyThatFollower` |
| 20 | Chained copying / loops | `TwoGroups_TradeOnA_CGetsOneCopy`, `ChainLoop_AtoB_BtoA`, `AllTopologies_3and4Accounts` |

User requirements from 2026-12-24 that are also pinned by tests:

| Requirement | Test(s) |
|---|---|
| A→B,C and B→C both on, C gets one copy | `TwoGroups_TradeOnA_CGetsOneCopy`, `TwoGroups_TradeOnB_CGetsOne` |
| No-stop → alert only, never auto-close | `NoStop_RetryOnceThenAlert_PositionKept` |
| Flatten one / all (leader included) / PA | `Flatten_One_ClosesAndDisarms`, `FlattenAll_IncludesLeader`, `FlattenPA_OnlyPA_RespectsSkip` |
| "Skip in flatten all" is opt-in, off by default | `FlattenAll_SkipListEmptyByDefault_ClosesEverything`, `FlattenAll_SkipsOptedIn`, `FlattenOwnButton_IgnoresSkip` |
| Late flatten refused after 15 s | `Flatten_After15s_Refused` |
| Close notice on every trade close; "left open" alert | `CloseRound_AllClosed_NotUrgent`, `CloseRound_OneOpen_Urgent`, `LeftOpen_AfterGrace` |
| Alerts sent once, never repeated | every alert test ends with a 10-minute no-repeat check |
