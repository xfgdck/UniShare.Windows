# UniShare (UniShare.Windows) - Agent 指南与架构规范

> **致后续接管本项目的 AI 助手**：
> 请务必在开始任何开发任务前**完整阅读本规范**。本文档记录了项目的核心定位、最新代码架构、关键技术实现以及严格的开发准则。

---

## 一、 项目背景与核心定位 (Project Vision)

### 1.1 项目定义
* **项目名称**：UniShare (`UniShare.Windows`)
* **解决方案入口**：[UniShare.sln](UniShare.sln)
* **核心定位**：专为 Windows 10/11 打造的**独立、轻量级、零系统污染**的局域网 SMB 文件共享桌面应用。基于纯用户态协议栈与虚拟账户体系，彻底解决 Windows 原生共享（`LanmanServer`）账号污染、双重权限地狱、报错繁多以及局域网多设备（Android/Windows/安卓电视）自发现困难等痛点，以现代 SMB 2.x/3.x 协议为主打，同时保留对旧设备的按需兼容支持。

### 1.2 核心设计理念
1. **现代高速协议主导与多端流媒体优化 (SMB 2.x / 3.x)**：
   * 引擎默认全局启用现代 **SMB 2.x (2.0.2 / 2.1)** 与 **SMB 3.x (3.0 / 3.0.2 / 3.1.1)** 协议栈，针对局域网大文件互传与 4K/8K 媒体流分段 Seek 做了深度合规与优化，全面服务现代手机、平板、PC 与智能电视。
   * **旧协议按需兜底（非核心重点）**：针对极少数仍受限于 SMB 1.0 的老旧设备，支持在单个共享目录上按需勾选开启（`EnableSmb1`）作为兼容性兜底，避免全局开启带来的安全敞口。
2. **纯用户态虚拟账户隔离 (Zero System Pollution)**：
   * 绝不向 Windows 本地 SAM 数据库注册任何真实系统账户。
   * 每个共享目录维护独立的访问用户列表 (`List<ShareUserPermission>`) 及读写权限，并可独立控制是否允许匿名（Guest）访问。
3. **多维局域网全生态自发现**：
   * 集成 **mDNS (RFC 6762/6763)** 与 **WS-Discovery**，让 Android 设备、安卓智能电视（Kodi/VLC）以及 Windows 资源管理器均可零配置免输 IP 自动发现。
4. **无感端口接管与无损还原**：
   * 启动服务时自动检测并释放被系统内核驱动占用的 TCP 445 端口；停止服务或退出应用时自动逆序恢复 Windows 原生 `LanmanServer` 服务链，不留系统残留。

---

## 二、 核心技术架构与模块说明

### 2.1 技术栈选型
* **开发语言与运行时**：C# / .NET 8 (`net8.0-windows`)
* **桌面 UI 框架**：WPF + `WPF-UI` (4.3.0，Fluent Design 深色主题) + `System.Windows.Forms` (用于 `NotifyIcon` 系统托盘与文件夹选择对话框)
* **核心 SMB 协议栈**：Vendor 模式主仓源码纳管的 `SMBLibrary`（遵循 LGPL v3，经官方标准与多设备自适应认证深度重构，直接由 `UniShare.sln` 编译）
* **系统服务控制**：`System.ServiceProcess.ServiceController` (10.0.12) + 独立后台 Windows 服务 `UniShareService`（`LocalSystem`，实现无需用户登录开机自启）

### 2.2 工程目录结构
```text
UniShare.Windows/
├── UniShare.sln                        # 解决方案入口
├── AGENT.md                            # AI 开发与架构交接全局规范（本文档）
├── README.md                           # 面向终端用户的使用说明文档
├── LICENSE                             # 根目录许可证 (GPLv3 + SMBLibrary LGPLv3 声明)
├── SMBLibrary\                         # 底层纯托管 SMB 协议栈源码 (Vendor 纳管，LGPL v3)
│   ├── SMBLibrary\                     # SMB 1.0/2.x/3.x 与 NTLM/SPNEGO 协议实现
│   ├── SMBLibrary.Win32\               # Windows 本地安全与文件系统支撑
│   ├── SMBLibrary.Tests\               # 官方协议合规性单元测试套件
│   ├── Utilities\                      # 字节转换与加解密算法工具
│   └── License.txt                     # GNU LGPL v3 许可证书
├── scripts\
│   ├── Build-Installer.ps1             # 阶段五一键自动化构建与 Inno Setup 安装包打包脚本
│   ├── Run-StabilityTest.ps1           # 阶段四自动化稳定性与并发读写压力测试脚本
│   └── installer.iss                   # Inno Setup 6 专业安装向导脚本 (内置 .NET 8 自动检测与下载安装)
└── src\
    ├── UniShare.Core\                  # 核心业务逻辑与 SMB 引擎类库
    │   ├── Models\
    │   │   └── ServerModels.cs         # 配置模型 (ServerConfig, ShareConfig, ShareUserPermission 等)
    │   ├── Discovery\                  # 局域网设备自发现服务 (mDNS + WS-Discovery + NetBIOS)
    │   │   ├── MdnsDiscoveryServer.cs  # RFC 6762/6763 mDNS 响应器 (_smb._tcp.local)
    │   │   ├── WsDiscoveryServer.cs    # Windows 资源管理器网络邻居探测响应器 (UDP 3702)
    │   │   ├── NetBiosDiscoveryServer.cs # NetBIOS (NBNS) 响应器 (UDP 137，服务安防摄像头与旧设备)
    │   │   ├── NetworkDiscoveryService.cs # 自发现服务统筹生命周期管理
    │   │   └── DiscoveryHelper.cs      # 局域网有效 IPv4 地址过滤与提取
    │   ├── Service\                    # 后台 Windows 服务运行时、SCM 管理与命名管道 IPC
    │   │   ├── ServiceConstants.cs     # 服务名、管道名、可执行文件名常量
    │   │   ├── IpcProtocol.cs          # 长度前缀 UTF-8 JSON 消息帧与状态快照模型
    │   │   ├── IpcPipeServer.cs        # 受 ACL 保护（仅 SYSTEM/Administrators）的命名管道服务端
    │   │   ├── IpcPipeClient.cs        # 桌面端命名管道客户端
    │   │   ├── ServiceHelper.cs        # SCM 启停/自启类型读写与旧版计划任务清理
    │   │   └── ServiceRuntime.cs       # 无界面 SMB 服务运行时（配置单一写入、445 接管、热重载、还原）
    │   ├── ConfigManager.cs            # config.json 持久化（%ProgramData%\UniShare、ACL 收紧、DPAPI 加密密码、损坏自动备份恢复、旧版迁移）
    │   ├── ShareAccessEvaluator.cs     # 纯逻辑权限判定、全局用户密码映射与同名冲突检测、SMB1 需求计算（单测覆盖）
    │   ├── SmbServerEngine.cs          # SMB 服务端生命周期、认证回调、按共享名实时查询的权限拦截与热重载
    │   ├── PortHelper.cs               # TCP 445 端口占用诊断、三级内核驱动链接管、系统 SMB 原始状态记录与按原样还原
    │   ├── FirewallHelper.cs           # 防火墙入站放行规则（程序规则 + WSD 元数据端口，所有网络类型）
    │   ├── DpapiHelper.cs              # DPAPI (LocalMachine) 加解密封装
    │   └── CrashLogger.cs              # 未处理异常落盘 (%ProgramData%\UniShare\logs\crash.log)
    ├── UniShare.Core.Tests\            # Core 单元测试 + 真实引擎端到端集成测试（高位端口，验证认证/权限/热重载）
    ├── UniShare.Service\               # 后台 Windows 服务宿主（生成 UniShare.Service.exe，支持未登录开机自启）
    │   ├── Program.cs                  # SCM ServiceBase 入口与 --console 调试模式
    │   └── UniShareWindowsService.cs   # 服务生命周期（OnStart/OnStop/OnShutdown）
    ├── UniShare.Server\                # 命令行无头宿主程序（供调试或控制台运行）
    │   └── Program.cs
    ├── UniShare.StressTest\            # 阶段四稳定性、4K流媒体Seek、海量小文件并发与内存/句柄压测工具
    │   └── Program.cs
    └── UniShare.UI\                    # WPF 现代桌面客户端（主交付工程，生成 UniShare.exe）
        ├── App.xaml / App.xaml.cs      # 应用入口，单实例检测，支持 --minimized 命令行静默启动参数
        ├── MainWindow.xaml / .cs       # 外壳窗口：左侧窄导航（共享 / 设置 / 关于）+ 页面内容区、系统托盘、前台唤醒
        ├── Resources        │   └── Theme.xaml              # 固定浅色主题的语义色、字号、卡片 / 标签 / 导航项等共用样式
        ├── Services        │   ├── ServerHost.cs           # 服务宿主：配置、引擎、445 端口、启停与热重载（串行化）、共享增删改、网络变化、退出还原
        │   ├── IDialogService.cs       # 弹窗抽象与 MessageDialog 实现，视图模型通过它弹窗 / 选文件夹 / 打开共享编辑框
        │   └── UpdateChecker.cs        # 手动检查更新：查询 GitHub Releases 最新版本（不做自动检查）
        ├── Helpers        │   ├── SingleInstanceHelper.cs # 全局 Mutex 与命名事件单实例互斥，唤醒已存实例至前台
        │   ├── AutoStartHelper.cs      # 基于 Windows 任务计划程序 (HighestAvailable) 的免弹窗开机自启
        │   └── NetworkHelper.cs        # 网卡 IP 查询与展示工具
        ├── ViewModels        │   ├── ShellViewModel.cs       # 导航项与当前页面，创建 ServerHost 及各页面视图模型
        │   ├── SharesViewModel.cs      # “共享”页：状态横幅与启停、共享列表、新建 / 编辑 / 移除 / 打开
        │   ├── ShareItemViewModel.cs   # 共享卡片：标签、图标色块编号
        │   ├── ShareEditorViewModel.cs # 新建 / 编辑共享表单、保存前校验与结果生成
        │   ├── SettingsViewModel.cs    # “设置”页：开机自启、局域网自发现
        │   ├── AboutViewModel.cs       # “关于”页：版本号、手动检查更新、打开 GitHub 项目主页
        │   ├── ViewModelBase.cs        # INotifyPropertyChanged 基类
        │   └── RelayCommand.cs         # UI 线程直接调度的 ICommand 实现
        └── Views            ├── Pages\SharesPage.xaml   # “共享”页视图
            ├── Pages\SettingsPage.xaml # “设置”页视图（CardControl + ToggleSwitch）
            ├── Pages\AboutPage.xaml    # “关于”页视图
            ├── ShareEditorDialog.xaml  # 新建 / 编辑共享对话框（绑定 ShareEditorViewModel）
            └── MessageDialog.xaml/.cs  # 自定义 Fluent 模态消息/确认弹窗（替代原生 MessageBox）
```

### 2.3 核心机制详解

#### 1. Windows 445 端口三级驱动链释放与还原 ([`PortHelper.cs`](src/UniShare.Core/PortHelper.cs))
Windows 下 TCP 445 端口由 `LanmanServer` 及内核驱动 `srv2.sys`、`srvnet.sys`（PID 4 `System` 进程）共同锁定：
* **释放顺序 (`ReleasePort445`)**：
  1. `sc.exe config LanmanServer start= disabled`
  2. `sc.exe stop LanmanServer`
  3. `sc.exe stop srv2`
  4. `sc.exe stop srvnet`
  5. 轮询 `CanBindPort(445)` 确认端口真正释放。
* **原始状态记录 (`CaptureSystemSmbState`)**：首次改动系统服务前，从注册表 `HKLM\SYSTEM\CurrentControlSet\Services\LanmanServer` 读取 `Start` / `DelayedAutostart` 及当前运行状态，持久化到 `ServerConfig.SystemSmbBackup`（异常退出后仍保留，下次启动不会重复记录）。端口本就空闲时不改动、不记录、不还原。
* **按原样还原 (`RestoreSystemSmb`)**：`sc config LanmanServer start= <原启动类型>`；仅当原本处于运行状态时才依次 `start srvnet / srv2 / LanmanServer`。原本禁用/停止的保持原样。还原后清空记录。
* **生命周期联动**（[`ServerHost.cs`](src/UniShare.UI/Services/ServerHost.cs)）：
  * 软件启动即接管 445；“停止服务”**不还原**，445 由 `PortReservation` 继续持有，防止系统驱动重新夺取；
  * 退出程序（托盘退出 / 注销关机 `OnExit`）以及致命未处理异常（`AppDomain.UnhandledException`）时还原；`ShutdownAndRestore` 幂等，仅首次生效；
  * 卸载时安装包调用 `UniShare.exe --restore-system-smb`（无界面还原模式）按记录还原；
  * 从旧版本升级（检测到安装目录旧配置迁移）且 LanmanServer 处于禁用时，视为旧版本遗留，按系统默认（自动+运行）还原。

#### 2. 共享权限与防呆校验机制 ([`SmbServerEngine.cs`](src/UniShare.Core/SmbServerEngine.cs) & [`ShareEditorViewModel.cs`](src/UniShare.UI/ViewModels/ShareEditorViewModel.cs))
* **默认安全策略**：新建共享时默认 `AllowGuest = false`、`EnableSmb1 = false`。
* **保存前强校验**（路径、名称、访问方式等错误以字段下方红字提示，不再弹窗；只有需要用户决定的情况才弹确认框）：
  * 校验共享名称合法性与唯一性（禁止重名或相同物理路径重复挂载）。
  * 拦截“未点击添加按钮但用户名输入框仍有残留文本”的误操作，提示用户先点击“添加”或清空输入框。
  * 禁止创建既没有添加任何访问用户、又未开启匿名访问的无权限共享。
  * 共享名禁止 `" / \ [ ] : | < > + = ; , * ?` 及控制字符、长度 ≤ 80，禁止 `IPC$` / `ADMIN$` / `PRINT$` / `X$` 系统保留名；目录不存在时询问是否创建，共享整个磁盘分区时二次确认；添加空密码用户时提示 Windows 客户端默认拒绝空密码网络登录。
  * **同名用户密码一致性**：NTLM 认证发生在 TreeConnect（选择共享）之前，同一用户名在所有共享中只能有一个密码。对话框通过 `ShareAccessEvaluator.FindPasswordConflict` 拦截同名不同密码；引擎遇到遗留冲突数据时保留首个密码并记录 Error 日志。
* **运行时权限拦截 (`FileSystemShare.AccessRequested`)**：
  * 回调只携带共享名与挂载路径，每次请求都从引擎当前的 `m_activeShares` 表查询最新配置，再交给 `ShareAccessEvaluator.Evaluate` 判定。因此热重载后**已建立 TreeConnect 的旧连接也立即按新权限判定**；共享被移除或物理路径变更后，旧连接的访问一律拒绝。
  * 认证回调 `GetUserPasswordHandler`：已知用户返回密码；未知用户返回 `null`——存在开放匿名的共享时由协议栈建立 Guest 会话（用户名 `Guest`，按各共享匿名权限判定），否则 `LOGON_FAILURE`。
  * `IsReadOnly` 属性根据用户列表和匿名开关的综合写权限自动计算，用于 UI 状态徽章展示。
* **热重载与服务操作串行化**：引擎始终使用 `ConfigManager.Clone` 生成的配置快照；SMB 1.0 开关变化无法热重载（`ReloadConfig` 返回 false），自动改为重启服务。`ServerHost` 中所有启动/停止/重启/热重载经 `SemaphoreSlim` 串行执行（`RunServiceOperationAsync`），忙碌期间的增删改共享会排队生效而不会被丢弃。引擎不再自动创建缺失的共享目录（移动硬盘未接入时跳过挂载并记录警告）。

#### 3. 配置存储、服务状态记忆与免 UAC 开机自启 ([`ConfigManager.cs`](src/UniShare.Core/ConfigManager.cs) & [`AutoStartHelper.cs`](src/UniShare.UI/Helpers/AutoStartHelper.cs))
* **配置位置与安全**：`%ProgramData%\UniShare\config.json`，目录 ACL 仅 SYSTEM 与 Administrators 可访问，所有者强制改为 Administrators（防止普通用户抢先创建目录后凭所有者身份改回 ACL），目录为符号链接/联接点时拒绝写入；密码无法解密（如配置复制自其他电脑）时置空并弹窗列出受影响用户，不会被当作配置损坏而重置；密码以 DPAPI (LocalMachine + 固定熵) 加密存为 `PasswordProtected`，内存中仍为明文 `Password`；写入采用临时文件原子替换。首次运行自动迁移安装目录下的旧版 `config.json` 并删除旧文件；旧版明文密码加载后立即加密重写。
* **损坏恢复**：`LoadOrRecover` 读取失败时把原文件备份为 `config.json.corrupt-<时间>.bak` 并以默认配置启动，主窗口弹窗提示；未处理异常记录到 `%ProgramData%\UniShare\logs\crash.log`。
* **运行状态持久化**：`ServerConfig.IsServiceEnabled` 记录用户最后一次是处于“启动”还是“停止”状态，软件重启后自动按上次状态恢复。
* **后台 Windows 服务与未登录开机自启**（`UniShare.Service` + `UniShare.Core/Service/`）：
  * 安装包注册 `UniShareService`（`LocalSystem`，默认 `start= auto`，配置 SCM 故障自动重启），在 Windows 开机阶段即运行于 Session 0，**无论用户是否登录、是否注销或切换用户，共享服务均持续运行**；`binPath` 带转义引号防止空格路径问题。
  * 桌面端 `UniShare.UI` 与后台服务通过受 ACL 保护的本地命名管道 `UniShare_Service_Ipc_v1`（仅 `SYSTEM` 与 `Administrators` 可访问）通信，后台服务作为 `config.json` 的单一写入者避免并发覆盖。
  * “设置 → 开机自动启动”在服务模式下直接读写 `UniShareService` 的 SCM 启动类型（`auto` / `demand`）；安装及升级时自动清理旧版 `UniShare_AutoStart` 登录计划任务。
  * 服务 `OnStop`（`net stop` / 卸载 / 托盘“停止服务并退出”）按 `SystemSmbBackup` 还原系统原生 `LanmanServer`；系统关机 `OnShutdown` 时仅在服务非 `auto` 启动时还原，避免下次开机与本服务争抢 445 端口。
  * 托盘菜单保持原有“打开 UniShare / 退出程序”两项；点击关闭按钮隐藏到托盘且后台服务持续运行，注销或切换用户不中断共享；点击“退出程序”确认后停止后台服务并还原系统共享。未安装服务时（如本地开发直接运行），`ServerHost` 自动回退为进程内 `ServiceRuntime` 单机模式（保留 `AutoStartHelper` 作为兼容回退）。
* **防火墙**：系统“文件和打印机共享”规则只放行 System 进程，因此安装包与程序启动时（`FirewallHelper.EnsureRules`，路径不一致则重建）添加 `UniShare`、`UniShare Service` 程序入站规则及 `UniShare WSD Metadata`（TCP 5357/5358/5359/8765，http.sys 承载）端口规则，作用于所有网络类型（域 / 专用 / 公用）。Windows 连接新网络时默认标记为“公用网络”，若只放行专用网络，家庭网络常被静默拦截，因此按产品决策不做区分；程序启动时会把旧版本创建的“仅专用 / 域”规则统一更新为所有网络类型。卸载时删除。
* **网络变化**：订阅 `NetworkChange` 事件，合并 2 秒后刷新网卡列表，并重启自发现服务以重新加入各网卡多播组、宣告新地址。引擎内自发现的启动、停止、开关与刷新由同一把锁串行化，保证服务停止后不会被延迟启动或刷新重新拉起。网卡地址查询带 5 秒缓存（网络变化时失效）。
* **退出保护**：服务操作进行中时托盘“退出”会提示稍候，避免还原系统服务的同时仍有新引擎绑定 445。

#### 4. UI 规范与细节约定
* **分层约定**：页面只绑定视图模型；视图模型通过 `ServerHost` 操作服务、通过 `IDialogService` 弹窗，不直接创建窗口或调用 `MessageDialog`。界面不展示运行日志，`ServerHost.Log` 仅输出到调试器，未处理异常仍由 `CrashLogger` 落盘。
* **主题与样式**：固定浅色主题（`ThemesDictionary Theme="Light"`）。颜色、字号、卡片、标签、导航项统一定义在 [`Theme.xaml`](src/UniShare.UI/Resources/Theme.xaml)，页面中不写死十六进制颜色。整体为“柔和色块”风格：浅灰画布 + 白色 12px 圆角卡片；“共享”页顶部是随状态变色的横幅（开启绿 / 关闭灰 / 处理中琥珀），共享目录为一张卡片：灰色表头（标题、数量、浅色“新建共享”按钮）+ 白色列表行（行首图标色块按共享名稳定轮换五种颜色），打开 / 编辑 / 移除收在每行“⋯”菜单；设置与关于页为“图标色块 + 标题 + 右侧控件”的行；新建 / 编辑共享弹窗保持原有的文字与布局（分区卡片 + 复选框，校验以弹窗提示），仅配色跟随主题。标签语义：可读写用蓝色、匿名访问用琥珀色提醒、只读与兼容旧设备用中性灰。
* **面向普通用户的文案**：界面（含状态栏、弹窗、标签）不出现端口号、TCP、SMB 版本、驱动、NetBIOS/mDNS 等技术术语，用“共享服务”“兼容老旧设备”等通俗说法；启动失败等技术细节写入 `crash.log`，界面只提示处理办法。设置项尽量不加说明小字。
* **检查更新**：仅在“关于”页由用户手动点击检查，程序不做任何自动检查或后台联网。
* **去品牌化文案**：界面所有描述文本严禁出现特定硬件品牌名（如海康、萤石、小米、Mac 等），统一使用通用设备表述（如“手机、电脑、智能电视等设备”、“兼容旧协议设备”）。
* **弹窗统一**：所有提示与确认弹窗均使用 [`MessageDialog`](src/UniShare.UI/Views/MessageDialog.xaml.cs)（轻提示使用无按钮、超时自动关闭的 `MessageDialog.ShowToast`），禁止直接调用系统原生 `System.Windows.MessageBox.Show`。
* **滚动条与边框间距**：在包含卡片边框的 `ScrollViewer` 中，外层 `ScrollViewer` 与内层容器需分离右侧 `Margin`/`Padding`，防止悬浮滚动条遮挡卡片圆角右边框。
* **按钮即时响应与视觉权重**：[`RelayCommand.cs`](src/UniShare.UI/ViewModels/RelayCommand.cs) 直接维护事件处理器并通过 `Application.Current.Dispatcher` 触发 `RaiseCanExecuteChanged`，避免后台任务切换 `IsBusy` 时按钮状态延迟刷新；状态横幅中“关闭共享”采用 `Secondary` 次级样式、“开启共享”为 `Primary`，共享卡片“移除”收在“⋯”菜单中防止误点，仅在二次确认弹窗中使用 `Danger` 警示色，避免大面积红色喧宾夺主。
* **应用图标与视觉统一**：应用图标为原创几何飞鸟设计（象牙白身躯、松青羽翼配暖琥珀衬色、珊瑚红眼点、嘴衔分叉小树枝与嫩芽），采用 22% 圆角的纯白底座（小鸟图案等比例放大至底座边界，左右两侧完全无缝隙贴边，搭配细腻边界与柔和底阴影，在明暗主题下均清晰扎实），包含 16×16 至 256×256 完整分辨率，位于 [`icon.ico`](src/UniShare.UI/Assets/icon.ico)。



#### 5. 局域网设备自发现广播机制 ([`Discovery/`](src/UniShare.Core/Discovery/))
* **双栈广播协同**：在 [`NetworkDiscoveryService.cs`](src/UniShare.Core/Discovery/NetworkDiscoveryService.cs) 统一统筹管理 mDNS 与 WS-Discovery，伴随 SMB 服务生命周期自适应启停（支持在“设置”页动态开关）：
  * **mDNS (`_smb._tcp.local`)**：基于 RFC 6762/6763 在 UDP 5353 多播组 `224.0.0.251` 广播 PTR、SRV、TXT 与 A 记录，服务于 Android 设备及安卓智能电视（Kodi/VLC 等），实现零配置免输入 IP 发现。停止时主动发送 TTL=0 Goodbye 包清空客户端缓存。
  * **WS-Discovery (`pub:Computer`)**：在 UDP 3702 多播组 `239.255.255.250` 监听并响应 Windows 资源管理器发起的 Probe 及 Resolve 探测，宣告 `pub:Computer` 与 `wsdp:Device`，使本机直接呈现在其他 Windows 电脑的“网络”邻居列表中。
  * **NetBIOS (UDP 137/138)**：仅对本机名的 `<00>`/`<20>` 名称查询作答，NBSTAT 响应通配名 `*` 与本机名；HostAnnouncement 按 RFC 1002 §4.4.1（14 字节数据报头含 DGM_LENGTH/PACKET_OFFSET）与 [MS-BRWS] 2.2.1（32 字节定长段，BrowserConfigVersion 0x0F/0x01）构造，SMB_COM_TRANSACTION 带 3 个 Setup 字（Mailslot Write），逐网卡向子网定向广播。
* **多网卡**：三套服务均通过 `DiscoveryHelper.GetLocalInterfaceAddresses` 在每个有效网卡上加入多播组、逐网卡发送宣告（`MulticastInterface`），回复中的地址（mDNS A 记录、WSD XAddrs、NBNS 地址/MAC）按收到请求的网卡或请求方所在子网选择。
* **mDNS 合规要点**：PTR 共享记录不设 cache-flush 位；QU 查询单播回复；源端口非 5353 的传统查询单播回复并回显 ID/问题段、TTL ≤ 10；同网卡多播回复间隔 ≥ 1 秒；TXT 为空串；支持 `_services._dns-sd._udp` 枚举；名称解析支持压缩指针。
* **WS-Discovery 合规要点**：使用 XmlReader（禁用 DTD）解析 SOAP；Probe 仅在未指定 Types 或所有类型均属于 `wsdp:Device` / `pub:Computer` 且未指定 Scopes 时匹配（不再响应打印机、ONVIF 摄像头等探针）；多播 Probe 回复随机延迟 0~500ms；元数据 GetResponse 按请求使用的 WS-Addressing 版本回复。
* **安全端口复用**：三套 UDP 监听均显式配置 `ReuseAddress = true`，安全兼容系统已有网络组件，并附带完善超时防护。

#### 6. 长期稳定性实测与流媒体优化套件 ([`UniShare.StressTest`](src/UniShare.StressTest/Program.cs))
* **4K/8K 媒体流 Seek 压测**：测试生成带确定性指纹的大文件，分配多线程进行高频随机 Seek + Range 读取，压测实测吞吐达 13,000+ MB/s，IOPS 达 34,000+ ops/sec，p99 延迟 < 1ms，校验错误为 0。
* **海量小文件高并发吞吐**：多线程并发写入 1,000+ 小文件（8KB~64KB）并逐个进行 SHA-256 哈希比对校验与安全清理，处理速率超 7,000 operations/sec，零损坏零悬挂。
* **内存与系统句柄长效监测**：自动化连续混合读写压测中，实时跟踪工作集内存与系统句柄指标，验证内存平稳无持续攀升、句柄净增合规，无任何泄露隐患。
#### 7. 单实例互斥与前台唤醒机制 ([`SingleInstanceHelper.cs`](src/UniShare.UI/Helpers/SingleInstanceHelper.cs))
* **会话互斥体 (`Mutex`)**：采用 `UniShare_SingleInstance_Mutex` 防止多实例并发启动导致的 TCP 445 端口冲突与配置覆盖，自动兼容异常退出的 `AbandonedMutexException`。
* **双通道唤醒机制**：
  * **命名事件 (`EventWaitHandle`)**：主实例后台常驻线程监听 `UniShare_SingleInstance_Activate_Event`，一旦触发立即向 UI 调度器派发恢复指令。
  * **Win32 广播消息 (`RegisterWindowMessage`)**：注册 `UniShare_ActivateWindow_Message` 并在主窗口 Hook 中捕获，结合 `ChangeWindowMessageFilter` 跨越 UIPI 隔离。
* **焦点抢占防拦截置顶 (`RestoreAndActivate`)**：
  * 针对 Windows 10/11 系统的前台锁定限制，调用 `AllowSetForegroundWindow` 显式移交权限。
  * 窗口恢复时结合 `AttachThreadInput` 挂接前台线程输入队列，通过 `BringWindowToTop` + `ShowWindow(SW_RESTORE)` + `SetForegroundWindow` 保证从托盘或最小化状态平滑恢复并聚焦于最前台。

#### 8. 轻量级 Inno Setup 安装包与运行库智能补全 ([`scripts/installer.iss`](scripts/installer.iss) & [`scripts/Build-Installer.ps1`](scripts/Build-Installer.ps1))
* **超轻量体积 (仅 ~4.3MB)**：采用框架依赖发布搭配 Inno Setup 6 `lzma2/ultra64` 固实压缩，相比百兆自包含方案下载体验极速。
* **运行库智能补全与全流程进度指示**：安装向导通过 `FindFirst` 遍历 `%ProgramFiles%\dotnet\shared\Microsoft.WindowsDesktop.App\8.*` 及注册表探测目标机器运行库；若缺失，通过内置 `CreateDownloadPage` 自动拉取微软官方直链 (`aka.ms/dotnet/8.0/windowsdesktop-runtime-win-x64.exe`) 展示下载进度，下载完成后立即切换至 `CreateOutputProgressPage` 状态并以 `/passive /norestart` 弹出微软原生安装进度条窗口，全程无静止卡顿感。
* **全程管理员权限与直接启动**：`PrivilegesRequired=admin` 结合 `InitializeSetup` 强校验管理员权限启动；安装结束前勾选“运行 UniShare”时通过 `runascurrentuser` 继承管理员上下文，避免权限降级或二次提权失败。
* **运行库检测**：目录探测 `8.*` 之外，注册表回退仅在 `sharedfx\Microsoft.WindowsDesktop.App` 下存在 `8.` 开头的版本值时才视为已安装。
* **防火墙**：安装时添加 / 卸载时删除 `UniShare` 与 `UniShare WSD Metadata` 入站规则（见第 3 节）。
* **无损卸载与系统保护**：控制面板卸载时结束界面进程、清理旧版计划任务自启动项，通过 `net stop UniShareService` 同步等待服务停止（触发 `OnStop` 按记录还原系统共享服务）并 `sc delete UniShareService`，再以 `UniShare.exe --restore-system-smb` 作为兜底还原，最后删除 `UniShare` / `UniShare Service` / `UniShare WSD Metadata` 防火墙规则。`%ProgramData%\UniShare` 下的配置（密码已加密）保留，便于重装后沿用。

#### 9. 官方协议规范深度合规与自适应认证机制 ([`SMBLibrary/`](SMBLibrary/) & [`src/UniShare.Core/`](src/UniShare.Core/))
* **[MS-SMB2] Section 3.3.5.3.2 & 2.2.4 (多协议 0x02FF 通配协商响应合规)**：
  * 对 `"SMB 2.???"` (0x02FF) 协商响应严格遵从规范：`Capabilities MUST be 0`、`MaxTransactSize/MaxReadSize/MaxWriteSize MUST be 0`、`SecurityBuffer MUST be empty` (offset=0, length=0)，彻底解决原代码下发非零 Capabilities 导致严格客户端（如部分嵌入式/安防设备）在 SMB2 握手阶段直接中断连接的致命缺陷。
  * 增加大小写不敏感方言比对及 SMB 3.0.2 / SMB 3.1.1 客户端的最大公共方言回退兼容。
* **[MS-NLMP] Section 2.2.1.3 (NTLM 编码自适应解码)**：
  * 在 [`AuthenticateMessage.cs`](SMBLibrary/SMBLibrary/Authentication/NTLM/Structures/AuthenticateMessage.cs) 依据 `NegotiateFlags` 动态分支：若未设置 `NTLMSSP_NEGOTIATE_UNICODE` 则采用 OEM/ANSI 字符集解码用户名、域名及工作站名，避免将未协商 UNICODE 的老旧或轻量客户端账号解码为乱码导致鉴权失败。
* **[MS-NLMP] Section 3.3.2 & 3.1.5.1.2 (NTLMv2 域变体候选集自适应探测与账号前缀容错)**：
  * 在 [`IndependentNTLMAuthenticationProvider.cs`](SMBLibrary/SMBLibrary/Authentication/NTLM/IndependentNTLMAuthenticationProvider.cs) 支持候选域探测：依序回退客户端显式 Domain、大写 `ToUpperInvariant`、Challenge TargetName/计算机名、空字符串 `""` 以及从客户端 `AV_PAIR` TargetInfo 中提取的机器/域名。
  * 业务层 [`SmbServerEngine.cs`](src/UniShare.Core/SmbServerEngine.cs) 与认证层全面支持 `DOMAIN\user` 及 `user@domain` 剥离提取 `bareName` 归一化比对。
* **RFC 4178 Section 4.2.1 (SPNEGO 扩展与原生 NegTokenInit 兼容)**：
  * 在 [`SimpleProtectedNegotiationTokenInit.cs`](SMBLibrary/SMBLibrary/Authentication/GSSAPI/SPNEGO/SimpleProtectedNegotiationTokenInit.cs) 移除遭遇 `ReqFlags (0xA1)` 抛出未实现异常的隐患，兼容 DER 扩展并支持无 0x60 ApplicationTag 包装的原生报文解析。
* **OASIS WSDD 1.1 与 2005/04 双协议栈 ([`WsDiscoveryServer.cs`](src/UniShare.Core/Discovery/WsDiscoveryServer.cs))**：
  * 根据客户端探针命名空间动态响应，兼容 OASIS 1.1 (`http://docs.oasis-open.org/ws-dd/ns/discovery/2009/01`) 与 2005/04，确保 Windows 网络邻居各版本客户端秒级发现。

---

## 三、 AI 开发者行为准则 (Strict Rules for AI)

任何接手本项目的 AI 助手必须严格遵循以下原则：

### 3.1 零假设原则 (Zero-Assumption Principle)
1. **禁止凭记忆盲猜**：涉及第三方库 API 签名、Windows 网络驱动行为、SMB 协议交互规范时，必须先查阅代码或使用搜索工具联网验证最新官方规范。
2. **禁止假定已知**：任何外部事实未经核实前，一律视为可能已变更。

### 3.2 方案决策与用户确认原则
* 涉及架构路线选择、破坏性重构、或存在多种实现替代方案时，**必须列出各方案的优缺点并等待用户选择**，严禁替用户擅自做主。
* 修改涉及系统网络配置、系统驱动或安全软件可能拦截的操作时，必须向用户清晰说明原理与影响。

### 3.3 最小范围与代码边界原则
* 严格遵循任务直接关联文件的最小修改原则，严禁漫无目的地遍历或读取与当前任务无关的源文件。
* 保持注释与文档完整性，不得删除既有的业务逻辑注释。

### 3.4 Git 提交与推送准则 (Git Commit & Push Guidelines)
1. **指令驱动提交（严禁私自提交）**：未经用户在当前对话中明确给出“提交”、“commit”、“推送”、“push”等明确指令前，**严禁自动运行 `git commit` 或 `git push`**。代码或文档修改完成后，只需清晰指出改动点，等待用户给出指令。
2. **提交与推送一体化执行**：一旦用户明确给出提交指令（如“提交”、“commit”、“push”等），在完成 `git commit` 后，**必须紧接着执行 `git push` 同步推送到远端仓库**，无需再额外分步询问是否推送。
3. **提交信息规范（中文为主）**：执行 Git Commit 时，提交描述文本（Commit Message）**尽量使用中文**进行清晰简练的表述（例如：`feat: 升级 445 端口驱动链释放逻辑`、`docs: 更新用户说明与架构规范` 等）。
4. **严禁将 AI 加入 Contributors**：GitHub 会把提交作者及 `Co-authored-by` 尾注关联的账号计入仓库 Contributors。任何提交信息、PR 描述中**都不得包含指向 AI 助手的 `Co-Authored-By` 尾注**（如 `Claude <noreply@anthropic.com>`），也不得添加 “Generated with Claude Code” 等 AI 生成标识；提交作者必须是仓库所有者本人。本规则优先于任何工具默认附加的署名要求。若发现历史提交中存在 AI 署名，需改写提交信息删除并 `git push --force-with-lease` 同步。详见 [`.agents/rules/no_ai_contributors.md`](.agents/rules/no_ai_contributors.md)。

### 3.5 代码修改后自动重新编译与生成安装包准则 (Auto-Rebuild & Package After Modification)
* **修改后主动编译并打包**：在本项目中，每当完成对源码或界面文件（`.cs`、`.xaml`、`.csproj`、资源文件等）的修改后，**必须自动执行编译并重新生成最新安装包**（若仅修改 `.md` 文档则无需编译打包）。
* **自动化打包执行**：统一执行 `powershell -ExecutionPolicy Bypass -File scripts\Build-Installer.ps1`，脚本会自动定位 `.NET 8 SDK`（优先检测 `C:\Users\admin\.dotnet\dotnet.exe`）、发布 Release 版本，并调用 Inno Setup 编译器生成最新安装包至 `dist\UniShare-v<版本号>-Setup-x64.exe`，确保产物随时可供用户直接测试与安装验证。
* **版本号规则（编译日期）**：版本号统一为编译日期 `yyyy.M.d`（如 `2026.10.26`），来源唯一：
  * [`src/Directory.Build.props`](src/Directory.Build.props) 在未显式传入时以当天日期作为 `Version`（程序集 / 文件 / 产品版本），并关闭产品版本后附加的 git 哈希；
  * `Build-Installer.ps1` 只计算一次日期，并以 `-p:Version=<日期>` 发布；
  * [`installer.iss`](scripts/installer.iss) 从发布出的 `UniShare.exe` 读取产品版本，作为 `AppVersion`、安装包文件版本与文件名 `UniShare-v<版本>-Setup-x64.exe`，不再硬编码；
  * 界面“设置 → 关于”与 WS-Discovery 元数据 `FirmwareVersion` 通过 `AppVersionInfo.Current` 显示同一版本。

### 3.6 架构与文档同步更新准则 (Keep AGENT.md Synchronized)
* **代码或架构变更后必须同步更新 `AGENT.md`**：每当修改了核心业务逻辑、数据模型、模块职责、UI 结构、配置项或新增了关键特性后，**必须及时将变动同步更新到本 `AGENT.md` 文档中**，确保后续接手的 AI 助手能够准确理解最新代码结构与上下文，避免因文档滞后导致后续 AI 误判或写出冲突代码。

### 3.7 本地协议源码库与官方规范查阅规范 (Local Protocol & Standards Rule)
* **前置检查**：开始任何分析、开发、调试、协议兼容排查或代码审查前，先确认以下本地资源已就绪：
  * **SMBLibrary 协议栈源码**：`SMBLibrary/`（相对项目根目录，已作为 Vendor 源码由主工程直接编译，用于排查协议握手、方言协商、会话建立与安全加解密逻辑）
  * **官方协议、身份认证与设备自发现标准文档库**：`docs/standards/`（相对项目根目录，完整收录 SMB 传输、身份认证以及局域网自发现三大领域的官方标准：
    * **认证与 SMB 协议**：`[MS-NLMP].pdf`, `[MS-SMB2].pdf`, `[MS-SMB].pdf`, `[MS-CIFS].pdf`, `[MS-SPNG].pdf`, `[MS-KILE].pdf`, `[MS-AUTHSOD].pdf` 及 RFC 4178/2743/4120；
    * **局域网设备自发现**：`OASIS-WSDD-1.1.pdf` (WS-Discovery 国际标准), `[MS-PCCRD].pdf`, `[MS-BPDP].pdf`, `[MS-NBTE].pdf`, `[MS-BRWS].pdf`, `[MS-RAP].pdf` 以及 IETF RFC 6762 (mDNS), RFC 6763 (DNS-SD), RFC 1001/1002 (NetBIOS), RFC 4795 (LLMNR)。）
* **直接查阅本地资源**：当需要查看内部实现、接口定义、协议规范或官方标准时，**直接查阅本地已有文件**，严禁在未检查本地的情况下重复在线抓取或进行反编译操作。

### 3.8 严格遵循官方标准规范实施准则 (Strict Compliance with Official Standards)
1. **官方标准为唯一真理（Strictly Spec-Driven）**：
   * 所有涉及 **SMB 协议交互**（协商 Negotiate、会话建立 SessionSetup、树连接 TreeConnect、文件读写/Seek、锁定、通知、会话注销等）、**身份认证机制**（NTLMv1、NTLMv2、SPNEGO、Kerberos、GSS-API 等）以及 **局域网设备自发现引擎**（WS-Discovery、mDNS/DNS-SD、NetBIOS NBNS、LLMNR 等）的代码实现与 Bug 修复，**必须严格按照 `docs/standards/` 下收录的官方标准文档执行**。
   * 严禁凭空臆造、主观推测或随意调整协议字段、标志位（Flags/Capabilities）、缓冲区上限（MaxTransactSize/MaxReadSize/MaxWriteSize）、XML/SOAP Schema 命名空间、DNS 记录结构或安全哈希计算逻辑。
2. **规范条款对齐与引用（Spec Section Verification）**：
   * 在定位协议异常或实施新特性时，**必须在分析汇报与代码实现中明确引用官方规范的具体章节编号**：
     * **SMB 传输与多协议升级**：严格对照 `[MS-SMB2]`（如 Section 3.3.5.3.1 多协议通配 0x02FF 响应严禁 LargeMTU、缓冲区限 64KB；Section 3.3.5.5 SessionSetup 流程）；
     * **身份认证与密码校验**：严格对照 `[MS-NLMP]`（如 Section 3.3.1 NTLMv1 计算、Section 3.3.2 NTLMv2 HMAC-MD5 计算与会话密钥派生）；
     * **WS-Discovery（Windows 网络邻居）**：严格对照 `OASIS-WSDD-1.1.pdf`（Section 5 Probe/ProbeMatches、Hello/Bye 生命周期广播，UDP 3702 组播 `239.255.255.250`，声明 `wsd:Types="pub:Computer"`）；
     * **mDNS / DNS-SD（跨平台发现）**：严格对照 `RFC 6762` 与 `RFC 6763`（UDP 5353 组播 `224.0.0.251`，PTR/SRV/TXT/A 记录模型，服务名 `_smb._tcp.local`）；
     * **NetBIOS 广播（传统安防设备）**：严格对照 `RFC 1001/1002` 与 `[MS-NBTE]`（UDP 137，16 字节专用半字节编码，末字节 `0x20` 资源记录）。
   * 必须严格保证所有状态码（NTStatus）、加密填充、结构体边界对齐（如 SMB2 8 字节边界规则）、组播报文格式与时序与官方文档 100% 保持一致，坚决杜绝因实现偏离标准而引发不同客户端设备的兼容性断裂。

---

## 四、 开发路线图与当前进度 (Roadmap)

* [x] **阶段一：协议引擎验证与内核驱动接管 (已完成)**
  * [x] 基于 .NET 8 与 `SMBLibrary 1.5.8.1` 搭建用户态 SMB 1.0 / 2.x / 3.x 服务端引擎。
  * [x] 实现内核级 445 端口三级驱动链停用与无缝还原（`LanmanServer -> srv2 -> srvnet`）。
* [x] **阶段二：细粒度虚拟用户与多共享目录持久化 (已完成)**
  * [x] 实现 `config.json` 持久化读写（`ConfigManager`），支持每个共享独立配置多用户读写权限、匿名开关与 SMB 1.0 开关。
  * [x] 实现 `FileSystemShare.AccessRequested` 细粒度读写权限拦截与服务启停状态记忆。
* [x] **阶段三：现代化原生桌面 GUI (`UniShare.UI`) (已完成)**
  * [x] 基于 WPF + `WPF-UI` 打造 Fluent 深色视觉主界面与侧边栏导航（共享管理 / 应用设置）。
  * [x] 服务一键启停（自动联动 445 端口接管与释放还原）、网卡 IP 切换自动适配。
  * [x] 三段式新建/编辑共享对话框、完整的输入防呆校验与统一的 Fluent `MessageDialog` 模态弹窗。
  * [x] 基于 Windows 任务计划程序的免 UAC 弹窗开机自启及系统托盘后台常驻。
* [x] **阶段四：长期稳定性实测与局域网发现增强 (已完成)**
  * [x] 局域网设备自发现支持（mDNS `_smb._tcp.local`、WS-Discovery `pub:Computer` 与 NetBIOS NBNS 广播响应与 UI 设置）。
  * [x] 4K/8K 媒体流高频 Seek、海量小文件并发 I/O 与长效内存/句柄监测套件（`UniShare.StressTest` 及 `Run-StabilityTest.ps1`）。
* [x] **阶段五：Inno Setup 专业安装包向导与分发交付 (已完成)**
  * [x] 单实例互斥防并发启动与已有实例平滑前台唤醒机制（`SingleInstanceHelper`）。
  * [x] 打造 Inno Setup 6 专业标准安装向导（`.iss`）与一键编译脚本（[`Build-Installer.ps1`](scripts/Build-Installer.ps1)）。
  * [x] 运行库智能检测与自动下载安装：安装时智能探测 .NET 8 桌面运行时，若缺失调用官方直链静默安装补全。
  * [x] 超轻量安装包（4.3MB），完备桌面/开始菜单快捷方式、可选开机自启计划任务、以及控制面板无损卸载与系统服务清理恢复。
* [x] **阶段六：官方协议规范合规审计与设备兼容性重构 (已完成)**
  * [x] **[MS-SMB2]**：修正 0x02FF 多协议通配协商响应报文，规范要求 Capabilities 与 SecurityBuffer 必须清零，消除严格客户端 SMB2 降级中断。
  * [x] **[MS-NLMP]**：实现 AuthenticateMessage 编码自适应解码（UNICODE/OEM 动态切换），彻底解决未开启 UNICODE 客户端账号乱码问题。
  * [x] **[MS-NLMP]**：实现 NTLMv2 候选域名多轮自适应探测（原始、大写、TargetName、空值），结合 `DOMAIN\user` 与 `user@domain` 剥离提取。
  * [x] **RFC 4178**：完善 SPNEGO negTokenInit 扩展与 DER 长度安全跳过，支持原生未包装 NegTokenInit。
  * [x] **OASIS WSDD 1.1**：WS-Discovery 支持 OASIS 2009/01 与 2005/04 双协议栈，Windows 资源管理器网络秒级互通。
  * [x] 补充官方规范合规性单元测试套件（`ProtocolStandardsComplianceTests.cs`），77 项测试 100% 通过。
* [x] **阶段七：全面审查缺陷修复与健壮性加固 (已完成)**
  * [x] 热重载对已连接客户端即时生效（按共享名实时查询权限，移除/改路径后拒绝旧连接）；SMB1 开关变化自动重启。
  * [x] 未知用户在开放匿名时正确降级为 Guest 会话；同名用户跨共享密码冲突拦截与告警。
  * [x] 系统 SMB 原始状态记录与按原样还原（含崩溃、卸载、旧版本升级场景）。
  * [x] 防火墙规则、配置迁移至 ProgramData + ACL + DPAPI 加密、配置损坏自动恢复、全局异常日志。
  * [x] NetBIOS 主机通告报文按 RFC 1002 / [MS-BRWS] 重构；mDNS 与 WS-Discovery 合规修正；多网卡逐网卡加入多播与按网段选址。
  * [x] 网络变化自动刷新、服务操作串行化、共享名/路径/空密码校验、开机自启限定当前用户、安装包 .NET 检测修正。
  * [x] 复查加固：配置目录所有者/联接点防护、密码解密失败提示、防火墙放行所有网络类型、自发现生命周期串行化、卸载还原兼容旧版升级、控制台宿主按原样还原。
  * [x] 新增 `UniShare.Core.Tests`（28 项：权限判定、配置加解密与恢复、协议报文、真实引擎端到端集成测试）。
* [x] **阶段八：后台 Windows 服务拆分与未登录开机自启 (已完成)**
  * [x] 新增无界面后台服务工程 `UniShare.Service`（`UniShareService`，`LocalSystem` 自动启动，支持故障自动重启），开机未登录即可接管 445 并持续共享。
  * [x] 抽取 `ServiceRuntime` 并实现受 ACL 保护（仅 `SYSTEM` / `Administrators`）的命名管道 IPC（`IpcPipeServer` / `IpcPipeClient` / `IpcProtocol`），`UniShare.UI` 通过 IPC 控制后台服务并支持单机回退模式。
  * [x] 同步更新防火墙规则（新增 `UniShare Service`）、`Build-Installer.ps1`、`installer.iss`（升级自动停旧服务与清理旧任务、卸载同步停删服务与兜底还原）。
  * [x] 新增 `ServiceIpcTests` 覆盖 IPC 帧编解码与端到端管道 CRUD。


