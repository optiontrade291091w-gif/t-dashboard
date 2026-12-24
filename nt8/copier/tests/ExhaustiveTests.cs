using System;
using System.Collections.Generic;
using System.Linq;

namespace NinjaTrader.NinjaScript.AddOns.Copier.Tests
{
    /// <summary>Every group layout over 3 and 4 accounts × every trading account × 4 order scripts, against an oracle.</summary>
    public class ExhaustiveTests
    {
        static IEnumerable<List<string>> Subsets(IList<string> items)
        {
            for (int mask = 1; mask < (1 << items.Count); mask++)
                yield return Enumerable.Range(0, items.Count).Where(i => (mask & (1 << i)) != 0).Select(i => items[i]).ToList();
        }

        /// <summary>Candidate groups, including invalid ones (leader in its own follower list).</summary>
        static List<Tuple<string, List<string>>> Candidates(string[] accts)
        {
            var r = new List<Tuple<string, List<string>>>();
            foreach (var l in accts) foreach (var f in Subsets(accts)) r.Add(Tuple.Create(l, f));
            return r;
        }

        static GroupConfig Make(string id, Tuple<string, List<string>> c) { return Cfg.G(id, c.Item1, c.Item2.ToArray()); }

        static IEnumerable<CopierConfig> AllConfigs(string[] accts, ref int rejectedChecked)
        {
            var cands = Candidates(accts);
            var valid = new List<CopierConfig>();
            int rej = 0;
            for (int x = 0; x < cands.Count; x++)
            {
                var one = Cfg.C(Make("g1", cands[x]));
                bool selfFollow = cands[x].Item2.Contains(cands[x].Item1);
                CheckVerdict(one, selfFollow, ref rej);
                if (!selfFollow) valid.Add(one);
                for (int y = x + 1; y < cands.Count; y++)
                {
                    var two = Cfg.C(Make("g1", cands[x]), Make("g2", cands[y]));
                    bool bad = selfFollow || cands[y].Item2.Contains(cands[y].Item1) || cands[x].Item1 == cands[y].Item1;
                    CheckVerdict(two, bad, ref rej);
                    if (!bad) valid.Add(two);
                }
            }
            rejectedChecked += rej;
            return valid;
        }

        static void CheckVerdict(CopierConfig c, bool shouldReject, ref int rej)
        {
            var errs = ConfigValidator.Validate(c);
            if (shouldReject)
            {
                rej++;
                Assert.True(errs.Count > 0, "validator must reject: " + Describe(c));
                Assert.True(errs.All(e => e.Contains("leads more than one") || e.Contains("follow itself")), "only leader/self errors expected: " + string.Join("; ", errs));
            }
            else Assert.Equal(0, errs.Count, "validator must accept " + Describe(c) + ": " + string.Join("; ", errs));
        }

        static string Describe(CopierConfig c) { return string.Join(" + ", c.Groups.Select(g => g.Leader + "->" + string.Join(",", g.Followers.Select(f => f.Account)))); }

        /// <summary>Oracle: a follower gets the trader's qty once if it is in the trader's group; never through another follower.</summary>
        static int Expected(CopierConfig c, string trader, string acct, int q)
        {
            if (acct == trader) return q;
            var g = c.Groups.FirstOrDefault(x => x.Enabled && x.Leader == trader);
            return g != null && g.Followers.Any(f => f.Account == acct) ? q : 0;
        }

        static void CheckPositions(World w, CopierConfig c, string[] accts, string trader, int q, string when)
        {
            foreach (var a in accts)
            {
                int want = Expected(c, trader, a, q);
                if (w.Pos(a) != want) throw new InvalidOperationException(when + ": " + a + " holds " + w.Pos(a) + ", expected " + want);
            }
        }

        delegate void Script(World w, CopierConfig c, string[] accts, string t);

        static readonly Script[] Scripts =
        {
            // market in / out
            (w, c, accts, t) => { w.Buy(t, 2); CheckPositions(w, c, accts, t, 2, "after entry"); w.Sell(t, 2); },
            // limit entry, then bracket, target fills
            (w, c, accts, t) =>
            {
                w.Manual(t, Side.Buy, 2, OrdType.Limit, lim: 99);
                w.Broker.SetPrice("ES", 99);
                CheckPositions(w, c, accts, t, 2, "after limit fill");
                w.Manual(t, Side.Sell, 2, OrdType.Limit, lim: 103, oco: "BR");
                w.Manual(t, Side.Sell, 2, OrdType.StopMarket, stp: 95, oco: "BR");
                w.Broker.SetPrice("ES", 103);
            },
            // market entry, bracket, stop fills
            (w, c, accts, t) =>
            {
                w.Buy(t, 2);
                w.Manual(t, Side.Sell, 2, OrdType.Limit, lim: 104, oco: "BR");
                w.Manual(t, Side.Sell, 2, OrdType.StopMarket, stp: 96, oco: "BR");
                w.Tick(4000);
                w.Broker.SetPrice("ES", 96);
            },
            // partial limit entry, rest cancelled, then exit
            (w, c, accts, t) =>
            {
                string lid = w.Manual(t, Side.Buy, 2, OrdType.Limit, lim: 98);
                w.Broker.PartialFill(lid, 1);
                foreach (var a in accts.Where(x => x != t))
                    foreach (var o in w.Broker.Orders(a).Where(o => o.IsWorking && ChainGuard.IsCopierName(o.Name)))
                        w.Broker.PartialFill(o.Id, 1);
                w.Broker.Cancel(lid);
                CheckPositions(w, c, accts, t, 1, "after cancel");
                w.Sell(t, 1);
            },
        };

        static int RunAll(string[] accts, ref int rejected)
        {
            int cases = 0;
            foreach (var c in AllConfigs(accts, ref rejected))
                foreach (var t in accts)
                    for (int s = 0; s < Scripts.Length; s++)
                    {
                        var w = new World(accts).Config(c.Groups.ToArray()).ArmAll();
                        try
                        {
                            Scripts[s](w, c, accts, t);
                            w.Tick(15000);
                            CheckPositions(w, c, accts, t, 0, "at end");
                            foreach (var a in accts) if (w.Working(a) != 0) throw new InvalidOperationException(a + " has " + w.Working(a) + " working orders at end");
                            Invariants.CheckAll(w, true);
                            var urgent = w.Alerts.Alerts.FirstOrDefault(x => x.Urgent);
                            if (urgent != null) throw new InvalidOperationException("unexpected urgent alert: " + urgent.Kind + " " + urgent.Message);
                        }
                        catch (Exception ex)
                        {
                            throw new InvalidOperationException("case " + Describe(c) + ", trader " + t + ", script " + s + ": " + ex.Message, ex);
                        }
                        cases++;
                    }
            return cases;
        }

        [Test] public void AllTopologies_3and4Accounts()
        {
            int rejected = 0;
            int n = RunAll(new[] { "A", "B", "C" }, ref rejected) + RunAll(new[] { "A", "B", "C", "D" }, ref rejected);
            Console.WriteLine("    exhaustive: " + n + " cases run, " + rejected + " invalid configs correctly rejected");
            Assert.True(n > 1000, "expected > 1000 cases, ran " + n);
        }
    }
}
