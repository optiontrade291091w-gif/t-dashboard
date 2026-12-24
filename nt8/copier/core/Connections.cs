// Trade copier core: dropped connections and the checks before (re-)arming.
// Spec §8 rows 14, 15.
using System;
using System.Linq;

namespace NinjaTrader.NinjaScript.AddOns.Copier
{
    public partial class CopierEngine
    {
        int disconnectSeq;

        partial void OnConnectionHook(string account, bool up)
        {
            Note(up ? "connected" : "disconnected", account, "");
            if (up) return;
            bool isFollower = Config.Groups.Any(g => g.Enabled && CopyPlanner.Member(g, account) != null);
            bool isLeader = Config.Groups.Any(g => g.Enabled && Acct.Same(g.Leader, account));
            if (!isFollower && !isLeader) return;
            bool holding = instrumentsSeen.Any(i => broker.Position(account, i) != 0 || ledger.CopiedTotal(account, i) != 0 || ledger.Own(account, i) != 0);
            if (isFollower) DisarmEverywhere(account, "disconnected");
            RaiseOnce(AlertKind.Disconnected, holding, "disc|" + account + "|" + (++disconnectSeq), account,
                account + " lost its connection" + (isLeader ? " (leader: nothing is copied from it until it is back)" : "") +
                (isFollower ? ". Copying to it is off; re-arm after checking it." : "") + (holding ? " It holds a position." : ""));
        }

        partial void ExtraArmCheck(GroupConfig g, string follower, ref string reason)
        {
            if (reason != null) return;
            // Broker flat but the copier's books say otherwise (closed by hand, events missed): start clean.
            foreach (var i in instrumentsSeen.ToList())
                if (broker.Position(follower, i) == 0 && (ledger.Own(follower, i) != 0 || ledger.CopiedTotal(follower, i) != 0))
                {
                    ledger.ResetAccountInstrument(follower, i);
                    Note("realigned", follower, i + ": broker flat, copier books reset");
                    SaveState();
                }
            foreach (var i in instrumentsSeen)
            {
                int broker_ = broker.Position(follower, i), books = ledger.Own(follower, i) + ledger.CopiedTotal(follower, i);
                if (broker_ != books) { reason = "positions don't match (" + i + ": broker " + broker_ + ", copier " + books + ")"; return; }
                var m = CopyPlanner.Member(g, follower);
                int expected = ledger.Own(g.Leader, i) * (m == null ? 1 : m.Multiplier), copied = ledger.Copied(follower, g.Id, i);
                if (copied != 0 && copied != expected) { reason = "positions don't match (" + i + ": holds " + copied + " from " + g.Leader + ", should be " + expected + ")"; return; }
            }
        }
    }
}
