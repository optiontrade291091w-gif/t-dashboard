// Trade copier core: the safety checks. Mismatch, missing stop, left open,
// close round, leader left open, second copier, rejections. Every alert is
// raised once per key and never repeated (spec §7.6, §7.7, §8).
using System;
using System.Collections.Generic;
using System.Linq;

namespace NinjaTrader.NinjaScript.AddOns.Copier
{
    public partial class CopierEngine
    {
        class PendingClose { public long At; public int Trade; public Dictionary<string, int> Snapshot; }
        class PendingRetry { public long Due; public FollowerLink Link; public OrderRequest Request; public string Instrument; }

        readonly Dictionary<string, long> lastActivity = new Dictionary<string, long>(StringComparer.Ordinal);        // group|instr
        readonly Dictionary<string, long> lastLeaderOrder = new Dictionary<string, long>(StringComparer.Ordinal);     // leader|instr|side
        readonly Dictionary<string, int> tradeNo = new Dictionary<string, int>(StringComparer.Ordinal);              // group|instr
        readonly Dictionary<string, HashSet<string>> participants = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        readonly Dictionary<string, PendingClose> pendingClose = new Dictionary<string, PendingClose>(StringComparer.Ordinal);
        readonly Dictionary<string, long> leaderAloneSince = new Dictionary<string, long>(StringComparer.Ordinal);
        readonly HashSet<string> refusedThisTrade = new HashSet<string>(StringComparer.Ordinal);                    // group|follower|instr
        readonly HashSet<string> retried = new HashSet<string>(StringComparer.Ordinal);
        readonly List<PendingRetry> retries = new List<PendingRetry>();
        readonly HashSet<string> instrumentsSeen = new HashSet<string>(StringComparer.Ordinal);
        int mismatchSeq;

        static string GI(string g, string i) { return g + "\u0001" + i; }
        static string GFI(string g, string f, string i) { return g + "\u0001" + (f ?? "").ToUpperInvariant() + "\u0001" + i; }
        void Touch(string g, string i) { lastActivity[GI(g, i)] = clock.NowMs; }
        bool Quiet(string g, string i, long ms) { long t; return !lastActivity.TryGetValue(GI(g, i), out t) || clock.NowMs - t >= ms; }
        int Trade(string g, string i) { int n; return tradeNo.TryGetValue(GI(g, i), out n) ? n : 0; }
        HashSet<string> Participants(string g, string i)
        {
            HashSet<string> p;
            if (!participants.TryGetValue(GI(g, i), out p)) { p = new HashSet<string>(Acct.Cmp); participants[GI(g, i)] = p; }
            return p;
        }
        IEnumerable<GroupConfig> LiveGroups { get { return Config.Groups.Where(g => g.Enabled && g.Mode == Mode.Live); } }
        IEnumerable<GroupConfig> LedBy(string account) { return LiveGroups.Where(g => Acct.Same(g.Leader, account)); }

        // ---------------- event hooks ----------------

        partial void OnOwnOrderHook(OrderInfo o, OrderInfo prev)
        {
            instrumentsSeen.Add(o.Instrument);
            foreach (var g in LedBy(o.Account))
            {
                Touch(g.Id, o.Instrument);
                // A new order while flat: freeze what followers hold, so the pending close round
                // is judged on the old trade, not on copies of the new one.
                PendingClose pc;
                if (prev == null && ledger.Own(g.Leader, o.Instrument) == 0 && pendingClose.TryGetValue(GI(g.Id, o.Instrument), out pc) && pc.Snapshot == null)
                    pc.Snapshot = Participants(g.Id, o.Instrument).ToDictionary(f => f, f => broker.Position(f, o.Instrument), Acct.Cmp);
            }
            if (prev != null) return;

            if (LedBy(o.Account).Any()) lastLeaderOrder[(o.Account.ToUpperInvariant()) + "\u0001" + o.Instrument + "\u0001" + o.Side] = clock.NowMs;

            // Second copier: an order we did not place shows up on an armed follower right after its leader traded.
            foreach (var g in LiveGroups.Where(x => IsArmed(x.Id, o.Account)))
            {
                long t;
                if (lastLeaderOrder.TryGetValue(g.Leader.ToUpperInvariant() + "\u0001" + o.Instrument + "\u0001" + o.Side, out t)
                    && clock.NowMs - t <= CopierTimings.SecondCopierWindowMs)
                {
                    DisarmEverywhere(o.Account, "possible second copier");
                    RaiseOnce(AlertKind.SecondCopier, true, "second|" + o.Account + "|" + o.Id, o.Account,
                        o.Account + ": an order the copier did not place appeared right after " + g.Leader + " traded — is another copier running? Copying to it is off.");
                    break;
                }
            }
        }

        partial void OnFollowerOrderHook(OrderInfo o, OrderInfo prev)
        {
            string gid, lid;
            FollowerLink link = null;
            if (ChainGuard.TryParse(o.Name, out gid, out lid))
                link = map.ByLeader(gid, lid).FirstOrDefault(l => Acct.Same(l.Follower, o.Account)) ?? map.ByFollowerOrder(o.Id);
            else link = map.ByFollowerOrder(o.Id);
            if (link == null) return;
            Touch(link.GroupId, o.Instrument);

            if (o.State != OrdState.Rejected || (prev != null && prev.State == OrdState.Rejected)) return;

            string key = link.GroupId + "|" + link.LeaderOrderId + "|" + link.Follower;
            if (link.Reducing && o.IsStop)
            {
                if (!retried.Contains(key))
                {
                    retried.Add(key);
                    Note("stop-rejected", o.Account, (o.RejectReason ?? "") + " — retrying once");
                    retries.Add(new PendingRetry
                    {
                        Due = clock.NowMs + CopierTimings.StopRetryDelayMs, Link = link, Instrument = o.Instrument,
                        Request = new OrderRequest { Account = o.Account, Instrument = o.Instrument, Name = o.Name, Oco = o.Oco, Side = o.Side, Type = o.Type, Qty = o.Qty, LimitPrice = o.LimitPrice, StopPrice = o.StopPrice }
                    });
                }
                else
                {
                    RaiseOnce(AlertKind.NoStop, true, "nostop|" + GFI(link.GroupId, o.Account, o.Instrument) + "|" + Trade(link.GroupId, o.Instrument), o.Account,
                        o.Account + " is in a trade with NO STOP (rejected twice: " + o.RejectReason + "). Open the Copier tab to flatten.");
                }
                return;
            }
            DisarmFollower(link.GroupId, o.Account, "order rejected");
            RaiseOnce(AlertKind.Rejected, true, "rejected|" + o.Id, o.Account,
                o.Account + ": copied order rejected (" + o.RejectReason + "). Copying to it is off; others continue.");
        }

        partial void OnOwnFillHook(Execution e)
        {
            instrumentsSeen.Add(e.Instrument);
            if (broker.Position(e.Account, e.Instrument) == 0 && Config.Groups.Any(x => x.Enabled && CopyPlanner.Member(x, e.Account) != null))
                CancelGhosts(e.Account, e.Instrument);
            foreach (var g in LedBy(e.Account))
            {
                Touch(g.Id, e.Instrument);
                int after = ledger.Own(e.Account, e.Instrument), before = after - e.Signed;
                string k = GI(g.Id, e.Instrument);
                if (before == 0 && after != 0)
                {
                    PendingClose pc;
                    if (pendingClose.TryGetValue(k, out pc)) EvaluateClose(g, e.Instrument, pc);
                    tradeNo[k] = Trade(g.Id, e.Instrument) + 1;
                    Participants(g.Id, e.Instrument).Clear();
                    foreach (var f in refusedThisTrade.Where(x => x.StartsWith(g.Id + "\u0001", StringComparison.Ordinal) && x.EndsWith("\u0001" + e.Instrument, StringComparison.Ordinal)).ToList())
                        refusedThisTrade.Remove(f);
                    // followers already holding from this group (joined before the fill) take part
                    foreach (var m in g.Followers) if (ledger.Copied(m.Account, g.Id, e.Instrument) != 0) Participants(g.Id, e.Instrument).Add(m.Account);
                }
                else if (before != 0 && after == 0)
                    pendingClose[k] = new PendingClose { At = clock.NowMs, Trade = Trade(g.Id, e.Instrument) };
            }
        }

        partial void OnFollowerFillHook(Execution e, string group)
        {
            instrumentsSeen.Add(e.Instrument);
            Touch(group, e.Instrument);
            var g = Group(group);
            if (g == null) return;
            if (ledger.Copied(e.Account, group, e.Instrument) != 0) Participants(group, e.Instrument).Add(e.Account);
            CapToMaxQty(g, e.Account, e.Instrument);
            TrimExits(g, e.Account, e.Instrument);
            if (broker.Position(e.Account, e.Instrument) == 0) { CancelGhosts(e.Account, e.Instrument); return; }
            if (g.Mode == Mode.Live) SyncProtection(g, e.Account, e.Instrument);
        }

        /// <summary>After a follower fill: every working leader exit/stop/target gets a follower copy sized to what the follower holds.</summary>
        void SyncProtection(GroupConfig g, string follower, string instrument, bool replaceDead = false)
        {
            var m = CopyPlanner.Member(g, follower);
            if (m == null || !IsArmed(g.Id, follower)) return;
            int own = ledger.Own(g.Leader, instrument);
            if (own == 0) return;
            int copied = ledger.Copied(follower, g.Id, instrument);
            var leaderExits = workingOrders.Values.Where(o => Acct.Same(o.Account, g.Leader) && o.Instrument == instrument && o.IsWorking
                && !ChainGuard.IsCopierName(o.Name) && (o.Side == Side.Buy ? 1 : -1) != Math.Sign(own)).ToList();
            bool changed = false;
            foreach (var lo in leaderExits)
            {
                int want = ProtectionSizer.ReducingQty(lo.Qty - lo.Filled, m.Multiplier, copied);
                var link = map.ByLeader(g.Id, lo.Id).FirstOrDefault(l => Acct.Same(l.Follower, follower));
                if (link != null && inFlight.Contains(link)) continue; // its own Submit is still running
                if (link != null && link.Sent)
                {
                    OrderInfo fo;
                    bool known = orderCache.TryGetValue(link.FollowerOrderId, out fo);
                    if (known && fo.IsWorking && fo.Qty - fo.Filled != want && want > 0)
                    {
                        broker.Change(fo.Id, fo.Filled + want, fo.LimitPrice, fo.StopPrice);
                        Note("resize", follower, fo.Id + " -> " + want);
                    }
                    // On (re-)arm, an exit that was cancelled is placed again; a filled one never is.
                    bool dead = known && (fo.State == OrdState.Cancelled || fo.State == OrdState.Rejected);
                    if (!(replaceDead && dead)) continue;
                }
                // same rule as every copied exit: never more than the follower really holds in that direction
                int actual = broker.Position(follower, instrument);
                int holding = (lo.Side == Side.Sell) == (actual > 0) ? Math.Abs(actual) : 0;
                want = Math.Min(want, holding);
                if (want <= 0) continue;
                var req = new OrderRequest
                {
                    Account = follower, Instrument = instrument, Side = lo.Side, Type = lo.Type, Qty = want, LimitPrice = lo.LimitPrice, StopPrice = lo.StopPrice,
                    Name = ChainGuard.Tag(g.Id, lo.Id), Oco = map.FreshOco(follower, g.Id, lo.Oco)
                };
                if (link == null) { link = new FollowerLink { GroupId = g.Id, LeaderOrderId = lo.Id, Follower = follower, Reducing = true }; map.Add(link); }
                link.Reducing = true; link.FollowerOco = req.Oco;
                inFlight.Add(link);
                string id;
                try { id = broker.Submit(req); } finally { inFlight.Remove(link); }
                map.SetFollowerOrder(link, id);
                changed = true;
                Note("protect", follower, lo.Side + " " + want + " " + lo.Type + " -> " + id);
            }
            if (changed) SaveState();
        }

        /// <summary>Hard limit: what a follower holds from a group plus what its working copied entries could
        /// still add never exceeds max qty (an OCO leg can part-fill before its sibling fills in full).</summary>
        void CapToMaxQty(GroupConfig g, string follower, string instrument)
        {
            var m = CopyPlanner.Member(g, follower);
            if (m == null) return;
            int copied = ledger.Copied(follower, g.Id, instrument);
            string tag = ChainGuard.Tag(g.Id, "");
            foreach (var o in workingOrders.Values.Where(x => Acct.Same(x.Account, follower) && x.Instrument == instrument
                         && x.Name != null && x.Name.StartsWith(tag, StringComparison.Ordinal)).ToList())
            {
                var l = map.ByFollowerOrder(o.Id);
                if (l == null || l.Reducing || inFlight.Contains(l)) continue;
                int dir = o.Side == Side.Buy ? 1 : -1;
                int rest = o.Qty - o.Filled;
                int room = Math.Max(0, m.MaxQty - Math.Max(0, copied * dir)); // how much more this side may add
                // OCO siblings are alternatives, not additions: each leg is judged on its own.
                if (rest <= room) continue;
                if (room == 0) { broker.Cancel(o.Id); Note("cap", follower, o.Id + " cancelled: would exceed max qty " + m.MaxQty); }
                else { broker.Change(o.Id, o.Filled + room, o.LimitPrice, o.StopPrice); Note("cap", follower, o.Id + " -> " + room + " left (max qty " + m.MaxQty + ")"); }
            }
        }

        /// <summary>A follower's copied exits never close more than it holds from that group: an exit that would
        /// open a position is cancelled, a too-big one is shrunk (stacked, non-OCO exits).</summary>
        void TrimExits(GroupConfig g, string follower, string instrument)
        {
            int copied = ledger.Copied(follower, g.Id, instrument);
            string tag = ChainGuard.Tag(g.Id, "");
            foreach (var o in workingOrders.Values.Where(x => Acct.Same(x.Account, follower) && x.Instrument == instrument
                         && x.Name != null && x.Name.StartsWith(tag, StringComparison.Ordinal)).ToList())
            {
                var l = map.ByFollowerOrder(o.Id);
                if (l == null || !l.Reducing || inFlight.Contains(l)) continue;
                bool closesHolding = copied != 0 && (o.Side == Side.Sell) == (copied > 0);
                int rest = o.Qty - o.Filled;
                if (!closesHolding) { broker.Cancel(o.Id); Note("trim", follower, o.Id + " cancelled: nothing left to close"); }
                else if (rest > Math.Abs(copied)) { broker.Change(o.Id, o.Filled + Math.Abs(copied), o.LimitPrice, o.StopPrice); Note("trim", follower, o.Id + " -> " + Math.Abs(copied)); }
            }
        }

        /// <summary>A flat follower must not keep copier exits/stops working: one could open a new position (spec §8 row 6).</summary>
        void CancelGhosts(string follower, string instrument)
        {
            foreach (var o in workingOrders.Values.Where(x => Acct.Same(x.Account, follower) && x.Instrument == instrument && x.IsWorking).ToList())
            {
                var l = map.ByFollowerOrder(o.Id);
                if (l == null || !l.Reducing || inFlight.Contains(l)) continue;
                broker.Cancel(o.Id);
                Note("cancel-ghost", follower, o.Id);
            }
        }

        readonly HashSet<string> orphanNoted = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>A copied order whose leader order was cancelled or rejected must not stay working
        /// (the cancel can miss a follower that was offline at the time).</summary>
        void SweepOrphans()
        {
            foreach (var o in workingOrders.Values.ToList())
            {
                string gid, lid; OrderInfo lo;
                if (!ChainGuard.TryParse(o.Name, out gid, out lid) || !orderCache.TryGetValue(lid, out lo)) continue;
                if (lo.State != OrdState.Cancelled && lo.State != OrdState.Rejected) continue;
                if (!broker.IsConnected(o.Account)) continue;
                broker.Cancel(o.Id);
                if (orphanNoted.Add(o.Id)) Note("cancel-orphan", o.Account, o.Id + " (leader order " + lid + " was " + lo.State + ")");
            }
        }

        // ---------------- periodic checks ----------------

        partial void TickHook()
        {
            long now = clock.NowMs;

            foreach (var r in retries.Where(x => x.Due <= now).ToList())
            {
                retries.Remove(r);
                if (!IsArmed(r.Link.GroupId, r.Link.Follower) && CopyPlanner.Member(Group(r.Link.GroupId) ?? new GroupConfig(), r.Link.Follower) == null) continue;
                if (broker.Position(r.Link.Follower, r.Instrument) == 0 || ledger.Copied(r.Link.Follower, r.Link.GroupId, r.Instrument) == 0)
                { Note("stop-retry-dropped", r.Link.Follower, "already flat"); continue; }
                string id = broker.Submit(r.Request);
                map.SetFollowerOrder(r.Link, id);
                Note("stop-retry", r.Link.Follower, id);
                SaveState();
            }

            SweepOrphans();

            foreach (var g in LiveGroups)
            {
                var instruments = instrumentsSeen.ToList();
                foreach (var i in instruments)
                {
                    CheckMismatch(g, i);
                    CheckNoStop(g, i);
                    CheckLeaderAlone(g, i);
                    PendingClose pc;
                    if (pendingClose.TryGetValue(GI(g.Id, i), out pc) && now - pc.At >= CopierTimings.LeftOpenGraceMs) EvaluateClose(g, i, pc);
                }
            }
            ExtraTick();
        }
        partial void ExtraTickHook();
        void ExtraTick() { ExtraTickHook(); }

        void CheckMismatch(GroupConfig g, string i)
        {
            if (!Quiet(g.Id, i, CopierTimings.ReconcileSettleMs)) return;
            int own = ledger.Own(g.Leader, i);
            foreach (var m in g.Followers.Where(f => f.Enabled && IsActive(g, f.Account)))
            {
                int expected = own * m.Multiplier, copied = ledger.Copied(m.Account, g.Id, i);
                if (copied == expected) continue;
                // Under-sized because an add was refused (already told): fine. Anything else is a mismatch.
                bool underSized = Math.Sign(copied) == Math.Sign(expected) && Math.Abs(copied) < Math.Abs(expected);
                if (underSized && (refusedThisTrade.Contains(GFI(g.Id, m.Account, i)) || Math.Abs(expected) > m.MaxQty)) continue;
                DisarmFollower(g.Id, m.Account, "position mismatch");
                RaiseOnce(AlertKind.Mismatch, true, "mismatch|" + GFI(g.Id, m.Account, i) + "|" + (++mismatchSeq), m.Account,
                    m.Account + " holds " + copied + " " + i + " from " + g.Leader + " but should hold " + expected + ". Copying to it is off.");
            }
        }

        void CheckNoStop(GroupConfig g, string i)
        {
            int own = ledger.Own(g.Leader, i);
            if (own == 0 || !Quiet(g.Id, i, CopierTimings.ReconcileSettleMs)) return;
            bool leaderHasStop = workingOrders.Values.Any(o => Acct.Same(o.Account, g.Leader) && o.Instrument == i && o.IsWorking && o.IsStop
                && !ChainGuard.IsCopierName(o.Name) && (o.Side == Side.Buy ? 1 : -1) != Math.Sign(own));
            if (!leaderHasStop) return;
            foreach (var m in g.Followers.Where(f => f.Enabled && IsArmed(g.Id, f.Account)))
            {
                if (ledger.Copied(m.Account, g.Id, i) == 0 || broker.Position(m.Account, i) == 0) continue;
                string tag = ChainGuard.Prefix + g.Id + "|";
                bool hasStop = workingOrders.Values.Any(o => Acct.Same(o.Account, m.Account) && o.Instrument == i && o.IsWorking && o.IsStop && o.Name != null && o.Name.StartsWith(tag, StringComparison.Ordinal));
                if (hasStop) continue;
                RaiseOnce(AlertKind.NoStop, true, "nostop|" + GFI(g.Id, m.Account, i) + "|" + Trade(g.Id, i), m.Account,
                    m.Account + " is in a trade with NO STOP while " + g.Leader + " has one. Open the Copier tab to flatten.");
            }
        }

        void CheckLeaderAlone(GroupConfig g, string i)
        {
            string k = GI(g.Id, i);
            int own = ledger.Own(g.Leader, i);
            var members = Participants(g.Id, i).Where(f => CopyPlanner.Member(g, f) != null).ToList();
            bool alone = own != 0 && members.Count > 0 && members.All(f => broker.Position(f, i) == 0);
            if (!alone) { leaderAloneSince.Remove(k); return; }
            long since;
            if (!leaderAloneSince.TryGetValue(k, out since)) { leaderAloneSince[k] = clock.NowMs; return; }
            if (clock.NowMs - since < CopierTimings.LeftOpenGraceMs) return;
            RaiseOnce(AlertKind.LeaderLeftOpen, true, "leaderopen|" + k + "|" + Trade(g.Id, i), g.Leader,
                g.Leader + " (leader) still open: " + Math.Abs(own) + " " + i + " " + (own > 0 ? "long" : "short") + " — all followers closed");
        }

        void EvaluateClose(GroupConfig g, string i, PendingClose pc)
        {
            pendingClose.Remove(GI(g.Id, i));
            var members = Participants(g.Id, i).Where(f => CopyPlanner.Member(g, f) != null).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
            if (members.Count == 0) return;
            Func<string, int> pos = f => { int v; return pc.Snapshot != null && pc.Snapshot.TryGetValue(f, out v) ? v : broker.Position(f, i); };
            var open = members.Where(f => pos(f) != 0).ToList();
            foreach (var f in open)
            {
                int q = pos(f);
                RaiseOnce(AlertKind.LeftOpen, true, "leftopen|" + GFI(g.Id, f, i) + "|" + pc.Trade, f,
                    f + " still open: " + Math.Abs(q) + " " + i + " " + (q > 0 ? "long" : "short") + " — all others closed");
            }
            int total = members.Count + 1, closed = total - open.Count;
            string msg = open.Count == 0
                ? "Closed on " + closed + " of " + total + " \u2713 (" + i + ", leader " + g.Leader + ")"
                : "Closed on " + closed + " of " + total + " — " + string.Join(", ", open) + " still open (" + i + ")";
            RaiseOnce(AlertKind.CloseRound, open.Count > 0, "close|" + GI(g.Id, i) + "|" + pc.Trade, g.Leader, msg);
        }

        void RecordRefusalForTrade(Refusal r, string instrument)
        {
            if (r.Reason != null && r.Reason.StartsWith(CopyPlanner.OverMaxQty, StringComparison.Ordinal))
                refusedThisTrade.Add(GFI(r.GroupId, r.Follower, instrument));
        }
    }
}
