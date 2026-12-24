using System.Linq;

namespace NinjaTrader.NinjaScript.AddOns.Copier.Tests
{
    public class PlannerTests
    {
        static OrderInfo O(string id, Side s, int qty, OrdType t = OrdType.Market, OrdState st = OrdState.Working, string oco = null, double lim = 0, double stp = 0)
        { return new OrderInfo { Id = id, Account = "A", Instrument = "ES", Side = s, Type = t, Qty = qty, State = st, Oco = oco, LimitPrice = lim, StopPrice = stp, Name = "Entry" }; }
        static Plan P(GroupConfig g, OrderInfo o, PositionLedger led = null, OrderMap map = null, OrderInfo prev = null)
        { return new CopyPlanner().OnLeaderOrder(g, o, prev, led ?? new PositionLedger(), map ?? new OrderMap(), f => true); }
        static FollowerAction For(Plan p, string f) { return p.Actions.Single(a => a.Follower == f); }
        static void Copied(PositionLedger led, string f, string g, int signed)
        { led.ApplyFill(new Execution { Account = f, Instrument = "ES", Side = signed > 0 ? Side.Buy : Side.Sell, Qty = System.Math.Abs(signed) }, g); }

        [Test] public void Opening_Market_CopiesWithMultiplier()
        {
            var g = Cfg.G("g1", "A", "B", "C"); g.Followers[1].Multiplier = 3;
            var p = P(g, O("L1", Side.Buy, 2));
            Assert.Equal(2, p.Actions.Count);
            Assert.Equal(2, For(p, "B").Request.Qty); Assert.Equal(6, For(p, "C").Request.Qty);
            Assert.Equal(Side.Buy, For(p, "C").Request.Side);
            Assert.Equal("TC|g1|L1", For(p, "B").Request.Name);
            Assert.Equal("C", For(p, "C").Request.Account);
            Assert.False(For(p, "B").Reducing);
        }
        [Test] public void Opening_OverMaxQty_Refused()
        {
            var g = Cfg.G("g1", "A", "B", "C"); g.Followers[1].Multiplier = 3; g.Followers[1].MaxQty = 5;
            var p = P(g, O("L1", Side.Buy, 2));
            Assert.Equal(1, p.Actions.Count); Assert.Equal("B", p.Actions[0].Follower);
            Assert.Equal(1, p.Refusals.Count); Assert.Equal("C", p.Refusals[0].Follower);
            Assert.Contains("over max qty", p.Refusals[0].Reason);
        }
        [Test] public void Reducing_SizedToCopiedPosition()
        {
            var g = Cfg.G("g1", "A", "B");
            var led = new PositionLedger();
            led.ApplyFill(new Execution { Account = "A", Instrument = "ES", Side = Side.Buy, Qty = 5 }, null);
            Copied(led, "B", "g1", 3);
            var a = For(P(g, O("L2", Side.Sell, 2, OrdType.StopMarket, stp: 90), led), "B");
            Assert.Equal(2, a.Request.Qty); Assert.True(a.Reducing); Assert.Equal(90.0, a.Request.StopPrice);
            Assert.Equal(3, For(P(g, O("L3", Side.Sell, 5, OrdType.StopMarket), led), "B").Request.Qty);
        }
        [Test] public void Reducing_FollowerWithNoCopiedPosition_Skipped()
        {
            var g = Cfg.G("g1", "A", "B", "C");
            var led = new PositionLedger();
            led.ApplyFill(new Execution { Account = "A", Instrument = "ES", Side = Side.Buy, Qty = 2 }, null);
            Copied(led, "B", "g1", 2);
            var p = P(g, O("L2", Side.Sell, 2), led);
            Assert.Equal(1, p.Actions.Count); Assert.Equal("B", p.Actions[0].Follower);
            Assert.Equal("C", p.Refusals.Single().Follower);
            Assert.Contains("no copied position", p.Refusals[0].Reason);
            Assert.False(p.Refusals[0].Alert, "not alerted");
        }
        [Test] public void Flip_SizedToCopiedPlusNew()
        {
            var g = Cfg.G("g1", "A", "B", "C"); g.Followers[0].Multiplier = 2;
            var led = new PositionLedger();
            led.ApplyFill(new Execution { Account = "A", Instrument = "ES", Side = Side.Buy, Qty = 1 }, null);
            Copied(led, "B", "g1", 2);   // in line: 1 x 2
            // C has 0 copied (its entry was refused): the flip only opens the new part
            var p = P(g, O("L2", Side.Sell, 3), led);
            Assert.Equal(2 + 2 * 2, For(p, "B").Request.Qty);
            Assert.Equal(2, For(p, "C").Request.Qty);
        }
        [Test] public void CopierNamedOrder_NotCopied()
        {
            var o = O("L1", Side.Buy, 1); o.Name = "TC|g9|X";
            var p = P(Cfg.G("g1", "A", "B"), o);
            Assert.Equal(0, p.Actions.Count); Assert.Equal(0, p.Refusals.Count);
        }
        [Test] public void Oco_FreshPerFollower()
        {
            var p = P(Cfg.G("g1", "A", "B", "C"), O("L1", Side.Buy, 1, OrdType.Limit, oco: "X", lim: 100));
            string b = For(p, "B").Request.Oco, c = For(p, "C").Request.Oco;
            Assert.True(b != null && c != null && b != c && b != "X" && c != "X");
            Assert.Equal(100.0, For(p, "B").Request.LimitPrice);
        }
        [Test] public void Cancel_CancelsMapped()
        {
            var map = new OrderMap();
            map.Add(new FollowerLink { GroupId = "g1", LeaderOrderId = "L1", Follower = "B", FollowerOrderId = "B-1" });
            map.Add(new FollowerLink { GroupId = "g1", LeaderOrderId = "L1", Follower = "C", FollowerOrderId = null });
            var p = P(Cfg.G("g1", "A", "B", "C"), O("L1", Side.Buy, 1, OrdType.Limit, OrdState.Cancelled), map: map);
            Assert.Equal(1, p.Actions.Count);
            Assert.Equal(ActionKind.Cancel, p.Actions[0].Kind); Assert.Equal("B-1", p.Actions[0].FollowerOrderId);
        }
        [Test] public void Rejected_CancelsMapped()
        {
            var map = new OrderMap();
            map.Add(new FollowerLink { GroupId = "g1", LeaderOrderId = "L1", Follower = "B", FollowerOrderId = "B-1" });
            var p = P(Cfg.G("g1", "A", "B"), O("L1", Side.Buy, 1, OrdType.Limit, OrdState.Rejected), map: map);
            Assert.Equal(ActionKind.Cancel, p.Actions.Single().Kind);
        }
        [Test] public void Change_PriceAndQty()
        {
            var g = Cfg.G("g1", "A", "B"); g.Followers[0].Multiplier = 2;
            var map = new OrderMap();
            map.Add(new FollowerLink { GroupId = "g1", LeaderOrderId = "L1", Follower = "B", FollowerOrderId = "B-1" });
            var prev = O("L1", Side.Buy, 2, OrdType.Limit, lim: 100);
            var cur = O("L1", Side.Buy, 3, OrdType.Limit, lim: 101);
            var a = P(g, cur, map: map, prev: prev).Actions.Single();
            Assert.Equal(ActionKind.Change, a.Kind); Assert.Equal("B-1", a.FollowerOrderId);
            Assert.Equal(6, a.NewQty); Assert.Equal(101.0, a.NewLimit);
        }
        [Test] public void Change_OverMaxQty_RefusedNotTrimmed()
        {
            var g = Cfg.G("g1", "A", "B"); g.Followers[0].MaxQty = 2;
            var map = new OrderMap();
            map.Add(new FollowerLink { GroupId = "g1", LeaderOrderId = "L1", Follower = "B", FollowerOrderId = "B-1" });
            var p = P(g, O("L1", Side.Buy, 3, OrdType.Limit, lim: 100), map: map, prev: O("L1", Side.Buy, 2, OrdType.Limit, lim: 100));
            Assert.Equal(0, p.Actions.Count);
            Assert.Contains("over max qty", p.Refusals.Single().Reason);
        }
        [Test] public void NoChange_NoAction()
        {
            var map = new OrderMap();
            map.Add(new FollowerLink { GroupId = "g1", LeaderOrderId = "L1", Follower = "B", FollowerOrderId = "B-1" });
            var o = O("L1", Side.Buy, 2, OrdType.Limit, lim: 100);
            Assert.Equal(0, P(Cfg.G("g1", "A", "B"), o, map: map, prev: o.Clone()).Actions.Count);
        }
        [Test] public void Inactive_Follower_Skipped()
        {
            var p = new CopyPlanner().OnLeaderOrder(Cfg.G("g1", "A", "B", "C"), O("L1", Side.Buy, 1), null, new PositionLedger(), new OrderMap(), f => f != "C");
            Assert.Equal("B", p.Actions.Single().Follower);
        }
        [Test] public void DisabledMember_Skipped()
        {
            var g = Cfg.G("g1", "A", "B", "C"); g.Followers[1].Enabled = false;
            Assert.Equal("B", P(g, O("L1", Side.Buy, 1)).Actions.Single().Follower);
        }
        [Test] public void AlreadySeen_Skipped()
        {
            var map = new OrderMap();
            map.Add(new FollowerLink { GroupId = "g1", LeaderOrderId = "L1", Follower = "B", FollowerOrderId = "B-1" });
            Assert.Equal("C", P(Cfg.G("g1", "A", "B", "C"), O("L1", Side.Buy, 1), map: map).Actions.Single().Follower);
        }
        [Test] public void Cancel_SkipsRemovedFollower()
        {
            var map = new OrderMap();
            map.Add(new FollowerLink { GroupId = "g1", LeaderOrderId = "L1", Follower = "B", FollowerOrderId = "B-1" });
            Assert.Equal(0, P(Cfg.G("g1", "A", "C"), O("L1", Side.Buy, 1, OrdType.Limit, OrdState.Cancelled), map: map).Actions.Count);
        }
        [Test] public void Change_QtyUp_WouldPassMaxQtyWithHeldPosition_Refused()
        {
            var g = Cfg.G("g1", "A", "B"); g.Followers[0].Multiplier = 2;
            var w = new World("A", "B").Config(g).ArmAll();
            w.Buy("A", 3);                                            // B holds 6
            string lid = w.Manual("A", Side.Buy, 1, OrdType.Limit, lim: 97); // B: working buy 2 → worst 8, fine
            w.Broker.Change(lid, 3, 97, 0);                           // B would go to 6 → worst 12
            var bo = w.Broker.Orders("B").Single(o => o.IsWorking);
            Assert.Equal(2, bo.Qty, "change refused: held 6 + 6 > max 10");
            Assert.Equal(1, w.Alerts.Alerts.Count(x => x.Kind == AlertKind.Refused));
        }
        [Test] public void FinishedOrder_NotCopiedLate()
        {
            var prev = O("L1", Side.Buy, 1, OrdType.Limit);
            var cur = O("L1", Side.Buy, 1, OrdType.Limit, OrdState.Filled);
            Assert.Equal(0, P(Cfg.G("g1", "A", "B"), cur, prev: prev).Actions.Count);
            Assert.Equal(0, P(Cfg.G("g1", "A", "B"), cur).Actions.Count, "first sighting already filled = history (NT8 startup replay): never copied");
        }
        [Test] public void ProtectionSizer_Table()
        {
            Assert.Equal(2, ProtectionSizer.ReducingQty(2, 1, 5));
            Assert.Equal(5, ProtectionSizer.ReducingQty(2, 3, 5));
            Assert.Equal(0, ProtectionSizer.ReducingQty(2, 1, 0));
            Assert.Equal(2, ProtectionSizer.ReducingQty(2, 1, -3));
        }
        [Test] public void Ledger_OwnAndCopiedSeparate()
        {
            var led = new PositionLedger();
            led.ApplyFill(new Execution { Account = "B", Instrument = "ES", Side = Side.Buy, Qty = 2 }, null);
            led.ApplyFill(new Execution { Account = "b", Instrument = "ES", Side = Side.Sell, Qty = 3 }, "g1");
            Assert.Equal(2, led.Own("B", "ES")); Assert.Equal(-3, led.Copied("B", "g1", "ES"));
            Assert.Equal(0, led.Copied("B", "g2", "ES")); Assert.Equal(0, led.Own("B", "NQ"));
        }
    }
}
