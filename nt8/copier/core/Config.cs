// Trade copier core: copy groups and their validation. Spec §5.
using System.Collections.Generic;
using System.Linq;

namespace NinjaTrader.NinjaScript.AddOns.Copier
{
    public class MemberConfig
    {
        public string Account;
        public int Multiplier = 1;
        public int MaxQty = 10;
        public bool Enabled = true;
    }

    public class GroupConfig
    {
        public string Id, Name, Leader;
        public bool Enabled;
        public Mode Mode = Mode.Off;
        public List<MemberConfig> Followers = new List<MemberConfig>();
    }

    public class CopierConfig
    {
        public List<GroupConfig> Groups = new List<GroupConfig>();
        /// <summary>Opt-in, empty by default: accounts that Flatten all / Flatten PA leave alone.</summary>
        public HashSet<string> SkipFlattenAll = new HashSet<string>(Acct.Cmp);
    }

    public static class ConfigValidator
    {
        public const int MinMultiplier = 1, MaxMultiplier = 10, MinMaxQty = 1, MaxMaxQty = 100;

        /// <summary>Empty list = valid. Each entry is a plain-English reason.</summary>
        public static List<string> Validate(CopierConfig c)
        {
            var errors = new List<string>();
            if (c == null || c.Groups == null) { errors.Add("config is empty"); return errors; }

            var ids = new HashSet<string>(Acct.Cmp);
            foreach (var g in c.Groups)
            {
                string gid = g.Id ?? "";
                if (gid.Length == 0) errors.Add("a group has no id");
                else if (!ids.Add(gid)) errors.Add("group id " + gid + " is used twice");
                if (string.IsNullOrEmpty(g.Leader)) { errors.Add("group " + gid + " has no leader"); continue; }

                var seen = new HashSet<string>(Acct.Cmp);
                foreach (var f in g.Followers ?? new List<MemberConfig>())
                {
                    if (string.IsNullOrEmpty(f.Account)) { errors.Add("group " + gid + " has a follower with no account"); continue; }
                    if (Acct.Same(f.Account, g.Leader)) errors.Add(f.Account + " cannot follow itself in group " + gid);
                    else if (!seen.Add(f.Account)) errors.Add(f.Account + " is in group " + gid + " twice");
                    if (f.Multiplier < MinMultiplier || f.Multiplier > MaxMultiplier)
                        errors.Add(f.Account + " multiplier " + f.Multiplier + " must be " + MinMultiplier + "-" + MaxMultiplier);
                    if (f.MaxQty < MinMaxQty || f.MaxQty > MaxMaxQty)
                        errors.Add(f.Account + " max qty " + f.MaxQty + " must be " + MinMaxQty + "-" + MaxMaxQty);
                }
            }

            // An account may follow many groups, but may lead only one enabled group.
            foreach (var dup in c.Groups.Where(g => g.Enabled && !string.IsNullOrEmpty(g.Leader))
                                        .GroupBy(g => g.Leader, Acct.Cmp).Where(x => x.Count() > 1))
                errors.Add(dup.Key + " leads more than one enabled group (" + string.Join(", ", dup.Select(g => g.Id)) + ")");
            return errors;
        }
    }
}
