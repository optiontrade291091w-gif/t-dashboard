using System.Linq;

namespace NinjaTrader.NinjaScript.AddOns.Copier.Tests
{
    /// <summary>One test (at least) per reported copier problem — see nt8/copier/SCENARIOS.md.</summary>
    public class ScenarioTests
    {
        static World W3() { return new World("A", "B", "C").Config(Cfg.G("g1", "A", "B", "C")).ArmAll(); }
        static OrderInfo Stop(World w, string acct) { return w.Broker.Orders(acct).Single(o => o.IsWorking && o.IsStop); }

        [Test] public void Atm_BracketAfterEntryFill_Copied()
        {
            var w = W3();
            w.Buy("A", 2);
            w.Manual("A", Side.Sell, 2, OrdType.Limit, lim: 104, oco: "ATM1");
            w.Manual("A", Side.Sell, 2, OrdType.StopMarket, stp: 96, oco: "ATM1");
            var bOcos = w.Broker.Orders("B").Where(o => o.IsWorking).Select(o => o.Oco).Distinct().ToList();
            var cOcos = w.Broker.Orders("C").Where(o => o.IsWorking).Select(o => o.Oco).Distinct().ToList();
            Assert.Equal(1, bOcos.Count); Assert.Equal(1, cOcos.Count);
            Assert.True(bOcos[0] != "ATM1" && cOcos[0] != "ATM1" && bOcos[0] != cOcos[0], "each follower gets its own fresh OCO id");
            w.Broker.SetPrice("ES", 104);
            Assert.Equal(0, w.Pos("A") + w.Pos("B") + w.Pos("C"));
            Assert.Equal(0, w.Working("A") + w.Working("B") + w.Working("C"));
        }
        [Test] public void PartialFillEntry_StopsResizedOnEachFill()
        {
            var w = new World("A", "B").Config(Cfg.G("g1", "A", "B")).ArmAll();
            string lid = w.Manual("A", Side.Buy, 3, OrdType.Limit, lim: 90);
            var bEntry = w.Broker.Orders("B").Single(o => o.IsWorking);
            w.Broker.PartialFill(lid, 3);
            w.Broker.PartialFill(bEntry.Id, 1);
            w.Manual("A", Side.Sell, 3, OrdType.StopMarket, stp: 85);
            Assert.Equal(1, Stop(w, "B").Qty);
            w.Broker.PartialFill(bEntry.Id, 1); Assert.Equal(2, Stop(w, "B").Qty);
            w.Broker.PartialFill(bEntry.Id, 1); Assert.Equal(3, Stop(w, "B").Qty);
            Assert.Equal(3, w.Pos("B"));
        }
        [Test] public void LeaderDragsStop_FollowerChanged()
        {
            var w = W3(); w.Buy("A");
            string sid = w.Manual("A", Side.Sell, 1, OrdType.StopMarket, stp: 95);
            w.Broker.Change(sid, 1, 0, 97);
            Assert.Equal(97.0, Stop(w, "B").StopPrice); Assert.Equal(97.0, Stop(w, "C").StopPrice);
        }
        [Test] public void TrailingStop_SeriesOfChanges()
        {
            var w = W3(); w.Buy("A", 2);
            string sid = w.Manual("A", Side.Sell, 2, OrdType.StopMarket, stp: 95);
            foreach (var p in new[] { 96.0, 97.0, 98.0, 99.0 }) { w.Broker.Change(sid, 2, 0, p); Assert.Equal(p, Stop(w, "B").StopPrice); }
            w.Broker.SetPrice("ES", 98.5);
            Assert.Equal(0, w.Pos("A")); Assert.Equal(0, w.Pos("B")); Assert.Equal(0, w.Pos("C"));
        }
        [Test] public void CancelPartFilledEntry_FollowerKeepsFilledWithStop()
        {
            var w = new World("A", "B").Config(Cfg.G("g1", "A", "B")).ArmAll();
            string lid = w.Manual("A", Side.Buy, 2, OrdType.Limit, lim: 90);
            var bEntry = w.Broker.Orders("B").Single(o => o.IsWorking);
            w.Broker.PartialFill(lid, 1); w.Broker.PartialFill(bEntry.Id, 1);
            w.Manual("A", Side.Sell, 1, OrdType.StopMarket, stp: 85);
            w.Broker.Cancel(lid);
            Assert.Equal(OrdState.Cancelled, w.Broker.Order(bEntry.Id).State);
            Assert.Equal(1, w.Pos("B")); Assert.Equal(1, Stop(w, "B").Qty);
        }
        [Test] public void ScaleIn_ScaleOut_Reverse()
        {
            var g = Cfg.G("g1", "A", "B"); g.Followers[0].Multiplier = 2;
            var w = new World("A", "B").Config(g).ArmAll();
            w.Buy("A"); Assert.Equal(2, w.Pos("B"));
            w.Buy("A"); Assert.Equal(4, w.Pos("B"));
            w.Sell("A"); Assert.Equal(2, w.Pos("B"));
            w.Sell("A", 3); Assert.Equal(-2, w.Pos("A")); Assert.Equal(-4, w.Pos("B"));   // reversal
            w.Buy("A", 2); Assert.Equal(0, w.Pos("A")); Assert.Equal(0, w.Pos("B"));
        }
        [Test] public void Reverse_OnlyIfLeaderReverses()
        {
            var w = W3(); w.Buy("A");
            w.Manual("A", Side.Sell, 1, OrdType.Limit, lim: 104);   // target, no reversal
            w.Broker.SetPrice("ES", 104);
            Assert.Equal(0, w.Pos("A")); Assert.Equal(0, w.Pos("B")); Assert.Equal(0, w.Pos("C"));
            w.Tick(20000);
            Assert.Equal(0, w.Pos("B"), "nothing opens on its own afterwards");
        }
        [Test] public void GhostOrders_CancelledWhenFollowerFlat()
        {
            var w = W3(); w.Buy("A");
            w.Manual("A", Side.Sell, 1, OrdType.StopMarket, stp: 95);   // stop and target NOT linked by OCO
            w.Manual("A", Side.Sell, 1, OrdType.Limit, lim: 104);
            w.Broker.SetPrice("ES", 104);                               // targets fill everywhere
            Assert.Equal(0, w.Pos("B"));
            Assert.Equal(0, w.Broker.Orders("B").Count(o => o.IsWorking), "B's leftover stop must not survive to open a short");
            Assert.Equal(0, w.Broker.Orders("C").Count(o => o.IsWorking));
        }
        [Test] public void FastMarket_RejectNoRetryLoop()
        {
            var w = W3();
            w.Broker.RejectNext("B", "price moved");
            int before = w.Broker.SubmitCount;
            w.Buy("A");
            w.Tick(5000);
            Assert.Equal(before + 2, w.Broker.SubmitCount, "one attempt each for B and C, no retry for entries");
            w.Broker.RejectNext("C", "stop rejected"); w.Broker.RejectNext("C", "stop rejected");
            int s2 = w.Broker.SubmitCount;
            w.Manual("A", Side.Sell, 1, OrdType.StopMarket, stp: 95);
            w.Tick(600); w.Tick(5000);
            Assert.Equal(s2 + 1 + 1, w.Broker.SubmitCount, "C's stop: original + exactly one retry (B is disarmed)");
        }
        [Test] public void RateLimit_Alerted()
        {
            var w = W3(); w.Broker.RateLimitPerSecond = 1;
            w.Broker.PlaceManual("B", new OrderRequest { Instrument = "NQ", Side = Side.Buy, Qty = 1, Type = OrdType.Market, Name = "Manual" }); // B used its quota
            w.Buy("A");
            var a = w.Alerts.Alerts.Single(x => x.Kind == AlertKind.Rejected);
            Assert.Equal("B", a.Account); Assert.True(a.Urgent); Assert.Contains("rate limit", a.Message);
            Assert.Equal(1, w.Pos("C"));
        }
        [Test] public void MarginReject_OthersContinue()
        {
            var w = new World("A", "B", "C", "D").Config(Cfg.G("g1", "A", "B", "C", "D")).ArmAll();
            w.Broker.RejectNext("C", "insufficient margin");
            w.Buy("A");
            Assert.Equal(1, w.Pos("B")); Assert.Equal(0, w.Pos("C")); Assert.Equal(1, w.Pos("D"));
            w.Sell("A");
            Assert.Equal(0, w.Pos("B")); Assert.Equal(0, w.Pos("D"));
        }
        [Test] public void ChainLoop_AtoB_BtoA()
        {
            var w = new World("A", "B").Config(Cfg.G("g1", "A", "B"), Cfg.G("g2", "B", "A")).ArmAll();
            w.Buy("A");
            Assert.Equal(1, w.Pos("A")); Assert.Equal(1, w.Pos("B"));
            w.Buy("B");
            Assert.Equal(2, w.Pos("A")); Assert.Equal(2, w.Pos("B"));
        }
        [Test] public void ManyFollowers_AllCopiedInOneEvent()
        {
            var names = Enumerable.Range(1, 20).Select(i => "F" + i).ToArray();
            var w = new World(new[] { "A" }.Concat(names).ToArray()).Config(Cfg.G("g1", "A", names)).ArmAll();
            w.Buy("A", 2);
            Assert.True(names.All(n => w.Pos(n) == 2));
            w.Sell("A", 2);
            Assert.True(names.All(n => w.Pos(n) == 0));
        }
        [Test] public void DuplicateCopierScenario_SecondCopierCaught()
        {
            var w = W3(); w.Buy("A");
            w.Broker.PlaceManual("C", new OrderRequest { Instrument = "ES", Side = Side.Buy, Qty = 1, Type = OrdType.Market, Name = "Replikanto" });
            Assert.Equal(1, w.Alerts.Alerts.Count(a => a.Kind == AlertKind.SecondCopier && a.Account == "C"));
        }
    }
}
