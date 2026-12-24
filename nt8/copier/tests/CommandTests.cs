using System.Linq;

namespace NinjaTrader.NinjaScript.AddOns.Copier.Tests
{
    public class CommandTests
    {
        static int seq;
        static Command Cmd(World w, CommandKind k, string acct = null, string group = null, long ageMs = 0)
        { return new Command { Id = "c" + (++seq), Kind = k, Account = acct, GroupId = group, CreatedMs = w.Clock.NowMs - ageMs }; }
        static World W() { return new World("A", "B", "C", "PAAPEX1", "PAAPEX2", "APEX2330283").Config(Cfg.G("g1", "A", "B", "C", "PAAPEX1")).ArmAll(); }

        [Test] public void Flatten_One_ClosesAndDisarms()
        {
            var w = W(); w.Buy("A"); w.Manual("A", Side.Sell, 1, OrdType.StopMarket, stp: 95);
            var r = w.Engine.Execute(Cmd(w, CommandKind.Flatten, "B"));
            Assert.True(r.Applied, r.Reason);
            Assert.Equal(0, w.Pos("B")); Assert.Equal(0, w.Working("B"));
            Assert.False(w.Engine.IsArmed("g1", "B"));
            Assert.Equal(FlattenStatus.Pending, w.Engine.FlattenState("B"));
            w.Tick(5000); Assert.Equal(FlattenStatus.Flat, w.Engine.FlattenState("B"));
            Assert.Equal(1, w.Pos("A")); Assert.Equal(1, w.Pos("C"));
        }
        [Test] public void Flatten_ThenLeaderTrades_StaysOut()
        {
            var w = W(); w.Buy("A");
            w.Engine.Execute(Cmd(w, CommandKind.Flatten, "B"));
            w.Sell("A"); w.Buy("A", 2);
            Assert.Equal(0, w.Pos("B")); Assert.Equal(2, w.Pos("C"));
        }
        [Test] public void Flatten_After15s_Refused()
        {
            var w = W(); w.Buy("A");
            var r = w.Engine.Execute(Cmd(w, CommandKind.Flatten, "B", ageMs: 15001));
            Assert.False(r.Applied); Assert.Equal("expired", r.Reason);
            Assert.Equal(1, w.Pos("B"));
            Assert.True(w.Engine.Execute(Cmd(w, CommandKind.Flatten, "B", ageMs: 15000)).Applied);
        }
        [Test] public void Arm_After60s_Refused()
        {
            var w = W(); w.Engine.DisarmAll();
            var r = w.Engine.Execute(Cmd(w, CommandKind.ArmGroup, group: "g1", ageMs: 60001));
            Assert.False(r.Applied); Assert.Equal("expired", r.Reason); Assert.False(w.Engine.IsArmed("g1", "B"));
        }
        [Test] public void Arm_At59s_Applied()
        {
            var w = W(); w.Engine.DisarmAll();
            Assert.True(w.Engine.Execute(Cmd(w, CommandKind.ArmGroup, group: "g1", ageMs: 59000)).Applied);
            Assert.True(w.Engine.IsArmed("g1", "B"));
        }
        [Test] public void DuplicateId_Refused()
        {
            var w = W(); var c = Cmd(w, CommandKind.DisarmGroup, group: "g1");
            Assert.True(w.Engine.Execute(c).Applied);
            var r = w.Engine.Execute(c);
            Assert.False(r.Applied); Assert.Equal("already applied", r.Reason);
        }
        [Test] public void UnknownAccount_Refused()
        {
            var w = W();
            Assert.Equal("unknown account", w.Engine.Execute(Cmd(w, CommandKind.Flatten, "ZZZ")).Reason);
            Assert.Equal("unknown group", w.Engine.Execute(Cmd(w, CommandKind.ArmGroup, group: "nope")).Reason);
            Assert.Equal("unknown account", w.Engine.Execute(Cmd(w, CommandKind.ArmFollower, "ZZZ", "g1")).Reason);
        }
        [Test] public void DisarmAll_And_FollowerArmDisarm()
        {
            var w = W();
            Assert.True(w.Engine.Execute(Cmd(w, CommandKind.DisarmFollower, "B", "g1")).Applied);
            Assert.False(w.Engine.IsArmed("g1", "B")); Assert.True(w.Engine.IsArmed("g1", "C"));
            Assert.True(w.Engine.Execute(Cmd(w, CommandKind.ArmFollower, "B", "g1")).Applied);
            Assert.True(w.Engine.IsArmed("g1", "B"));
            Assert.True(w.Engine.Execute(Cmd(w, CommandKind.DisarmAll)).Applied);
            Assert.False(w.Engine.IsArmed("g1", "C"));
        }
        [Test] public void FlattenAll_IncludesLeader()
        {
            var w = W(); w.Buy("A"); w.Buy("APEX2330283");
            Assert.True(w.Engine.Execute(Cmd(w, CommandKind.FlattenAll)).Applied);
            Assert.Equal(0, w.Pos("A") + w.Pos("B") + w.Pos("C") + w.Pos("PAAPEX1"));
            Assert.False(w.Engine.IsArmed("g1", "C"));
            Assert.Equal(1, w.Pos("APEX2330283"), "not in any group, so not part of Flatten all");
        }
        [Test] public void FlattenAll_SkipsOptedIn()
        {
            var w = W(); w.Engine.Config.SkipFlattenAll.Add("c");
            w.Buy("A");
            w.Engine.Execute(Cmd(w, CommandKind.FlattenAll));
            Assert.Equal(0, w.Pos("A")); Assert.Equal(0, w.Pos("B")); Assert.Equal(1, w.Pos("C"));
        }
        [Test] public void FlattenAll_SkipListEmptyByDefault_ClosesEverything()
        {
            var w = W(); Assert.Equal(0, w.Engine.Config.SkipFlattenAll.Count);
            w.Buy("A"); w.Engine.Execute(Cmd(w, CommandKind.FlattenAll));
            Assert.Equal(0, w.Pos("A") + w.Pos("B") + w.Pos("C") + w.Pos("PAAPEX1"));
        }
        [Test] public void FlattenPA_OnlyPA_RespectsSkip()
        {
            var w = W(); w.Engine.Config.SkipFlattenAll.Add("PAAPEX2");
            w.Buy("A"); w.Buy("PAAPEX2"); w.Buy("APEX2330283");
            Assert.True(w.Engine.Execute(Cmd(w, CommandKind.FlattenPA)).Applied);
            Assert.Equal(0, w.Pos("PAAPEX1")); Assert.Equal(1, w.Pos("PAAPEX2"));
            Assert.Equal(1, w.Pos("A")); Assert.Equal(1, w.Pos("B")); Assert.Equal(1, w.Pos("APEX2330283"));
            Assert.False(w.Engine.IsArmed("g1", "PAAPEX1")); Assert.True(w.Engine.IsArmed("g1", "B"));
        }
        [Test] public void FlattenOwnButton_IgnoresSkip()
        {
            var w = W(); w.Engine.Config.SkipFlattenAll.Add("APEX2330283");
            w.Buy("APEX2330283");
            Assert.True(w.Engine.Execute(Cmd(w, CommandKind.Flatten, "APEX2330283")).Applied);
            Assert.Equal(0, w.Pos("APEX2330283"));
        }
        [Test] public void Flatten_Leader_OnlyThatAccount()
        {
            var w = W(); w.Buy("A");
            Assert.True(w.Engine.Execute(Cmd(w, CommandKind.Flatten, "A")).Applied);
            Assert.Equal(0, w.Pos("A"));
            Assert.Equal(1, w.Pos("B"), "flattening one account never closes others"); Assert.Equal(1, w.Pos("C"));
        }
        [Test] public void Flatten_Leader_CancelsFollowerCopiesOfItsOrders()
        {
            var w = W();
            w.Manual("A", Side.Buy, 1, OrdType.Limit, lim: 97);       // resting entry, copied to followers
            Assert.Equal(1, w.Working("B"));
            w.Engine.Execute(Cmd(w, CommandKind.Flatten, "A"));
            Assert.Equal(0, w.Working("A"));
            Assert.Equal(0, w.Working("B"), "the leader's cancel still reaches followers");
            Assert.Equal(0, w.Working("C"));
        }
        [Test] public void Flatten_PositionOpenedWhileCopierOff_StillOpen_NotFlat()
        {
            var w = W();
            w.Engine.Detach();                            // copier not running…
            w.Manual("B", Side.Buy, 1, instr: "CL");      // …while B opens CL
            w.Broker.ForgetHistory();                     // NT8 restart: old orders gone, positions stay
            w.Restart();
            w.Engine.ApplyConfig(Cfg.C(Cfg.G("g1", "A", "B", "C", "PAAPEX1")));
            w.Broker.FlattenBroken = true;                // flatten silently does nothing
            w.Engine.Execute(Cmd(w, CommandKind.Flatten, "B"));
            w.Tick(5000);
            Assert.Equal(1, w.Pos("B", "CL"));
            Assert.Equal(FlattenStatus.NotFlat, w.Engine.FlattenState("B"), "must not claim flat while CL is open");
        }
        [Test] public void Flatten_MidFill_EndsFlat()
        {
            var w = W(); w.Broker.AutoFillMarket = false;
            w.Buy("A", 2);
            var bo = w.Broker.Orders("B").Single(o => o.IsWorking);
            w.Broker.PartialFill(bo.Id, 1);          // B half filled, rest still working
            w.Broker.AutoFillMarket = true;
            w.Engine.Execute(Cmd(w, CommandKind.Flatten, "B"));
            Assert.Equal(0, w.Pos("B")); Assert.Equal(0, w.Working("B"));
            w.Tick(5000); Assert.Equal(FlattenStatus.Flat, w.Engine.FlattenState("B"));
        }
        [Test] public void Flatten_StillOpenAfter5s_NotFlatAlert()
        {
            var w = W(); w.Buy("A");
            w.Broker.RejectNext("B", "market closed");
            w.Engine.Execute(Cmd(w, CommandKind.Flatten, "B"));
            Assert.Equal(1, w.Pos("B"));
            w.Tick(4000); Assert.Equal(FlattenStatus.Pending, w.Engine.FlattenState("B"));
            w.Tick(1000);
            Assert.Equal(FlattenStatus.NotFlat, w.Engine.FlattenState("B"));
            var a = w.Alerts.Alerts.Single(x => x.Kind == AlertKind.FlattenFailed);
            Assert.True(a.Urgent); Assert.Equal("B", a.Account);
            w.Tick(60000); Assert.Equal(1, w.Alerts.Alerts.Count(x => x.Kind == AlertKind.FlattenFailed), "never repeated");
        }
    }
}
