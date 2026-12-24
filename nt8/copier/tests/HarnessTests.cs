using System;

namespace NinjaTrader.NinjaScript.AddOns.Copier.Tests
{
    public class HarnessTests
    {
        [Test] public void Passes() { Assert.True(true); }
        [Test] public void ThrowsCatches() { Assert.Throws<InvalidOperationException>(() => { throw new InvalidOperationException(); }); }
    }
}
