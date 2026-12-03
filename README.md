# ProxiFyre 分流工作台 (ProxiFyre Workbench)

基于开源内核 [wiresock/proxifyre](https://github.com/wiresock/proxifyre) 与界面项目 [sky22333/proxifyre-ui](https://github.com/sky22333/proxifyre-ui) 重新设计并实现的中文 Windows 桌面分流工作台。

本项目摒弃了传统代理工具直接暴露底层 JSON 规则列表与节点配置表单的做法，围绕日常高频使用的三个独立入口进行重构：**Google Gemini 桌面客户端**、**Google Antigravity 桌面客户端** 与 **专用代理 Google Chrome 窗口**。

---

## 运行界面预览（Windows 实机渲染截图）

| 浅色主题（首页） | 深色主题（首页） |
| :---: | :---: |
| ![浅色首页运行截图](docs/screenshots/home-light.png) | ![深色首页运行截图](docs/screenshots/home-dark.png) |

| 浅色主题（设置与诊断） | 深色主题（设置与诊断） |
| :---: | :---: |
| ![浅色设置与诊断运行截图](docs/screenshots/settings-light.png) | ![深色设置与诊断运行截图](docs/screenshots/settings-dark.png) |

---

## 核心特性与行为契约

### 1. 面向操作直觉的首页重设计
- **第一眼看清状态与下一步操作**：首页顶部集中展示本地共享 SOCKS5（默认 `127.0.0.1:1080`）的协议握手状态与分流核心状态；下方呈现三个熟悉的高清应用图标，无需翻找表单即可知晓哪个正在运行、哪个启用了代理、下一步该点击哪里。
- **差异化入口控件**：
  - **Google Gemini / Google Antigravity**：聚焦 **「使用代理」** 独立拨动开关与 **「启动应用」** 按钮，两个客户端可分别启动、分别开启或关闭代理；**关闭代理不会退出客户端，也不会打断另一个客户端**。
  - **专用 Google Chrome**：聚焦 **「打开专用浏览器」** 主操作，一键拉起隔离配置窗口进入账号管理页。
- **收纳低频配置**：端口、驱动状态、安装路径、专属子进程规则以及实时引擎日志统一收进 **「设置与诊断」** 页面，并提供完整的现代 Windows 浅色与深色两套主题。

### 2. 严格诚实的三态连接反馈
界面与底层状态机严格区分以下状态，**绝不在仅确认规则装载时假称“连接成功”**：
- **应用正在运行 / 未运行**：基于系统进程树快照实时检测主进程及子进程。
- **代理规则已启用**：本地 SOCKS5 协议握手正常、ProxiFyre 已完成路径规则装载，但尚未捕获到该客户端进程树发起真实代理流量（以蓝色规则态展示，明确提示等待首个连接）。
- **已观察到代理连接**：仅当从 ProxiFyre `Redirecting TCP/UDP` 转发日志或规则专属本地中继监听端口 + 系统 `GetExtendedTcpTable` / `GetExtendedUdpTable` 连接表中核实到归属于该客户端进程树的实际转发会话时，才切换为绿色的「已观察到代理连接」。

### 3. 自动路径定位与防误伤专属子进程规则
- **多渠道自动查找（零硬编码路径）**：自动扫描系统环境变量标准安装目录、Windows 注册表 `App Paths` / `Uninstall`（64 位与 32 位视图）、开始菜单 `.lnk` 快捷方式及运行进程，自动排除浏览器 PWA 套壳快捷方式（`chrome_proxy.exe` / `msedge_proxy.exe`）；未找到时支持一键手动选择 `.exe`。
- **完整路径隔离，绝不按裸进程名抢占其他软件**：
  - 所有写入 `app-config.json` 的匹配项强制包含目录分隔符 `\`（利用 ProxiFyre 完整路径前缀匹配特性）。
  - 对于安装在独立目录的客户端（如 `%LOCALAPPDATA%\Programs\Antigravity\`），按以 `\` 结尾的专属目录前缀匹配，自动涵盖目录内的专属子进程（如 `language_server_windows_x64.exe`），同时绝不会误接管其他软件（如 Windsurf 等）中同名的子进程。
  - 动态追踪客户端进程树：若专属辅助子进程位于应用私有数据目录（如 `%LOCALAPPDATA%\Antigravity\`），自动按完整 `.exe` 路径纳入规则，并严格过滤排除系统组件、终端、`ssh.exe` 及浏览器。

### 4. 专用 Chrome 独立配置与回环穿透
- 使用本机已安装的 Google Chrome 启动独立配置窗口，固定默认用户数据目录为：
  `%LOCALAPPDATA%\SshProxyTools\ChromeProxyProfile`
- 完整启动参数严格为：
  ```text
  --user-data-dir="独立用户数据目录的实际展开路径" --proxy-server=socks5://127.0.0.1:1080 --proxy-bypass-list=<-loopback> --no-first-run --new-window "http://127.0.0.1:18318/"
  ```
- 其中 `<-loopback>` 始终保留，确保 `127.0.0.1:18318` 经过 SOCKS5 代理访问隧道远端的回环端口，而非本机 `18318` 端口。
- **绝不给 `chrome.exe` 添加全局进程规则**（且在 `app-config.json` 的 `excludes` 中显式排除 `chrome.exe`、`msedge.exe` 与 `ssh.exe`），支持同时开启日常办公内网 Chrome 与专用代理 Chrome 窗口互不干扰。

### 5. 共享 SOCKS5 与 SSH 隧道安全生命周期
- **本地代理即插即用**：默认检测 `127.0.0.1:1080` 并执行真实 RFC 1928 SOCKS5 握手验证；未就绪时明确提示，绝不伪装已连接。
- **可选本机 SSH 隧道（零写死服务器/凭据）**：自动只读解析 `%USERPROFILE%\.ssh\config`（含 `Include` 子配置）列出已有主机别名供选择。
- **严格隧道保护规则**：
  - **外部隧道绝不关闭**：若本地 `127.0.0.1:1080` 并非由本面板启动，面板只复用，在任何情况下（包括关闭专用 Chrome、关闭客户端代理或退出面板）绝不关闭该隧道。
  - **关闭专用 Chrome 不断开客户端隧道**：只要 Gemini 或 Antigravity 仍在使用代理，关闭专用 Chrome 绝不会断开隧道。
- **零系统代理污染**：全工程不包含任何写入 Windows 系统代理（WinINET `ProxyEnable` / `ProxyServer` / `AutoConfigURL` 或 WinHTTP）的代码，并在「设置与诊断」页提供实时只读隔离审计。

---

## 快速使用与源码构建

### 直接运行（Windows 10 / 11 x64）
1. 从本仓库 [Releases](https://github.com/Bigheadh/proxifyre-workbench/releases) 下载 `ProxiFyreWorkbench-win-x64.zip` 并解压到任意目录（压缩包已自包含 .NET 8 运行时与经过 SHA-256 校验的 `ProxiFyre v2.8.0` 核心组件）。
2. 确保本机已安装 [Windows Packet Filter (NDISAPI)](https://github.com/wiresock/ndisapi/releases) 驱动（若未安装，打开软件后进入「设置与诊断」点击 **「一键补齐缺失依赖」** 即可自动通过代理或直连下载安装）。
3. 双击运行 `ProxiFyreWorkbench.exe`。

### 从源码构建
环境要求：[.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)

**在 Windows PowerShell 下构建并打包：**
```powershell
./scripts/package-win-x64.ps1
```

**在 Linux / macOS 下交叉编译 Windows x64 发布包：**
```bash
./scripts/package-win-x64.sh
```

打包产物输出至 `dist/ProxiFyreWorkbench-win-x64.zip`（可执行程序位于 `dist/ProxiFyreWorkbench/ProxiFyreWorkbench.exe`）。

---

## 验证说明（云端已验证项 vs 需本机实机验证项）

由于本次开发在云端环境完成，以下坦诚列出各项能力的实际验证边界：

### 已在云端与真实 Windows Server CI 环境验证通过
1. **自动化单元测试（Linux + Windows 双平台通过）**：
   - 专用 Chrome 参数生成（含 `%LOCALAPPDATA%\SshProxyTools\ChromeProxyProfile` 与 `--proxy-bypass-list=<-loopback>` 完整性）。
   - 专用 Chrome 与日常办公 Chrome 的进程命令行隔离分类。
   - Gemini / Antigravity 专属安装目录前缀匹配、共享目录精确 `.exe` 匹配、专属子进程完整路径纳入与系统/浏览器进程剔除。
   - `app-config.json` 独立开关生成与 `chrome.exe` / `msedge.exe` / `ssh.exe` 强制排除校验。
   - 诚实三态观测机（规则启用未发包时严格停留在 `RuleEnabled`，捕获转发源端口后才进入 `TrafficObserved`）。
   - RFC 1928 SOCKS5 真实协议握手与非 SOCKS 端口识别。
   - `~/.ssh/config`（含 `Include`）解析与外部隧道/活跃客户端不断连保护策略。
2. **原生 Windows 可执行文件构建与实机启动渲染（GitHub Actions `windows-latest`）**：
   - 编译产出 `ProxiFyreWorkbench.exe` 自包含单文件程序，并在真实 Windows Server 系统上实际启动 `ProxiFyreWorkbench.exe` 完成浅色与深色首页、设置与诊断页的真实 WPF 视觉树运行截图采集（非设计稿合成）。

### 需要您在本机 Windows 办公电脑验证的项目
云端虚拟机无法安装内核态网卡过滤驱动，也没有您的企业内网、真实 SSH 隧道及已登录的桌面客户端，请在本机按以下验收场景核验：
1. **NDISAPI 内核驱动联动与单次提权守护**：首次开启 Gemini 或 Antigravity 的「使用代理」时，验证 Windows Packet Filter (`ndisrd`) 驱动正常加载，`ProxiFyre.exe` 正常关联路径规则。
2. **本机客户端路径自动发现**：验证您电脑上的 Google Gemini 与 Google Antigravity 安装目录是否被自动识别（若安装在非标准自定义位置，验证手动选择 `.exe` 后持久化生效）。
3. **完整办公内网联合验收流程**：
   - 保持日常办公 Chrome 访问公司内网页面；
   - 在工作台点击 **「打开专用浏览器」**，确认独立窗口正常通过隧道打开 `http://127.0.0.1:18318/` Codex 账号管理页，同时办公 Chrome 内网访问不受影响；
   - 分别打开 Gemini 与 Antigravity 的 **「使用代理」** 并启动客户端发起对话，观察卡片状态从 **「代理规则已启用」** 变为 **「已观察到代理连接」**；
   - 关闭专用 Chrome 窗口，确认本地隧道未被断开，Gemini 与 Antigravity 仍可继续正常对话，且日常办公 Chrome 与系统代理设置自始至终未被改动。

---

## 开源许可与致谢

本项目基于 **GNU Affero General Public License v3.0 (AGPL-3.0)** 开源，详见 [LICENSE](LICENSE)。
- 核心透明代理引擎：[wiresock/proxifyre](https://github.com/wiresock/proxifyre) (AGPL-3.0)
- 原始界面参考基础：[sky22333/proxifyre-ui](https://github.com/sky22333/proxifyre-ui) (AGPL-3.0)
