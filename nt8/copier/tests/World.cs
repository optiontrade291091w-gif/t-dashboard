using System.Linq;
using NinjaTrader.NinjaScript.AddOns.Copier.Sim;

namespace NinjaTrader.NinjaScript.AddOns.Copier.Tests
{
    /// <summary>A sandbox: clock + fake broker + engine, with helpers for "a human trades".</summary>
    public class World
    {
        public SimClock Clock = new SimClock();
        public SimBroker Broker;
        public ListAlertSink Alerts = new ListAlertSink();
        public MemoryStore Store = new MemoryStore();
        public CopierEngine Engine;

        public World(params string[] accounts)
        {
            Clock.NowMs = 1000000;
            Broker = new SimBroker(Clock, accounts);
            Broker.SetPrice("ES", 100);
            Engine = new CopierEngine(Broker, Clock, Alerts, Store);
        }

        public World Config(params GroupConfig[] groups) { var e = Engine.ApplyConfig(Cfg.C(groups)); Assert.Equal(0, e.Count, string.Join("|", e)); return this; }
        public World ArmAll() { foreach (var g in Engine.Config.Groups) Engine.ArmGroup(g.Id); return this; }

        public string Manual(string acct, Side s, int q, OrdType t = OrdType.Market, double lim = 0, double stp = 0, string oco = null, string instr = "ES")
        { return Broker.PlaceManual(acct, new OrderRequest { Instrument = instr, Side = s, Qty = q, Type = t, LimitPrice = lim, StopPrice = stp, Oco = oco, Name = "Manual" }); }
        public string Buy(string acct, int q = 1) { return Manual(acct, Side.Buy, q); }
        public string Sell(string acct, int q = 1) { return Manual(acct, Side.Sell, q); }
        public int Pos(string acct, string instr = "ES") { return Broker.Position(acct, instr); }
        public int Working(string acct) { return Broker.Orders(acct).Count(o => o.IsWorking); }
        public void Tick(long ms) { Clock.Advance(ms); Engine.Tick(); }
        /// <summary>Alerts raised before the current engine started (its log does not cover them).</summary>
        public int AlertsBeforeEngine;
        public World Restart() { Engine.Detach(); AlertsBeforeEngine = Alerts.Alerts.Count; Engine = new CopierEngine(Broker, Clock, Alerts, Store); return this; }
    }
}
