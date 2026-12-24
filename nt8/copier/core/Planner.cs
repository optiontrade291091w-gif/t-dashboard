// Trade copier core: what each follower should do when the leader's order
// appears, changes, or is cancelled. Pure decisions — the engine executes them.
// Spec §7.1 (CopyPlanner), §8 rows 2, 3, 5, 17, 18.
using System;
using System.Collections.Generic;
using System.Linq;

namespace NinjaTrader.NinjaScript.AddOns.Copier
{
    public enum ActionKind { Submit, Change, Cancel }

    public class FollowerAction
    {
        public ActionKind Kind;
        public string Follower, GroupId, LeaderOrderId, FollowerOrderId;
        public OrderRequest Request;
        public int NewQty;
        public double NewLimit, NewStop;
        public bool Reducing;
        public override string ToString() { return Kind + " " + Follower + " " + (Request != null ? Request.Side + " " + Request.Qty + " " + Request.Type : FollowerOrderId + " q" + NewQty); }
    }

    public class Refusal
    {
        public string Follower, GroupId, LeaderOrderId, Reason;
        /// <summary>True when the user should be told (e.g. over max qty). "No copied position" is logged only.</summary>
        public bool Alert;
    }

    public class Plan
    {
        public List<FollowerAction> Actions = new List<FollowerAction>();
        public List<Refusal> Refusals = new List<Refusal>();
    }

    public static class ProtectionSizer
    {
        /// <summary>An exit/stop/target on a follower is never bigger than what that follower actually holds from this group.</summary>
        public static int ReducingQty(int leaderQty, int multiplier, int copiedPosition)
        {
            return Math.Min(leaderQty * multiplier, Math.Abs(copiedPosition));
        }
    }

    public class CopyPlanner
    {
        public const string OverMaxQty = "over max qty";
        public const string NoCopiedPosition = "no copied position";

        /// <param name="previous">The last version of this leader order the engine saw, or null if it is new.</param>
        /// <param name="followerActive">Armed, connected, not pending-join.</param>
        /// <param name="pendingOpening">Optional: (follower, instrument, leader OCO) → {buy qty, sell qty (negative)} the
        /// follower's working copied entries in this group could still add, OCO alternatives counted once, this order's
        /// own OCO group excluded. Either side may fill, so the worst case is checked.</param>
        public Plan OnLeaderOrder(GroupConfig g, OrderInfo leaderOrder, OrderInfo previous, PositionLedger ledger, OrderMap map, Func<string, bool> followerActive,
            Func<string, string, string, int[]> pendingOpening = null)
        {
            var plan = new Plan();
            if (leaderOrder == null || ChainGuard.IsCopierName(leaderOrder.Name)) return plan; // never copy a copy

            var existing = map.ByLeader(g.Id, leaderOrder.Id);

            if (leaderOrder.State == OrdState.Cancelled || leaderOrder.State == OrdState.Rejected)
            {
                // Followers removed from the group keep their orders (spec §5).
                foreach (var l in existing.Where(x => x.Sent && Member(g, x.Follower) != null))
                    plan.Actions.Add(new FollowerAction { Kind = ActionKind.Cancel, Follower = l.Follower, GroupId = g.Id, LeaderOrderId = leaderOrder.Id, FollowerOrderId = l.FollowerOrderId, Reducing = l.Reducing });
                return plan;
            }

            // Changes to an order we already copied (price drag, qty edit).
            if (previous != null && leaderOrder.IsWorking &&
                (previous.Qty != leaderOrder.Qty || previous.LimitPrice != leaderOrder.LimitPrice || previous.StopPrice != leaderOrder.StopPrice))
            {
                foreach (var l in existing.Where(x => x.Sent))
                {
                    var m = Member(g, l.Follower);
                    if (m == null) continue; // follower removed from group: its orders are left alone (spec §5)
                    int remaining = leaderOrder.Qty - leaderOrder.Filled;
                    int q = l.Reducing
                        ? ProtectionSizer.ReducingQty(remaining, m.Multiplier, ledger.Copied(l.Follower, g.Id, leaderOrder.Instrument))
                        : remaining * m.Multiplier;
                    // An entry resized up is judged on the position it could leave, like a new one.
                    int held = Math.Abs(ledger.Copied(l.Follower, g.Id, leaderOrder.Instrument) + (leaderOrder.Side == Side.Buy ? q : -q));
                    if (!l.Reducing && (q > m.MaxQty || held > m.MaxQty))
                    {
                        plan.Refusals.Add(new Refusal { Follower = l.Follower, GroupId = g.Id, LeaderOrderId = leaderOrder.Id, Reason = OverMaxQty + " (" + Math.Max(q, held) + " > " + m.MaxQty + ")", Alert = true });
                        continue;
                    }
                    plan.Actions.Add(new FollowerAction { Kind = ActionKind.Change, Follower = l.Follower, GroupId = g.Id, LeaderOrderId = leaderOrder.Id, FollowerOrderId = l.FollowerOrderId, NewQty = q, NewLimit = leaderOrder.LimitPrice, NewStop = leaderOrder.StopPrice, Reducing = l.Reducing });
                }
            }

            // First sighting for each active follower. Only a working order is copied. A finished order seen for the first time is history
            // (NT8 replays old orders on startup) and is never copied late.
            if (!leaderOrder.IsWorking) return plan;
            int ownPos = ledger.Own(leaderOrder.Account, leaderOrder.Instrument);
            int signed = leaderOrder.Side == Side.Buy ? leaderOrder.Qty : -leaderOrder.Qty;
            bool reducing = ownPos != 0 && Math.Sign(signed) != Math.Sign(ownPos) && Math.Abs(signed) <= Math.Abs(ownPos);
            bool flip = ownPos != 0 && Math.Sign(signed) != Math.Sign(ownPos) && Math.Abs(signed) > Math.Abs(ownPos);

            foreach (var m in g.Followers.Where(f => f.Enabled))
            {
                if (map.Seen(g.Id, leaderOrder.Id, m.Account) || !followerActive(m.Account)) continue;
                int copied = ledger.Copied(m.Account, g.Id, leaderOrder.Instrument);
                int q;
                if (reducing)
                {
                    q = ProtectionSizer.ReducingQty(leaderOrder.Qty, m.Multiplier, copied);
                    if (q == 0)
                    {
                        plan.Refusals.Add(new Refusal { Follower = m.Account, GroupId = g.Id, LeaderOrderId = leaderOrder.Id, Reason = NoCopiedPosition, Alert = false });
                        continue;
                    }
                }
                else
                {
                    int opening = flip ? (Math.Abs(signed) - Math.Abs(ownPos)) * m.Multiplier : leaderOrder.Qty * m.Multiplier;
                    // Judge the position it would leave, not the order alone: scaling in adds to what is held.
                    int dir = leaderOrder.Side == Side.Buy ? 1 : -1;
                    var pending = pendingOpening == null ? new[] { 0, 0 } : pendingOpening(m.Account, leaderOrder.Instrument, leaderOrder.Oco);
                    int start = flip ? 0 : copied, after = start + dir * opening;
                    int resulting = Math.Max(Math.Abs(after), Math.Max(Math.Abs(after + pending[0]), Math.Abs(after + pending[1])));
                    if (opening > m.MaxQty || resulting > m.MaxQty)
                    {
                        plan.Refusals.Add(new Refusal { Follower = m.Account, GroupId = g.Id, LeaderOrderId = leaderOrder.Id, Reason = OverMaxQty + " (" + Math.Max(opening, resulting) + " > " + m.MaxQty + ")", Alert = true });
                        continue;
                    }
                    // A flip closes what this follower holds from the group, then opens the new part.
                    q = flip ? Math.Abs(copied) + opening : opening;
                }
                plan.Actions.Add(new FollowerAction
                {
                    Kind = ActionKind.Submit, Follower = m.Account, GroupId = g.Id, LeaderOrderId = leaderOrder.Id, Reducing = reducing,
                    Request = new OrderRequest
                    {
                        Account = m.Account, Instrument = leaderOrder.Instrument, Side = leaderOrder.Side, Type = leaderOrder.Type, Qty = q,
                        LimitPrice = leaderOrder.LimitPrice, StopPrice = leaderOrder.StopPrice,
                        Name = ChainGuard.Tag(g.Id, leaderOrder.Id), Oco = map.FreshOco(m.Account, g.Id, leaderOrder.Oco)
                    }
                });
            }
            return plan;
        }

        public static MemberConfig Member(GroupConfig g, string account)
        {
            return g.Followers.FirstOrDefault(f => Acct.Same(f.Account, account));
        }
    }
}
