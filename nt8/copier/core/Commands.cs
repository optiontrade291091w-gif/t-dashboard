// Trade copier core: commands from the dashboard (arm/disarm, flatten buttons).
// Stale commands are refused: 60 s, or 15 s for any flatten — a late flatten
// could close a trade opened since (spec §7.5).
using System;
using System.Collections.Generic;
using System.Linq;

namespace NinjaTrader.NinjaScript.AddOns.Copier
{
    public enum CommandKind { ArmGroup, DisarmGroup, DisarmAll, ArmFollower, DisarmFollower, Flatten, FlattenAll, FlattenPA }

    public class Command
    {
        public string Id;
        public CommandKind Kind;
        public string GroupId, Account;
        public long CreatedMs;
    }

    public class CommandResult
    {
        public string Id;
        public bool Applied;
        public string Reason;
        public override string ToString() { return Id + (Applied ? " applied" : " refused: " + Reason); }
    }

    public enum FlattenStatus { None, Pending, Flat, NotFlat }

    public partial class CopierEngine
    {
        readonly HashSet<string> appliedCommands = new HashSet<string>(StringComparer.Ordinal);
        readonly Dictionary<string, FlattenStatus> flattenState = new Dictionary<string, FlattenStatus>(Acct.Cmp);
        readonly Dictionary<string, long> flattenAt = new Dictionary<string, long>(Acct.Cmp);
        int flattenSeq;

        static bool IsFlatten(CommandKind k) { return k == CommandKind.Flatten || k == CommandKind.FlattenAll || k == CommandKind.FlattenPA; }

        /// <summary>A Flatten button closes that account only: its closing orders are never copied.</summary>
        bool IsBeingFlattened(string account) { return FlattenState(account) == FlattenStatus.Pending; }

        public FlattenStatus FlattenState(string account) { FlattenStatus s; return flattenState.TryGetValue(account ?? "", out s) ? s : FlattenStatus.None; }

        public CommandResult Execute(Command c)
        {
            var r = new CommandResult { Id = c.Id };
            long age = clock.NowMs - c.CreatedMs;
            long limit = IsFlatten(c.Kind) ? CopierTimings.FlattenCommandExpiryMs : CopierTimings.CommandExpiryMs;
            if (c.Id == null) return Refuse(r, c, "missing id");
            if (appliedCommands.Contains(c.Id)) return Refuse(r, c, "already applied");
            if (age > limit) return Refuse(r, c, "expired");

            bool needsGroup = c.Kind == CommandKind.ArmGroup || c.Kind == CommandKind.DisarmGroup || c.Kind == CommandKind.ArmFollower || c.Kind == CommandKind.DisarmFollower;
            bool needsAccount = c.Kind == CommandKind.ArmFollower || c.Kind == CommandKind.DisarmFollower || c.Kind == CommandKind.Flatten;
            GroupConfig g = needsGroup ? Group(c.GroupId) : null;
            if (needsAccount && (c.Account == null || !broker.Accounts.Any(a => Acct.Same(a, c.Account)))) return Refuse(r, c, "unknown account");
            if (needsGroup && g == null) return Refuse(r, c, "unknown group");
            if ((c.Kind == CommandKind.ArmFollower || c.Kind == CommandKind.DisarmFollower) && CopyPlanner.Member(g, c.Account) == null) return Refuse(r, c, "unknown account");

            appliedCommands.Add(c.Id);
            switch (c.Kind)
            {
                case CommandKind.ArmGroup:
                    if (!g.Enabled) { appliedCommands.Remove(c.Id); return Refuse(r, c, "group is off"); }
                    ArmGroup(g.Id); break;
                case CommandKind.DisarmGroup: DisarmGroup(g.Id); break;
                case CommandKind.DisarmAll: DisarmAll(); break;
                case CommandKind.ArmFollower:
                    string why = ArmOne(g, c.Account);
                    if (why != null) { appliedCommands.Remove(c.Id); return Refuse(r, c, why); }
                    break;
                case CommandKind.DisarmFollower: DisarmFollower(g.Id, c.Account, "dashboard"); break;
                case CommandKind.Flatten: FlattenAccount(c.Account); break;
                case CommandKind.FlattenAll:
                    DisarmAll();
                    foreach (var a in GroupAccounts().Where(a => !Config.SkipFlattenAll.Contains(a)).ToList()) FlattenAccount(a);
                    break;
                case CommandKind.FlattenPA:
                    foreach (var a in broker.Accounts.Where(a => Acct.IsPA(a) && !Config.SkipFlattenAll.Contains(a)).ToList()) FlattenAccount(a);
                    break;
            }
            r.Applied = true;
            Note("command", c.Account, c.Kind + " " + (c.GroupId ?? "") + " applied");
            return r;
        }

        CommandResult Refuse(CommandResult r, Command c, string reason)
        {
            r.Applied = false; r.Reason = reason;
            Note("command-refused", c.Account, c.Kind + " " + (c.GroupId ?? "") + ": " + reason);
            return r;
        }

        /// <summary>Every leader and follower of every enabled group.</summary>
        IEnumerable<string> GroupAccounts()
        {
            var set = new HashSet<string>(Acct.Cmp);
            foreach (var g in Config.Groups.Where(x => x.Enabled))
            {
                set.Add(g.Leader);
                foreach (var f in g.Followers) set.Add(f.Account);
            }
            return set;
        }

        void FlattenAccount(string account)
        {
            DisarmEverywhere(account, "flattened");
            flattenState[account] = FlattenStatus.Pending; // before Flatten: its events can arrive synchronously
            flattenAt[account] = clock.NowMs;
            broker.Flatten(account);
            Note("flatten", account, "sent");
        }

        bool AllFlat(string account)
        {
            // Ask the broker for every position, not just instruments the copier has seen.
            if (broker.Instruments(account).Any(i => broker.Position(account, i) != 0)) return false;
            foreach (var i in instrumentsSeen) if (broker.Position(account, i) != 0) return false;
            return !broker.Orders(account).Any(o => o.IsWorking);
        }

        partial void ExtraTickHook()
        {
            foreach (var kv in flattenState.Where(x => x.Value == FlattenStatus.Pending).ToList())
            {
                if (clock.NowMs - flattenAt[kv.Key] < CopierTimings.FlattenVerifyMs) continue;
                if (AllFlat(kv.Key)) { flattenState[kv.Key] = FlattenStatus.Flat; Note("flatten", kv.Key, "verified flat"); }
                else
                {
                    flattenState[kv.Key] = FlattenStatus.NotFlat;
                    RaiseOnce(AlertKind.FlattenFailed, true, "flattenfailed|" + kv.Key + "|" + (++flattenSeq), kv.Key,
                        kv.Key + " is NOT flat 5 s after Flatten — check NinjaTrader now.");
                }
            }
        }
    }
}
