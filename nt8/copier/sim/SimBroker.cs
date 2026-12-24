// Sandbox only — never copied into NinjaTrader. A deterministic fake broker:
// accounts, orders, fills at a scripted price, partial fills, rejections,
// disconnects (events queued until reconnect), replays, rate limits.
using System;
using System.Collections.Generic;
using System.Linq;

namespace NinjaTrader.NinjaScript.AddOns.Copier.Sim
{
    public class SimBroker : IBroker
    {
        readonly SimClock clock;
        readonly Dictionary<string, bool> connected = new Dictionary<string, bool>(Acct.Cmp);
        readonly List<OrderInfo> orders = new List<OrderInfo>();
        readonly Dictionary<string, OrderInfo> byId = new Dictionary<string, OrderInfo>(StringComparer.Ordinal);
        readonly Dictionary<string, List<OrderInfo>> byAccount = new Dictionary<string, List<OrderInfo>>(Acct.Cmp);
        List<OrderInfo> Of(string account) { List<OrderInfo> l; if (!byAccount.TryGetValue(account ?? "", out l)) { l = new List<OrderInfo>(); byAccount[account ?? ""] = l; } return l; }
        OrderInfo Find(string id) { OrderInfo o; return id != null && byId.TryGetValue(id, out o) ? o : null; }
        readonly Dictionary<string, int> positions = new Dictionary<string, int>(StringComparer.Ordinal);
        readonly Dictionary<string, double> prices = new Dictionary<string, double>(StringComparer.Ordinal);
        readonly Dictionary<string, string> rejectNext = new Dictionary<string, string>(Acct.Cmp);
        readonly Dictionary<string, List<Action>> queued = new Dictionary<string, List<Action>>(Acct.Cmp);
        readonly Dictionary<string, Tuple<long, int>> rate = new Dictionary<string, Tuple<long, int>>(Acct.Cmp);
        int nextId;

        public bool AutoFillMarket = true;
        public int RateLimitPerSecond;
        public int SubmitCount, ChangeCount, CancelCount;

        public event Action<OrderInfo> OrderUpdated;
        public event Action<Execution> Executed;
        public event Action<string, bool> ConnectionChanged;

        public SimBroker(SimClock clock, params string[] accounts)
        {
            this.clock = clock;
            foreach (var a in accounts) AddAccount(a);
        }

        public void AddAccount(string a) { connected[a] = true; queued[a] = new List<Action>(); }
        public IEnumerable<string> Accounts { get { return connected.Keys.ToList(); } }
        public bool IsConnected(string account) { bool c; return connected.TryGetValue(account, out c) && c; }

        static string PK(string a, string i) { return a.ToUpperInvariant() + "\u0001" + i; }
        public int Position(string account, string instrument) { int p; return positions.TryGetValue(PK(account, instrument), out p) ? p : 0; }
        public IEnumerable<OrderInfo> Orders(string account) { return Of(account).Select(o => o.Clone()).ToList(); }
        public OrderInfo Order(string id) { var o = Find(id); return o == null ? null : o.Clone(); }
        public double Price(string instrument) { double p; return prices.TryGetValue(instrument, out p) ? p : 100; }

        // ---- event delivery: queued while the account is disconnected ----
        void Deliver(string account, Action raise)
        {
            if (IsConnected(account)) raise(); else queued[account].Add(raise);
        }
        void RaiseUpdate(OrderInfo o) { var c = o.Clone(); Deliver(o.Account, () => { var h = OrderUpdated; if (h != null) h(c); }); }
        void RaiseExec(Execution e) { Deliver(e.Account, () => { var h = Executed; if (h != null) h(e); }); }

        public string Submit(OrderRequest r) { SubmitCount++; return Place(r); }
        /// <summary>A human placing an order (same events as Submit).</summary>
        public string PlaceManual(string account, OrderRequest r) { var c = r.Clone(); c.Account = account; return Place(c); }

        string Place(OrderRequest r)
        {
            var o = new OrderInfo
            {
                Id = r.Account + "-" + (++nextId), Account = r.Account, Instrument = r.Instrument, Name = r.Name, Oco = r.Oco,
                Side = r.Side, Type = r.Type, Qty = r.Qty, LimitPrice = r.LimitPrice, StopPrice = r.StopPrice, State = OrdState.Submitted
            };
            orders.Add(o); byId[o.Id] = o; Of(o.Account).Add(o);
            string reason = null, rj;
            if (!IsConnected(r.Account)) reason = "disconnected";
            else if (rejectNext.TryGetValue(r.Account, out rj)) { reason = rj; rejectNext.Remove(r.Account); }
            else if (RateLimited(r.Account)) reason = "rate limit";
            else if (r.Qty <= 0) reason = "bad quantity";
            else if (r.Type == OrdType.StopMarket || r.Type == OrdType.StopLimit)
            {
                double p = Price(r.Instrument);
                if ((r.Side == Side.Buy && r.StopPrice <= p) || (r.Side == Side.Sell && r.StopPrice >= p)) reason = "stop on wrong side of market";
            }
            if (reason != null)
            {
                o.State = OrdState.Rejected; o.RejectReason = reason;
                if (IsConnected(r.Account)) RaiseUpdate(o);
                else { var c = o.Clone(); var h = OrderUpdated; if (h != null) h(c); } // a submit while disconnected is refused immediately
                return o.Id;
            }
            o.State = OrdState.Working;
            RaiseUpdate(o);
            if (o.Type == OrdType.Market && AutoFillMarket) Fill(o, o.Qty - o.Filled, Price(o.Instrument));
            else if (o.Type == OrdType.Limit) TryFill(o);
            return o.Id;
        }

        bool RateLimited(string account)
        {
            if (RateLimitPerSecond <= 0) return false;
            long sec = clock.NowMs / 1000;
            Tuple<long, int> t;
            int n = rate.TryGetValue(account, out t) && t.Item1 == sec ? t.Item2 : 0;
            rate[account] = Tuple.Create(sec, n + 1);
            return n + 1 > RateLimitPerSecond;
        }

        void Fill(OrderInfo o, int qty, double price)
        {
            if (qty <= 0 || !o.IsWorking) return;
            o.Filled += qty;
            o.State = o.Filled >= o.Qty ? OrdState.Filled : OrdState.PartFilled;
            string k = PK(o.Account, o.Instrument);
            positions[k] = Position(o.Account, o.Instrument) + (o.Side == Side.Buy ? qty : -qty);
            RaiseUpdate(o);
            RaiseExec(new Execution { Account = o.Account, OrderId = o.Id, Instrument = o.Instrument, Side = o.Side, Qty = qty, Price = price, TimeMs = clock.NowMs });
            if (o.State == OrdState.Filled && !string.IsNullOrEmpty(o.Oco))
                foreach (var s in Of(o.Account).Where(x => x != o && x.IsWorking && x.Oco == o.Oco).ToList())
                { s.State = OrdState.Cancelled; RaiseUpdate(s); }
        }

        bool Crossed(OrderInfo o, double p)
        {
            switch (o.Type)
            {
                case OrdType.Limit: return o.Side == Side.Buy ? p <= o.LimitPrice : p >= o.LimitPrice;
                case OrdType.StopMarket:
                case OrdType.StopLimit: return o.Side == Side.Buy ? p >= o.StopPrice : p <= o.StopPrice;
                default: return false;
            }
        }
        void TryFill(OrderInfo o)
        {
            double p = Price(o.Instrument);
            if (o.IsWorking && Crossed(o, p)) Fill(o, o.Qty - o.Filled, o.Type == OrdType.Limit ? o.LimitPrice : p);
        }

        public void SetPrice(string instrument, double price)
        {
            prices[instrument] = price;
            foreach (var o in orders.Where(x => x.Instrument == instrument && x.IsWorking && x.Type != OrdType.Market).ToList()) TryFill(o);
        }

        public void PartialFill(string orderId, int qty)
        {
            var o = Find(orderId);
            Fill(o, Math.Min(qty, o.Qty - o.Filled), o.Type == OrdType.Limit ? o.LimitPrice : Price(o.Instrument));
        }

        /// <summary>Fill the remainder of a working market order (for AutoFillMarket = false scenarios).</summary>
        public void FillNow(string orderId) { var o = Find(orderId); Fill(o, o.Qty - o.Filled, Price(o.Instrument)); }

        public void RejectNext(string account, string reason) { rejectNext[account] = reason; }

        public void Change(string orderId, int qty, double limit, double stop)
        {
            ChangeCount++;
            var o = Find(orderId);
            if (o == null || !o.IsWorking || !IsConnected(o.Account)) return;
            o.Qty = Math.Max(qty, o.Filled); o.LimitPrice = limit; o.StopPrice = stop;
            if (o.Filled >= o.Qty) { o.State = OrdState.Filled; RaiseUpdate(o); return; }
            RaiseUpdate(o);
            TryFill(o);
        }

        public void Cancel(string orderId)
        {
            CancelCount++;
            var o = Find(orderId);
            if (o == null || !o.IsWorking || !IsConnected(o.Account)) return;
            o.State = OrdState.Cancelled; RaiseUpdate(o);
        }

        /// <summary>Simulates an NT8 restart: finished orders from the old session are gone; positions and working orders stay.</summary>
        public void ForgetHistory()
        {
            foreach (var o in orders.Where(x => !x.IsWorking).ToList()) { orders.Remove(o); byId.Remove(o.Id); Of(o.Account).Remove(o); }
        }

        public IEnumerable<string> Instruments(string account)
        {
            string prefix = (account ?? "").ToUpperInvariant() + "\u0001";
            return positions.Where(p => p.Value != 0 && p.Key.StartsWith(prefix, StringComparison.Ordinal)).Select(p => p.Key.Substring(prefix.Length)).ToList();
        }

        /// <summary>Test control: Flatten cancels orders but silently fails to close positions.</summary>
        public bool FlattenBroken;

        public void Flatten(string account)
        {
            foreach (var o in Of(account).Where(x => x.IsWorking).ToList()) { o.State = OrdState.Cancelled; RaiseUpdate(o); }
            if (FlattenBroken) return;
            foreach (var kv in positions.Where(p => p.Value != 0 && p.Key.StartsWith(account.ToUpperInvariant() + "\u0001", StringComparison.Ordinal)).ToList())
            {
                string instr = kv.Key.Substring(kv.Key.IndexOf('\u0001') + 1);
                Place(new OrderRequest { Account = account, Instrument = instr, Side = kv.Value > 0 ? Side.Sell : Side.Buy, Qty = Math.Abs(kv.Value), Type = OrdType.Market, Name = "Close" });
            }
        }

        public void Disconnect(string account) { connected[account] = false; var h = ConnectionChanged; if (h != null) h(account, false); }
        public void Reconnect(string account)
        {
            connected[account] = true;
            var h = ConnectionChanged; if (h != null) h(account, true);
            var q = queued[account].ToList(); queued[account].Clear();
            foreach (var a in q) a();
        }

        /// <summary>Re-raise the latest state of every order on the account (NT8 does this on reconnect).</summary>
        public void ReplayOrderEvents(string account) { foreach (var o in Of(account).ToList()) RaiseUpdate(o); }
    }
}
