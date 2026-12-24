// Trade copier core: positions split by origin. "Own" = fills of orders a human
// (or the user's strategy) placed on that account. "Copied" = fills of copier
// orders, per group. Groups copy only Own trades — that is what stops chaining
// (spec §5: A→B,C plus B→C, trading A reaches C exactly once).
using System;
using System.Collections.Generic;
using System.Linq;

namespace NinjaTrader.NinjaScript.AddOns.Copier
{
    public class PositionLedger
    {
        readonly Dictionary<string, int> own = new Dictionary<string, int>(StringComparer.Ordinal);
        readonly Dictionary<string, int> copied = new Dictionary<string, int>(StringComparer.Ordinal);

        static string K(string a, string i) { return (a ?? "").ToUpperInvariant() + "\u0001" + i; }
        static string K(string a, string g, string i) { return (a ?? "").ToUpperInvariant() + "\u0001" + g + "\u0001" + i; }
        static int Get(Dictionary<string, int> d, string k) { int v; return d.TryGetValue(k, out v) ? v : 0; }

        public int Own(string account, string instrument) { return Get(own, K(account, instrument)); }
        public int Copied(string account, string groupId, string instrument) { return Get(copied, K(account, groupId, instrument)); }

        /// <summary>groupIdOrNull == null: an own-origin fill.</summary>
        public void ApplyFill(Execution e, string groupIdOrNull)
        {
            if (groupIdOrNull == null) { string k = K(e.Account, e.Instrument); own[k] = Get(own, k) + e.Signed; }
            else { string k = K(e.Account, groupIdOrNull, e.Instrument); copied[k] = Get(copied, k) + e.Signed; }
        }

        /// <summary>Sum of copied positions for an account/instrument across all groups.</summary>
        public int CopiedTotal(string account, string instrument)
        {
            string prefix = (account ?? "").ToUpperInvariant() + "\u0001", suffix = "\u0001" + instrument;
            return copied.Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal) && kv.Key.EndsWith(suffix, StringComparison.Ordinal)
                                      && kv.Key.Count(ch => ch == '\u0001') == 2).Sum(kv => kv.Value);
        }

        /// <summary>Instruments with a non-zero own position for this account.</summary>
        public IEnumerable<string> OwnInstruments(string account)
        {
            string prefix = (account ?? "").ToUpperInvariant() + "\u0001";
            return own.Where(kv => kv.Value != 0 && kv.Key.StartsWith(prefix, StringComparison.Ordinal)).Select(kv => kv.Key.Substring(prefix.Length)).ToList();
        }

        /// <summary>Non-zero copied positions: (account, group, instrument, qty).</summary>
        public IEnumerable<Tuple<string, string, string, int>> CopiedPositions()
        {
            return copied.Where(kv => kv.Value != 0).Select(kv => { var p = kv.Key.Split('\u0001'); return Tuple.Create(p[0], p[1], p[2], kv.Value); }).ToList();
        }

        /// <summary>Forget everything about one account/instrument. Used only when the broker says it is flat.</summary>
        public void ResetAccountInstrument(string account, string instrument)
        {
            string a = (account ?? "").ToUpperInvariant();
            own.Remove(K(account, instrument));
            foreach (var k in copied.Keys.Where(k => { var p = k.Split('\u0001'); return p.Length == 3 && p[0] == a && p[2] == instrument; }).ToList()) copied.Remove(k);
        }

        /// <summary>Every instrument with a non-zero own or copied position on any account.</summary>
        public IEnumerable<string> Instruments()
        {
            return own.Where(x => x.Value != 0).Select(x => x.Key.Split('\u0001')[1])
                .Concat(copied.Where(x => x.Value != 0).Select(x => x.Key.Split('\u0001')[2])).Distinct().ToList();
        }

        public string Serialize()
        {
            var b = new System.Text.StringBuilder();
            foreach (var kv in own.Where(x => x.Value != 0).OrderBy(x => x.Key, StringComparer.Ordinal))
            { var p = kv.Key.Split('\u0001'); b.Append("o|").Append(OrderMap.Esc(p[0])).Append('|').Append(OrderMap.Esc(p[1])).Append('|').Append(kv.Value).Append('\n'); }
            foreach (var kv in copied.Where(x => x.Value != 0).OrderBy(x => x.Key, StringComparer.Ordinal))
            { var p = kv.Key.Split('\u0001'); b.Append("c|").Append(OrderMap.Esc(p[0])).Append('|').Append(OrderMap.Esc(p[1])).Append('|').Append(OrderMap.Esc(p[2])).Append('|').Append(kv.Value).Append('\n'); }
            return b.ToString();
        }

        public void LoadLine(string line)
        {
            var f = line.Split('|');
            int q;
            if (f[0] == "o" && f.Length == 4 && int.TryParse(f[3], out q)) own[K(OrderMap.Unesc(f[1]), OrderMap.Unesc(f[2]))] = q;
            else if (f[0] == "c" && f.Length == 5 && int.TryParse(f[4], out q)) copied[K(OrderMap.Unesc(f[1]), OrderMap.Unesc(f[2]), OrderMap.Unesc(f[3]))] = q;
            else throw new FormatException("bad ledger line");
        }
    }
}
