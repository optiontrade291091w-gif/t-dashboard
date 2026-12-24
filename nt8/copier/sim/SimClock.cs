// Sandbox only — never copied into NinjaTrader.
namespace NinjaTrader.NinjaScript.AddOns.Copier.Sim
{
    public class SimClock : IClock
    {
        public long NowMs { get; set; }
        public void Advance(long ms) { NowMs += ms; }
    }
}
