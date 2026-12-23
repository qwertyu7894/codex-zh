# Codex 中文化工具

基于 [shibaweidu/codex-desktop-zh](https://github.com/shibaweidu/codex-desktop-zh) 的改版。

汉化默认走**运行时注入**：启动 Codex 时连上它的渲染进程，把中文界面注入进去 ——
作用在**正在跑的那个版本**上，所以 **Codex 升级后不需要重打**。
注入失败会**自动回退**到**磁盘补丁**（复制一份 Codex、改副本的 `app.asar`）。

当前版本见 [`CHANGELOG.md`](CHANGELOG.md)，
版本号唯一来源是 `src/AppInfo.cs` 的 `AppInfo.Version`。

### 已验证支持的 Codex 版本

| Codex 版本 | 打包结构 | 工具版本 | 验证 |
| --- | --- | --- | --- |
| `26.1215.9514.0` | owl 运行时（内嵌 Chromium 159），程序在 `app\`，asar 在 `app\resources\` | v1.4.8 | 2026-12-23 两条路线实测通过 |
| `26.1123.12889.0` | Electron，渲染层拆到 `webview.asar` | v1.4.8 | 两条路线实测通过 |
| `26.1111.2228.0` | Electron，渲染层在 `app.asar` | v1.4.6 起 | 规则命中、门禁全绿 |

说明：

- 注入路线作用在**正在跑的那个版本**上，Codex 小版本升级一般不用重打。
- 磁盘补丁路线靠**挑串**（`"enable_i18n",!1`）。Codex 改打包结构时工具能自动跟上
  （已经历 `app.asar` → `webview.asar` → `app\resources\` 三次），但 OpenAI 哪天
  改了开关的写法，补丁会报"补丁未命中"——那时需要更新 `src/LocalizationRules.cs`。
- 新版 Codex 出来后怎么确认还支不支持，见 [`PROJECT_INDEX.md`](PROJECT_INDEX.md)
  "适配 Codex 新版本"一条。

版本号怎么进位、标签怎么打、发一次版走哪些步 —— 见
[`docs/VERSIONING.md`](docs/VERSIONING.md)。发布前跑
`.\scripts\verify-version.ps1` 可以确认版本号没对不上。

---

## ⚠️ 构建产物文件名必须为纯 ASCII

**不要**把 exe 命名为 `GPT汉化.exe` 这类含中文的名字。

实机定位结论：可执行文件**文件名**含非 ASCII 字符时，这类 .NET Framework WPF
程序会在初始化图形设备阶段触发 `ucrtbase.dll` 的
`__fastfail(FAST_FAIL_FATAL_APP_EXIT)`，事件日志表现为
`ucrtbase.dll` + `0xC0000409`，进程在 1~6 秒内**无声消失** ——
没有窗口、没有错误框、没有控制台输出，用户看到的就是"双击没反应"。

- **这不是本工具特有的**：上游官方正版、乃至现场手写的最小 WPF 程序，
  改成中文名同样崩；改成 ASCII 名同样好。
- **fail-fast 拦不住**：它绕过全部托管异常处理，
  `try/catch` / `AppDomain.UnhandledException` / `DispatcherUnhandledException` 全部无效。
- **只有文件名敏感**：文件夹名、品牌显示名（窗口标题、程序属性）用中文都不受影响，
  因为那些不经过文件系统。

`scripts/package.py` 里的 `BUILDS` 已固定这条约束并附注释。

---

## 许可

**本项目开源，采用 [MIT License](LICENSE)。**

| 范围 | 版权 |
| --- | --- |
| 上游原始文件（`src/`、`shared/`、`macos/`、`build.ps1` 骨架等） | © 2026 Codex Zh Launcher contributors |
| 本分支的新增与修改（`localize/` 全目录、重写的 `LocalizationRuntime`、快捷方式、配色等） | © 2026 qwertyu7894 |

两者都以 MIT 授权：**可自由使用、修改、分发、商用、闭源再发布，只需保留版权声明与许可文本。**

上游项目的署名义务另见 [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md)。

---

## 这个分支改了什么

上游 v0.7.7 用 `--inspect` 连 Electron **主进程**注入 JS 改写原生菜单。
**新版** Codex（`26.1007.*` 起）关掉了 Electron fuse `EnableNodeCliInspectArguments`，
`--inspect` 被静默忽略 —— 那条路在新版上不可用。

> 它不是"永久失效"：fuse 是**编译期**烧进二进制的属性，绑的是 **Codex 的版本**而不是时间。
> 仍跑旧版 Codex 的机器上照常工作。

本分支改用两条路，**互为保险**：

### 路线选择：有本地化副本时优先副本（`src/LaunchCoordinator.cs`）

这是启动流程的固定顺序，**不要随意调整**：

1. 有 Codex 在跑 → 先关掉（否则新实例会被单实例锁顶掉）
2. **`%USERPROFILE%\.codex\codex-zh\app` 里已有本地化副本 → 直接走磁盘补丁 / 启动副本，
   完全不尝试注入**
3. 没有副本 → 才尝试运行时注入（只有首次安装会走到这里）
4. 注入失败 → 回退创建副本

原因：注入在本机实测约 43 秒（大头是等 App 自己重取一次动态配置），而副本启动只要
约 2 秒；商店版在客户机上还经常因为 `WindowsApps` 权限或单实例锁直接注入失败。
副本落后于新版时会由磁盘补丁路线自动重拷，所以"优先副本"不会把用户钉在旧版本上。

日志特征：走副本时一定有 `launch.route.prefer-copy` 和 `launch.mode=patch prefer-copy`；
只有出现 `inject.begin` 而没有这两行，才说明这次真的尝试了注入。

### 首次安装才用：运行时注入（`src/InjectionRuntime.cs`）

启动 Codex 时带 `--remote-debugging-port=<随机回环端口>`，连上**渲染进程**注入
`shared/i18n-bootstrap.js`：

| 层 | 做法 |
| --- | --- |
| **界面** | 劫持 Statsig 的 `getDynamicConfig` / `getLayer`，把 configId `72216192` 强制成 `enable_i18n=true` |
| **菜单** | 同时强制 `locale_source='SYSTEM'` —— App 自己按系统语言重建原生菜单 |

成功判据是页内 `__codexZhI18nState.patchedConfigs >= 1`（实测 16~40 秒生效，
因为要等 App 自己去重取一次动态配置）。

> **`--remote-debugging-port` 是 Chromium 的开关，不受 Electron fuse 管辖** ——
> 实测在新版上仍然可用。而 `--inspect` 那条路已经死了，所以**不要**把它加回来
> （`--self-test` 里有断言拦着）。

### 回退：磁盘补丁（C# 内置引擎）

注入不成功时自动回退（回退前必须先关掉刚启动的实例 —— 与副本共用单实例锁）。
自 v1.4.0 起，这套逻辑全部在 `src/` 的 C# 引擎里实现：**不再释放任何 `.ps1`，
也不再启动 PowerShell**（`localize/` 仅作为历史参考保留）。
改 `app.asar` 内 `enable_i18n` 的**默认值** `false` → `true`，
改完**必须**同步两处哈希，否则 App 启动瞬间崩溃：

```
FATAL:third_party\electron\shell\common\asar\asar_util.cc:143
Integrity check failed for asar archive
```

| 步骤 | 内容 |
| --- | --- |
| 1 | 改写目标 JS 的文件字节（**必须等长**，1 字节） |
| 2 | 同步更新 asar 头部里该文件的 per-file SHA-256 |
| 3 | 重算「头部 JSON 区」的 SHA-256，写回 `ChatGPT.exe` 里嵌入的记录 |

商店版无法原地改（`WindowsApps` 受 ACL 保护），所以先复制一份再改副本。

---

## 构建

```powershell
.\build.ps1 -Configuration Release
# 产物：dist\CodexZh-Windows-x64.exe
```

**不需要任何 SDK** —— 用 Windows 自带的
`%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe` 编译。

汉化逻辑位于 `src\`（asar 读写、完整性哈希、规则、状态与安装流程均为 C# 实现），
**不再嵌入或释放任何脚本**。`localize\` 里的旧 PowerShell 实现只作为历史参考保留。
**逻辑只有一份**：改 `localize\` 下的脚本后重新构建即可，C# 侧无需改动。

---

## 用法

双击 `CodexZh-Windows-x64.exe` → 点「汉化并启动」。

默认走运行时注入，约 **20~40 秒**（期间界面先英文、后中文）；
若注入失败会自动回退磁盘补丁（会多花一两分钟复制副本）。日志里会写明走的哪条路。

**本工具不创建任何快捷方式** —— 想用中文版就再双击一次本工具。

### 检查更新

点右上角的「关于与更新」→「检查更新」。

工具**不在启动时联网**，所以不点就不会知道有新版本 —— 这是刻意的，
为了保住"默认不联网"这条。查到新版本可以一键下载、校验 SHA-256、
覆盖并重启工具；连不上 GitHub 时会明确说没查成，而不是假装已是最新。

**1.2.2 及更早的版本没有这个能力**，需要手工换一次 1.3.0。

> 主版本不自动创建快捷方式；需要快捷方式时使用变体版，它指向工具本身，
> 由工具检查副本和源安装版本，而不是固定指向某一版 Codex。

**有本地化副本时优先使用副本**，不会因为运行时注入可用就自动删除。
只有本次注入成功、用户明确批准且安全检查通过时，才允许把当前副本移到回收站。
清理前会重新检查默认配置目录及显式 `CODEX_HOME` 的 `config.toml` 和
`chrome-native-hosts-v2.json`：MCP、notify 或浏览器宿主仍引用副本，或者无法可靠读取、
解码配置时，都会保留目录；过去批准过清理也不能跳过检查。工具不会自动改写这些配置。
发现疑似历史或第三方目录 `codex-localized` 时仅提示，不自动删除。
移动到回收站不立即释放空间，确认不再需要后再自行清空。

### 调试用的命令行开关

```
--launch-zh                 默认路线（注入 → 失败回退补丁）
--launch-zh-inject-only     只走注入，不回落
--launch-zh-patch-only      只走磁盘补丁
--self-test                 构建期自检
--diagnostics               打印探测到的安装信息
--diagnose-inject           注入起不来时用：只读收集原因，见下
```

### `--diagnose-inject`

有些机器上**运行时注入永远起不来** —— 直接启动
`C:\Program Files\WindowsApps\...\ChatGPT.exe` 报"拒绝访问"，于是那台机器
只能用约 2 GB 的本地化副本。这个命令**什么都不改、也不启动 Codex**，
只把能解释"为什么被拒绝"的事实一次收齐：

- 包是注册给**哪个 Windows 账户**的（`Get-AppxPackage`，当前用户 + 所有用户）
- exe 与安装目录的 **ACL**（能不能 Execute）、读权限探测
- **Smart App Control**、**代码完整性策略**、**AppLocker**、杀毒软件
- 日志里最近的 `inject.*` 记录（含异常类型与 HRESULT）

输出同时写进 `%LOCALAPPDATA%\CodexZhLauncher\logs\launcher.log`，
让用户把那个文件发回来即可。

---

## 更新后汉化还在吗

**默认路线（运行时注入）：永远在，而且永远是最新版。**

汉化是在 Codex 跑起来之后注入的，所以它作用在**当前正在跑的那个版本**上 ——
Codex 什么时候更新，下次打开就是最新版 + 中文。**不需要任何"重打"。**

**回退路线（磁盘补丁）：汉化打在"复制那一刻的版本"上**，所以：

| | 界面汉化（改 asar） | 菜单汉化 |
| --- | --- | --- |
| **商店版**（`store-copy`） | 还在（副本是独立目录，商店更新碰不到它），**但停在旧版本** | 不受影响 |
| **官网版 / 便携版**（`direct`） | 更新会覆盖 `app.asar` → **失效** | 不受影响 |

重跑一次工具即可跟上（`-Install` 会比对 `state.json` 记录的版本与当前源安装版本，
不一致就重做副本 + 重打补丁）。

> 这正是引入运行时注入的原因：磁盘补丁那条路会在 Codex 升级后
> **让用户停在旧版而毫无察觉** —— 界面上没有新版本的内容。

---

## 项目结构

| 路径 | 说明 |
| --- | --- |
| `localize/` | 旧 PowerShell 实现（**历史参考，不参与构建**） |
| `src/` | Windows 桌面端（C# / WPF，无 XAML，UI 全部代码构建） |
| `macos/` | macOS 端（Swift）—— **本分支未适配，仍是上游原样** |
| `shared/` | 注入载荷（`i18n-bootstrap.js`、`locale-script.js` 等）—— **运行时注入路线正在使用** |
| `scripts/` | 构建 / 打包 / 发布：`publish.ps1`、`release.ps1`、`verify-version.ps1`、`package.py` |
| `docs/` | [版本与发布规范](docs/VERSIONING.md)、[发布指南](docs/PUBLISHING.md)、使用说明模板 |

---

## 明确不做的事

默认**不联网、不写注册表**：不下载、不装服务 / 计划任务、不读凭据、
**不修改 `C:\Program Files\WindowsApps\` 里的任何原版文件**。

两个例外，都写在明处：

- **联网**：只有**你自己点**「关于与更新 → 检查更新」时才会向本仓库的
  GitHub API 查一次版本号；点「立即更新」才会下载并校验新版本。
  **工具启动时不发起任何请求。**
- **注册表**：为修任务栏图标（未打包启动会让它退化成一张白纸），会在
  `HKCU\Software\Classes\AppUserModelId\com.openai.codex` 下写 `DisplayName`
  与 `IconUri`。**只此一个键、只在当前用户下**，删掉即恢复原样。

上游的自动更新早已在本分支停用 —— 它指向原作者仓库，留着会把用户的工具
覆盖成上游版本，而那一套在新版 Codex 上已经用不了。

> **1.2.2 及更早的版本不会自动更新**：那些版本里的更新检查是写死关闭的。
> 需要手工换一次 1.3.0，之后才能用上这个能力。
