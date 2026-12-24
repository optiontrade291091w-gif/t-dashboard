using System.Linq;

namespace NinjaTrader.NinjaScript.AddOns.Copier.Tests
{
    public class RestartTests
    {
        [Test] public void Restart_MidTrade_DisarmedAndNoDuplicates()
        {
            var w = new World("A", "B", "C").Config(Cfg.G("g1", "A", "B", "C")).ArmAll();
            w.Buy("A", 2); w.Manual("A", Side.Sell, 2, OrdType.StopMarket, stp: 95);
            int subs = w.Broker.SubmitCount;
            w.Restart();
            w.Engine.ApplyConfig(Cfg.C(Cfg.G("g1", "A", "B", "C")));
            Assert.False(w.Engine.IsArmed("g1", "B"), "starts disarmed after restart");
            foreach (var a in new[] { "A", "B", "C" }) w.Broker.ReplayOrderEvents(a);
            Assert.Equal(subs, w.Broker.SubmitCount, "replayed events never re-copy");
            w.Engine.ArmGroup("g1");
            Assert.True(w.Engine.IsArmed("g1", "B")); Assert.False(w.Engine.IsPendingJoin("g1", "B"), "already in line: fully armed");
            w.Sell("A", 2);
            Assert.Equal(0, w.Pos("A")); Assert.Equal(0, w.Pos("B")); Assert.Equal(0, w.Pos("C"));
        }
        [Test] public void Restart_LedgerPersisted()
        {
            var w = new World("A", "B").Config(Cfg.G("g1", "A", "B")).ArmAll();
            w.Buy("A", 3);
            w.Restart();
            Assert.Equal(3, w.Engine.Ledger.Own("A", "ES"));
            Assert.Equal(3, w.Engine.Ledger.Copied("B", "g1", "ES"));
        }
        [Test] public void Restart_FollowerAheadOfLeader_ArmRefused()
        {
            var w = new World("A", "B").Config(Cfg.G("g1", "A", "B")).ArmAll();
            w.Manual("A", Side.Buy, 2, OrdType.Limit, lim: 98);
            var bo = w.Broker.Orders("B").Single(o => o.IsWorking);
            w.Broker.PartialFill(bo.Id, 1);          // B filled before A
            w.Restart();
            w.Engine.ApplyConfig(Cfg.C(Cfg.G("g1", "A", "B")));
            w.Engine.ArmGroup("g1");
            Assert.False(w.Engine.IsArmed("g1", "B"), "restart must still know B holds a copy");
        }
        [Test] public void Restart_ReplayOfOldFinishedOrders_NeverCopied()
        {
            var w = new World("A", "B").Config(Cfg.G("g1", "A", "B"));   // not armed: nothing copied
            w.Buy("A", 2); w.Sell("A", 2);
            w.Restart();
            w.Engine.ApplyConfig(Cfg.C(Cfg.G("g1", "A", "B")));
            w.ArmAll();
            int subs = w.Broker.SubmitCount;
            w.Broker.ReplayOrderEvents("A");                         // NT8 replays history on startup
            Assert.Equal(subs, w.Broker.SubmitCount, "history is never copied");
            Assert.Equal(0, w.Pos("B"));
        }
        [Test] public void Restart_MidTrade_RearmedFollowerHasStop()
        {
            var w = new World("A", "B").Config(Cfg.G("g1", "A", "B")).ArmAll();
            w.Buy("A", 2); w.Manual("A", Side.Sell, 2, OrdType.StopMarket, stp: 95);
            var bStop = w.Broker.Orders("B").Single(o => o.IsWorking && o.IsStop);
            w.Broker.Cancel(bStop.Id);                                 // B lost its stop
            w.Restart();                                               // no replay: the engine must look itself
            w.Engine.ApplyConfig(Cfg.C(Cfg.G("g1", "A", "B")));
            w.Engine.ArmGroup("g1");
            Assert.True(w.Engine.IsArmed("g1", "B"));
            Assert.Equal(1, w.Broker.Orders("B").Count(o => o.IsWorking && o.IsStop), "arming in line gives B the leader's stop");
            w.Broker.SetPrice("ES", 95);
            Assert.Equal(0, w.Pos("A")); Assert.Equal(0, w.Pos("B"));
        }
        [Test] public void Rearm_MidTrade_GetsStop()
        {
            var w = new World("A", "B").Config(Cfg.G("g1", "A", "B")).ArmAll();
            w.Buy("A"); 
            w.Engine.DisarmGroup("g1");
            w.Manual("A", Side.Sell, 1, OrdType.StopMarket, stp: 95);   // placed while B disarmed
            Assert.Equal(0, w.Broker.Orders("B").Count(o => o.IsWorking));
            w.Engine.ArmGroup("g1");
            Assert.Equal(1, w.Broker.Orders("B").Count(o => o.IsWorking && o.IsStop));
        }
        [Test] public void CorruptStore_StaysDisarmedAndAlerts()
        {
            var w = new World("A", "B");
            w.Store.Data = "garbage";
            w.Restart();
            w.Engine.ApplyConfig(Cfg.C(Cfg.G("g1", "A", "B")));
            w.Engine.ArmGroup("g1");
            Assert.False(w.Engine.IsArmed("g1", "B"));
            Assert.True(w.Engine.StateUnreadable);
            var a = w.Alerts.Alerts.Single(x => x.Kind == AlertKind.Mismatch);
            Assert.True(a.Urgent); Assert.Contains("unreadable", a.Message);
            w.Buy("A"); Assert.Equal(0, w.Pos("B"));
            Assert.Equal("garbage", w.Store.Data, "corrupt state is kept as evidence, not overwritten");
        }
        [Test] public void FollowerDisconnect_DisarmsAndAlerts()
        {
            var w = new World("A", "B", "C").Config(Cfg.G("g1", "A", "B", "C")).ArmAll();
            w.Buy("A");
            w.Broker.Disconnect("B");
            Assert.False(w.Engine.IsArmed("g1", "B"));
            var a = w.Alerts.Alerts.Single(x => x.Kind == AlertKind.Disconnected);
            Assert.True(a.Urgent, "holds a copied position"); Assert.Equal("B", a.Account);
            Assert.Equal(1, w.Pos("C"), "others continue");
        }
        [Test] public void FollowerDisconnect_Flat_NotUrgent()
        {
            var w = new World("A", "B").Config(Cfg.G("g1", "A", "B")).ArmAll();
            w.Broker.Disconnect("B");
            Assert.False(w.Alerts.Alerts.Single(x => x.Kind == AlertKind.Disconnected).Urgent);
        }
        [Test] public void LeaderDisconnect_NoCopies()
        {
            var w = new World("A", "B").Config(Cfg.G("g1", "A", "B")).ArmAll();
            w.Broker.Disconnect("A");
            w.Buy("A");   // rejected at the broker while disconnected
            w.Broker.Reconnect("A");
            Assert.Equal(0, w.Pos("B"));
            Assert.True(w.Engine.IsArmed("g1", "B"), "followers stay armed");
            w.Buy("A"); Assert.Equal(1, w.Pos("B"));
        }
        [Test] public void LeaderDisconnect_StopFillsWhileDown_FollowersGetExitOnReconnect()
        {
            var w = new World("A", "B").Config(Cfg.G("g1", "A", "B")).ArmAll();
            w.Buy("A");
            w.Manual("A", Side.Sell, 1, OrdType.StopMarket, stp: 95);
            w.Broker.Disconnect("A");
            w.Broker.SetPrice("ES", 94);     // both stops fill at the broker; B's own stop protects B
            w.Broker.Reconnect("A");
            Assert.Equal(0, w.Pos("A")); Assert.Equal(0, w.Pos("B"));
        }
        [Test] public void FollowerOffline_LeaderCancels_CopyCancelledAfterReconnect()
        {
            var w = new World("A", "B").Config(Cfg.G("g1", "A", "B")).ArmAll();
            string lid = w.Manual("A", Side.Buy, 1, OrdType.Limit, lim: 97);
            w.Broker.Disconnect("B");
            w.Broker.Cancel(lid);                      // the cancel can't reach B
            w.Broker.Reconnect("B");
            Assert.Equal(1, w.Working("B"), "B's copy survived the outage");
            w.Tick(1000);
            Assert.Equal(0, w.Working("B"), "the regular check cancels it");
        }
        [Test] public void Rearm_AfterReconnect_RequiresMatch()
        {
            var w = new World("A", "B").Config(Cfg.G("g1", "A", "B")).ArmAll();
            w.Buy("A", 2);
            w.Broker.Disconnect("B");
            w.Sell("A", 1);                  // B missed this exit
            w.Broker.Reconnect("B");
            var r = w.Engine.Execute(new Command { Id = "x1", Kind = CommandKind.ArmFollower, Account = "B", GroupId = "g1", CreatedMs = w.Clock.NowMs });
            Assert.False(r.Applied); Assert.Contains("positions don't match", r.Reason);
            w.Sell("A", 1);                  // leader flat; B still holds 2 → still refused
            Assert.False(w.Engine.Execute(new Command { Id = "x2", Kind = CommandKind.ArmFollower, Account = "B", GroupId = "g1", CreatedMs = w.Clock.NowMs }).Applied);
            w.Broker.Flatten("B");           // user fixes B by hand
            var ok = w.Engine.Execute(new Command { Id = "x3", Kind = CommandKind.ArmFollower, Account = "B", GroupId = "g1", CreatedMs = w.Clock.NowMs });
            Assert.True(ok.Applied, ok.Reason);
        }
    }
}
