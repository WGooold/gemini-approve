# gemini-approve (Windows 版)

适用于 Windows 桌面端 Gemini（`Gemini.exe` Electron 客户端）的自动审批与自动续跑辅助守护进程，使用 Windows 原生 UI Automation（`System.Windows.Automation`）与离屏 `PrintWindow` 像素检测复刻状态机与安全校验逻辑，**零第三方依赖**，直接由系统自带 .NET Framework 4.x `csc.exe` 编译为原生可执行文件。

## 核心能力

- **内联工具确认卡自动审批**：识别当前或后台会话的内联确认卡（按 `preferLabels` / `allowLabels` 优先级点击，严格跳过 `denyLabels`）。
- **离屏侧栏徽标与旋转加载圈检测**：针对 Windows Electron 版 `Gemini.exe` 侧栏状态徽标（`aria-hidden="true"`）从 UIA 树剥离的特性，使用 Per-Monitor V2 DPI 感知 + 无焦点抢占的 `PrintWindow(PW_RENDERFULLCONTENT)` 区分高饱和注意力蓝点与旋转中的 `IN_PROGRESS` 加载圈。
- **单轮额度耗尽自动续跑（`autoContinue`）**：监测当前会话或刚结束的后台长任务最新一条助手回复（排除思维链 `thinking-collapsible`、代码块与引号示例词），确认输入框为空（`ql-blank` + `GetLastInputInfo` 物理输入空闲保护）后通过 `ValuePattern` 无焦点写入续跑指令并触发发送，完成后自动切回原会话。

## 安装与开机自启

在仓库根目录执行：

```powershell
powershell -ExecutionPolicy Bypass -File .\windows\install.ps1
```

安装脚本会：
1. 编译 `dist\gemini-approve.exe`（命令行调试版）与 `dist\gemini-approvew.exe`（无窗口后台守护版）；
2. 复制到 `%LOCALAPPDATA%\gemini-approve\`，保留已有 `config.json`（升级时若旧配置缺少 `autoContinue` 字段会自动补齐默认配置）；
3. 注册名为 `GeminiApproveAgent` 的 Windows 计划任务（当前用户登录时自动启动、交互式桌面会话、无超时、异常退出后 1 分钟自动拉起）并立即启动。

> 说明：Windows Session-0 系统服务无法访问用户桌面 GUI 的 UI Automation 树，因此使用登录触发的交互式计划任务实现开机自启守护。

## 测试与常用命令

```powershell
# 运行状态机与 Electron UIA 解析单元测试
powershell -ExecutionPolicy Bypass -File .\windows\test.ps1

# 查看实时日志
Get-Content "$env:LOCALAPPDATA\gemini-approve\gemini-approve.log" -Wait -Tail 30

# 仅观察不点击/不自动发送（调试模式）
.\dist\gemini-approve.exe observe --dry-run --verbose

# 导出当前 Gemini 窗口 UIA 快照与状态摘要
.\dist\gemini-approve.exe dump

# 修改配置后重启守护进程
Stop-Process -Name gemini-approvew -ErrorAction SilentlyContinue
Start-ScheduledTask -TaskName GeminiApproveAgent

# 卸载计划任务（加 -Purge 一并删除程序与配置）
powershell -ExecutionPolicy Bypass -File .\windows\uninstall.ps1
powershell -ExecutionPolicy Bypass -File .\windows\uninstall.ps1 -Purge
```
