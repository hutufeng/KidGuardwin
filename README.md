# KidGuard（Windows 绿色便携版电脑使用时间管理）

基于 `.NET 8` + `WPF` + 原生 Win32 Windows 服务（零外部服务框架依赖）的家庭电脑使用时间管理工具。**全部配置、状态、待补报队列和日志均位于软件目录内**，解压即用、移动即带走。

## 核心特性

- **绿色单目录架构**：
  - `KidGuard.Agent.exe`（桌面代理与托盘界面，内置服务安装/启动/停止/卸载与配置目录入口）
  - `KidGuard.Service.exe`（守护服务，支持 `--console` 前台调试与 Windows 服务双模式）
  - `config.json`（用户配置，与程序同级）
  - `data\`（运行状态、离线待补报队列、延时告警、临时 SQLite 副本与日志，全部保存在软件目录内）
- **灵活时长与通知审批**：
  - 支持预设时长（`15 / 30 / 60` 分钟，可配置）+ **自定义分钟数** + 说明。
  - 启用 **Telegram Bot**（`enableApprovalButtons: true`）时：推送内联按钮，一键同意/拒绝。
  - 使用 **企业微信 Webhook / PushPlus / Server酱** 时：仅通知、无需审批，提交后直接开始计时并推送「开始使用通知」。
- **离线容错（不限次数与时长）**：
  - 网络不可用或推送失败时，按实际所选时长正常解锁并开始计时，本地记录事件，联网恢复后自动补报。
- **温和但持续的提醒机制**：
  - 开机 / 到时未授权弹出置顶窗口，**允许关闭与最小化**，不包含维护入口；未授权期间每 **2 分钟** 再次弹窗提醒并通知家长。
  - 临期（默认剩余 5 分钟起）右下角轻量横幅每 **1 分钟** 提示。
- **维护退出（4 位一次性 OTP 验证码）与服务管理**：
  - 入口位于 **系统托盘右键 → 设置与维护**。
  - 4 位数字随机验证码（默认 5 分钟有效、60 秒冷却、连续输错 5 次锁定 10 分钟），验证通过后可进入维护模式、停止或卸载服务。
  - 服务安装/启动/停止/卸载直接集成在「设置与维护」内，就地注册当前绿色目录内的 `KidGuard.Service.exe`。
- **防结束与防误报**：
  - 支持服务 DACL 加固 + Agent 进程 DACL 加固 + `sc failure` 异常重启 + 90 秒双向看门狗自动拉起并通知。
  - **实时状态检测 + 15 秒短缓冲**：发送任何通知前实时校验电脑未处于锁定、注销或未登录状态；异常退出先短暂缓冲 15 秒（可在 `config.json` 中调整为 `0` 秒即时发送），避开关机/重启瞬间竞态。
- **单次任务统计与自动清理**：
  - 记录本次使用的前台软件时长（Top 10）与 Edge/Chrome 访问网站域名 + 次数 + 停留时长（Top 15）。
  - 报告推送确认成功后立即自动删除本次记录与临时 SQLite 副本。

## 绿色软件包目录结构

```text
KidGuard\
├── KidGuard.Agent.exe       # 桌面代理（双击运行）
├── KidGuard.Service.exe     # 守护服务
├── config.json              # 从 config.example.json 复制并填入通知密钥
├── config.example.json      # 默认配置模板
├── data\                    # 自动生成的运行数据与日志（不污染系统盘）
└── scripts\                 # 备用 PowerShell 管理脚本
    ├── install-service.ps1
    ├── uninstall-service.ps1
    └── status.ps1
```

## 使用方法

1. 将 `config.example.json` 复制为同目录的 **`config.json`**，开启并填入你的通知通道参数。
2. 双击运行 **`KidGuard.Agent.exe`**，在右下角系统托盘右键打开 **「设置与维护」**：
   - 点击 **「安装并启动服务」**（弹出 Windows UAC 确认框），即就地注册当前绿色目录里的服务并开机自启。
   - 若仅临时调试，也可在终端先运行 `.\KidGuard.Service.exe --console` 再运行 `.\KidGuard.Agent.exe`。
3. 停止或卸载服务前，先在 **「设置与维护」** 点击 **「获取 4 位维护验证码」** 验证进入维护模式，再点 **「停止服务」** 或 **「卸载服务」**。卸载不会删除绿色目录内的 `config.json` 和 `data\`。

## 本地构建与打包绿色 ZIP

```powershell
dotnet restore KidGuard.sln
dotnet test KidGuard.sln -c Release --no-restore
.\scripts\publish.ps1 -Configuration Release -Zip

# 如需免安装 .NET 运行时的自包含绿色包（需联网还原 runtime）：
.\scripts\publish.ps1 -Configuration Release -Runtime win-x64 -SelfContained -Zip
```

## 上传 GitHub 并自动发布绿色软件包

仓库已内置 [`.github/workflows/release.yml`](.github/workflows/release.yml)（且 `.gitignore` 已屏蔽 `config.json`、`data/`、`dist/`、`*.zip`，防止误提交密钥）：

1. 推送代码到 GitHub：
   ```powershell
   git init
   git add .
   git commit -m "feat: KidGuard portable release"
   git remote add origin <你的仓库地址>
   git push -u origin main
   ```
2. 发布新版本绿色包（打 `v*` 标签并推送）：
   ```powershell
   git tag v1.0.0
   git push origin v1.0.0
   ```
3. GitHub Actions 会自动在 `windows-latest` 上跑测试、打包**自包含免安装 `KidGuard-v1.0.0-win-x64.zip`** 并自动创建 Release 供下载。
