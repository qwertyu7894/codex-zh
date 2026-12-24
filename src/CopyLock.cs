using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace CodexZhLauncher
{
    /// <summary>
    /// 本地化副本的跨进程互斥锁。
    ///
    /// 为什么需要：复制 → 挪走旧副本 → 启用新副本 → 删旧副本 这一串不是原子的。
    /// 两个进程同时做（双击开了两个工具窗口、或者窗口开着又跑了 --launch-zh），
    /// 会互相踩：
    ///   · 后一个进程发现 <c>app</c> 不存在（前一个刚把它挪成 app.old-*），跳过"挪旧"；
    ///   · 两个进程各自启用自己的临时目录，后一个失败；
    ///   · 失败的那个想回滚也回滚不了（app 已被对方占用），
    ///     磁盘上就留下 <c>app</c> + <c>app.old-*</c> 两份各约 2 GB。
    /// 更糟的是清理逻辑本身也会误删对方正在用的临时目录。
    ///
    /// 所以整段流程必须在同一把锁里跑。锁按目标副本路径取名，
    /// 不同副本根目录（例如测试用的临时目录）互不干扰。
    ///
    /// 等待是安全的：后一个进程拿到锁时会重新判断"要不要复制"，
    /// 那时 state.json 已经被前一个进程更新过，通常直接跳过复制。
    /// </summary>
    internal sealed class CopyLock : IDisposable
    {
        /// <summary>等另一个实例做完的上限。复制 2 GB 加替换，正常远小于这个值。</summary>
        private const int WaitTimeoutMs = 10 * 60 * 1000;

        private readonly System.Threading.Mutex mutex;
        private readonly bool owned;
        private readonly bool usable;

        private CopyLock(System.Threading.Mutex mutex, bool owned, bool usable)
        {
            this.mutex = mutex;
            this.owned = owned;
            this.usable = usable;
        }

        /// <summary>
        /// 锁名：Local\ 命名空间（同一登录会话内互斥，不需要额外权限），
        /// 后面跟目标路径的 SHA-256 前 16 字节。路径本身可能含空格和中文，
        /// 不能直接拼进内核对象名。
        /// </summary>
        public static string NameFor(string targetApp)
        {
            var full = targetApp ?? "";
            try { full = Path.GetFullPath(full); }
            catch { /* 路径不合法时按原样参与哈希即可 */ }

            // GetFullPath 不会去掉末尾分隔符，而 DefaultRootDir() 拼出来的路径没有它、
            // 调用方传进来的可能带 —— 不归一化的话，同一个副本目录会算出两把不同的锁，
            // 互斥就漏了。盘符根（"C:\"）和 UNC 根要保留原样。
            var trimmed = full.TrimEnd('\\', '/');
            if (trimmed.Length == 0 || trimmed.EndsWith(":", StringComparison.Ordinal))
                trimmed = full;
            full = trimmed.ToLowerInvariant();

            byte[] hash;
            using (var algorithm = SHA256.Create())
                hash = algorithm.ComputeHash(Encoding.UTF8.GetBytes(full));

            var name = new StringBuilder("Local\\CodexZh.Copy.");
            for (int i = 0; i < 16; i++)
                name.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
            return name.ToString();
        }

        /// <summary>
        /// 拿锁。拿不到就等另一个实例做完；等太久说明对方卡住了，
        /// 宁可报"稍后再试"，也不要两个进程同时动副本目录。
        /// </summary>
        public static CopyLock Acquire(string targetApp, Action<string> progress)
        {
            var name = NameFor(targetApp);
            System.Threading.Mutex mutex;
            try
            {
                bool createdNew;
                mutex = new System.Threading.Mutex(false, name, out createdNew);
            }
            catch (Exception ex)
            {
                // 锁对象建不出来（极少见）时不能把用户挡在门外：退回"不加锁"，
                // 行为与改动前一致，只记日志。
                AppLog.Write("copy.lock.unavailable " + name + " " + ex.Message);
                return new CopyLock(null, false, false);
            }

            bool owned = false;
            try
            {
                try { owned = mutex.WaitOne(0); }
                catch (System.Threading.AbandonedMutexException)
                {
                    // 持有者进程崩了。锁已经归我们，副本目录可能停在中间状态，
                    // 随后的清理逻辑会处理残骸。
                    owned = true;
                    AppLog.Write("copy.lock.abandoned " + name);
                }

                if (!owned)
                {
                    Report(progress, "[信息] 另一个工具实例正在处理本地化副本，等待它完成…");
                    AppLog.Write("copy.lock.wait " + name);
                    try { owned = mutex.WaitOne(WaitTimeoutMs); }
                    catch (System.Threading.AbandonedMutexException)
                    {
                        owned = true;
                        AppLog.Write("copy.lock.abandoned " + name);
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("copy.lock.failed " + name + " " + ex.Message);
                try { mutex.Dispose(); } catch { }
                return new CopyLock(null, false, false);
            }

            if (!owned)
            {
                try { mutex.Dispose(); } catch { }
                throw new SourceInstallException(Diagnostics.CopyBusy(name));
            }
            return new CopyLock(mutex, true, true);
        }

        public void Dispose()
        {
            if (!usable || mutex == null) return;
            if (owned)
            {
                try { mutex.ReleaseMutex(); }
                catch (Exception ex) { AppLog.Write("copy.lock.release.failed " + ex.Message); }
            }
            try { mutex.Dispose(); } catch { }
        }

        private static void Report(Action<string> progress, string message)
        {
            if (progress != null) progress(message);
        }
    }
}
