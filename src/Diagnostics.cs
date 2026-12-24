using System;
using System.Collections.Generic;
using System.IO;

namespace CodexZhLauncher
{
    /// <summary>
    /// 一条给用户看的诊断：**发生了什么、为什么、该做什么**。
    ///
    /// 为什么要有这个类：客户机出问题时，界面上只显示一句
    /// "复制后的副本不完整（缺少 snapshot_blob.bin），已中止；请检查磁盘空间或杀软隔离。"
    /// —— 这句话把 90% 的人引向错误方向（去清磁盘、去关杀软），而真实原因是
    /// **Codex 安装本身已经损坏**。用户按错误提示折腾几小时后放弃。
    ///
    /// 所以每条诊断必须同时给出：
    ///   Title    —— 一句话说清是什么问题（界面上作为主标题）
    ///   Cause    —— 为什么会这样（界面上作为副标题，可折叠）
    ///   Actions  —— 按顺序该做什么（编号步骤，直接可执行）
    ///   Detail   —— 原始技术信息（日志里留档，界面上放"详情"里）
    ///
    /// 所有文案都写给**非技术用户**看：不出现 HRESULT、SxS、ACL 这类词，
    /// 需要时放在 Detail 里。
    /// </summary>
    internal sealed class Diagnostic
    {
        /// <summary>问题代号。日志里用它做聚合统计，稳定不变。</summary>
        public string Code;

        /// <summary>一句话结论，界面上当主标题。不超过 30 字。</summary>
        public string Title;

        /// <summary>为什么会出现这个问题，给用户建立正确认知。</summary>
        public string Cause;

        /// <summary>按顺序要做的事。每一条都是一个可执行动作，不写"请联系管理员"这种废话。</summary>
        public List<string> Actions = new List<string>();

        /// <summary>原始错误信息，给日志和"复制详情"用。</summary>
        public string Detail;

        /// <summary>是不是"用户自己能修"的问题。false 表示需要重装软件或换机器。</summary>
        public bool UserFixable = true;

        public Diagnostic(string code, string title, string cause)
        {
            Code = code;
            Title = title;
            Cause = cause;
        }

        public Diagnostic WithAction(string action)
        {
            if (!String.IsNullOrWhiteSpace(action)) Actions.Add(action);
            return this;
        }

        public Diagnostic WithDetail(string detail)
        {
            Detail = detail;
            return this;
        }

        public Diagnostic NotUserFixable()
        {
            UserFixable = false;
            return this;
        }

        /// <summary>
        /// 界面日志区用的多行文本：结论 + 原因 + 编号步骤。
        /// 顺序刻意是"结论在前"—— 用户滚动日志时第一眼看到的是"该做什么"，
        /// 而不是技术细节。
        /// </summary>
        public string ToDisplayText()
        {
            var sb = new System.Text.StringBuilder();
            sb.Append(Title);
            if (!String.IsNullOrWhiteSpace(Cause))
            {
                sb.AppendLine();
                sb.Append(Cause);
            }
            if (Actions.Count > 0)
            {
                sb.AppendLine();
                for (int i = 0; i < Actions.Count; i++)
                {
                    sb.AppendLine();
                    sb.Append((i + 1).ToString()).Append(". ").Append(Actions[i]);
                }
            }
            return sb.ToString().TrimEnd();
        }

        /// <summary>单行摘要，用于状态栏那种放不下多行的地方。</summary>
        public string ToSummary()
        {
            return Title;
        }

        public override string ToString()
        {
            return Code + ": " + Title + (Detail == null ? "" : " | " + Detail);
        }
    }

    /// <summary>
    /// 把各种失败翻译成 <see cref="Diagnostic"/>。
    ///
    /// 这里是**唯一**决定"用户看到什么"的地方 —— 不要在别处拼错误文案，
    /// 否则同一个问题在不同路径下会显示不同说法，用户搜不到、我们也对不上日志。
    /// </summary>
    internal static class Diagnostics
    {
        // ---------------------------------------------------------------- 源安装损坏

        /// <summary>
        /// 源 Codex 安装目录里缺少关键文件。
        ///
        /// 这是客户机 2026-12-02 那个案例的真实原因：注入报"并行配置不正确"，
        /// 复制报"缺少 snapshot_blob.bin"，两个现象同一个根因 ——
        /// WindowsApps 里的 Codex 文件被删/被拦/更新中断，安装本身坏了。
        /// 我们的工具无论怎么改都修不了这个，只能让用户去修 Codex。
        /// </summary>
        public static Diagnostic SourceInstallIncomplete(string missingFile, string appDir)
        {
            var d = new Diagnostic(
                "source-incomplete",
                "Codex 安装不完整，需要先修复 Codex",
                "系统里安装的 Codex 缺少关键文件（" + missingFile + "），" +
                "所以既没法启动、也没法复制出一份可用的副本。这不是汉化工具的问题。")
                .WithAction("打开「设置」→「应用」→「已安装的应用」，找到 Codex 或 ChatGPT。")
                .WithAction("点右侧「…」→「高级选项」→ 先点「修复」，等它跑完。")
                // 不用 **加粗** 之类的 Markdown：日志面板是纯文本，星号会原样显示。
                .WithAction("修复后先直接双击 Codex 图标，确认它能正常打开（英文界面也算正常）。")
                .WithAction("如果还是打不开，回到高级选项点「重置」；仍不行就卸载后从 Microsoft Store 重装。")
                .WithAction("Codex 能正常打开之后，再回来点这个按钮。")
                .WithDetail("缺少: " + missingFile + " | 目录: " + appDir)
                .NotUserFixable();
            return d;
        }

        /// <summary>
        /// 源 exe 启动时报 SxS / 并行配置错误 —— 同样是安装损坏，但表现更明确。
        /// </summary>
        public static Diagnostic SourceExeBroken(string rawMessage)
        {
            return new Diagnostic(
                "source-exe-broken",
                "Codex 程序本身启动失败，需要重装",
                "系统里的 Codex 无法启动（运行库缺失或安装损坏）。" +
                "这种情况下任何汉化方式都不会成功，因为要汉化的程序本身跑不起来。")
                .WithAction("打开「设置」→「应用」→「已安装的应用」，找到 Codex 或 ChatGPT。")
                .WithAction("「…」→「高级选项」→ 点「修复」。")
                .WithAction("修复后直接双击 Codex 图标验证能打开。")
                .WithAction("打不开就卸载，从 Microsoft Store 重新安装。")
                .WithAction("确认 Codex 能正常打开后，再回来点这个按钮。")
                .WithDetail(rawMessage)
                .NotUserFixable();
        }

        // ---------------------------------------------------------------- 复制失败

        /// <summary>
        /// 复制过程本身失败（源没问题，是写入侧被拦）。
        /// </summary>
        public static Diagnostic CopyFailed(string rawMessage, string targetDir)
        {
            return new Diagnostic(
                "copy-failed",
                "复制 Codex 文件失败",
                "把 Codex 复制到本地化目录时出错。常见原因是安全软件拦截、" +
                "磁盘空间不足，或目标目录没有写入权限。")
                .WithAction("确认 C 盘剩余空间大于 5 GB。")
                .WithAction("临时关闭安全软件（360、火绒、Windows Defender 的「受控文件夹访问」），再试一次。")
                .WithAction("如果反复失败，手动删除这个目录后重试：" + targetDir)
                .WithDetail(rawMessage);
        }

        /// <summary>复制后校验发现缺文件 —— 与源损坏区分开：源是好的，只是没拷全。</summary>
        public static Diagnostic CopyIncomplete(string missingFile, string rawMessage)
        {
            return new Diagnostic(
                "copy-incomplete",
                "复制出来的副本不完整",
                "复制过程没有报错，但校验时发现少了文件（" + missingFile + "）。" +
                "通常是安全软件在复制过程中删掉了文件，或磁盘写入出错。")
                .WithAction("临时关闭安全软件后重试。")
                .WithAction("确认 C 盘剩余空间大于 5 GB。")
                .WithAction("仍然失败的话，把下方「详情」里的内容发给开发者。")
                .WithDetail(rawMessage);
        }

        // ---------------------------------------------------------------- 副本正被另一个实例处理

        /// <summary>
        /// 等另一个工具实例的互斥锁超时。
        ///
        /// 两个实例同时改本地化副本目录会互相踩（各自启用自己的临时目录、
        /// 回滚时又发现 app 已被对方占用），最后磁盘上留下两份各约 2 GB。
        /// 所以宁可报"稍后再试"，也不能让两个进程同时动那个目录。
        /// </summary>
        public static Diagnostic CopyBusy(string lockName)
        {
            return new Diagnostic(
                "copy-busy",
                "另一个工具实例正在处理本地化副本",
                "等了 10 分钟，另一个工具实例还没处理完本地化副本。" +
                "两个实例同时改这个目录会互相破坏，所以本次没有动它。")
                .WithAction("关掉其他正在运行的工具窗口，再点重试。")
                .WithAction("如果任务管理器里已经没有别的实例，说明它卡住了：重启电脑后重新运行本工具。")
                .WithDetail("锁: " + lockName);
        }

        // ---------------------------------------------------------------- 补丁失败

        /// <summary>
        /// 关键补丁点没命中 —— Codex 改了打包方式，规则需要更新。
        /// </summary>
        public static Diagnostic PatchPointMissed(string ruleId, string scope)
        {
            return new Diagnostic(
                "patch-point-missed",
                "这个版本的 Codex 还没适配",
                "Codex 更新后改了内部结构，汉化工具需要的替换点在当前版本里找不到。" +
                "需要开发者更新适配规则，用户这边做什么都不会成功。")
                .WithAction("把下方「详情」里的内容发给开发者。")
                .WithAction("暂时可以先用英文版；或等工具更新后再试。")
                .WithDetail("规则: " + ruleId + " | 范围: " + scope)
                .NotUserFixable();
        }

        /// <summary>asar 解析失败。</summary>
        public static Diagnostic AsarUnreadable(string rawMessage)
        {
            return new Diagnostic(
                "asar-unreadable",
                "Codex 的程序包无法解析",
                "Codex 的主程序包（app.asar）读取失败，可能是文件损坏或版本结构变化。")
                .WithAction("先按「修复 Codex 安装」的步骤处理一次。")
                .WithAction("仍然失败就把「详情」发给开发者。")
                .WithDetail(rawMessage);
        }

        // ---------------------------------------------------------------- 启动失败

        /// <summary>副本启动失败（副本本身有问题）。</summary>
        public static Diagnostic CopyLaunchFailed(string rawMessage)
        {
            return new Diagnostic(
                "copy-launch-failed",
                "本地化副本启动失败",
                "副本已经打好补丁，但启动时出错。可能副本被安全软件改动了，或 Codex 更新后副本过期。")
                .WithAction("删除本地化副本目录后重试（工具会自动重新复制）：")
                .WithAction(DefaultCopyDir())
                .WithDetail(rawMessage);
        }

        // ---------------------------------------------------------------- 文件被占用

        /// <summary>
        /// 目标文件/目录被别的进程占着，改名或删除失败。
        ///
        /// 客户机上最常见：Codex 还没完全退出（后台进程残留）、杀软正在扫描、
        /// 资源管理器开着那个目录。原文是 Win32 的共享冲突（32）或锁定冲突（33）。
        /// </summary>
        public static Diagnostic TargetLocked(string rawMessage)
        {
            return new Diagnostic(
                "target-locked",
                "有文件正被占用，请先关掉相关程序",
                "本地化副本目录正被别的程序占用，工具无法替换它。" +
                "最常见的原因是 Codex 还有后台进程没退干净，或安全软件正在扫描该目录。")
                .WithAction("打开任务管理器（Ctrl+Shift+Esc），在「详细信息」里找到所有 ChatGPT.exe / Codex.exe，全部结束任务。")
                .WithAction("如果开着资源管理器窗口停留在副本目录，把它关掉。")
                .WithAction("等 10 秒让安全软件扫描完，再点重试。")
                .WithAction("反复失败就重启电脑后直接运行本工具。")
                .WithDetail(rawMessage);
        }

        // ---------------------------------------------------------------- 进程关不掉

        public static Diagnostic ShutdownFailed(int remaining)
        {
            return new Diagnostic(
                "shutdown-failed",
                "有 Codex 进程关不掉",
                "还有 " + remaining + " 个 Codex 进程在运行，关不掉的话新启动的实例会被顶掉，" +
                "表现为「点了没反应」。")
                .WithAction("打开任务管理器（Ctrl+Shift+Esc），在「详细信息」里找到所有 ChatGPT.exe / Codex.exe，全部结束任务。")
                .WithAction("回到工具点重试。")
                .WithDetail("剩余进程数: " + remaining);
        }

        // ---------------------------------------------------------------- 找不到 Codex

        /// <summary>既没检测到安装、副本又不完整 —— 机器上根本没有可用的 Codex。</summary>
        public static Diagnostic NoCodexFound(string localizedAppDir)
        {
            return new Diagnostic(
                "no-codex",
                "没有找到可用的 Codex",
                "系统里没检测到 Codex 安装，本地化副本也不完整。" +
                "需要先装好 Codex 才能汉化。")
                .WithAction("从 Microsoft Store 搜索「Codex」安装。")
                .WithAction("装好后先直接打开一次，确认能正常使用。")
                .WithAction("回到工具点重试。")
                .WithAction("如果之前装过，可能是残留的半成品副本挡路，可以删掉这个目录再试：")
                .WithAction(localizedAppDir ?? DefaultCopyDir())
                .WithDetail("副本目录: " + localizedAppDir);
        }

        /// <summary>
        /// exe 里找不到 asar 完整性记录 —— 打补丁会让 App 启动崩溃，所以必须中止。
        /// 这种情况说明 Codex 的打包方式变了，需要更新工具。
        /// </summary>
        public static Diagnostic EmbeddedIntegrityMissing(string exeName)
        {
            return new Diagnostic(
                "integrity-missing",
                "这个 Codex 版本暂时无法打补丁",
                "Codex 的可执行文件里找不到完整性校验记录。强行打补丁会导致 App 启动崩溃，" +
                "所以工具主动中止了。这通常意味着 Codex 改了打包方式，需要工具更新适配。")
                .WithAction("把下方「详情」里的内容发给开发者。")
                .WithAction("暂时可以先用英文版；等工具更新后再试。")
                .WithDetail("可执行文件: " + exeName)
                .NotUserFixable();
        }

        // ---------------------------------------------------------------- 兜底

        /// <summary>认不出来的错误。至少把原文给出去，别吞掉。</summary>
        public static Diagnostic Unknown(string rawMessage, string stage)
        {
            return new Diagnostic(
                "unknown",
                "操作失败",
                "在「" + stage + "」阶段出错。具体原因见下方详情。")
                .WithAction("点一次重试。")
                .WithAction("仍然失败就把「详情」里的内容发给开发者。")
                .WithDetail(rawMessage);
        }

        // ---------------------------------------------------------------- 识别

        /// <summary>
        /// 只从一段**文案**里认问题，不需要异常对象。
        ///
        /// 用途：失败信息可能在 Exception.Message 里，也可能在
        /// LaunchReport.Message 里（不抛异常的失败路径）。两条路都要能认，
        /// 所以把"从文案认"单独拆出来，FromException 内部也调它。
        ///
        /// 返回 null 表示认不出 —— 调用方自己决定兜底文案，不要强行归类。
        /// </summary>
        public static Diagnostic Recognize(string message)
        {
            if (String.IsNullOrWhiteSpace(message)) return null;
            var msg = message;

            // SxS / 并行配置：Codex 自己坏了
            if (msg.IndexOf("并行配置", StringComparison.OrdinalIgnoreCase) >= 0 ||
                msg.IndexOf("side-by-side", StringComparison.OrdinalIgnoreCase) >= 0)
                return SourceExeBroken(msg);

            // 文件/目录被占用：共享冲突(32)、锁定冲突(33)、另一个进程正在使用
            if (msg.IndexOf("另一个进程正在使用", StringComparison.OrdinalIgnoreCase) >= 0 ||
                msg.IndexOf("正由另一进程使用", StringComparison.OrdinalIgnoreCase) >= 0 ||
                msg.IndexOf("being used by another process", StringComparison.OrdinalIgnoreCase) >= 0 ||
                msg.IndexOf("共享冲突", StringComparison.OrdinalIgnoreCase) >= 0 ||
                msg.IndexOf("无法移走旧副本", StringComparison.OrdinalIgnoreCase) >= 0)
                return TargetLocked(msg);

            // 副本不完整
            if (msg.IndexOf("副本不完整", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var m = System.Text.RegularExpressions.Regex.Match(msg, @"缺少\s*([^\s，,）)]+)");
                return CopyIncomplete(m.Success ? m.Groups[1].Value : "关键文件", msg);
            }

            // 复制失败
            if (msg.IndexOf("复制", StringComparison.OrdinalIgnoreCase) >= 0)
                return CopyFailed(msg, DefaultCopyDir());

            // asar
            if (msg.IndexOf("asar", StringComparison.OrdinalIgnoreCase) >= 0)
                return AsarUnreadable(msg);

            return null;
        }

        /// <summary>
        /// 从异常里认出是哪类问题；认不出就给兜底（保证永远有话可说）。
        /// </summary>
        public static Diagnostic FromException(Exception ex, string stage)
        {
            var raw = DescribeException(ex);
            var msg = ex == null ? "" : (ex.Message ?? "");

            var recognized = Recognize(msg);
            return recognized ?? Unknown(raw, stage);
        }

        /// <summary>
        /// 异常的人话版：类型 + HRESULT + 消息 + 内层。
        /// 与 LaunchCoordinator.Describe 同一格式，方便日志里对着看。
        /// </summary>
        public static string DescribeException(Exception ex)
        {
            if (ex == null) return "(无异常)";
            var text = ex.GetType().Name + " 0x" + ex.HResult.ToString("X8") + " " + ex.Message;
            if (ex.InnerException != null)
            {
                text += "  <-  " + ex.InnerException.GetType().Name +
                    " 0x" + ex.InnerException.HResult.ToString("X8") + " " + ex.InnerException.Message;
            }
            return text;
        }

        private static string DefaultCopyDir()
        {
            try { return LocalizationPaths.AppDir; }
            catch { return @"%USERPROFILE%\.codex\codex-zh\app"; }
        }
    }
}
