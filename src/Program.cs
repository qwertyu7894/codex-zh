using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;

[assembly: System.Reflection.AssemblyTitle(CodexZhLauncher.AppInfo.BrandName)]
[assembly: System.Reflection.AssemblyDescription(CodexZhLauncher.AppInfo.BrandTagline)]
[assembly: System.Reflection.AssemblyCompany("Codex Localization Enhancer Community")]
[assembly: System.Reflection.AssemblyProduct(CodexZhLauncher.AppInfo.BrandName)]
[assembly: System.Reflection.AssemblyCopyright("Copyright 2026")]
[assembly: System.Reflection.AssemblyVersion("1.4.9.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.4.9.0")]

namespace CodexZhLauncher
{
    internal static class Program
    {
        private const int AttachParentProcess = -1;
        private const int SwRestore = 9;

        [DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int processId);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr windowHandle);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr windowHandle);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr windowHandle, int command);

        [STAThread]
        private static void Main(string[] args)
        {
            // winexe 的致命伤：启动阶段任何未捕获异常都不会有任何提示 ——
            // 没有控制台输出、没有弹框，进程直接静默消失，
            // 用户看到的就是"双击没反应"。这里兜住所有未处理异常。
            AppDomain.CurrentDomain.UnhandledException +=
                delegate(object sender, UnhandledExceptionEventArgs e)
                {
                    ReportFatal(e.ExceptionObject as Exception, "运行时发生未处理异常");
                };

            try
            {
                RunMain(args);
            }
            catch (Exception ex)
            {
                ReportFatal(ex, "启动失败");
                Environment.ExitCode = 1;
            }
        }

        private static void RunMain(string[] args)
        {
            if (args.Length > 0 && String.Equals(args[0], "--apply-update-windows", StringComparison.Ordinal))
            {
                Environment.ExitCode = UpdateInstaller.ApplyWindowsUpdate(args);
                return;
            }

            if (args.Length > 0)
            {
                AttachConsole(AttachParentProcess);
                // 没有控制台时（被脚本/CI 调起、stdout 是管道）set_OutputEncoding
                // 会抛 IOException "句柄无效"。它原先写在 try 外面，结果整套命令行
                // 模式在那种环境下**什么都没跑就死了** —— 而这正是最需要它出诊断的场合。
                // 设不上编码不影响功能：Output() 会同时把结果写进日志文件。
                try { Console.OutputEncoding = Encoding.UTF8; }
                catch (Exception ex) { AppLog.Write("console.encoding.failed " + ex.Message); }

                try
                {
                    RunCommand(args);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("error: " + ex.Message);
                    AppLog.Write("command.failed " + ex);
                    Environment.ExitCode = 1;
                }
                return;
            }

            // 单实例：双击两次（或用户以为没反应又点一次）时不能开第二个窗口 ——
            // 两个实例同时汉化会互相踩副本目录，磁盘上留下两份各约 2 GB。
            // 先等几秒再判定：自动更新重启时，旧进程可能还没完全退出，
            // 立刻放弃会让新版连窗口都出不来。
            System.Threading.Mutex instanceMutex;
            if (!TryClaimSingleInstance(out instanceMutex))
            {
                // 把已有窗口提到前台后自己退出，用户看到的是"窗口跳出来了"，而不是又一个。
                if (ActivateExistingInstance())
                {
                    AppLog.Write("instance.activated-existing");
                    return;
                }

                // 已有实例在跑但没有可见窗口（最小化、卡在启动阶段……）。
                // 这时不能再开第二个：两个窗口会互相抢 Codex 的单实例锁和副本目录。
                AppLog.Write("instance.exists.no-window");
                MessageBox.Show(
                    AppInfo.BrandName + " 已经在运行了。\n\n如果看不到窗口，请在任务栏里找一下，" +
                    "或到任务管理器里结束已有的 " + AppInfo.BrandName + " 进程后重新打开。",
                    AppInfo.BrandName,
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            System.Windows.Media.RenderOptions.ProcessRenderMode =
                System.Windows.Interop.RenderMode.SoftwareOnly;
            var app = new Application();
            app.ShutdownMode = ShutdownMode.OnMainWindowClose;
            app.DispatcherUnhandledException +=
                delegate(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
                {
                    ReportFatal(e.Exception, "运行时发生未处理异常");
                    e.Handled = true;
                };
            UpdateInstaller.ScheduleCleanup();
            app.Run(new MainWindow());

            // 进程退出时内核会自动释放 Mutex；显式释放只是让同名等待者立刻醒来。
            try { if (instanceMutex != null) instanceMutex.ReleaseMutex(); } catch { }
            try { if (instanceMutex != null) instanceMutex.Dispose(); } catch { }
        }

        /// <summary>
        /// 抢单实例锁。拿到返回 true（调用方负责持有到退出）；
        /// 已有实例在跑返回 false。
        /// </summary>
        private static bool TryClaimSingleInstance(out System.Threading.Mutex mutex)
        {
            mutex = null;
            const string name = "Local\\CodexZh.SingleInstance";
            // 自动更新会把新版 exe 拉起来，此时旧进程正在退出途中。
            // 等它几秒，而不是立刻判"已有实例"。
            const int waitMs = 8000;
            try
            {
                bool createdNew;
                var candidate = new System.Threading.Mutex(false, name, out createdNew);
                bool owned = false;
                try { owned = candidate.WaitOne(waitMs); }
                catch (System.Threading.AbandonedMutexException)
                {
                    // 上一个实例被强杀：锁归我们，它没有窗口可激活，直接接管。
                    owned = true;
                    AppLog.Write("instance.mutex.abandoned");
                }

                if (!owned)
                {
                    try { candidate.Dispose(); } catch { }
                    return false;
                }
                mutex = candidate;
                return true;
            }
            catch (Exception ex)
            {
                // 锁对象建不出来（极少见）时不能把用户挡在门外：按"没有别的实例"处理，
                // 行为与改动前一致，只记日志。
                AppLog.Write("instance.mutex.unavailable " + ex.Message);
                return true;
            }
        }

        /// <summary>
        /// 找到同名实例的主窗口并把它提到前台。找到并激活返回 true。
        /// </summary>
        private static bool ActivateExistingInstance()
        {
            try
            {
                var self = System.Diagnostics.Process.GetCurrentProcess();
                var name = self.ProcessName;
                foreach (var other in System.Diagnostics.Process.GetProcessesByName(name))
                {
                    if (other.Id == self.Id) continue;
                    if (other.MainWindowHandle == IntPtr.Zero) continue;
                    if (IsIconic(other.MainWindowHandle)) ShowWindow(other.MainWindowHandle, SwRestore);
                    SetForegroundWindow(other.MainWindowHandle);
                    try { other.Dispose(); } catch { }
                    return true;
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("instance.activate.error " + ex.Message);
            }
            return false;
        }

        /// <summary>
        /// 把"静默死亡"变成"看得见"：写日志 + 弹框。
        /// 客户端不可能去翻日志文件，但错误框会直接把原因摆在他面前。
        /// </summary>
        private static void ReportFatal(Exception ex, string title)
        {
            var detail = ex == null ? "（无异常详情）" : ex.ToString();
            try { AppLog.Write("fatal [" + title + "] " + detail); }
            catch { }
            try
            {
                MessageBox.Show(
                    title + "\n\n" + detail + "\n\n日志文件：\n" + AppLog.FilePath,
                    AppInfo.BrandName + " 出错了",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch { }
        }

        private static void RunCommand(string[] args)
        {
            var command = args[0].ToLowerInvariant();
            if (command == "--self-test")
            {
                Output(LocalizationScripts.SelfTest());
                Output(InjectionRuntime.SelfTest());
                Output(UpdateChecker.SelfTest());
                Output(UpdateInstaller.SelfTest());
                Output(AppIconRegistration.SelfTest());
                return;
            }

            var install = CodexDiscovery.DetectAsync().GetAwaiter().GetResult();
            if (command == "--diagnostics")
            {
                PrintDiagnostics(install);
                return;
            }

            if (command == "--diagnose-inject")
            {
                // 必须用**原始安装**：注入路线要启动的就是它。
                // DetectAsync 是"副本优先"，在有本地化副本的机器上会指向副本，
                // 而那台机器要诊断的恰恰是原始安装为什么起不来。
                InjectionDiagnostics.Run(
                    SourceInstallOrFallback(install),
                    delegate(string message) { Output(message); });
                return;
            }

            if (command == "--launch-zh" || command == "--launch-en" ||
                command == "--launch-zh-inject-only" || command == "--launch-zh-patch-only")
            {
                var locale = command == "--launch-en" ? "en-US" : "zh-CN";
                Action<string> progress = delegate(string message) { Output(message); };
                LaunchReport report;

                if (command == "--launch-zh-patch-only")
                {
                    // 强制磁盘补丁（跳过注入）—— 用来单独验补丁那条路
                    report = LocalizationRuntime.LaunchAsync(install, locale, progress).GetAwaiter().GetResult();
                    report.Mode = "patch";
                }
                else if (command == "--launch-zh-inject-only")
                {
                    // 强制注入（不回落）—— 用来单独验注入那条路
                    var injectSource = SourceInstallOrFallback(install);
                    report = InjectionRuntime.LaunchAsync(injectSource, locale, progress).GetAwaiter().GetResult();
                }
                else
                {
                    // 默认：注入优先，失败自动回退磁盘补丁
                    var source = SourceInstallOrFallback(install);
                    report = LaunchCoordinator.LaunchAsync(source, locale, progress).GetAwaiter().GetResult();
                }

                Output(report.Message);
                Output(String.Format("mode={0}; pid={1}; renderer_port={2}; inspector_port={3}",
                    report.Mode ?? "-", report.ProcessId, report.RendererPort, report.InspectorPort));
                Output(String.Format("locale={0}; menu={1}", report.LocaleApplied, report.MenuApplied));
                if (!String.IsNullOrWhiteSpace(report.InjectionDetail)) Output("injection=" + report.InjectionDetail);
                if (!String.IsNullOrWhiteSpace(report.FallbackReason)) Output("fallback=" + report.FallbackReason);
                Environment.ExitCode = report.Complete ? 0 : 2;
                return;
            }

            throw new ArgumentException(
                "未知参数。可用参数：--diagnostics、--diagnose-inject（注入起不来时用）、" +
                "--self-test、--launch-zh、--launch-en、" +
                "--launch-zh-inject-only（只验注入）、--launch-zh-patch-only（只验磁盘补丁）");
        }

        /// <summary>
        /// 注入路线要的是"**原始安装**"（跳过本地化副本）—— 副本只是磁盘补丁那一版留下的旧快照。
        /// 解析不到就退回传进来的那个，至少不会因为返回 null 而直接抛异常。
        /// </summary>
        private static CodexInstall SourceInstallOrFallback(CodexInstall fallback)
        {
            try
            {
                var source = CodexDiscovery.DetectSourceInstallAsync().GetAwaiter().GetResult();
                return source ?? fallback;
            }
            catch (Exception ex)
            {
                AppLog.Write("source.detect.failed " + ex.Message);
                return fallback;
            }
        }

        private static void PrintDiagnostics(CodexInstall install)
        {
            Output("Codex Localization Enhancer " + AppInfo.Version);
            Output("os=" + Environment.OSVersion.VersionString);
            Output("64bit=" + Environment.Is64BitOperatingSystem);
            if (install == null)
            {
                Output("codex=not-found");
                Environment.ExitCode = 2;
                return;
            }
            Output("codex=found");
            Output("kind=" + install.Kind);
            Output("version=" + install.Version);
            Output("location=" + install.InstallLocation);
            Output("aumid=" + (install.AppUserModelId ?? "-"));
            Output("running_processes=" + CodexDiscovery.CountRunningCodexProcesses(install));
            Output("log=" + AppLog.FilePath);
        }

        private static void Output(string value)
        {
            Console.WriteLine(value);
            AppLog.Write("cli " + value);
        }
    }
}
