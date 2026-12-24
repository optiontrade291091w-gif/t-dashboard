// Trade copier core: which follower orders belong to which leader order, and
// the tag that stops a copy from ever being copied again. Spec §5, §7.1.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace NinjaTrader.NinjaScript.AddOns.Copier
{
    /// <summary>Every order the copier places is named TC|groupId|leaderOrderId.</summary>
    public static class ChainGuard
    {
        public const string Prefix = "TC|";
        public static string Tag(string groupId, string leaderOrderId) { return Prefix + groupId + "|" + leaderOrderId; }
        public static bool IsCopierName(string orderName) { return orderName != null && orderName.StartsWith(Prefix, StringComparison.Ordinal); }
        public static bool TryParse(string name, out string groupId, out string leaderOrderId)
        {
            groupId = leaderOrderId = null;
            if (!IsCopierName(name)) return false;
            string rest = name.Substring(Prefix.Length);
            int i = rest.IndexOf('|');
            if (i < 0) return false;
            groupId = rest.Substring(0, i);
            leaderOrderId = rest.Substring(i + 1);
            return true;
        }
    }

    public class FollowerLink
    {
        public string GroupId, LeaderOrderId, Follower, FollowerOrderId, FollowerOco;
        /// <summary>True when the leader order reduced the leader's position when first seen (exits, stops, targets).</summary>
        public bool Reducing;
        /// <summary>FollowerOrderId == null means "decided, nothing sent" (refused or shadow).</summary>
        public bool Sent { get { return FollowerOrderId != null; } }
    }

    public class OrderMap
    {
        readonly List<FollowerLink> links = new List<FollowerLink>();
        readonly Dictionary<string, List<FollowerLink>> byLeader = new Dictionary<string, List<FollowerLink>>(StringComparer.Ordinal);
        readonly Dictionary<string, FollowerLink> byFollowerOrder = new Dictionary<string, FollowerLink>(StringComparer.Ordinal);
        readonly Dictionary<string, string> ocos = new Dictionary<string, string>(StringComparer.Ordinal);
        long ocoCounter;

        public int Count { get { return links.Count; } }
        public IEnumerable<FollowerLink> All { get { return links; } }

        static string Key(params string[] parts) { return string.Join("\u0001", parts.Select(p => (p ?? "").ToUpperInvariant())); }
        static string LeaderKey(string groupId, string leaderOrderId) { return (groupId ?? "") + "\u0001" + (leaderOrderId ?? ""); }
        static string OcoKey(string follower, string groupId, string leaderOco) { return Key(follower) + "\u0002" + (groupId ?? "") + "\u0002" + leaderOco; }

        public void Add(FollowerLink l)
        {
            links.Add(l);
            List<FollowerLink> bl;
            string lk = LeaderKey(l.GroupId, l.LeaderOrderId);
            if (!byLeader.TryGetValue(lk, out bl)) { bl = new List<FollowerLink>(); byLeader[lk] = bl; }
            bl.Add(l);
            if (l.FollowerOrderId != null) byFollowerOrder[l.FollowerOrderId] = l;
        }

        /// <summary>Records the follower order id once the broker has assigned it.</summary>
        public void SetFollowerOrder(FollowerLink l, string followerOrderId)
        {
            l.FollowerOrderId = followerOrderId;
            if (followerOrderId != null) byFollowerOrder[followerOrderId] = l;
        }

        public IList<FollowerLink> ByLeader(string groupId, string leaderOrderId)
        {
            List<FollowerLink> bl;
            return byLeader.TryGetValue(LeaderKey(groupId, leaderOrderId), out bl) ? bl.ToList() : new List<FollowerLink>();
        }

        public FollowerLink ByFollowerOrder(string followerOrderId)
        {
            FollowerLink l;
            return followerOrderId != null && byFollowerOrder.TryGetValue(followerOrderId, out l) ? l : null;
        }

        public bool IsCopierOrder(string orderId) { return ByFollowerOrder(orderId) != null; }

        public bool Seen(string groupId, string leaderOrderId, string follower)
        {
            List<FollowerLink> bl;
            return byLeader.TryGetValue(LeaderKey(groupId, leaderOrderId), out bl) && bl.Any(l => Acct.Same(l.Follower, follower));
        }

        /// <summary>Same value for the same (follower, group, leader OCO); never the leader's own id.</summary>
        public string FreshOco(string follower, string groupId, string leaderOco)
        {
            if (string.IsNullOrEmpty(leaderOco)) return null;
            string k = OcoKey(follower, groupId, leaderOco), v;
            if (!ocos.TryGetValue(k, out v)) { v = "TCOCO-" + (++ocoCounter); ocos[k] = v; }
            return v;
        }

        // ---- persistence: "TCMAP1" header, then N|counter, L|link fields, O|oco entries ----
        const string Header = "TCMAP1";

        internal static string Esc(string s)
        {
            if (s == null) return "\\0";
            var b = new StringBuilder();
            foreach (char ch in s)
            {
                if (ch == '\\') b.Append("\\\\");
                else if (ch == '|') b.Append("\\p");
                else if (ch == '\n') b.Append("\\n");
                else if (ch == '\r') b.Append("\\r");
                else b.Append(ch);
            }
            return b.ToString();
        }

        internal static string Unesc(string s)
        {
            if (s == "\\0") return null;
            var b = new StringBuilder();
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] != '\\') { b.Append(s[i]); continue; }
                if (++i >= s.Length) throw new FormatException("bad escape in copier state");
                switch (s[i])
                {
                    case '\\': b.Append('\\'); break;
                    case 'p': b.Append('|'); break;
                    case 'n': b.Append('\n'); break;
                    case 'r': b.Append('\r'); break;
                    default: throw new FormatException("bad escape in copier state");
                }
            }
            return b.ToString();
        }

        public string Serialize()
        {
            var b = new StringBuilder();
            b.Append(Header).Append('\n');
            b.Append("N|").Append(ocoCounter).Append('\n');
            foreach (var l in links)
                b.Append("L|").Append(string.Join("|", new[] { l.GroupId, l.LeaderOrderId, l.Follower, l.FollowerOrderId, l.FollowerOco }.Select(Esc))).Append('|').Append(l.Reducing ? "R" : "O").Append('\n');
            foreach (var kv in ocos.OrderBy(k => k.Value, StringComparer.Ordinal))
                b.Append("O|").Append(Esc(kv.Key)).Append('|').Append(Esc(kv.Value)).Append('\n');
            return b.ToString();
        }

        /// <summary>Empty/null = fresh start. Anything unreadable throws FormatException — never loads as empty.</summary>
        public static OrderMap Deserialize(string data)
        {
            var m = new OrderMap();
            if (string.IsNullOrEmpty(data)) return m;
            var lines = data.Split('\n');
            if (lines[0] != Header) throw new FormatException("copier state has no TCMAP1 header");
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.Length == 0) continue;
                var f = line.Split('|');
                switch (f[0])
                {
                    case "N":
                        if (f.Length != 2 || !long.TryParse(f[1], out m.ocoCounter)) throw new FormatException("bad counter line");
                        break;
                    case "L":
                        if (f.Length != 7 || (f[6] != "R" && f[6] != "O")) throw new FormatException("bad link line " + i);
                        m.Add(new FollowerLink { GroupId = Unesc(f[1]), LeaderOrderId = Unesc(f[2]), Follower = Unesc(f[3]), FollowerOrderId = Unesc(f[4]), FollowerOco = Unesc(f[5]), Reducing = f[6] == "R" });
                        break;
                    case "O":
                        if (f.Length != 3) throw new FormatException("bad oco line " + i);
                        m.ocos[Unesc(f[1])] = Unesc(f[2]);
                        break;
                    default:
                        throw new FormatException("unknown line in copier state: " + f[0]);
                }
            }
            return m;
        }
    }
}
