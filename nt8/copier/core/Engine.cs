// Trade copier core: the engine. Listens to the broker, decides with the
// planner, sends follower orders, keeps the ledger and the order map.
// Spec §5, §7.1. Starts disarmed, always.
using System;
using System.Collections.Generic;
using System.Linq;

namespace NinjaTrader.NinjaScript.AddOns.Copier
{
    public partial class CopierEngine
    {
        readonly IBroker broker;
        readonly IClock clock;
        readonly IAlertSink alerts;
        readonly ICopierStore store;
        readonly CopyPlanner planner = new CopyPlanner();
        readonly List<LogEntry> log = new List<LogEntry>();
        readonly List<FollowerAction> shadowLog = new List<FollowerAction>();
        readonly Dictionary<string, OrderInfo> orderCache = new Dictionary<string, OrderInfo>(StringComparer.Ordinal);
        readonly HashSet<string> armed = new HashSet<string>(StringComparer.Ordinal);
        readonly HashSet<string> pendingJoin = new HashSet<string>(StringComparer.Ordinal);
        readonly HashSet<string> alertKeys = new HashSet<string>(StringComparer.Ordinal);
        /// <summary>Links whose Submit call has not returned yet (fills can arrive inside it).</summary>
        readonly HashSet<FollowerLink> inFlight = new HashSet<FollowerLink>();
        OrderMap map = new OrderMap();
        PositionLedger ledger = new PositionLedger();

        public CopierConfig Config { get; private set; }
        public PositionLedger Ledger { get { return ledger; } }
        public OrderMap Map { get { return map; } }
        public IReadOnlyList<LogEntry> Log { get { return log; } }
        public IReadOnlyList<FollowerAction> ShadowLog { get { return shadowLog; } }

        public CopierEngine(IBroker broker, IClock clock, IAlertSink alerts, ICopierStore store)
        {
            this.broker = broker; this.clock = clock; this.alerts = alerts; this.store = store;
            Config = new CopierConfig();
            LoadState();
            broker.OrderUpdated += OnOrderUpdated;
            broker.Executed += OnExecuted;
            broker.ConnectionChanged += OnConnectionChanged;
        }

        // ---------------- config & arming ----------------

        static string AK(string groupId, string follower) { return groupId + "\u0001" + (follower ?? "").ToUpperInvariant(); }

        public GroupConfig Group(string groupId) { return Config.Groups.FirstOrDefault(g => g.Id == groupId); }

        /// <summary>Returns validator errors; on any error the old config is kept.</summary>
        public IList<string> ApplyConfig(CopierConfig cfg)
        {
            var errors = ConfigValidator.Validate(cfg);
            if (errors.Count > 0) { Note("config-rejected", null, string.Join("; ", errors)); return errors; }
            Config = cfg;
            // Followers removed (or groups disabled) stop receiving copies. Nothing is cancelled or closed.
            foreach (var k in armed.ToList())
            {
                var parts = k.Split('\u0001');
                var g = Group(parts[0]);
                if (g == null || !g.Enabled || CopyPlanner.Member(g, parts[1]) == null) { armed.Remove(k); pendingJoin.Remove(k); }
            }
            Note("config-applied", null, cfg.Groups.Count + " groups");
            return errors;
        }

        public void ArmGroup(string groupId)
        {
            var g = Group(groupId);
            if (g == null || !g.Enabled) { Note("arm-refused", null, "group " + groupId + " missing or disabled"); return; }
            foreach (var m in g.Followers.Where(f => f.Enabled)) ArmOne(g, m.Account);
        }

        /// <returns>null on success, otherwise the reason.</returns>
        string ArmOne(GroupConfig g, string follower)
        {
            string reason = ArmBlockReason(g, follower);
            if (reason != null) { Note("arm-refused", follower, reason); return reason; }
            string k = AK(g.Id, follower);
            if (armed.Contains(k)) return null; // already armed: unchanged
            armed.Add(k);
            // Leader mid-trade: a follower already in line takes part; a flat one joins from the next trade.
            var m = CopyPlanner.Member(g, follower);
            if (ledger.OwnInstruments(g.Leader).Any(i => ledger.Copied(follower, g.Id, i) != ledger.Own(g.Leader, i) * (m == null ? 1 : m.Multiplier)))
                pendingJoin.Add(k);
            Note("armed", follower, "group " + g.Id + (pendingJoin.Contains(k) ? " (joins next trade)" : ""));
            return null;
        }

        public void DisarmGroup(string groupId)
        {
            foreach (var k in armed.Where(x => x.StartsWith(groupId + "\u0001", StringComparison.Ordinal)).ToList()) { armed.Remove(k); pendingJoin.Remove(k); }
            Note("disarmed", null, "group " + groupId);
        }

        public void DisarmAll() { armed.Clear(); pendingJoin.Clear(); Note("disarmed", null, "all"); }

        void DisarmFollower(string groupId, string follower, string why)
        {
            string k = AK(groupId, follower);
            if (armed.Remove(k)) Note("disarmed", follower, "group " + groupId + ": " + why);
            pendingJoin.Remove(k);
        }

        void DisarmEverywhere(string follower, string why)
        {
            foreach (var g in Config.Groups) DisarmFollower(g.Id, follower, why);
        }

        public bool IsArmed(string groupId, string follower) { return armed.Contains(AK(groupId, follower)); }
        public bool IsPendingJoin(string groupId, string follower) { return pendingJoin.Contains(AK(groupId, follower)); }

        bool IsActive(GroupConfig g, string follower)
        {
            string k = AK(g.Id, follower);
            return armed.Contains(k) && !pendingJoin.Contains(k) && broker.IsConnected(follower);
        }

        // ---------------- broker events ----------------

        void OnOrderUpdated(OrderInfo o)
        {
            OrderInfo prev;
            orderCache.TryGetValue(o.Id, out prev);
            orderCache[o.Id] = o.Clone();

            string gid, lid;
            if (ChainGuard.TryParse(o.Name, out gid, out lid) || map.IsCopierOrder(o.Id))
            {
                OnFollowerOrder(o, prev);
                return;
            }

            OnOwnOrder(o, prev);

            foreach (var g in Config.Groups.Where(x => x.Enabled && x.Mode != Mode.Off && Acct.Same(x.Leader, o.Account)))
            {
                if (!broker.IsConnected(g.Leader)) continue;
                if (IsBeingFlattened(g.Leader)) { Note("not-copied", g.Leader, "leader is being flattened from the dashboard: " + o.Id); continue; }
                var plan = planner.OnLeaderOrder(g, o, prev, ledger, map, f => IsActive(g, f));
                Execute(g, plan);
            }
        }

        void OnExecuted(Execution e)
        {
            string group = GroupOfOrder(e.OrderId);
            ledger.ApplyFill(e, group);
            SaveState();
            if (group != null) OnFollowerFill(e, group);
            else OnOwnFill(e);
        }

        string GroupOfOrder(string orderId)
        {
            OrderInfo info;
            string gid, lid;
            if (orderCache.TryGetValue(orderId, out info) && ChainGuard.TryParse(info.Name, out gid, out lid)) return gid;
            var l = map.ByFollowerOrder(orderId);
            return l == null ? null : l.GroupId;
        }

        // ---------------- executing plans ----------------

        void Execute(GroupConfig g, Plan plan)
        {
            bool changed = false;
            foreach (var r in plan.Refusals)
            {
                RecordRefusalForTrade(r, InstrumentOf(r.GroupId, r.LeaderOrderId));
                if (!map.Seen(r.GroupId, r.LeaderOrderId, r.Follower))
                    map.Add(new FollowerLink { GroupId = r.GroupId, LeaderOrderId = r.LeaderOrderId, Follower = r.Follower });
                changed = true;
                Note("refused", r.Follower, "group " + r.GroupId + " order " + r.LeaderOrderId + ": " + r.Reason);
                if (r.Alert) RaiseOnce(AlertKind.Refused, false, "refused|" + r.GroupId + "|" + r.LeaderOrderId + "|" + r.Follower, r.Follower,
                    "Not copied to " + r.Follower + ": " + r.Reason);
            }
            foreach (var a in plan.Actions)
            {
                if (g.Mode == Mode.Shadow)
                {
                    shadowLog.Add(a);
                    if (a.Kind == ActionKind.Submit)
                    {
                        map.Add(new FollowerLink { GroupId = a.GroupId, LeaderOrderId = a.LeaderOrderId, Follower = a.Follower, Reducing = a.Reducing });
                        changed = true;
                    }
                    Note("shadow", a.Follower, a.ToString());
                    continue;
                }
                switch (a.Kind)
                {
                    case ActionKind.Submit:
                        if (a.Reducing)
                        {
                            // Never let an exit open a position: cap by what the follower really holds.
                            int actual = broker.Position(a.Follower, a.Request.Instrument);
                            int dir = a.Request.Side == Side.Sell ? 1 : -1; // a sell reduces a long
                            int holding = Math.Sign(actual) == dir ? Math.Abs(actual) : 0;
                            if (holding == 0)
                            {
                                map.Add(new FollowerLink { GroupId = a.GroupId, LeaderOrderId = a.LeaderOrderId, Follower = a.Follower, Reducing = true });
                                changed = true;
                                Note("refused", a.Follower, "exit skipped: follower already flat");
                                continue;
                            }
                            if (a.Request.Qty > holding) a.Request.Qty = holding;
                        }
                        var link = new FollowerLink { GroupId = a.GroupId, LeaderOrderId = a.LeaderOrderId, Follower = a.Follower, FollowerOco = a.Request.Oco, Reducing = a.Reducing };
                        map.Add(link); // before Submit: the broker may report fills synchronously
                        inFlight.Add(link);
                        string id;
                        try { id = broker.Submit(a.Request); } finally { inFlight.Remove(link); }
                        map.SetFollowerOrder(link, id);
                        changed = true;
                        Note("submit", a.Follower, a.ToString() + " -> " + id);
                        break;
                    case ActionKind.Change:
                        if (IsWorkingAtBroker(a.FollowerOrderId)) { broker.Change(a.FollowerOrderId, a.NewQty, a.NewLimit, a.NewStop); Note("change", a.Follower, a.ToString()); }
                        break;
                    case ActionKind.Cancel:
                        if (IsWorkingAtBroker(a.FollowerOrderId)) { broker.Cancel(a.FollowerOrderId); Note("cancel", a.Follower, a.FollowerOrderId); }
                        break;
                }
            }
            if (changed) SaveState();
        }

        string InstrumentOf(string groupId, string leaderOrderId)
        {
            OrderInfo o;
            return leaderOrderId != null && orderCache.TryGetValue(leaderOrderId, out o) ? o.Instrument : null;
        }

        bool IsWorkingAtBroker(string orderId)
        {
            OrderInfo o;
            return orderId != null && orderCache.TryGetValue(orderId, out o) && o.IsWorking;
        }

        // ---------------- persistence ----------------

        bool stateUnreadable;
        public bool StateUnreadable { get { return stateUnreadable; } }

        void LoadState()
        {
            string data = null;
            try
            {
                data = store.Load();
                ParseState(data);
            }
            catch (FormatException ex)
            {
                stateUnreadable = true;
                map = new OrderMap();
                Note("state-unreadable", null, ex.Message);
                RaiseOnce(AlertKind.Mismatch, true, "state-unreadable", null, "Copier state unreadable — copier stays off until checked");
            }
        }

        void SaveState()
        {
            if (stateUnreadable) return; // never overwrite evidence of a corrupt file
            store.Save(StateHeader + "\n" + ledger.Serialize() + MapMarker + "\n" + map.Serialize());
        }

        const string StateHeader = "TCSTATE1", MapMarker = "MAP";

        /// <summary>Empty = fresh start. Anything unreadable throws FormatException.</summary>
        void ParseState(string data)
        {
            map = new OrderMap(); ledger = new PositionLedger();
            if (string.IsNullOrEmpty(data)) return;
            if (!data.StartsWith(StateHeader + "\n", StringComparison.Ordinal)) throw new FormatException("copier state has no " + StateHeader + " header");
            int mi = data.IndexOf("\n" + MapMarker + "\n", StringComparison.Ordinal);
            if (mi < 0) throw new FormatException("copier state has no map section");
            string ledgerPart = data.Substring(StateHeader.Length + 1, mi - StateHeader.Length);
            foreach (var line in ledgerPart.Split('\n')) if (line.Length > 0) ledger.LoadLine(line);
            map = OrderMap.Deserialize(data.Substring(mi + MapMarker.Length + 2));
        }

        /// <summary>Stop listening to the broker (shutdown, or replacing the engine).</summary>
        public void Detach()
        {
            broker.OrderUpdated -= OnOrderUpdated;
            broker.Executed -= OnExecuted;
            broker.ConnectionChanged -= OnConnectionChanged;
        }

        // ---------------- log & alerts ----------------

        void Note(string kind, string account, string detail)
        {
            log.Add(new LogEntry { TimeMs = clock.NowMs, Kind = kind, Account = account, Detail = detail });
        }

        /// <summary>Each alert key is raised once, ever (spec §7.7: no repeats).</summary>
        void RaiseOnce(AlertKind kind, bool urgent, string key, string account, string message)
        {
            if (!alertKeys.Add(key)) return;
            Note("alert", account, kind + (urgent ? " (urgent) " : " ") + message);
            alerts.Raise(new Alert { Kind = kind, Urgent = urgent, Key = key, Account = account, Message = message });
        }

        // ---------------- hooks filled in by later parts ----------------

        partial void OnFollowerOrderHook(OrderInfo o, OrderInfo prev);
        partial void OnFollowerFillHook(Execution e, string group);
        partial void OnOwnFillHook(Execution e);
        partial void OnOwnOrderHook(OrderInfo o, OrderInfo prev);
        partial void OnConnectionHook(string account, bool up);
        partial void TickHook();

        void OnFollowerOrder(OrderInfo o, OrderInfo prev) { OnFollowerOrderHook(o, prev); }
        void OnFollowerFill(Execution e, string group) { OnFollowerFillHook(e, group); }
        void OnOwnOrder(OrderInfo o, OrderInfo prev) { OnOwnOrderHook(o, prev); }
        void OnOwnFill(Execution e)
        {
            // Leader back to flat: followers waiting to join become active for the next trade.
            foreach (var g in Config.Groups.Where(x => Acct.Same(x.Leader, e.Account)))
                if (!ledger.OwnInstruments(g.Leader).Any())
                    foreach (var k in pendingJoin.Where(x => x.StartsWith(g.Id + "\u0001", StringComparison.Ordinal)).ToList()) pendingJoin.Remove(k);
            OnOwnFillHook(e);
        }
        void OnConnectionChanged(string account, bool up) { OnConnectionHook(account, up); }

        string ArmBlockReason(GroupConfig g, string follower)
        {
            if (stateUnreadable) return "copier state unreadable";
            if (!broker.IsConnected(follower)) return "not connected";
            return ExtraArmBlockReason(g, follower);
        }
        string ExtraArmBlockReason(GroupConfig g, string follower) { string r = null; ExtraArmCheck(g, follower, ref r); return r; }
        partial void ExtraArmCheck(GroupConfig g, string follower, ref string reason);

        /// <summary>Call regularly (e.g. every 500 ms). Runs time-based checks.</summary>
        public void Tick() { TickHook(); }
    }
}
