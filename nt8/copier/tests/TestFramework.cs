using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace NinjaTrader.NinjaScript.AddOns.Copier.Tests
{
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class TestAttribute : Attribute { }

    public sealed class AssertFailed : Exception { public AssertFailed(string m) : base(m) { } }

    public static class Assert
    {
        public static void Equal<T>(T expected, T actual, string msg = null)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
                throw new AssertFailed((msg != null ? msg + ": " : "") + "expected <" + expected + "> but was <" + actual + ">");
        }
        public static void True(bool c, string msg = null) { if (!c) throw new AssertFailed(msg ?? "expected true"); }
        public static void False(bool c, string msg = null) { if (c) throw new AssertFailed(msg ?? "expected false"); }
        public static void Contains(string needle, string hay)
        {
            if (hay == null || needle == null || hay.IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0)
                throw new AssertFailed("expected <" + hay + "> to contain <" + needle + ">");
        }
        public static TEx Throws<TEx>(Action a) where TEx : Exception
        {
            try { a(); }
            catch (TEx e) { return e; }
            catch (Exception e) { throw new AssertFailed("expected " + typeof(TEx).Name + " but got " + e.GetType().Name + ": " + e.Message); }
            throw new AssertFailed("expected " + typeof(TEx).Name + " but nothing was thrown");
        }
    }

    public static class TestRunner
    {
        public static int Main(string[] args)
        {
            string filter = args.Length > 0 ? args[0] : null;
            var tests = Assembly.GetExecutingAssembly().GetTypes()
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
                    .Where(m => m.GetCustomAttributes(typeof(TestAttribute), false).Length > 0)
                    .Select(m => new { Type = t, Method = m, Name = t.Name + "." + m.Name }))
                .Where(x => filter == null || x.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(x => x.Name, StringComparer.Ordinal)
                .ToList();
            int passed = 0, failed = 0;
            foreach (var t in tests)
            {
                try
                {
                    object inst = t.Method.IsStatic ? null : Activator.CreateInstance(t.Type);
                    t.Method.Invoke(inst, null);
                    passed++;
                    Console.WriteLine("PASS " + t.Name);
                }
                catch (TargetInvocationException e)
                {
                    failed++;
                    var inner = e.InnerException ?? e;
                    Console.WriteLine("FAIL " + t.Name + ": " + inner.Message);
                    if (!(inner is AssertFailed)) Console.WriteLine(inner.StackTrace);
                }
            }
            Console.WriteLine(passed + " passed, " + failed + " failed");
            return (failed > 0 || passed == 0) ? 1 : 0;
        }
    }
}
