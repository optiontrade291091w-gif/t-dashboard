using System.Linq;

namespace NinjaTrader.NinjaScript.AddOns.Copier.Tests
{
    public class ReconcilerTests
    {
        static World W3() { return new World("A", "B", "C").Config(Cfg.G("g1", "A", "B", "C")).ArmAll(); }
        static Alert One(World w, AlertKind k)
        {
            var list = w.Alerts.Alerts.Where(a => a.Kind == k).ToList();
            Assert.Equal(1, list.Count, k + " alerts: " + string.Join(" / ", w.Alerts.Alerts));
            return list[0];
        }
        static void NoRepeat(World w)
        {
            int n = w.Alerts.Alerts.Count;
            w.Tick(300000); w.Tick(300000);
            Assert.Equal(n, w.Alerts.Alerts.Count, "alerts must never repeat: " + string.Join(" / ", w.Alerts.Alerts));
        }

        [Test] public void Mismatch_PartialFillRace_DisarmsAndAlerts()
        {
            var w = W3();
            w.Broker.AutoFillMarket = false;
            string lid = w.Buy("A", 2);           // leader market order working
            var bOrder = w.Broker.Orders("B").Single(o => o.IsWorking);
            w.Broker.FillNow(lid);                // leader fills 2
            w.Broker.PartialFill(bOrder.Id, 1);   // B only gets 1 ...
            w.Broker.Cancel(bOrder.Id);           // ... and the rest is cancelled
            foreach (var o in w.Broker.Orders("C").Where(x => x.IsWorking)) w.Broker.FillNow(o.Id);
            w.Tick(1000); Assert.Equal(0, w.Alerts.Alerts.Count(x => x.Kind == AlertKind.Mismatch), "not before settle");
            w.Tick(3000);
            var a = One(w, AlertKind.Mismatch);
            Assert.True(a.Urgent); Assert.Equal("B", a.Account);
            Assert.False(w.Engine.IsArmed("g1", "B")); Assert.True(w.Engine.IsArmed("g1", "C"));
            NoRepeat(w);
        }
        [Test] public void Mismatch_ExternalPositionChange()
        {
            var w = W3();
            w.Buy("A");
            w.Broker.PlaceManual("B", new OrderRequest { Instrument = "ES", Side = Side.Buy, Qty = 1, Type = OrdType.Market, Name = "Manual" });
            // a manual order on a follower is own-origin: ledger knows it, so no "outside" mismatch
            w.Tick(5000);
            Assert.Equal(0, w.Alerts.Alerts.Count(a => a.Kind == AlertKind.Mismatch), string.Join(" / ", w.Alerts.Alerts));
            // a position change the copier never saw an event for (events lost)
            w.Broker.Disconnect("C"); w.Broker.PlaceManual("C", new OrderRequest { Instrument = "ES", Side = Side.Buy, Qty = 1, Type = OrdType.Market, Name = "x" });
            w.Broker.Reconnect("C");
            w.Tick(5000);
            Assert.Equal(0, w.Alerts.Alerts.Count(a => a.Kind == AlertKind.Mismatch && a.Account == "C"), "rejected while disconnected: no position");
        }
        [Test] public void NoStop_RetryOnceThenAlert_PositionKept()
        {
            var w = W3();
            w.Buy("A");
            w.Broker.RejectNext("B", "stop rejected");
            w.Manual("A", Side.Sell, 1, OrdType.StopMarket, stp: 95);
            w.Broker.RejectNext("B", "stop rejected again");
            w.Tick(600);   // retry happens and is rejected
            var a = One(w, AlertKind.NoStop);
            Assert.True(a.Urgent); Assert.Equal("B", a.Account);
            Assert.Equal(1, w.Pos("B"), "alert only — the copier never closes the trade");
            NoRepeat(w);
        }
        [Test] public void NoStop_RetrySucceeds_NoAlert()
        {
            var w = W3();
            w.Buy("A");
            w.Broker.RejectNext("B", "stop rejected");
            w.Manual("A", Side.Sell, 1, OrdType.StopMarket, stp: 95);
            w.Tick(600);
            Assert.Equal(0, w.Alerts.Alerts.Count(x => x.Kind == AlertKind.NoStop));
            Assert.Equal(1, w.Broker.Orders("B").Count(o => o.IsWorking && o.IsStop));
            w.Broker.SetPrice("ES", 94);
            Assert.Equal(0, w.Pos("A")); Assert.Equal(0, w.Pos("B"));
        }
        [Test] public void StopRetry_FollowerAlreadyFlat_DroppedNoAlert()
        {
            var w = new World("A", "B").Config(Cfg.G("g1", "A", "B")).ArmAll();
            w.Buy("A");
            w.Broker.RejectNext("B", "busy");
            w.Manual("A", Side.Sell, 1, OrdType.StopMarket, stp: 95);   // B's stop rejected, retry scheduled
            w.Sell("B");                                               // trader closes B by hand first
            w.Broker.RejectNext("B", "busy");
            w.Tick(600);
            Assert.Equal(0, w.Alerts.Alerts.Count(x => x.Kind == AlertKind.NoStop), "B is flat: no stop needed, no alarm");
        }
        [Test] public void LateFollowerFill_GetsStopPlaced()
        {
            var w = W3();
            w.Broker.AutoFillMarket = false;
            string lid = w.Buy("A");
            w.Broker.FillNow(lid);
            w.Manual("A", Side.Sell, 1, OrdType.StopMarket, stp: 95);   // B,C not filled yet → nothing to protect
            Assert.Equal(0, w.Broker.Orders("B").Count(o => o.IsWorking && o.IsStop));
            foreach (var o in w.Broker.Orders("B").Concat(w.Broker.Orders("C")).Where(x => x.IsWorking && x.Type == OrdType.Market)) w.Broker.FillNow(o.Id);
            Assert.Equal(1, w.Broker.Orders("B").Count(o => o.IsWorking && o.IsStop), "stop placed as soon as B filled");
            Assert.Equal(1, w.Broker.Orders("C").Count(o => o.IsWorking && o.IsStop));
            w.Tick(4000);
            Assert.Equal(0, w.Alerts.Alerts.Count(a => a.Kind == AlertKind.NoStop));
        }
        [Test] public void NoStop_FollowerStopCancelledByHand_Alerted()
        {
            var w = W3();
            w.Buy("A");
            w.Manual("A", Side.Sell, 1, OrdType.StopMarket, stp: 95);
            var bStop = w.Broker.Orders("B").Single(o => o.IsWorking && o.IsStop);
            w.Broker.Cancel(bStop.Id);
            w.Tick(1000);
            Assert.Equal(0, w.Alerts.Alerts.Count(x => x.Kind == AlertKind.NoStop), "not before settle");
            w.Tick(3000);
            var a = One(w, AlertKind.NoStop);
            Assert.True(a.Urgent); Assert.Equal("B", a.Account);
            NoRepeat(w);
        }
        [Test] public void FollowerFlattenedByHand_LeaderExit_DoesNotFlipFollower()
        {
            var w = W3();
            w.Buy("A");
            w.Broker.Flatten("B");
            w.Sell("A");
            Assert.Equal(0, w.Pos("B"), "exit is capped by what B actually holds");
            Assert.Equal(0, w.Pos("C"));
        }
        [Test] public void LeftOpen_AfterGrace()
        {
            var w = W3();
            w.Buy("A");
            w.Engine.DisarmGroup("g1");          // disarmed mid-trade: B and C will miss the exit
            w.Sell("A");
            w.Tick(10000);
            Assert.Equal(2, w.Alerts.Alerts.Count(a => a.Kind == AlertKind.LeftOpen && a.Urgent));
            Assert.Contains("still open: 1 ES long", w.Alerts.Alerts.First(a => a.Kind == AlertKind.LeftOpen).Message);
            NoRepeat(w);
        }
        [Test] public void LeftOpen_NotBeforeGrace()
        {
            var w = W3();
            w.Buy("A"); w.Engine.DisarmGroup("g1"); w.Sell("A");
            w.Tick(9000);
            Assert.Equal(0, w.Alerts.Alerts.Count(a => a.Kind == AlertKind.LeftOpen));
        }
        [Test] public void CloseRound_AllClosed_NotUrgent()
        {
            var w = W3();
            w.Buy("A"); w.Sell("A"); w.Tick(10000);
            var a = One(w, AlertKind.CloseRound);
            Assert.False(a.Urgent); Assert.Contains("Closed on 3 of 3", a.Message);
            NoRepeat(w);
        }
        [Test] public void CloseRound_OneOpen_Urgent()
        {
            var w = W3();
            w.Buy("A");
            w.Broker.RejectNext("C", "exit rejected");
            w.Sell("A"); w.Tick(10000);
            var a = One(w, AlertKind.CloseRound);
            Assert.True(a.Urgent); Assert.Contains("Closed on 2 of 3", a.Message); Assert.Contains("C still open", a.Message);
            Assert.Equal("C", One(w, AlertKind.LeftOpen).Account);
        }
        [Test] public void RemovedFollower_NoLeftOpen()
        {
            var w = W3();
            w.Buy("A");
            w.Config(Cfg.G("g1", "A", "C"));
            w.Sell("A"); w.Tick(10000);
            Assert.Equal(0, w.Alerts.Alerts.Count(a => a.Kind == AlertKind.LeftOpen));
            Assert.Contains("Closed on 2 of 2", One(w, AlertKind.CloseRound).Message);
            Assert.Equal(1, w.Pos("B"));
        }
        [Test] public void LeaderLeftOpen_AfterGrace()
        {
            var w = W3();
            w.Buy("A");
            w.Broker.Flatten("B"); w.Broker.Flatten("C");   // followers closed by hand, leader still in
            w.Tick(5000);
            w.Tick(10000);
            var a = One(w, AlertKind.LeaderLeftOpen);
            Assert.True(a.Urgent); Assert.Equal("A", a.Account);
            NoRepeat(w);
        }
        [Test] public void SecondCopier_Detected()
        {
            var w = new World("A", "B").Config(Cfg.G("g1", "A", "B")).ArmAll();
            w.Buy("A");
            w.Clock.Advance(300);
            w.Broker.PlaceManual("B", new OrderRequest { Instrument = "ES", Side = Side.Buy, Qty = 1, Type = OrdType.Market, Name = "OtherCopier" });
            var a = One(w, AlertKind.SecondCopier);
            Assert.True(a.Urgent); Assert.False(w.Engine.IsArmed("g1", "B"));
        }
        [Test] public void ManualFollowerTradeLater_NotSecondCopier()
        {
            var w = new World("A", "B").Config(Cfg.G("g1", "A", "B")).ArmAll();
            w.Buy("A"); w.Clock.Advance(2000);
            w.Broker.PlaceManual("B", new OrderRequest { Instrument = "ES", Side = Side.Buy, Qty = 1, Type = OrdType.Market, Name = "Manual" });
            Assert.Equal(0, w.Alerts.Alerts.Count(a => a.Kind == AlertKind.SecondCopier));
            Assert.True(w.Engine.IsArmed("g1", "B"));
        }
        [Test] public void Rejected_DisarmsOnlyThatFollower()
        {
            var w = W3();
            w.Broker.RejectNext("B", "margin");
            w.Buy("A");
            var a = One(w, AlertKind.Rejected);
            Assert.True(a.Urgent); Assert.Equal("B", a.Account); Assert.Contains("margin", a.Message);
            Assert.False(w.Engine.IsArmed("g1", "B")); Assert.True(w.Engine.IsArmed("g1", "C"));
            Assert.Equal(1, w.Pos("C"));
        }
        [Test] public void Refused_NotUrgent()
        {
            var g = Cfg.G("g1", "A", "B"); g.Followers[0].MaxQty = 1;
            var w = new World("A", "B").Config(g).ArmAll();
            w.Buy("A", 2);
            var a = One(w, AlertKind.Refused);
            Assert.False(a.Urgent); Assert.Contains("over max qty", a.Message);
            Assert.Equal(0, w.Pos("B"));
            Assert.True(w.Engine.Log.Any(l => l.Kind == "refused"));
        }
        [Test] public void NormalTrade_NoAlertsAtAll()
        {
            var w = W3();
            w.Buy("A", 2);
            w.Manual("A", Side.Sell, 2, OrdType.StopMarket, stp: 95, oco: "X");
            w.Manual("A", Side.Sell, 2, OrdType.Limit, lim: 104, oco: "X");
            w.Tick(4000);
            w.Broker.SetPrice("ES", 104);
            w.Tick(11000);
            Assert.Equal(0, w.Pos("A") + w.Pos("B") + w.Pos("C"));
            Assert.Equal(0, w.Working("A") + w.Working("B") + w.Working("C"));
            var others = w.Alerts.Alerts.Where(a => !(a.Kind == AlertKind.CloseRound && !a.Urgent)).ToList();
            Assert.Equal(0, others.Count, string.Join(" / ", others));
        }
    }
}
