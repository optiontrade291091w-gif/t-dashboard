using System;
using System.Collections.Generic;
using System.Linq;

namespace NinjaTrader.NinjaScript.AddOns.Copier.Tests
{
    /// <summary>Safety rules that must hold after every step of any test (spec §9).</summary>
    public static class Invariants
    {
        static readonly string[] Instruments = { "ES", "NQ" };

        /// <summary>Throws InvalidOperationException naming the first rule broken. "settled" = no activity for ≥ settle time and Tick has run.</summary>
        public static void CheckAll(World w, bool settled)
        {
            var e = w.Engine; var b = w.Broker; var cfg = e.Config;
            foreach (var g in cfg.Groups.Where(x => x.Enabled && x.Mode == Mode.Live))
                foreach (var m in g.Followers)
                    foreach (var i in Instruments)
                    {
                        int copied = e.Ledger.Copied(m.Account, g.Id, i), own = e.Ledger.Own(g.Leader, i);
                        // 1. never more than the leader's own position × multiplier, never over max qty
                        if (Math.Abs(copied) > m.MaxQty) Fail("1", m.Account + " copied " + copied + " " + i + " from " + g.Id + " > max " + m.MaxQty);
                        bool active = e.IsArmed(g.Id, m.Account) && !e.IsPendingJoin(g.Id, m.Account) && b.IsConnected(m.Account) && b.IsConnected(g.Leader);
                        if (settled && active && Math.Abs(copied) > Math.Abs(own) * m.Multiplier)
                            Fail("1", m.Account + " copied " + copied + " " + i + " but leader " + g.Leader + " holds " + own + " (×" + m.Multiplier + ")");
                        // 2. leader flat and settled → armed follower holds no copy and has no working copier orders
                        if (settled && active && own == 0)
                        {
                            if (copied != 0) Fail("2", m.Account + " still holds copied " + copied + " " + i + " while leader " + g.Leader + " is flat");
                            // a copy of a leader order that is no longer working is a ghost; so is an exit on a flat follower
                            foreach (var o in b.Orders(m.Account).Where(o => o.IsWorking && o.Instrument == i && o.Name != null && o.Name.StartsWith(ChainGuard.Tag(g.Id, ""), StringComparison.Ordinal)))
                            {
                                string gid, lid; ChainGuard.TryParse(o.Name, out gid, out lid);
                                var lo = b.Order(lid);
                                var link = e.Map.ByFollowerOrder(o.Id);
                                if (lo == null || !lo.IsWorking) Fail("2", m.Account + " has working copier order " + o.Id + " but leader order " + lid + " is not working");
                                if (link != null && link.Reducing && b.Position(m.Account, i) == 0) Fail("2", m.Account + " is flat but keeps exit " + o.Id + " working");
                            }
                        }
                        // 3. follower holding a copy while the leader has a stop → follower has a stop, or a NoStop alert was sent
                        if (settled && active && copied != 0 && b.Position(m.Account, i) != 0)
                        {
                            bool leaderStop = own != 0 && b.Orders(g.Leader).Any(o => o.IsWorking && o.IsStop && o.Instrument == i && !ChainGuard.IsCopierName(o.Name)
                                && (o.Side == Side.Buy ? 1 : -1) != Math.Sign(own));
                            bool hasStop = b.Orders(m.Account).Any(o => o.IsWorking && o.IsStop && o.Instrument == i && o.Name != null && o.Name.StartsWith(ChainGuard.Tag(g.Id, ""), StringComparison.Ordinal));
                            bool told = w.Alerts.Alerts.Any(a => a.Kind == AlertKind.NoStop && Acct.Same(a.Account, m.Account));
                            if (leaderStop && !hasStop && !told) Fail("3", m.Account + " holds " + copied + " " + i + " with no stop and no NoStop alert");
                        }
                    }
            // 4. no duplicate copy; a copier order is never treated as a leader order
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var l in e.Map.All)
            {
                if (!seen.Add(l.GroupId + "|" + l.LeaderOrderId + "|" + l.Follower)) Fail("4", "duplicate link " + l.GroupId + "/" + l.LeaderOrderId + " -> " + l.Follower);
                var lo = b.Order(l.LeaderOrderId);
                if (lo != null && ChainGuard.IsCopierName(lo.Name)) Fail("4", "copier order " + lo.Id + " was copied again (chaining)");
            }
            // 5. every money-at-risk alert is also in the log
            foreach (var a in w.Alerts.Alerts.Skip(w.AlertsBeforeEngine).Where(x => x.Urgent && x.Account != null))
                if (!e.Log.Any(l => Acct.Same(l.Account, a.Account))) Fail("5", "urgent " + a.Kind + " for " + a.Account + " has no log entry");
        }

        static void Fail(string rule, string msg) { throw new InvalidOperationException("invariant " + rule + ": " + msg); }
    }
}
