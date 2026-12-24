using System.Collections.Generic;
using System.Linq;

namespace NinjaTrader.NinjaScript.AddOns.Copier.Tests
{
    public static class Cfg
    {
        // G("g1", "A", "B", "C") => group g1, leader A, followers B and C (×1, max 10), enabled, Live.
        public static GroupConfig G(string id, string leader, params string[] followers)
        {
            return new GroupConfig
            {
                Id = id, Name = id, Leader = leader, Enabled = true, Mode = Mode.Live,
                Followers = followers.Select(f => new MemberConfig { Account = f }).ToList()
            };
        }
        public static CopierConfig C(params GroupConfig[] groups)
        {
            return new CopierConfig { Groups = groups.ToList() };
        }
    }
}
