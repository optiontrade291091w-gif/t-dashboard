using System.Linq;

namespace NinjaTrader.NinjaScript.AddOns.Copier.Tests
{
    public class EngineTests
    {
        [Test] public void StartsDisarmed_NoCopies()
        {
            var w = new World("A", "B").Config(Cfg.G("g1", "A", "B"));
            w.Buy("A");
            Assert.Equal(0, w.Pos("B")); Assert.False(w.Engine.IsArmed("g1", "B"));
        }
        [Test] public void Live_Armed_Copies()
        {
            var w = new World("A", "B").Config(Cfg.G("g1", "A", "B")).ArmAll();
            w.Buy("A"); Assert.Equal(1, w.Pos("B"));
            w.Sell("A"); Assert.Equal(0, w.Pos("B"));
            Assert.Equal(0, w.Engine.Ledger.Own("A", "ES"));
        }
        [Test] public void Shadow_LogsButSendsNothing()
        {
            var g = Cfg.G("g1", "A", "B"); g.Mode = Mode.Shadow;
            var w = new World("A", "B").Config(g).ArmAll();
            int before = w.Broker.SubmitCount;
            w.Buy("A");
            Assert.Equal(0, w.Pos("B")); Assert.Equal(before, w.Broker.SubmitCount);
            var a = w.Engine.ShadowLog.Single();
            Assert.Equal("B", a.Follower); Assert.Equal(1, a.Request.Qty);
        }
        [Test] public void Off_DoesNothing()
        {
            var g = Cfg.G("g1", "A", "B"); g.Mode = Mode.Off;
            var w = new World("A", "B").Config(g).ArmAll();
            w.Buy("A"); Assert.Equal(0, w.Pos("B")); Assert.Equal(0, w.Engine.ShadowLog.Count);
        }
        [Test] public void OneGroup_AtoB_BtoC_TradeOnA_COnlyIfInGroup()
        {
            var w = new World("A", "B", "C").Config(Cfg.G("g1", "A", "B"), Cfg.G("g2", "B", "C")).ArmAll();
            w.Buy("A");
            Assert.Equal(1, w.Pos("B")); Assert.Equal(0, w.Pos("C"));
        }
        [Test] public void TwoGroups_TradeOnA_CGetsOneCopy()
        {
            var w = new World("A", "B", "C").Config(Cfg.G("g1", "A", "B", "C"), Cfg.G("g2", "B", "C")).ArmAll();
            w.Buy("A");
            Assert.Equal(1, w.Pos("B")); Assert.Equal(1, w.Pos("C"));
            w.Sell("A");
            Assert.Equal(0, w.Pos("B")); Assert.Equal(0, w.Pos("C"));
        }
        [Test] public void TwoGroups_TradeOnB_CGetsOne()
        {
            var w = new World("A", "B", "C").Config(Cfg.G("g1", "A", "B", "C"), Cfg.G("g2", "B", "C")).ArmAll();
            w.Buy("B");
            Assert.Equal(1, w.Pos("C")); Assert.Equal(0, w.Pos("A"));
        }
        [Test] public void TwoGroups_ManualOnAandB_CGetsTwo()
        {
            var w = new World("A", "B", "C").Config(Cfg.G("g1", "A", "B", "C"), Cfg.G("g2", "B", "C")).ArmAll();
            w.Buy("A"); w.Buy("B");
            Assert.Equal(2, w.Pos("C")); Assert.Equal(2, w.Pos("B"));
        }
        [Test] public void DuplicateLeaderEvent_NoDuplicateCopy()
        {
            var w = new World("A", "B").Config(Cfg.G("g1", "A", "B")).ArmAll();
            w.Buy("A"); w.Manual("A", Side.Sell, 1, OrdType.StopMarket, stp: 95);
            int subs = w.Broker.SubmitCount;
            w.Broker.ReplayOrderEvents("A"); w.Broker.ReplayOrderEvents("B");
            Assert.Equal(1, w.Pos("B")); Assert.Equal(subs, w.Broker.SubmitCount);
        }
        [Test] public void RemoveFollowerMidTrade_KeepsPosition()
        {
            var w = new World("A", "B", "C").Config(Cfg.G("g1", "A", "B", "C")).ArmAll();
            w.Buy("A"); w.Manual("A", Side.Sell, 1, OrdType.StopMarket, stp: 95, oco: "X"); w.Manual("A", Side.Sell, 1, OrdType.Limit, lim: 105, oco: "X");
            Assert.Equal(2, w.Working("B"));
            w.Config(Cfg.G("g1", "A", "C"));
            w.Broker.SetPrice("ES", 105); // leader target fills, its stop is cancelled
            Assert.Equal(0, w.Pos("A")); Assert.Equal(0, w.Pos("C"));
            Assert.Equal(0, w.Pos("B"), "B's own copied target filled at the broker by itself");
            Assert.Equal(0, w.Working("B"), "B's own OCO cancelled its stop at the broker");
        }
        [Test] public void RemoveFollowerMidTrade_NothingCancelled()
        {
            var w = new World("A", "B").Config(Cfg.G("g1", "A", "B")).ArmAll();
            w.Buy("A"); w.Manual("A", Side.Sell, 1, OrdType.StopMarket, stp: 95);
            w.Config(Cfg.G("g1", "A"));
            int cancels = w.Broker.CancelCount;
            w.Sell("A"); // leader exits by hand, then cancels its stop
            var stop = w.Broker.Orders("A").Single(o => o.IsWorking);
            w.Broker.Cancel(stop.Id);
            Assert.Equal(1, w.Pos("B")); Assert.Equal(1, w.Working("B"));
            Assert.Equal(cancels + 1, w.Broker.CancelCount, "only the leader's own cancel");
        }
        [Test] public void AddFollowerMidTrade_JoinsNextTrade()
        {
            var w = new World("A", "B", "C").Config(Cfg.G("g1", "A", "B")).ArmAll();
            w.Buy("A");
            w.Config(Cfg.G("g1", "A", "B", "C")); w.Engine.ArmGroup("g1");
            Assert.True(w.Engine.IsArmed("g1", "C")); Assert.Equal(0, w.Pos("C"));
            w.Sell("A"); Assert.Equal(0, w.Pos("C")); Assert.Equal(0, w.Pos("B"));
            w.Buy("A"); Assert.Equal(1, w.Pos("C")); Assert.Equal(1, w.Pos("B"));
        }
        [Test] public void ReArm_AlreadyArmed_Unchanged()
        {
            var w = new World("A", "B").Config(Cfg.G("g1", "A", "B")).ArmAll();
            w.Buy("A"); w.Engine.ArmGroup("g1");
            w.Sell("A"); Assert.Equal(0, w.Pos("B"), "B was not demoted to pending-join");
        }
        [Test] public void InvalidConfig_Rejected_OldKept()
        {
            var w = new World("A", "B", "C").Config(Cfg.G("g1", "A", "B")).ArmAll();
            var errs = w.Engine.ApplyConfig(Cfg.C(Cfg.G("g1", "A", "A")));
            Assert.Equal(1, errs.Count);
            w.Buy("A"); Assert.Equal(1, w.Pos("B"));
        }
        [Test] public void ManualTradeOnFollower_NotCopiedAnywhere()
        {
            var w = new World("A", "B", "C").Config(Cfg.G("g1", "A", "B", "C")).ArmAll();
            w.Buy("B");
            Assert.Equal(0, w.Pos("A")); Assert.Equal(0, w.Pos("C"));
        }
        [Test] public void WorkingOrderFilledLater_NotCopiedToNewlyArmed()
        {
            var w = new World("A", "B", "C").Config(Cfg.G("g1", "A", "B", "C"));
            w.Engine.ArmGroup("g1");
            w.Engine.DisarmGroup("g1");
            w.Manual("A", Side.Buy, 1, OrdType.Limit, lim: 99);
            w.Engine.ArmGroup("g1");
            w.Broker.SetPrice("ES", 99);
            Assert.Equal(1, w.Pos("A")); Assert.Equal(0, w.Pos("B"), "a filled order is never copied late");
        }
        [Test] public void LimitEntry_CopiedAsLimit_FillsTogether()
        {
            var w = new World("A", "B").Config(Cfg.G("g1", "A", "B")).ArmAll();
            w.Manual("A", Side.Buy, 2, OrdType.Limit, lim: 99);
            Assert.Equal(1, w.Working("B"));
            w.Broker.SetPrice("ES", 99);
            Assert.Equal(2, w.Pos("B"));
        }
    }
}
