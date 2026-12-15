# gemini-approve (Windows 版)

适用于 Windows 桌面端 Gemini（`Gemini.exe`）的自动审批辅助守护进程，使用 Windows 原生 UI Automation（`System.Windows.Automation`）读取辅助功能树并复刻原仓库的状态机与安全校验逻辑，**零第三方依赖**，直接由系统自带 .NET Framework 4.x `csc.exe` 编译为原生可执行文件。

## 安装与开机自启

在仓库根目录执行：

```powershell
powershell -ExecutionPolicy Bypass -File .\windows\install.ps1
```

安装脚本会：
1. 编译 `dist\gemini-approve.exe`（命令行调试版）与 `dist\gemini-approvew.exe`（无窗口后台守护版）；
2. 复制到 `%LOCALAPPDATA%\gemini-approve\`，保留已有 `config.json`；
3. 注册名为 `GeminiApproveAgent` 的 Windows 计划任务（当前用户登录时自动启动、交互式桌面会话、无超时、异常退出后 1 分钟自动拉起）并立即启动。

> 说明：Windows Session-0 系统服务无法访问用户桌面 GUI 的 UI Automation 树，因此使用登录触发的交互式计划任务实现开机自启守护。

## 常用命令

```powershell
# 查看实时日志
Get-Content "$env:LOCALAPPDATA\gemini-approve\gemini-approve.log" -Wait -Tail 30

# 仅观察不点击（调试模式）
.\dist\gemini-approve.exe observe --dry-run --verbose

# 导出当前 Gemini 窗口 UIA 控件树
.\dist\gemini-approve.exe dump --filter 允许

# 修改配置后重启守护进程
Stop-Process -Name gemini-approvew -ErrorAction SilentlyContinue
Start-ScheduledTask -TaskName GeminiApproveAgent

# 卸载计划任务（加 -Purge 一并删除程序与配置）
powershell -ExecutionPolicy Bypass -File .\windows\uninstall.ps1
powershell -ExecutionPolicy Bypass -File .\windows\uninstall.ps1 -Purge
```
