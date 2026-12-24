using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace NinjaTrader.NinjaScript.AddOns.Copier.Tests
{
    /// <summary>Seeded random sequences with the invariants checked after every step, and the 100-account scale test.</summary>
    public class StressTests
    {
        const int Sequences = 1000, Steps = 50;
        /// <summary>Edit to rerun one failing seed alone: run-tests.ps1 -Filter Replay</summary>
        const int ReplaySeed = 59234;
        // Set to a seed to print its step trace, log and orders when it fails.
        static int DebugSeed = -1;

        class Spec { public string Leader; public List<string> Followers; public List<int> Mult; public Mode Mode = Mode.Live; public bool Enabled = true; }

        static CopierConfig Build(List<Spec> specs)
        {
            var c = new CopierConfig();
            for (int i = 0; i < specs.Count; i++)
            {
                var s = specs[i];
                c.Groups.Add(new GroupConfig
                {
                    Id = "g" + (i + 1), Name = "g" + (i + 1), Leader = s.Leader, Enabled = s.Enabled, Mode = s.Mode,
                    Followers = s.Followers.Select((f, k) => new MemberConfig { Account = f, Multiplier = s.Mult[k], MaxQty = 10 }).ToList()
                });
            }
            return c;
        }

        static List<Spec> RandomSpecs(Random r, string[] accts)
        {
            while (true)
            {
                var specs = new List<Spec>();
                int groups = r.Next(1, 4);
                for (int g = 0; g < groups; g++)
                {
                    string leader = accts[r.Next(accts.Length)];
                    var fs = accts.Where(a => a != leader && r.Next(2) == 0).ToList();
                    if (fs.Count == 0) fs.Add(accts.First(a => a != leader));
                    specs.Add(new Spec { Leader = leader, Followers = fs, Mult = fs.Select(_ => r.Next(1, 3)).ToList() });
                }
                if (ConfigValidator.Validate(Build(specs)).Count == 0) return specs;
            }
        }

        static void RunSequence(int seed)
        {
            var r = new Random(seed);
            int n = r.Next(2, 7);
            var accts = Enumerable.Range(0, n).Select(i => i == 0 && r.Next(3) == 0 ? "PAAPEX" + i : "A" + i).ToArray();
            var specs = RandomSpecs(r, accts);
            var w = new World(accts);
            w.Broker.SetPrice("NQ", 200);
            w.Config(Build(specs).Groups.ToArray()).ArmAll();
            int cmd = 0;
            string step = "start";
            try
            {
                for (int s = 0; s < Steps; s++)
                {
                    string a = accts[r.Next(accts.Length)];
                    string instr = r.Next(5) == 0 ? "NQ" : "ES";
                    double px = w.Broker.Price(instr);
                    var working = accts.SelectMany(x => w.Broker.Orders(x)).Where(o => o.IsWorking).ToList();
                    bool settledCheck = false;
                    int k = r.Next(18);
                    step = "step " + s + " kind " + k + " on " + a;
                    if (seed == DebugSeed) Console.WriteLine("STEP " + step + " instr " + instr + " px " + px);
                    switch (k)
                    {
                        case 0: case 1: case 2:
                            w.Manual(a, r.Next(2) == 0 ? Side.Buy : Side.Sell, r.Next(1, 4), instr: instr); break;
                        case 3:
                            { var sd = r.Next(2) == 0 ? Side.Buy : Side.Sell; w.Manual(a, sd, r.Next(1, 3), OrdType.Limit, lim: sd == Side.Buy ? px - r.Next(1, 4) : px + r.Next(1, 4), instr: instr); }
                            break;
                        case 4:
                            {
                                int p = w.Pos(a, instr);
                                if (p == 0) break;
                                var sd = p > 0 ? Side.Sell : Side.Buy;
                                string oco = "R" + seed + "-" + s;
                                w.Manual(a, sd, Math.Abs(p), OrdType.Limit, lim: p > 0 ? px + 3 : px - 3, oco: oco, instr: instr);
                                w.Manual(a, sd, Math.Abs(p), OrdType.StopMarket, stp: p > 0 ? px - 3 : px + 3, oco: oco, instr: instr);
                            }
                            break;
                        case 5: case 6:
                            w.Broker.SetPrice(instr, px + (r.Next(2) == 0 ? -1 : 1) * r.Next(1, 5)); break;
                        case 7:
                            if (working.Count > 0) { var o = working[r.Next(working.Count)]; if (o.Qty - o.Filled > 1) w.Broker.PartialFill(o.Id, 1); }
                            break;
                        case 8:
                            if (working.Count > 0) w.Broker.Cancel(working[r.Next(working.Count)].Id);
                            break;
                        case 9:
                            {
                                var stops = working.Where(x => x.IsStop && !ChainGuard.IsCopierName(x.Name)).ToList();
                                if (stops.Count == 0) break;
                                var o = stops[r.Next(stops.Count)];
                                double p2 = o.StopPrice + (o.Side == Side.Sell ? 1 : -1);
                                double m = w.Broker.Price(o.Instrument);
                                if ((o.Side == Side.Sell && p2 < m) || (o.Side == Side.Buy && p2 > m)) w.Broker.Change(o.Id, o.Qty, 0, p2);
                            }
                            break;
                        case 10:
                            w.Broker.RejectNext(a, "random reject"); break;
                        case 11:
                            if (w.Broker.IsConnected(a)) w.Broker.Disconnect(a); else w.Broker.Reconnect(a);
                            break;
                        case 12:
                            w.Broker.ReplayOrderEvents(a); break;
                        case 13:
                            w.Restart(); w.Engine.ApplyConfig(Build(specs));
                            if (r.Next(2) == 0) w.ArmAll();
                            break;
                        case 14:
                            {
                                var kinds = new[] { CommandKind.Flatten, CommandKind.FlattenAll, CommandKind.FlattenPA, CommandKind.DisarmAll };
                                w.Engine.Execute(new Command { Id = "s" + (++cmd), Kind = kinds[r.Next(kinds.Length)], Account = a, CreatedMs = w.Clock.NowMs - r.Next(0, 20000) });
                            }
                            break;
                        case 15:
                            {
                                var sp = specs[r.Next(specs.Count)];
                                int what = r.Next(4);
                                if (what == 0) sp.Mode = sp.Mode == Mode.Live ? Mode.Shadow : Mode.Live;
                                else if (what == 1 && sp.Followers.Count > 1) { int i = r.Next(sp.Followers.Count); sp.Followers.RemoveAt(i); sp.Mult.RemoveAt(i); }
                                else if (what == 2) sp.Enabled = !sp.Enabled;
                                if (ConfigValidator.Validate(Build(specs)).Count > 0) sp.Enabled = !sp.Enabled; // undo an invalid toggle
                                if (ConfigValidator.Validate(Build(specs)).Count == 0) w.Engine.ApplyConfig(Build(specs));
                                if (what == 3) w.ArmAll();
                            }
                            break;
                        case 16:
                            w.Tick(r.Next(100, 1500)); break;
                        default:
                            // settled = quiet for the settle time, including anything the engine itself did on the first tick
                            w.Tick(r.Next(5000, 15000)); w.Tick(CopierTimings.ReconcileSettleMs + 500); settledCheck = true; break;
                    }
                    Invariants.CheckAll(w, settledCheck);
                }
                w.Tick(15000); w.Tick(15000);
                Invariants.CheckAll(w, true);
            }
            catch (Exception ex)
            {
                if (seed == DebugSeed) { foreach (var l in w.Engine.Log) Console.WriteLine("  LOG " + l); foreach (var x in accts) foreach (var o in w.Broker.Orders(x)) Console.WriteLine("  ORD " + o.Id + " " + o.Name + " " + o.Side + " " + o.Qty + "/" + o.Filled + " " + o.Type + " " + o.State + " oco=" + o.Oco + " L=" + o.LimitPrice + " S=" + o.StopPrice); }
                throw new InvalidOperationException("seed " + seed + ", " + step + ", config " + string.Join(" + ", specs.Select(x => x.Leader + "->" + string.Join(",", x.Followers))) + ": " + ex.Message, ex);
            }
        }

        [Test] public void Random_1000Sequences()
        {
            for (int seed = 1; seed <= Sequences; seed++) RunSequence(seed);
            Console.WriteLine("    stress: " + Sequences + " sequences × " + Steps + " steps, invariants after every step");
        }

        [Test] public void Replay() { RunSequence(ReplaySeed); }

        [Test] public void Scale_100Followers()
        {
            var fs = Enumerable.Range(1, 99).Select(i => "F" + i).ToArray();
            var w = new World(new[] { "L" }.Concat(fs).ToArray()).Config(Cfg.G("g1", "L", fs)).ArmAll();
            var sw = new Stopwatch();
            int events = 0;
            for (int t = 0; t < 20; t++)
            {
                int q = 1 + t % 3;
                sw.Start(); w.Buy("L", q); sw.Stop(); events++;
                sw.Start(); string sid = w.Manual("L", Side.Sell, q, OrdType.StopMarket, stp: 90); sw.Stop(); events++;
                Assert.True(fs.All(f => w.Pos(f) == q), "all 99 filled on trade " + t);
                sw.Start(); w.Broker.Change(sid, q, 0, 91); sw.Stop(); events++;
                sw.Start(); w.Sell("L", q); sw.Stop(); events++;
                w.Tick(11000);
                Invariants.CheckAll(w, true);
            }
            Assert.True(fs.All(f => w.Pos(f) == 0 && w.Working(f) == 0), "all 99 end flat with nothing working");
            double avg = sw.Elapsed.TotalMilliseconds / events;
            Console.WriteLine("    scale: 99 followers, " + events + " leader events, avg " + avg.ToString("0.00") + " ms per event");
            Assert.True(avg < 50, "avg " + avg + " ms per leader event (limit 50)");
        }
    }
}
