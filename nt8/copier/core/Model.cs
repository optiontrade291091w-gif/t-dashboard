// Trade copier core: plain data types. Pure C# 7.3, no NinjaTrader types,
// no I/O, no wall clock. See docs/superpowers/specs/2026-12-23-trade-copier-design.md.
using System;

namespace NinjaTrader.NinjaScript.AddOns.Copier
{
    public enum Side { Buy, Sell }
    public enum OrdType { Market, Limit, StopMarket, StopLimit }
    public enum OrdState { Submitted, Working, PartFilled, Filled, Cancelled, Rejected }
    public enum Mode { Off, Shadow, Live }

    public class OrderInfo
    {
        public string Id, Account, Instrument, Name, Oco;
        public Side Side;
        public OrdType Type;
        public int Qty, Filled;
        public double LimitPrice, StopPrice;
        public OrdState State;
        public string RejectReason;

        public bool IsWorking { get { return State == OrdState.Submitted || State == OrdState.Working || State == OrdState.PartFilled; } }
        public bool IsStop { get { return Type == OrdType.StopMarket || Type == OrdType.StopLimit; } }
        public OrderInfo Clone() { return (OrderInfo)MemberwiseClone(); }
    }

    public class OrderRequest
    {
        public string Account, Instrument, Name, Oco;
        public Side Side;
        public OrdType Type;
        public int Qty;
        public double LimitPrice, StopPrice;
        public OrderRequest Clone() { return (OrderRequest)MemberwiseClone(); }
    }

    public class Execution
    {
        public string Account, OrderId, Instrument;
        public Side Side;
        public int Qty;
        public double Price;
        public long TimeMs;
        public int Signed { get { return Side == Side.Buy ? Qty : -Qty; } }
    }

    public enum AlertKind { NoStop, LeftOpen, LeaderLeftOpen, Mismatch, SecondCopier, Refused, Rejected, Disconnected, CloseRound, FlattenFailed }

    public class Alert
    {
        public AlertKind Kind;
        public bool Urgent;
        public string Key, Account, Message;
        public override string ToString() { return Kind + (Urgent ? "!" : "") + " " + Account + ": " + Message; }
    }

    public class LogEntry
    {
        public long TimeMs;
        public string Kind, Account, Detail;
        public override string ToString() { return TimeMs + " " + Kind + " " + Account + " " + Detail; }
    }

    /// <summary>All timing rules in one place (milliseconds). Spec §7.5–7.7, plan Global Constraints.</summary>
    public static class CopierTimings
    {
        public const long LeftOpenGraceMs = 10000;
        public const long ReconcileSettleMs = 3000;
        public const long CommandExpiryMs = 60000;
        public const long FlattenCommandExpiryMs = 15000;
        public const long FlattenVerifyMs = 5000;
        public const long SecondCopierWindowMs = 1000;
        public const long StopRetryDelayMs = 500;
    }

    public static class Acct
    {
        public static readonly StringComparer Cmp = StringComparer.OrdinalIgnoreCase;
        public static bool Same(string a, string b) { return Cmp.Equals(a ?? "", b ?? ""); }
        public static bool IsPA(string a) { return a != null && a.StartsWith("PAAPEX", StringComparison.OrdinalIgnoreCase); }
    }
}
