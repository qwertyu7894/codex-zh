using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace CodexZhLauncher
{
    internal sealed class InstallRequest
    {
        public string TargetDir;
        public string Locale = "zh-CN";
        public bool Apply = true;
        public string RootDir;
        public string ConfigTomlPath;
        public CodexInstall SourceHint;
        public Action<string> Progress;
    }

    internal sealed class InstallOutcome
    {
        public int ExitCode;
        public string TargetApp;
        public string Mode;
        public string Message;
        public bool CriticalMiss;
        public bool HadError;
        public bool FastSkip;

        /// <summary>
        /// 给人看的诊断（结论 + 原因 + 该做什么）。为 null 表示这次没有失败，
        /// 或者失败来自还没接诊断的旧路径。
        ///
        /// 界面优先显示这个；只有它为 null 时才回退到 Message。
        /// </summary>
        public Diagnostic Diagnostic;
    }

    /// <summary>
    /// 带诊断信息的安装失败。抛出它就等于"我知道问题是什么、也知道该怎么修"，
    /// 上层不必再从异常文案里猜。
    ///
    /// 为什么用异常而不是返回值：失败点散在多层（探测、复制、补丁、启动），
    /// 逐层返回错误码会把每个签名都改一遍，还容易漏。异常能保证一路冒到
    /// 唯一的 catch 点，那里统一转成界面文案。
    /// </summary>
    internal sealed class SourceInstallException : Exception
    {
        public readonly Diagnostic Diagnostic;

        public SourceInstallException(Diagnostic diagnostic)
            : base(diagnostic == null ? "安装失败" : diagnostic.ToDisplayText())
        {
            Diagnostic = diagnostic;
        }

        public SourceInstallException(Diagnostic diagnostic, Exception inner)
            : base(diagnostic == null ? "安装失败" : diagnostic.ToDisplayText(), inner)
        {
            Diagnostic = diagnostic;
        }
    }

    /// <summary>
    /// 复制出来的副本缺文件。带上是哪个文件，供上层生成准确提示。
    /// </summary>
    internal sealed class IncompleteCopyException : IOException
    {
        public readonly string MissingFile;

        public IncompleteCopyException(string missingFile, string message)
            : base(message)
        {
            MissingFile = missingFile;
        }
    }

    /// <summary>
    /// 与 CodexZh.ps1 的 Invoke-Install / Invoke-Launch 对应。
    /// 顺序严格保持：探测 → 复制决策 → 备份 → 快路径 → 补丁 → 嵌入完整性
    /// → localeOverride → state.json。
    /// </summary>
    internal static class PatchInstaller
    {
        public static InstallOutcome Install(InstallRequest request)
        {
            var outcome = new InstallOutcome();

            // 整段安装（复制 → 挪旧 → 启用新副本 → 删旧 → 打补丁 → 写 state）必须在
            // 同一把跨进程锁里跑：两个进程同时改副本目录会互相踩，最后磁盘上留下两份。
            // 锁在入口拿，state.json 也就在锁内读取 —— 后一个进程等到锁时读到的是
            // 前一个进程刚写的新 state，才会正确跳过复制、走快路径。
            var root = String.IsNullOrWhiteSpace(request.RootDir)
                ? DefaultRootDir()
                : Path.GetFullPath(request.RootDir);
            try
            {
                using (CopyLock.Acquire(root, request.Progress))
                {
                    return InstallCore(request, outcome);
                }
            }
            catch (Exception ex)
            {
                outcome.ExitCode = 1;
                outcome.HadError = true;

                // 已经分类过的失败（SourceInstallException）直接用它的诊断；
                // 没分类的交给 Diagnostics 从异常文案里认。
                // 两条路都保证 outcome.Diagnostic 非空 —— 界面永远有话可说。
                var diagnosed = ex as SourceInstallException;
                outcome.Diagnostic = diagnosed != null
                    ? diagnosed.Diagnostic
                    : Diagnostics.FromException(ex, "准备本地化副本");
                outcome.Message = outcome.Diagnostic.ToDisplayText();

                AppLog.Write("patch.install.exception " + ex.GetType().Name + ": " + ex.Message);
                AppLog.Write("patch.install.diagnostic " + outcome.Diagnostic.ToString());

                // 只打一条单行摘要 —— 完整的分步指引由界面按 Diagnostic 逐条渲染。
                // 这里若把 ToDisplayText() 整段传下去，多行文本会挤进同一个 Run，
                // WPF 不渲染换行，五步会连成一坨。
                Report(request.Progress, "[错误] " + outcome.Diagnostic.Title +
                    "（" + outcome.Diagnostic.Code + "），详见下方说明。");
                return outcome;
            }
        }

        private static InstallOutcome InstallCore(InstallRequest request, InstallOutcome outcome)
        {
            var root = String.IsNullOrWhiteSpace(request.RootDir) ? DefaultRootDir() : Path.GetFullPath(request.RootDir);
            var statePath = Path.Combine(root, "state.json");
            var configToml = String.IsNullOrWhiteSpace(request.ConfigTomlPath)
                ? DefaultConfigTomlPath()
                : Path.GetFullPath(request.ConfigTomlPath);
            var localizedAppDir = Path.Combine(root, "app");

            var statePrev = PatchState.Load(statePath);

            // PowerShell 的 -Install 自己调用 Find-CodexInstall，不使用 C# 传进来的
            // CodexInstall。这里保留同样的行为，但允许把"非副本"的探测结果当提示，
            // 以便手动指定的便携版也能正确工作。
            var found = CodexInstallLocator.FromHint(request.SourceHint, localizedAppDir);
            if (found == null) found = CodexInstallLocator.Find(request.TargetDir);

            // 源安装可能已经卸载，但本地化副本本身是独立目录、仍然可用。
            // 旧 PS CLI 在 -Install 失败后仍会 -Launch 这份副本；C# 不能因为源
            // 探测失败就把一份完好的副本判死刑。
            bool existingCopyComplete =
                FindMissingCopyFile(localizedAppDir) == null &&
                File.Exists(Path.Combine(localizedAppDir, "resources", "app.asar"));

            if (found == null && String.IsNullOrWhiteSpace(request.TargetDir) && !existingCopyComplete)
            {
                outcome.ExitCode = 1;
                outcome.Diagnostic = Diagnostics.NoCodexFound(localizedAppDir);
                outcome.Message = outcome.Diagnostic.ToDisplayText();
                Report(request.Progress, "[错误] " + outcome.Diagnostic.Title);
                return outcome;
            }

            var ruleSignature = LocalizationRules.Signature();
            var nowVersion = found != null ? CodexInstallLocator.GetVersion(found.AppDir) : "unknown";

            string targetApp;
            string mode;

            if (!String.IsNullOrWhiteSpace(request.TargetDir))
            {
                if (!Directory.Exists(request.TargetDir)) throw new DirectoryNotFoundException("目标目录不存在：" + request.TargetDir);
                targetApp = Path.GetFullPath(request.TargetDir);
                mode = "explicit";
            }
            else if (found == null)
            {
                // 源安装没了，但副本完整 —— 直接在这份副本上做快路径/全量复查。
                targetApp = localizedAppDir;
                mode = "store-copy";
                if (statePrev != null && !String.IsNullOrWhiteSpace(statePrev.Version) &&
                    !String.Equals(statePrev.Version, "unknown", StringComparison.OrdinalIgnoreCase))
                    nowVersion = statePrev.Version;
                else
                    nowVersion = CodexInstallLocator.GetVersion(localizedAppDir);
                Report(request.Progress, "[警告] 未检测到源安装，使用现有本地化副本继续。");

                // 源安装卸载后不会再走 HandleStoreCopy，残骸（app.old-* / app.copying-*，
                // 每个约 2 GB）就再也没人清了。这里补一次清理，让"上次中断"能自愈。
                CleanupStaleCopyDirectories(targetApp, request.Progress);
            }
            else if (String.Equals(found.Kind, "store", StringComparison.OrdinalIgnoreCase) ||
                     !FileSystemUtils.IsDirectoryWritable(found.AppDir))
            {
                targetApp = localizedAppDir;
                mode = "store-copy";
                if (!request.Apply)
                {
                    Report(request.Progress, "[信息] DryRun：将把 " + found.AppDir + " 复制到 " + targetApp);
                }
                else
                {
                    HandleStoreCopy(request, found, targetApp, statePrev, nowVersion);
                }
            }
            else
            {
                targetApp = found.AppDir;
                mode = "direct";
            }

            outcome.TargetApp = targetApp;
            outcome.Mode = mode;

            if (!request.Apply && String.Equals(mode, "store-copy", StringComparison.OrdinalIgnoreCase) &&
                found != null)
            {
                Report(request.Progress, "[信息] （DryRun 下副本尚未复制，补丁环节改为对源 asar 做只读检测）");
                AsarPatchPass.Run(ResolveArchives(found.AppDir), LocalizationRules.All, false, request.Progress);
                outcome.ExitCode = 0;
                return outcome;
            }

            // 26.1123 起补丁点分布在多个 asar 里（webview.asar + app.asar）。
            // 至少要有一个存在，否则什么也做不了。
            var archives = ResolveArchives(targetApp);
            if (archives.Count == 0)
            {
                outcome.ExitCode = 1;
                outcome.Diagnostic = Diagnostics.AsarUnreadable(
                    "目标目录下找不到任何 asar：" + Path.Combine(targetApp, "resources"));
                outcome.Message = outcome.Diagnostic.ToDisplayText();
                Report(request.Progress, "[错误] " + outcome.Diagnostic.Title);
                return outcome;
            }

            // direct 模式改的是用户原本的 asar，没有副本可退，必须先备份。
            if (String.Equals(mode, "direct", StringComparison.OrdinalIgnoreCase) && request.Apply)
            {
                foreach (var archiveName in archives.Keys)
                {
                    var archivePath = archives[archiveName];
                    var backup = archivePath + ".bak";
                    if (File.Exists(backup)) continue;
                    Report(request.Progress, "[信息] 为原安装目录留一份备份：" + backup);
                    try
                    {
                        File.Copy(archivePath, backup, true);
                    }
                    catch (Exception ex)
                    {
                        outcome.ExitCode = 1;
                        outcome.Diagnostic = Diagnostics.CopyFailed(
                            "备份失败：" + ex.Message, targetApp);
                        outcome.Message = outcome.Diagnostic.ToDisplayText();
                        Report(request.Progress, "[错误] 备份失败：" + ex.Message);
                        return outcome;
                    }
                }
            }

            Report(request.Progress, String.Empty);
            Report(request.Progress, "[信息] --- 应用补丁 ---");

            bool fastSkip = false;
            PatchPassResult patch = null;

            if (request.Apply && PatchState.IsStillValid(statePrev, targetApp, nowVersion, ruleSignature))
            {
                fastSkip = true;
                outcome.FastSkip = true;
                Report(request.Progress, "[成功] 副本自上次打补丁后未变化（版本 " + nowVersion + "），跳过全量扫描。");
                foreach (var rule in LocalizationRules.All)
                {
                    bool hit = false;
                    foreach (var record in statePrev.Patch.Entries)
                    {
                        if (record != null && String.Equals(record.Id, rule.Id, StringComparison.OrdinalIgnoreCase))
                        {
                            hit = true;
                            break;
                        }
                    }
                    Report(request.Progress, hit
                        ? "[信息]     复查通过（已打过补丁）：" + rule.Desc
                        : "[信息]     与上次相同（未命中）：" + rule.Desc);
                }
            }

            if (!fastSkip)
            {
                patch = AsarPatchPass.Run(archives, LocalizationRules.All, request.Apply, request.Progress);
                outcome.CriticalMiss = patch.CriticalMiss > 0;
                outcome.HadError = patch.Errors > 0;
                if (outcome.CriticalMiss)
                {
                    Report(request.Progress,
                        "[警告] 关键补丁点未命中：界面很可能仍是英文。App 版本结构已变化，需要更新规则表。");
                }
            }

            Report(request.Progress, String.Empty);
            Report(request.Progress, "[信息] --- 嵌入式完整性哈希 ---");

            // 即使走了快路径也要做这一步：开销只有读头部 + 扫几 MB exe，
            // 但能保证“state 说没变、exe 里的记录却是旧值”这种情况不会漏掉。
            // 记录找不到时不能继续 —— 否则 App 启动会 FATAL，而工具还报成功。
            // 26.1123 起 ChatGPT.exe 里有两条记录（app.asar / webview.asar），各验各的。
            foreach (var archiveName in archives.Keys)
            {
                var embedded = EmbeddedAsarIntegrity.Update(targetApp, archives[archiveName], request.Apply);
                if (String.Equals(embedded.Status, "updated", StringComparison.OrdinalIgnoreCase))
                {
                    Report(request.Progress, "[成功] 已同步 " + archiveName + " → " + Path.GetFileName(embedded.File));
                    Report(request.Progress, "[信息]   " + embedded.Old);
                    Report(request.Progress, "[信息]   -> " + embedded.New);
                }
                else if (String.Equals(embedded.Status, "already-ok", StringComparison.OrdinalIgnoreCase))
                {
                    Report(request.Progress, "[信息] 已是最新 " + archiveName);
                }
                else if (String.Equals(embedded.Status, "needs-update", StringComparison.OrdinalIgnoreCase))
                {
                    Report(request.Progress, "[警告] 待更新 " + archiveName + "（DryRun 未写入）");
                }
                else
                {
                    outcome.HadError = true;
                    outcome.Diagnostic = Diagnostics.EmbeddedIntegrityMissing(
                        Path.GetFileName(LocalizationPaths.ResolveExecutable(targetApp)));
                    outcome.Message = outcome.Diagnostic.ToDisplayText();
                    Report(request.Progress, "[错误] " + outcome.Diagnostic.Title + "：" + archiveName);
                    break;
                }
            }

            Report(request.Progress, String.Empty);
            Report(request.Progress, "[信息] --- 语言设置 ---");
            if (outcome.HadError)
            {
                // 已经决定中止启动，就不要再动用户的 config.toml。
                Report(request.Progress, "[信息] 补丁未成功，跳过语言设置（避免修改用户配置）。");
            }
            else
            {
                var locale = CodexConfigToml.SetLocaleOverride(configToml, request.Locale, request.Apply);
                if (locale.Changed)
                    Report(request.Progress, "[成功] localeOverride -> " + request.Locale + "（" + locale.Reason + "）");
                else
                    Report(request.Progress, "[信息] localeOverride 已是 " + request.Locale);
            }

            // 失败时不写“可被快路径信任”的 state：否则下一次会 fastSkip 并报成功。
            if (request.Apply && !fastSkip && !outcome.HadError)
            {
                var entries = new List<PatchEntryRecord>();
                foreach (var ruleResult in patch.Results)
                {
                    foreach (var record in ruleResult.Entries)
                    {
                        if (record != null) entries.Add(record);
                    }
                }

                var exeInfo = new FileInfo(LocalizationPaths.ResolveExecutable(targetApp));

                // 多 asar：把每个包的长度/时间戳都记下来，IsStillValid 逐个验。
                // 旧的单值字段继续填 app.asar 的值，老工具读到这个 state 也能用。
                var asarSizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                var asarTicks = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                long appAsarSize = 0, appAsarTicks = 0;
                foreach (var pair in archives)
                {
                    var info = new FileInfo(pair.Value);
                    asarSizes[pair.Key] = info.Length;
                    asarTicks[pair.Key] = info.LastWriteTimeUtc.Ticks;
                    if (String.Equals(pair.Key, LocalizationPaths.AppAsarName, StringComparison.OrdinalIgnoreCase))
                    {
                        appAsarSize = info.Length;
                        appAsarTicks = info.LastWriteTimeUtc.Ticks;
                    }
                }

                var state = new LocalizationState
                {
                    SchemaVersion = 2,
                    Mode = mode,
                    SourcePath = found != null ? found.AppDir : null,
                    InstallPath = targetApp,
                    Version = nowVersion,
                    Language = request.Locale,
                    PatchedAt = DateTime.Now.ToString("s", CultureInfo.InvariantCulture),
                    Patch = new PatchRecord
                    {
                        InstallPath = targetApp,
                        RulesSignature = ruleSignature,
                        CriticalMiss = patch.CriticalMiss,
                        DataOffset = patch.DataOffset,
                        AsarSize = appAsarSize,
                        AsarTicks = appAsarTicks,
                        ExeSize = exeInfo.Length,
                        ExeTicks = exeInfo.LastWriteTimeUtc.Ticks,
                        Entries = entries,
                        // RunOne 会把每个扫过的 asar 的数据区起点记进 DataOffsets。
                        DataOffsets = patch.DataOffsets,
                        AsarSizes = asarSizes,
                        AsarTicksByArchive = asarTicks
                    }
                };
                PatchState.Save(statePath, state);
            }

            // 硬错误（副本不完整、嵌入完整性 miss、length-mismatch 等）必须体现在
            // 退出码上；调用方还会看 HadError，但命令行/测试也该看到失败。
            outcome.ExitCode = outcome.HadError ? 1 : 0;
            return outcome;
        }

        /// <summary>
        /// 目标目录下实际存在的、规则表会用到的 asar，键是文件名。
        /// 只返回存在的文件：旧版没有 webview.asar 是正常的，不该因此报错。
        /// </summary>
        private static Dictionary<string, string> ResolveArchives(string appDir)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (String.IsNullOrEmpty(appDir)) return result;
            foreach (var name in LocalizationRules.Archives())
            {
                var path = Path.Combine(appDir, "resources", name);
                if (File.Exists(path)) result[name] = path;
            }
            return result;
        }

        // 启动本地化副本所需的 Chromium / Electron 关键文件。
        // 缺任何一个都说明副本不完整（复制中断、杀软隔离、用户误删），必须重拷。
        // webview.asar 单独处理：只有源目录有它时才要求副本也有（26.1123 起才有）。
        private static readonly string[] RequiredCopyFiles =
        {
            "chrome_elf.dll",
            "chrome.dll",
            "resources.pak",
            "icudtl.dat",
            "v8_context_snapshot.bin",
            "snapshot_blob.bin",
            Path.Combine("resources", "app.asar")
        };

        private static void HandleStoreCopy(InstallRequest request, DiscoveredInstall found,
            string targetApp, LocalizationState statePrev, string nowVersion)
        {
            // 先把上次中断的残骸处理掉（必要时恢复被挪开的旧副本），
            // 再判断"到底要不要复制" —— 顺序反了的话，刚恢复的副本会被当成不存在而白拷一遍。
            CleanupStaleCopyDirectories(targetApp, request.Progress);

            var copyAsar = Path.Combine(targetApp, "resources", "app.asar");
            bool needCopy = false;

            if (!File.Exists(copyAsar))
            {
                needCopy = true;
                Report(request.Progress, "[信息] 首次安装，需要复制副本。");
            }
            else
            {
                var missing = FindMissingCopyFile(targetApp);
                if (missing != null)
                {
                    // 旧副本可能是上次复制中断留下的半成品（客户机真实案例：
                    // chrome_elf.dll 缺失 -> ChatGPT.exe 启动时报“找不到模块”）。
                    // 只要关键文件不齐就强制重拷，不能因为它“看起来存在”而跳过。
                    needCopy = true;
                    Report(request.Progress, "[警告] 本地化副本不完整（缺少 " + missing + "），需要重新复制。");
                }
                else
                {
                    // 只有 state 明确属于这个目标副本时才信任版本号。
                    // state 被删/写坏/来自 direct 模式时，不能把旧副本当成“最新”。
                    bool trustState = statePrev != null && statePrev.Patch != null &&
                        String.Equals(statePrev.Mode, "store-copy", StringComparison.OrdinalIgnoreCase) &&
                        String.Equals(statePrev.InstallPath, targetApp, StringComparison.OrdinalIgnoreCase) &&
                        String.Equals(statePrev.Patch.InstallPath, targetApp, StringComparison.OrdinalIgnoreCase);
                    var prevVersion = trustState ? statePrev.Version : null;

                    if (!trustState)
                    {
                        needCopy = true;
                        Report(request.Progress, "[警告] state.json 缺失或与当前副本不匹配，无法确认版本；将重新复制。");
                    }
                    else if (String.IsNullOrEmpty(prevVersion))
                    {
                        needCopy = true;
                        Report(request.Progress, "[警告] state.json 里没有版本号，无法确认副本版本；将重新复制。");
                    }
                    else if (!String.IsNullOrEmpty(nowVersion) &&
                             !String.Equals(prevVersion, nowVersion, StringComparison.OrdinalIgnoreCase))
                    {
                        Report(request.Progress, "[警告] 检测到 Codex 版本变化：" + prevVersion + " -> " + nowVersion);
                        Report(request.Progress, "[信息] 旧的本地化副本已过期，需要重新复制。");
                        needCopy = true;
                    }
                    else
                    {
                        Report(request.Progress, "[信息] 副本已是最新（" + nowVersion + "），跳过复制。");
                    }
                }
            }

            if (!needCopy) return;

            // ---- 复制前先验源 ----
            // 客户机真实案例（2026-12-02）：Codex 安装目录里的文件被删/被拦，
            // 复制只跑了 1 秒就"完成"，然后校验报"缺少 snapshot_blob.bin"，
            // 提示语还把用户引向"检查磁盘空间或杀软隔离"—— 完全错误的方向。
            //
            // 源里就缺文件的话，复制一万次也不会成功。所以先查源，
            // 缺了就直接给出「去修复 Codex」的指引，不浪费用户几分钟去复制。
            var sourceMissing = FindMissingCopyFile(found.AppDir);
            if (sourceMissing != null)
            {
                var diag = Diagnostics.SourceInstallIncomplete(sourceMissing, found.AppDir);
                Report(request.Progress, "[错误] " + diag.Title);
                Report(request.Progress, diag.Cause);
                AppLog.Write("patch.source.incomplete missing=" + sourceMissing +
                    " dir=" + found.AppDir + " diag=" + diag.Code);
                throw new SourceInstallException(diag);
            }

            // 先复制到临时目录，成功后再替换旧副本。
            // 这样即使复制中途失败/被杀软打断，也不会留下一个“半成品 app”被下次误用。
            var tempDir = targetApp + ".copying-" + Guid.NewGuid().ToString("N");
            Report(request.Progress, "[信息] 复制 Codex 到临时目录（约 1-2 GB，可能需要一会）...");
            var stopwatch = Stopwatch.StartNew();
            try
            {
                FileSystemUtils.CopyTree(found.AppDir, tempDir);
                VerifyCopiedApp(found.AppDir, tempDir);
            }
            catch (Exception ex)
            {
                try { if (Directory.Exists(tempDir)) FileSystemUtils.DeleteTreeForce(tempDir); }
                catch { }

                // 复制阶段的异常要翻译成人话再抛。区分两种：
                //   源完好但复制没拷全 -> 杀软/磁盘写入问题
                //   复制过程直接报错   -> 权限/空间问题
                var diag = ex is IncompleteCopyException
                    ? Diagnostics.CopyIncomplete(((IncompleteCopyException)ex).MissingFile,
                        Diagnostics.DescribeException(ex))
                    : Diagnostics.CopyFailed(Diagnostics.DescribeException(ex), targetApp);
                AppLog.Write("patch.copy.failed diag=" + diag.Code + " " + diag.Detail);
                throw new SourceInstallException(diag, ex);
            }
            stopwatch.Stop();
            Report(request.Progress, "[成功] 复制完成，耗时 " + (int)stopwatch.Elapsed.TotalSeconds + " 秒");

            // 旧副本先"挪开"而不是"删掉"：
            //   删 → 改名的顺序有个窄窗口：旧副本删了、新副本改名失败，用户一时没有可用副本。
            //   改 → 挪 → 删则是：旧副本只在**新副本已经就位**之后才删除；万一新副本顶不上，
            //   把旧的原样挪回去即可，最多损失一次复制时间。
            // 同一父目录内的改名是瞬时的，不涉及数据搬运。
            var oldDir = (string)null;
            if (Directory.Exists(targetApp))
            {
                oldDir = targetApp + ".old-" + Guid.NewGuid().ToString("N");
                Report(request.Progress, "[信息] 替换旧的本地化副本…");
                try
                {
                    MoveCopyWithRetry(targetApp, oldDir, request);
                }
                catch (Exception ex)
                {
                    TryDeleteQuietly(tempDir);
                    throw new IOException("无法移走旧副本：" + ex.Message + "。请确认 Codex 已完全退出后重试。", ex);
                }
            }

            try
            {
                MoveCopyWithRetry(tempDir, targetApp, request);
            }
            catch (Exception ex)
            {
                if (oldDir != null)
                {
                    try
                    {
                        MoveCopyWithRetry(oldDir, targetApp, request);
                        oldDir = null;
                        Report(request.Progress, "[警告] 新副本没能启用，已恢复旧副本。");
                    }
                    catch (Exception restoreEx)
                    {
                        AppLog.Write("copy.restore.failed " + restoreEx.Message);
                        Report(request.Progress, "[错误] 旧副本没能挪回原位：" + restoreEx.Message +
                            "。它还在：" + oldDir);
                    }
                }
                TryDeleteQuietly(tempDir);
                throw new IOException("无法启用新副本：" + ex.Message + "。请确认 Codex 已完全退出后重试。", ex);
            }

            if (oldDir != null)
            {
                try
                {
                    DeleteCopyWithRetry(oldDir, request);
                }
                catch (Exception ex)
                {
                    // 旧副本删不掉只是多占 1-2 GB，下次启动会再清一次 —— 不能因此判定安装失败，
                    // 新副本已经在用了，中文版是能启动的。
                    AppLog.Write("copy.old.cleanup.failed " + oldDir + " " + ex.Message);
                    Report(request.Progress, "[警告] 旧副本暂时删不掉，下次启动会再清理：" +
                        Path.GetFileName(oldDir));
                }
            }

            Report(request.Progress, "[成功] 本地化副本已更新。");
        }

        // 杀软/索引器会在刚写完的文件上临时持有句柄：目录改名、删除都会报“访问被拒绝”。
        // 客户机真实案例（2026-10-31，Codex 26.1027）：3,619 个文件复制成功，
        // 最后一步 Directory.Move 被拒，整次安装前功尽弃 —— 而客户重跑一次就好了。
        // 既然“重跑一次就好”，就应该在工具里重试，而不是让人点第二次。
        private const int CopyIoAttempts = 24;
        private const int CopyIoRetryDelayMs = 500;

        private static void MoveCopyWithRetry(string source, string destination, InstallRequest request)
        {
            Exception last = null;
            for (int attempt = 1; attempt <= CopyIoAttempts; attempt++)
            {
                try
                {
                    Directory.Move(source, destination);
                    if (attempt > 1)
                        Report(request.Progress, "[信息] 第 " + attempt + " 次尝试后已启用新副本。");
                    return;
                }
                catch (Exception ex)
                {
                    last = ex;
                    if (attempt == 1)
                        Report(request.Progress, "[警告] 副本目录暂时被占用（多半是杀软在扫描），正在重试…");
                    if (attempt < CopyIoAttempts)
                        System.Threading.Thread.Sleep(CopyIoRetryDelayMs);
                }
            }
            throw new IOException(last.Message, last);
        }

        private static void DeleteCopyWithRetry(string path, InstallRequest request)
        {
            Exception last = null;
            for (int attempt = 1; attempt <= CopyIoAttempts; attempt++)
            {
                try
                {
                    if (!Directory.Exists(path)) return;
                    FileSystemUtils.DeleteTreeForce(path);
                    if (attempt > 1)
                        Report(request.Progress, "[信息] 第 " + attempt + " 次尝试后已删除旧副本。");
                    return;
                }
                catch (Exception ex)
                {
                    last = ex;
                    if (attempt == 1)
                        Report(request.Progress, "[警告] 旧副本暂时被占用（多半是杀软在扫描），正在重试…");
                    if (attempt < CopyIoAttempts)
                        System.Threading.Thread.Sleep(CopyIoRetryDelayMs);
                }
            }
            throw new IOException(last.Message, last);
        }

        private static void TryDeleteQuietly(string path)
        {
            try
            {
                if (Directory.Exists(path)) FileSystemUtils.DeleteTreeForce(path);
            }
            catch (Exception ex)
            {
                AppLog.Write("copy.temp.cleanup.failed " + path + " " + ex.Message);
            }
        }

        /// <summary>
        /// 处理上次中断留下的残骸（每个约 1-2 GB）：
        ///   · <c>app.old-*</c>：替换过程中把旧副本挪开了，但新副本没顶上 ——
        ///     <c>app</c> 不存在时先把它挪回去，别白删一份能用的副本再重拷；
        ///   · <c>app.copying-*</c>：复制到一半的临时目录，直接删。
        /// 删不掉只是浪费磁盘，不能影响本次安装。
        /// </summary>
        private static void CleanupStaleCopyDirectories(string targetApp, Action<string> progress)
        {
            try
            {
                var parent = Path.GetDirectoryName(targetApp);
                if (String.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return;
                var name = Path.GetFileName(targetApp);

                // 1) 先救：app 丢了但还有挪开的旧副本。
                if (!Directory.Exists(targetApp))
                {
                    var rescued = Directory.GetDirectories(parent, name + ".old-*");
                    if (rescued.Length > 0)
                    {
                        Array.Sort(rescued);
                        var newest = rescued[rescued.Length - 1];
                        try
                        {
                            Directory.Move(newest, targetApp);
                            Report(progress, "[警告] 上次替换中途中断，已先恢复旧副本。");
                        }
                        catch (Exception ex)
                        {
                            AppLog.Write("copy.stale.restore.failed " + newest + " " + ex.Message);
                        }
                    }
                }

                // 2) 再清：其余残骸都删掉。
                foreach (var pattern in new[] { name + ".copying-*", name + ".old-*" })
                {
                    foreach (var dir in Directory.GetDirectories(parent, pattern))
                    {
                        try
                        {
                            FileSystemUtils.DeleteTreeForce(dir);
                            Report(progress, "[信息] 已清理上次失败留下的临时目录：" + Path.GetFileName(dir));
                        }
                        catch (Exception ex)
                        {
                            AppLog.Write("copy.stale.cleanup.failed " + dir + " " + ex.Message);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("copy.stale.scan.failed " + ex.Message);
            }
        }

        private static string FindMissingCopyFile(string appDir)
        {
            var chatGpt = Path.Combine(appDir, "ChatGPT.exe");
            var codex = Path.Combine(appDir, "Codex.exe");
            if (!IsNonEmptyFile(chatGpt) && !IsNonEmptyFile(codex))
                return "ChatGPT.exe/Codex.exe";

            foreach (var rel in RequiredCopyFiles)
            {
                if (!IsNonEmptyFile(Path.Combine(appDir, rel))) return rel;
            }
            return null;
        }

        private static bool IsNonEmptyFile(string path)
        {
            try { return File.Exists(path) && new FileInfo(path).Length > 0; }
            catch { return false; }
        }

        /// <summary>
        /// 复制结束后、替换旧副本之前，对临时目录做一次完整性校验。
        /// 杀软可能在复制过程中隔离/截断文件；不校验就启用，等于把客户机这次
        /// “缺少 chrome_elf.dll”的故障原样复制一遍。
        /// </summary>
        private static void VerifyCopiedApp(string sourceDir, string copiedDir)
        {
            var missing = FindMissingCopyFile(copiedDir);
            if (missing != null)
                throw new IncompleteCopyException(missing,
                    "复制后的副本不完整（缺少 " + missing + "）");

            foreach (var rel in RequiredCopyFiles)
            {
                var sourceFile = Path.Combine(sourceDir, rel);
                if (!File.Exists(sourceFile)) continue;
                var copiedFile = Path.Combine(copiedDir, rel);
                if (new FileInfo(copiedFile).Length != new FileInfo(sourceFile).Length)
                    throw new IncompleteCopyException(rel,
                        "复制后的文件大小不一致（" + rel + "）");
            }

            // webview.asar 是 26.1123 起才有的大包（370+ MB），复制最容易出问题；
            // 源目录有它就一并校验长度和头部可解析性。
            var webviewRel = Path.Combine("resources", LocalizationPaths.WebviewAsarName);
            if (IsNonEmptyFile(Path.Combine(sourceDir, webviewRel)))
            {
                if (!IsNonEmptyFile(Path.Combine(copiedDir, webviewRel)))
                    throw new IncompleteCopyException(webviewRel,
                        "复制后的副本不完整（缺少 " + webviewRel + "）");
                if (new FileInfo(Path.Combine(copiedDir, webviewRel)).Length !=
                    new FileInfo(Path.Combine(sourceDir, webviewRel)).Length)
                    throw new IncompleteCopyException(webviewRel,
                        "复制后的文件大小不一致（" + webviewRel + "）");
            }

            var sourceExe = LocalizationPaths.ResolveExecutable(sourceDir);
            var copiedExe = LocalizationPaths.ResolveExecutable(copiedDir);
            if (!File.Exists(sourceExe) || !File.Exists(copiedExe) ||
                new FileInfo(copiedExe).Length != new FileInfo(sourceExe).Length)
                throw new IncompleteCopyException("ChatGPT.exe", "复制后的可执行文件不完整");

            // 每个 asar 都要能解析：补丁点分布在这些包里，坏了就什么都做不了。
            foreach (var rel in RequiredCopyFiles)
            {
                if (!rel.EndsWith(".asar", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    AsarArchive.ReadHeader(Path.Combine(copiedDir, rel));
                }
                catch (Exception ex)
                {
                    throw new IOException("复制后的 " + Path.GetFileName(rel) + " 无法解析：" + ex.Message, ex);
                }
            }
            if (IsNonEmptyFile(Path.Combine(copiedDir, webviewRel)))
            {
                try
                {
                    AsarArchive.ReadHeader(Path.Combine(copiedDir, webviewRel));
                }
                catch (Exception ex)
                {
                    throw new IOException("复制后的 webview.asar 无法解析：" + ex.Message, ex);
                }
            }
        }

        public static int Launch(string targetApp, string lang, Action<string> progress)
        {
            if (String.IsNullOrWhiteSpace(targetApp))
            {
                Report(progress, "[错误] 没有可启动的本地化副本。先运行 -Install，或用 -Target 指定目录。");
                return 1;
            }

            var exe = LocalizationPaths.ResolveExecutable(targetApp);
            if (!File.Exists(exe))
            {
                Report(progress, "[错误] 找不到可执行文件：" + targetApp);
                return 1;
            }

            // 补丁路线也是“未打包启动”，同样需要给 AUMID 注册图标；
            // 否则非中文系统/注入失败时任务栏会变成白纸。
            try
            {
                AppIconRegistration.Ensure(new CodexInstall
                {
                    Kind = "patch",
                    DisplayName = "Codex",
                    Version = "-",
                    InstallLocation = targetApp,
                    ExecutablePath = exe
                });
            }
            catch { }

            var arguments = String.IsNullOrEmpty(lang) ? String.Empty : "--lang=" + lang;
            Report(progress, "[信息] 启动：" + exe + " " + arguments);

            var baseline = CountCodexProcesses();
            var startInfo = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = arguments,
                WorkingDirectory = targetApp,
                UseShellExecute = true
            };
            var process = Process.Start(startInfo);

            // 与注入路线一致的早退探针：副本被单实例锁顶掉时会立即退出，
            // 不能“Process.Start 一返回就报成功”。
            //
            // 26.1123 起 ChatGPT.exe 是薄壳启动器：拉起主进程后自己就退
            // （实测 0.6 秒内），所以不能只盯启动器 PID。启动器退了之后
            // 再给子进程一点时间登记，进程数比启动前多就算成功。
            if (process != null)
            {
                try
                {
                    if (process.WaitForExit(1500))
                    {
                        // 启动器退了：薄壳启动器把主进程拉起后自己退是正常的，
                        // 被单实例锁顶掉则是异常。两者的区别在于"有没有带窗口的进程"。
                        // 窗口可能要 1~2 秒才出现，所以多观察几轮。
                        bool alive = false;
                        for (int i = 0; i < 10 && !alive; i++)
                        {
                            System.Threading.Thread.Sleep(200);
                            alive = HasWindowedCodexProcess() || CountCodexProcesses() > baseline;
                        }
                        if (!alive)
                        {
                            Report(progress, "[警告] Codex 启动后立即退出；可能被已有的 Codex 实例占用（单实例锁）。");
                            return 1;
                        }
                        Report(progress, "[信息] 启动器已把主进程拉起。");
                    }
                }
                catch { }
            }

            Report(progress, "[成功] 已启动。");
            return 0;
        }

        /// <summary>有没有带主窗口的 Codex/ChatGPT 进程（= 界面已经起来了）。</summary>
        private static bool HasWindowedCodexProcess()
        {
            foreach (var name in new[] { "Codex", "ChatGPT" })
            {
                try
                {
                    foreach (var p in Process.GetProcessesByName(name))
                    {
                        try
                        {
                            if (p.MainWindowHandle != IntPtr.Zero) return true;
                        }
                        finally { p.Dispose(); }
                    }
                }
                catch { }
            }
            return false;
        }

        /// <summary>数一下当前 Codex/ChatGPT 进程总数，用于判断“启动后是否多了进程”。</summary>
        private static int CountCodexProcesses()
        {
            var seen = new HashSet<int>();
            foreach (var name in new[] { "Codex", "ChatGPT" })
            {
                try
                {
                    foreach (var p in Process.GetProcessesByName(name))
                    {
                        try { seen.Add(p.Id); } finally { p.Dispose(); }
                    }
                }
                catch { }
            }
            return seen.Count;
        }

        private static string DefaultRootDir()
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (String.IsNullOrWhiteSpace(profile))
                profile = Environment.GetEnvironmentVariable("USERPROFILE");
            return Path.Combine(profile, ".codex", "codex-zh");
        }

        private static string DefaultConfigTomlPath()
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (String.IsNullOrWhiteSpace(profile))
                profile = Environment.GetEnvironmentVariable("USERPROFILE");
            return Path.Combine(profile, ".codex", "config.toml");
        }

        private static void Report(Action<string> progress, string message)
        {
            if (progress != null) progress(message);
        }
    }
}
