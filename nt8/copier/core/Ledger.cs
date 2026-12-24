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
    }
}
