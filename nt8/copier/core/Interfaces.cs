// Trade copier core: the only ways the core talks to the outside world.
using System;
using System.Collections.Generic;

namespace NinjaTrader.NinjaScript.AddOns.Copier
{
    public interface IClock { long NowMs { get; } }

    public interface IAlertSink { void Raise(Alert a); }

    public interface ICopierStore { string Load(); void Save(string data); }

    public interface IBroker
    {
        IEnumerable<string> Accounts { get; }
        bool IsConnected(string account);
        /// <summary>Returns the new order's id. The order's events arrive through OrderUpdated/Executed.</summary>
        string Submit(OrderRequest r);
        void Change(string orderId, int qty, double limit, double stop);
        void Cancel(string orderId);
        void Flatten(string account);
        int Position(string account, string instrument);
        IEnumerable<OrderInfo> Orders(string account);
        /// <summary>Instruments in which this account has a non-zero position (NT8: Account.Positions).</summary>
        IEnumerable<string> Instruments(string account);
        event Action<OrderInfo> OrderUpdated;
        event Action<Execution> Executed;
        event Action<string, bool> ConnectionChanged;
    }
}
