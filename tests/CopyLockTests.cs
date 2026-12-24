using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace CodexZhLauncher
{
    /// <summary>
    /// 副本互斥锁的行为测试。
    ///
    /// 要证明的是：两个实例不会同时进到"改副本目录"那段代码里。
    /// 真正的并发交错（各自启用临时目录、回滚失败）没法在单进程里复现，
    /// 这里用"第二个持锁者必须等第一个放锁"来验证互斥本身成立。
    /// </summary>
    internal static class CopyLockTests
    {
        private static int assertions;

        public static int Run()
        {
            var work = Path.Combine(Path.GetTempPath(), "codexzh-copylock-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try
            {
                var rootA = Path.Combine(work, "root-a");
                var rootB = Path.Combine(work, "root-b");
                Directory.CreateDirectory(rootA);
                Directory.CreateDirectory(rootB);

                // ---- 锁名按路径区分，且大小写/写法不同也指向同一把锁 ----
                Assert(CopyLock.NameFor(rootA) != CopyLock.NameFor(rootB),
                    "different roots use different locks");
                Assert(CopyLock.NameFor(rootA) == CopyLock.NameFor(rootA),
                    "same root yields a stable lock name");
                Assert(CopyLock.NameFor(rootA.ToUpperInvariant()) == CopyLock.NameFor(rootA),
                    "lock name ignores path casing");
                Assert(CopyLock.NameFor(rootA + Path.DirectorySeparatorChar) == CopyLock.NameFor(rootA),
                    "trailing separator does not change the lock");
                Assert(CopyLock.NameFor(rootA).StartsWith("Local\\CodexZh.Copy.", StringComparison.Ordinal),
                    "lock lives in the per-session namespace");
                Assert(CopyLock.NameFor(null) == CopyLock.NameFor(""),
                    "null and empty resolve to the same lock");

                // ---- 同一把锁：第二个必须等 ----
                int concurrent = 0;
                int maxConcurrent = 0;
                var entered = new ManualResetEventSlim(false);
                var release = new ManualResetEventSlim(false);
                var first = Task.Run(delegate
                {
                    using (CopyLock.Acquire(rootA, null))
                    {
                        Interlocked.Increment(ref concurrent);
                        UpdateMax(ref maxConcurrent, concurrent);
                        entered.Set();
                        release.Wait(10000);
                        Interlocked.Decrement(ref concurrent);
                    }
                });

                Assert(entered.Wait(10000), "first holder entered the lock");

                var second = Task.Run(delegate
                {
                    using (CopyLock.Acquire(rootA, null))
                    {
                        Interlocked.Increment(ref concurrent);
                        UpdateMax(ref maxConcurrent, concurrent);
                        Interlocked.Decrement(ref concurrent);
                    }
                });

                // 第一个还持锁时，第二个必须进不来。
                Assert(!second.Wait(500), "second holder is blocked while the first holds the lock");
                release.Set();
                Assert(first.Wait(10000), "first holder released");
                Assert(second.Wait(10000), "second holder proceeds after release");
                Assert(maxConcurrent == 1, "never two holders at once (observed " + maxConcurrent + ")");

                // ---- 放锁后可以立刻再拿 ----
                using (CopyLock.Acquire(rootA, null)) { }
                using (CopyLock.Acquire(rootA, null)) { }
                Assert(true, "lock is reusable after release");

                // ---- 不同副本根目录互不阻塞 ----
                using (var holdA = CopyLock.Acquire(rootA, null))
                {
                    var other = Task.Run(delegate
                    {
                        using (CopyLock.Acquire(rootB, null)) { }
                        return true;
                    });
                    Assert(other.Wait(10000), "a different root is not blocked");
                }

                // ---- 等待时给出提示，而不是静默卡住 ----
                var messages = new System.Collections.Generic.List<string>();
                var holder = Task.Run(delegate
                {
                    using (CopyLock.Acquire(rootA, null))
                    {
                        Thread.Sleep(1500);
                    }
                });
                Thread.Sleep(200);
                using (CopyLock.Acquire(rootA, delegate(string m) { lock (messages) messages.Add(m); }))
                {
                }
                holder.Wait(10000);
                lock (messages)
                {
                    Assert(messages.Count == 1, "waiting reports progress once (got " + messages.Count + ")");
                    Assert(messages[0].Contains("另一个工具实例"), "wait message names the other instance");
                }

                Console.WriteLine("copy-lock tests passed: " + assertions + " assertions");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("copy-lock test failed: " + ex.Message);
                return 1;
            }
            finally
            {
                try { if (Directory.Exists(work)) Directory.Delete(work, true); }
                catch { }
            }
        }

        private static void UpdateMax(ref int max, int value)
        {
            int current;
            do
            {
                current = Volatile.Read(ref max);
                if (value <= current) return;
            }
            while (Interlocked.CompareExchange(ref max, value, current) != current);
        }

        private static void Assert(bool condition, string message)
        {
            assertions++;
            if (!condition) throw new InvalidOperationException("copy lock test failed: " + message);
        }
    }
}
