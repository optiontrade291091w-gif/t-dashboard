using System;
using System.Linq;

namespace NinjaTrader.NinjaScript.AddOns.Copier.Tests
{
    public class OrderMapTests
    {
        static FollowerLink L(string g, string lo, string f, string fo, string oco = null)
        { return new FollowerLink { GroupId = g, LeaderOrderId = lo, Follower = f, FollowerOrderId = fo, FollowerOco = oco }; }

        [Test] public void Tag_RoundTrips()
        {
            string g, l;
            Assert.True(ChainGuard.TryParse(ChainGuard.Tag("g1", "L7"), out g, out l));
            Assert.Equal("g1", g); Assert.Equal("L7", l);
            Assert.True(ChainGuard.IsCopierName("TC|g1|L7"));
            Assert.False(ChainGuard.IsCopierName("Entry"));
            Assert.False(ChainGuard.IsCopierName(null));
        }
        [Test] public void Tag_LeaderIdContainingPipe()
        {
            string g, l;
            Assert.True(ChainGuard.TryParse(ChainGuard.Tag("g1", "a|b"), out g, out l));
            Assert.Equal("g1", g); Assert.Equal("a|b", l);
        }
        [Test] public void Seen_AfterAdd()
        {
            var m = new OrderMap();
            m.Add(L("g1", "L1", "B", "B-1"));
            Assert.True(m.Seen("g1", "L1", "B"));
            Assert.False(m.Seen("g1", "L1", "C"));
            Assert.False(m.Seen("g2", "L1", "B"));
            Assert.True(m.Seen("g1", "L1", "b"), "account ids are case-insensitive");
        }
        [Test] public void IsCopierOrder()
        {
            var m = new OrderMap();
            m.Add(L("g1", "L1", "B", "B-1"));
            Assert.True(m.IsCopierOrder("B-1"));
            Assert.False(m.IsCopierOrder("B-2"));
            Assert.Equal("L1", m.ByFollowerOrder("B-1").LeaderOrderId);
            Assert.Equal(1, m.ByLeader("g1", "L1").Count);
        }
        [Test] public void FreshOco_StablePerTriple_DistinctAcrossFollowers()
        {
            var m = new OrderMap();
            string b1 = m.FreshOco("B", "g1", "X"), b2 = m.FreshOco("B", "g1", "X"), c1 = m.FreshOco("C", "g1", "X"), b3 = m.FreshOco("B", "g2", "X");
            Assert.Equal(b1, b2);
            Assert.True(b1 != c1 && b1 != "X" && c1 != "X" && b3 != b1);
            Assert.Equal(null, m.FreshOco("B", "g1", null));
            Assert.Equal(null, m.FreshOco("B", "g1", ""));
        }
        [Test] public void Serialize_RoundTrip()
        {
            var m = new OrderMap();
            m.Add(L("g|1", "L,1", "B\\x", "B-1", "oco|1"));
            m.Add(L("g1", "L2", "C", "C-9"));
            m.Add(L("g1", "L2", "Dé", null));
            string o1 = m.FreshOco("B", "g1", "X|y");
            var r = OrderMap.Deserialize(m.Serialize());
            Assert.Equal(m.Serialize(), r.Serialize());
            Assert.True(r.Seen("g|1", "L,1", "B\\x"));
            Assert.Equal("oco|1", r.ByFollowerOrder("B-1").FollowerOco);
            Assert.True(r.Seen("g1", "L2", "Dé"));
            Assert.Equal(o1, r.FreshOco("B", "g1", "X|y"));
            Assert.True(r.FreshOco("C", "g1", "Z") != o1, "counter must survive the round trip");
        }
        [Test] public void Deserialize_Garbage_Throws() { Assert.Throws<FormatException>(() => OrderMap.Deserialize("not a map")); }
        [Test] public void Deserialize_TruncatedLine_Throws() { Assert.Throws<FormatException>(() => OrderMap.Deserialize("TCMAP1\nL|g1|L1")); }
        [Test] public void Deserialize_EmptyString_EmptyMap()
        {
            Assert.Equal(0, OrderMap.Deserialize("").Count);
            Assert.Equal(0, OrderMap.Deserialize(null).Count);
        }
    }
}
