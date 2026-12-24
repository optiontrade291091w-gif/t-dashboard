// Sandbox only — never copied into NinjaTrader.
using System.Collections.Generic;

namespace NinjaTrader.NinjaScript.AddOns.Copier.Sim
{
    public class ListAlertSink : IAlertSink
    {
        public readonly List<Alert> Alerts = new List<Alert>();
        public void Raise(Alert a) { Alerts.Add(a); }
    }

    public class MemoryStore : ICopierStore
    {
        public string Data;
        public int Saves;
        public string Load() { return Data; }
        public void Save(string data) { Data = data; Saves++; }
    }
}
