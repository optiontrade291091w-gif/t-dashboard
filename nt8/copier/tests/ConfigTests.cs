using System.Linq;

namespace NinjaTrader.NinjaScript.AddOns.Copier.Tests
{
    public class ConfigTests
    {
        static string All(System.Collections.Generic.List<string> e) { return string.Join(" | ", e); }

        [Test] public void Valid_TwoGroups_FollowerInBoth()
        {
            var e = ConfigValidator.Validate(Cfg.C(Cfg.G("g1", "A", "B", "C"), Cfg.G("g2", "B", "C")));
            Assert.Equal(0, e.Count, All(e));
        }
        [Test] public void Invalid_LeaderLeadsTwoEnabledGroups()
        {
            var e = ConfigValidator.Validate(Cfg.C(Cfg.G("g1", "A", "B"), Cfg.G("g2", "A", "C")));
            Assert.Equal(1, e.Count, All(e));
            Assert.Contains("A leads more than one", e[0]);
        }
        [Test] public void Valid_LeaderLeadsTwo_OneDisabled()
        {
            var g2 = Cfg.G("g2", "A", "C"); g2.Enabled = false;
            Assert.Equal(0, ConfigValidator.Validate(Cfg.C(Cfg.G("g1", "A", "B"), g2)).Count);
        }
        [Test] public void Invalid_LeaderFollowsItself()
        {
            var e = ConfigValidator.Validate(Cfg.C(Cfg.G("g1", "A", "A")));
            Assert.Equal(1, e.Count, All(e));
            Assert.Contains("follow itself", e[0]);
        }
        [Test] public void Invalid_DuplicateFollowerInGroup()
        {
            var e = ConfigValidator.Validate(Cfg.C(Cfg.G("g1", "A", "B", "B")));
            Assert.Equal(1, e.Count, All(e));
            Assert.Contains("twice", e[0]);
        }
        [Test] public void Invalid_Multiplier()
        {
            var g = Cfg.G("g1", "A", "B", "C");
            g.Followers[0].Multiplier = 0; g.Followers[1].Multiplier = 11;
            var e = ConfigValidator.Validate(Cfg.C(g));
            Assert.Equal(2, e.Count, All(e));
            Assert.True(e.All(x => x.Contains("multiplier")), All(e));
        }
        [Test] public void Invalid_MaxQty()
        {
            var g = Cfg.G("g1", "A", "B", "C");
            g.Followers[0].MaxQty = 0; g.Followers[1].MaxQty = 101;
            var e = ConfigValidator.Validate(Cfg.C(g));
            Assert.Equal(2, e.Count, All(e));
            Assert.True(e.All(x => x.Contains("max qty")), All(e));
        }
        [Test] public void Invalid_EmptyLeader()
        {
            var e = ConfigValidator.Validate(Cfg.C(Cfg.G("g1", "", "B")));
            Assert.Equal(1, e.Count, All(e));
            Assert.Contains("no leader", e[0]);
        }
        [Test] public void Invalid_DuplicateGroupId()
        {
            var e = ConfigValidator.Validate(Cfg.C(Cfg.G("g1", "A", "B"), Cfg.G("g1", "C", "D")));
            Assert.Equal(1, e.Count, All(e));
            Assert.Contains("g1", e[0]);
        }
        [Test] public void CaseInsensitive_Accounts()
        {
            var e = ConfigValidator.Validate(Cfg.C(Cfg.G("g1", "a", "A")));
            Assert.Equal(1, e.Count, All(e));
            Assert.Contains("follow itself", e[0]);
        }
        [Test] public void Defaults()
        {
            var m = new MemberConfig();
            Assert.Equal(1, m.Multiplier); Assert.Equal(10, m.MaxQty); Assert.True(m.Enabled);
            Assert.Equal(0, new CopierConfig().SkipFlattenAll.Count);
        }
    }
}
