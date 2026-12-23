# ClipBridge

让 **Android 手机上的 CyIME 剪贴板** 与 **Windows 10/11 系统剪贴板** 安全地双向同步当前一条纯文本。

ClipBridge 不依赖第三方中转服务器：同步内容写入**你自己的 HTTPS WebDAV**，并在离开设备前使用同步组密钥完成 **AES-256-GCM** 加密。Windows 端是一个轻量托盘程序，只读写系统剪贴板，不修改第三方输入法或剪贴板工具的安装包、源码与本地数据库。

## 功能特性

- **手机 → 电脑**：手机在 CyIME 中复制纯文本后，电脑轮询到加密条目并写入 Windows 系统剪贴板，可直接 `Ctrl+V` 粘贴。
- **电脑 → 手机**：电脑复制纯文本后上传；手机打开 CyIME 键盘即可拉取到剪贴板，可直接粘贴。
- **端到端加密**：WebDAV 中只保存 `.cyr` 密文文件（`CYR1` + nonce + AES-256-GCM 密文 + 认证标签），文件名为随机设备 UUID。
- **本地数据保护**：WebDAV 密码、同步组密钥、待上传/待接收状态均通过 Windows DPAPI（当前用户）加密后落盘。
- **隐私日志**：日志只记录事件码、HTTP 状态、时间戳序号和字节数，不记录剪贴板正文、密码、密钥或配对凭据。
- **边界清晰**：只同步 UTF-8 纯文本且单条不超过 64 KiB；空白、图片、富文本、文件、历史列表和手机端敏感内容不会进入同步链路。
- **冲突与回环保护**：两端按时间戳序号采用较新内容；收到并写入本机的远端内容不会再次回传；启动前已存在的剪贴板内容只作为基线，不会误上传。
- **一键重新配对手机**：`Pair-Phone.cmd` 或托盘菜单“重新配对手机…”启动本地 HTTPS 配对助手（自签 ECDSA P-256 证书、单次配对 secret、纯离线二维码），退出时自动清理临时文件、监听端口和本次 `adb reverse`。
- **不破坏现有应用**：不要求手机 Root，不绕过 Android 权限模型，不搭建云服务，不与第三方应用内部逻辑耦合。

## 工作原理

```text
┌────────────── Android 手机 ──────────────┐        ┌────────────── Windows 电脑 ──────────────┐
│ CyIME 剪贴板                             │        │ ClipBridge 托盘程序                      │
│   │ 复制纯文本 / 打开键盘拉取            │        │   │ 监听系统剪贴板 / 定时轮询            │
│   ▼                                      │        │   ▼                                      │
│ CyIME 内置 WebDAV 网盘中转               │        │ 加密 / 解密 / 去重 / 冲突处理            │
│   │ AES-256-GCM 加密                     │        │   │                                      │
└───┼──────────────────────────────────────┘        └───┼──────────────────────────────────────┘
    ▼                                                   ▼
                   你自己的 HTTPS WebDAV：CyIME-Sync/<同步组>/clip/<设备>.cyr
```

- **同步协议**：`clipboard-relay-v1`，与 CyIME 内置的网盘中转兼容。
- **配对助手**：只负责 CyIME v2 电脑配对握手（`POST /api/pair`、`GET /api/status` 和空的 `GET/PUT /api/clipboard`），**不传输剪贴板正文**，日常同步时不需要运行。
- **配对与同步组是两件事**：
  - **电脑配对**（`cyime://pair?v=2...`）让 CyIME 的内置网盘中转生效。重新配对会替换手机端旧 token，但**不会修改** WebDAV 地址、账号或同步组。
  - **同步组**（`cyime://relay?v=1...`）决定两端读写网盘里的哪个目录。**电脑和新手机必须使用同一个同步码**，否则两端各自上传成功，却永远看不到对方的内容。

## 第三方适配情况

- **CyIME**：CyIME 是 Android 端原输入法，ClipBridge 是为其配套的 Windows 端同步实现，复用 CyIME 内置的 `clipboard-relay-v1` 网盘中转与 v2 电脑配对协议。用户需自行安装 [CyIME](https://github.com/Cyletix/CyIME)（已验证 1.16.13）；本项目未改动 CyIME 的源码、安装包或设置，也未重新分发 CyIME。
- **Clippi / 其他剪贴板历史工具**：可适配第三方剪贴板应用，目前已在 Clippi 上完美适配，不是运行必需。ClipBridge 只读写 Windows 系统剪贴板，不读写 Clippi 数据库，也不与其内部逻辑耦合。

## 环境要求

- Windows 10/11 x64；
- [.NET 8 Desktop Runtime（x64）](https://dotnet.microsoft.com/download/dotnet/8.0) 或更新版本（发布包为框架依赖，`RollForward=LatestMajor`）；
- Android 手机已安装带“通过网盘同步 / 跨网络同步”功能的 CyIME（已验证 CyIME 1.16.13）；
- 一个你自己控制的 **HTTPS WebDAV** 账号（用户名 + 应用密码），支持 Basic 认证、`MKCOL`、`PUT`、`GET`、`PROPFIND (Depth: 1)`；
- 可选：Android SDK Platform-Tools（`adb`），用于 USB 方式重新配对；没有 ADB 时脚本会回退到局域网地址。

## 获取与安装

### 使用发布包

从 Releases 下载 `ClipBridge-win-x64.zip`，解压到固定目录（例如 `C:\Tools\ClipBridge\`）。

> 请保留整个文件夹，不要只复制 `ClipBridge.exe`；同目录的 `.dll`、`.json` 和脚本都是必需的。

### 从源码构建

需要 .NET SDK 8 或更新版本：

```powershell
# 运行自动化测试，发布程序到 dist/，并生成 ClipBridge-win-x64.zip
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

## 快速开始

### 1. 手机 CyIME：配置 WebDAV 与同步组

1. 在 CyIME 的“WebDAV 同步与备份”中填写你自己的 HTTPS WebDAV 地址、用户名和应用密码（应用密码不是网盘网页登录密码）。
2. 打开“跨网络同步 / 通过网盘同步”。
3. 首次使用会让填写“同步码（可选）”：
   - **第一台设备**：留空即可新建同步组，保存后复制界面生成的同步码 `cyime://relay?v=1...`；
   - **新手机加入已有电脑同步组**：不要留空，必须粘贴或扫描电脑/旧手机的同步码，否则会新建另一个同步组，导致两端各自上传但无法互通。
4. 同步码包含同步组密钥，请勿发给不信任的人。

### 2. Windows：导入同步码并连接

1. 双击 `Start-ClipBridge.cmd`（或 `ClipBridge.exe`）。
2. 首次启动会打开“ClipBridge 设置与配对”：
   - 把 CyIME 同步码粘贴到 **CyIME 同步码**，点击 **导入同步码**；
   - 确认 **WebDAV 地址**，填写 **用户名** 和 **应用密码**；
   - 点击 **测试连接**，成功后点击 **保存并启用**。
3. 程序最小化到系统托盘；托盘图标双击可重新打开设置。首次启动时，剪贴板中已有的旧内容只作为基线，不会自动上传。

### 3. 配对电脑

CyIME 1.16.13 需要先完成一次电脑配对，内置网盘中转才会挂接；**仅填写 WebDAV 并打开同步开关不够**。

- 双击 `Pair-Phone.cmd`，或右键托盘图标选择 **重新配对手机…** 并确认；
- 有可用 ADB 真机时，脚本自动建立 `adb reverse tcp:<端口> tcp:<端口>`；脚本不会选择模拟器，并会自动适配本机其他工具占用的非默认 ADB 服务端口；没有 ADB 时使用本机局域网地址并提示允许 Windows 专用网络防火墙；
- 在手机 CyIME 的“扫码连接”中扫描弹出的二维码；
- 配对成功后窗口显示“配对成功，可按任意键退出”，按任意键或关闭窗口后脚本自动清理临时二维码、状态文件、监听端口和本次 `adb reverse`；
- 在系统应用管理中对 CyIME 执行一次“强行停止”，重新选择 CyIME 为默认输入法并打开键盘，直到手机显示“已连接 ClipBridge 电脑”。

### 4. 日常使用

- **手机复制**：在手机上复制纯文本，电脑轮询到后写入系统剪贴板，可直接粘贴。
- **电脑复制**：在电脑复制纯文本，手机打开 CyIME 键盘后拉取到剪贴板。
- 手机端受 Android 后台限制，**不保证后台秒级拉取**：打开键盘时拉取一次，键盘保持可见时约每 30 秒拉取一次；复制时会立即尝试上传。
- 电脑端默认每 5 秒轮询一次（可在设置中改为 2–60 秒）。

## 重新配对手机

- 入口：双击 `Pair-Phone.cmd`，或托盘右键 → **重新配对手机…**（设置窗口不重复放置入口）。
- 点击托盘入口后先弹出确认框，说明会生成新的配对二维码、手机需要重新扫码、WebDAV 配置不会改变、旧配对会被新配对替换。
- 确认后调用与 `Pair-Phone.cmd` 相同的配对脚本，不复制配对逻辑；脚本缺失或启动失败时只记录脱敏日志，不影响托盘程序运行。
- 配对成功后手机旧 token 被替换，**WebDAV 地址、账号和同步组保持不变**。
- 不会修改 `%APPDATA%\ClipBridge\config.bin` 与 `%LOCALAPPDATA%\ClipBridge\state.bin`，也不会修改手机系统设置或 CyIME 等第三方应用的数据库。
- 退出后无残留监听端口、临时二维码/secret/状态文件，也无残留的本次 `adb reverse`。

> **重新配对 ≠ 加入同步组。** 配对二维码不携带同步组密钥；新手机仍需扫描电脑的同步码（`cyime://relay?v=1...`）并点击“保存并连接”。

## 隐私与安全边界

| 项目 | 处理方式 |
| --- | --- |
| 传输与云端文件 | 用户自己的 HTTPS WebDAV；`.cyr` 文件使用 AES-256-GCM 加密，不含明文正文 |
| 本地配置与状态 | DPAPI 当前用户加密后落盘：`config.bin`、`state.bin` |
| 日志 | 仅事件码、状态码、序号、字节数；不含正文、密钥、密码、配对 secret、access token |
| 配对助手 | 仅内存保存 TLS 私钥与证书；配对 secret 单次有效；临时目录退出即清理 |
| 同步范围 | 仅当前一条纯文本，≤64 KiB；空白/图片/富文本/文件/历史/敏感内容不同步 |
| 应用修改 | 不修改第三方应用安装包、源码、数据库或系统组件；不要求 Root |

**已知边界**：

- 不同步图片、文件、富文本、HTML、音视频，也不合并/传输剪贴板历史、固定项或收藏；
- CyIME 的无痕模式、密码输入框和系统敏感标记由 CyIME 自身过滤；Windows 普通程序以纯文本写入剪贴板的密码无法被统一识别，处理敏感内容前请先暂停同步；
- 不支持 iOS、macOS、Linux；Windows 端需要 .NET 8 Desktop Runtime 或更新版本；
- 不支持局域网剪贴板正文直连，也不提供项目方中转服务器、账号体系或订阅服务；
- 同一毫秒内多设备并发时，Windows 端有确定性的平局规则，CyIME 端沿用其既有协议行为。

## 常见问题

**Q：两端都显示上传成功，但剪贴板没有同步？**  
A：检查两端是否使用同一个同步码/同步组。打开 WebDAV 的 `CyIME-Sync/`，若存在多个不同 UUID 的同步组目录，说明新手机留空同步码新建了组；让新手机扫描电脑或旧手机的同步码并“保存并连接”。

**Q：扫码提示连不上？**  
A：优先使用 `Pair-Phone.cmd` 的 ADB 模式并确认手机已授权 USB 调试；若电脑同时运行 Android 模拟器，脚本会自动查找非默认 ADB 服务端口并选择真机。没有 ADB 时确认手机与电脑在同一局域网且 Windows 防火墙允许专用网络访问。

**Q：配对成功后手机仍显示旧名称或未生效？**  
A：强行停止 CyIME 输入法进程后重新设为默认输入法并打开键盘，让新配对记录生效。

**Q：手机复制了但电脑没有？**  
A：查看电脑日志是否有 `pull.candidate` / `apply.ok`；若只有 `upload.ok`，通常是同步组不一致或手机端未开启“通过网盘同步 / 同步剪贴板”。

**Q：电脑复制了但手机没有？**  
A：先在电脑日志确认 `clip.local` / `upload.ok`，然后在手机上打开 CyIME 键盘等待拉取。带 RTF 等富文本格式的内容会被按“非纯文本”跳过，请使用纯文本复制。

## 开发与测试

```powershell
# 完整自动化测试（33 项 C# 测试 + Pair-Phone 脚本自测 14 项）
powershell -ExecutionPolicy Bypass -File .\tests\run-tests.ps1

# 可选：真实 Windows 剪贴板探针（会临时替换真实剪贴板并恢复）
powershell -ExecutionPolicy Bypass -File .\tests\run-tests.ps1 -NativeProbe

# 测试并重新构建 dist/ 与 ClipBridge-win-x64.zip
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

测试覆盖：

- 协议兼容向量、AES-256-GCM 信封与篡改拒绝、64 KiB/Unicode 边界、同步码与 PROPFIND 解析；
- WebDAV 往返与故障注入、同步状态机、冲突/去重/回环/启动基线/断点恢复；
- DPAPI 与日志脱敏、纯文本格式策略；
- 配对助手单次 secret（201/401/410）、Bearer 鉴权（401/200/204）、端口回退与释放、退出清理；
- 纯 C# 离线二维码矩阵/PNG 独立解码及与配对 payload 的一致性；
- `Pair-Phone.ps1` 自测：假 ADB 设备、`adb reverse` 增删、端口冲突回退、退出清理、`config.bin`/`state.bin` 不变。

## 目录结构

```text
ClipBridge/
├─ windows/
│  ├─ ClipBridge.Core/          同步协议、加密、WebDAV、剪贴板策略、状态机、DPAPI 持久化
│  ├─ ClipBridge/               Windows 托盘 UI、设置窗口、后台同步线程、重新配对入口
│  ├─ ClipBridge.Pairing.Core/  配对协议、单次 secret、TLS、HTTPS 服务、脱敏日志、离线 QR/PNG
│  └─ ClipBridge.Pairing/       配对助手 WinForms 二维码窗口与无窗口测试模式
├─ packaging/                   启动脚本、配对脚本
├─ tests/
│  ├─ ClipBridge.Tests/         33 项 C# 自动化测试
│  └─ run-tests.ps1             C# 测试 + Pair-Phone 脚本自测入口
├─ docs/                        用户说明、技术文档、测试说明
├─ build.ps1                    测试、发布 Windows 程序并生成发布压缩包
├─ LICENSE                      MIT 许可证
├─ README.md
└─ .gitignore
```

`build.ps1` 会在本地生成 `dist/` 和 `ClipBridge-win-x64.zip`（已加入 `.gitignore`，不纳入版本库）。

## 文档

- [用户说明](docs/用户说明.md)：安装、首次配置、重新配对、日常使用、故障排查、回滚
- [技术文档](docs/技术文档.md)：协议、数据结构、同步状态机、失败模式、安全边界
- [测试说明](docs/测试说明.md)：测试矩阵、运行命令、故障注入与验证方法

## 许可证

本项目采用 [MIT License](LICENSE)。