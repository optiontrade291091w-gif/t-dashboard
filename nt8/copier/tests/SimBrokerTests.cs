using System.Collections.Generic;
using System.Linq;
using NinjaTrader.NinjaScript.AddOns.Copier.Sim;

namespace NinjaTrader.NinjaScript.AddOns.Copier.Tests
{
    public class SimBrokerTests
    {
        SimClock clock = new SimClock();
        SimBroker B(params string[] a) { var b = new SimBroker(clock, a); b.SetPrice("ES", 100); return b; }
        static OrderRequest R(string acct, Side s, int q, OrdType t = OrdType.Market, double lim = 0, double stp = 0, string oco = null)
        { return new OrderRequest { Account = acct, Instrument = "ES", Side = s, Qty = q, Type = t, LimitPrice = lim, StopPrice = stp, Oco = oco, Name = "x" }; }

        [Test] public void Market_FillsAtPrice()
        {
            var b = B("A"); var ex = new List<Execution>(); b.Executed += ex.Add;
            string id = b.Submit(R("A", Side.Buy, 2));
            Assert.Equal(2, b.Position("A", "ES"));
            Assert.Equal(100.0, ex.Single().Price); Assert.Equal(id, ex[0].OrderId);
            Assert.Equal(OrdState.Filled, b.Orders("A").Single().State);
        }
        [Test] public void Limit_FillsWhenCrossed()
        {
            var b = B("A"); b.Submit(R("A", Side.Buy, 1, OrdType.Limit, lim: 99));
            Assert.Equal(0, b.Position("A", "ES"));
            b.SetPrice("ES", 99.5); Assert.Equal(0, b.Position("A", "ES"));
            b.SetPrice("ES", 99); Assert.Equal(1, b.Position("A", "ES"));
        }
        [Test] public void Stop_FillsWhenCrossed()
        {
            var b = B("A"); b.Submit(R("A", Side.Sell, 1, OrdType.StopMarket, stp: 98));
            b.SetPrice("ES", 98.5); Assert.Equal(0, b.Position("A", "ES"));
            b.SetPrice("ES", 97); Assert.Equal(-1, b.Position("A", "ES"));
        }
        [Test] public void Stop_WrongSideOfMarket_Rejected()
        {
            var b = B("A"); var ups = new List<OrderInfo>(); b.OrderUpdated += ups.Add;
            b.Submit(R("A", Side.Sell, 1, OrdType.StopMarket, stp: 101));
            Assert.Equal(OrdState.Rejected, ups.Last().State);
            Assert.Contains("wrong side", ups.Last().RejectReason);
        }
        [Test] public void Oco_FillCancelsSibling()
        {
            var b = B("A"); b.Submit(R("A", Side.Buy, 1));
            b.Submit(R("A", Side.Sell, 1, OrdType.Limit, lim: 102, oco: "X"));
            b.Submit(R("A", Side.Sell, 1, OrdType.StopMarket, stp: 98, oco: "X"));
            b.SetPrice("ES", 102);
            Assert.Equal(0, b.Position("A", "ES"));
            Assert.Equal(0, b.Orders("A").Count(o => o.IsWorking));
            Assert.Equal(OrdState.Cancelled, b.Orders("A").Single(o => o.Type == OrdType.StopMarket).State);
        }
        [Test] public void PartialFill_UpdatesFilledAndPosition()
        {
            var b = B("A"); string id = b.Submit(R("A", Side.Buy, 3, OrdType.Limit, lim: 90));
            b.PartialFill(id, 1);
            var o = b.Orders("A").Single();
            Assert.Equal(OrdState.PartFilled, o.State); Assert.Equal(1, o.Filled); Assert.Equal(1, b.Position("A", "ES"));
        }
        [Test] public void RejectNext_RaisesRejected()
        {
            var b = B("A"); var ups = new List<OrderInfo>(); b.OrderUpdated += ups.Add;
            b.RejectNext("A", "margin");
            b.Submit(R("A", Side.Buy, 1));
            Assert.Equal(OrdState.Rejected, ups.Last().State); Assert.Equal("margin", ups.Last().RejectReason);
            Assert.Equal(0, b.Position("A", "ES"));
            b.Submit(R("A", Side.Buy, 1)); Assert.Equal(1, b.Position("A", "ES"));
        }
        [Test] public void Disconnect_RaisesEventAndRejectsSubmits()
        {
            var b = B("A"); var cc = new List<bool>(); b.ConnectionChanged += (a, up) => cc.Add(up);
            b.Disconnect("A");
            Assert.False(b.IsConnected("A"));
            b.Submit(R("A", Side.Buy, 1)); Assert.Equal(0, b.Position("A", "ES"));
            b.Reconnect("A");
            Assert.Equal("False,True", string.Join(",", cc));
        }
        [Test] public void Disconnected_EventsQueuedUntilReconnect()
        {
            var b = B("A"); b.Submit(R("A", Side.Sell, 1, OrdType.StopMarket, stp: 98));
            var ex = new List<Execution>(); b.Executed += ex.Add;
            b.Disconnect("A"); b.SetPrice("ES", 97);
            Assert.Equal(-1, b.Position("A", "ES")); Assert.Equal(0, ex.Count);
            b.Reconnect("A"); Assert.Equal(1, ex.Count);
        }
        [Test] public void RateLimit_RejectsExcess()
        {
            var b = B("A"); b.RateLimitPerSecond = 2; var ups = new List<OrderInfo>(); b.OrderUpdated += ups.Add;
            b.Submit(R("A", Side.Buy, 1)); b.Submit(R("A", Side.Buy, 1)); b.Submit(R("A", Side.Buy, 1));
            Assert.Equal(2, b.Position("A", "ES")); Assert.Equal("rate limit", ups.Last().RejectReason);
            clock.Advance(1000); b.Submit(R("A", Side.Buy, 1)); Assert.Equal(3, b.Position("A", "ES"));
        }
        [Test] public void Flatten_CancelsAndCloses()
        {
            var b = B("A"); b.Submit(R("A", Side.Buy, 2)); b.Submit(R("A", Side.Sell, 2, OrdType.StopMarket, stp: 90));
            b.Flatten("A");
            Assert.Equal(0, b.Position("A", "ES")); Assert.Equal(0, b.Orders("A").Count(o => o.IsWorking));
        }
        [Test] public void Replay_ReRaisesEvents()
        {
            var b = B("A"); b.Submit(R("A", Side.Buy, 1)); b.Submit(R("A", Side.Sell, 1, OrdType.Limit, lim: 110));
            var ups = new List<OrderInfo>(); b.OrderUpdated += ups.Add;
            b.ReplayOrderEvents("A");
            Assert.Equal(2, ups.Count); Assert.Equal(1, b.Position("A", "ES"));
        }
        [Test] public void EventOrder_UpdateBeforeExecution()
        {
            var b = B("A"); var seq = new List<string>();
            b.OrderUpdated += o => seq.Add("U:" + o.State); b.Executed += e => seq.Add("E");
            b.Submit(R("A", Side.Buy, 1));
            Assert.Equal("U:Working,U:Filled,E", string.Join(",", seq));
        }
        [Test] public void Change_And_Cancel()
        {
            var b = B("A"); string id = b.Submit(R("A", Side.Buy, 1, OrdType.Limit, lim: 90));
            b.Change(id, 2, 91, 0);
            var o = b.Orders("A").Single(); Assert.Equal(2, o.Qty); Assert.Equal(91.0, o.LimitPrice);
            b.Cancel(id); Assert.Equal(OrdState.Cancelled, b.Orders("A").Single().State);
        }
        [Test] public void Ids_Deterministic()
        {
            var b = B("A", "B");
            Assert.Equal("A-1", b.Submit(R("A", Side.Buy, 1))); Assert.Equal("B-2", b.Submit(R("B", Side.Buy, 1)));
        }
    }
}
