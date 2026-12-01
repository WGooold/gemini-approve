# sim-bridge

macOS 上运行在沙盒外的轻量级模拟器/真机桥接守护脚本，用于解决 Gemini 桌面端 Task 模式（`sandbox-exec`）内无法直接调用 iOS Simulator（`CoreSimulatorService` XPC 被拒）或 Android Emulator（`ps` / 进程检查受限）的问题。

零第三方依赖，仅使用 Python 3 标准库。

## 原理

Gemini 桌面端在本地执行命令时，会通过 macOS 内核级 `sandbox-exec` 限制子进程的系统服务访问（且规则强制继承给所有子进程）。

`sim-bridge.py` 在你的本机常规终端（沙盒外）作为后台守护进程启动：
- 同时监听 **本地文件队列**（`~/.gemini-sim-bridge/inbox/`，`0700` 权限）和 **`127.0.0.1` 回环 HTTP 接口**（Bearer Token 鉴权）。
- 沙盒内的 Agent 只需调用 `sim-bridge-cli.py` 往 `inbox/` 投递 JSON 任务、从 `jobs/` 读取状态与日志——**无需网络访问权限**，也不用反复弹审批卡。
- 严格白名单 + 无 Shell 执行（`subprocess.Popen(..., shell=False)`），仅允许运行配置里明确列出的脚本或工具（默认仅开放 `simctl` 与自动探测到的 `adb`）。

## 快速开始

### 1. 准备配置（可选）

默认不写配置即可直接使用 `simctl` 和 `adb`，工作目录限制在 `~` 下。如果需要允许自己的项目构建/测试脚本或自定义环境变量，复制示例配置：

```sh
mkdir -p ~/.gemini-sim-bridge
cp sim-bridge/config.example.json ~/.gemini-sim-bridge/config.json
```

按实际路径编辑 `~/.gemini-sim-bridge/config.json`（支持 `~` 展开）：

| 字段 | 说明 |
|---|---|
| `port` | 本地回环端口，默认 `18765` |
| `allowed_cwd_roots` | 允许任务执行的根目录白名单 |
| `allowed_scripts_dir` | 允许运行的 Python 脚本所在目录 |
| `allowed_scripts` | 上述目录中允许执行的脚本文件名白名单 |
| `allowed_binaries` | 允许直接调用的二进制工具映射（如 `simctl`、`adb`、`xcodebuild`） |
| `env` / `extra_path` | 自动注入给子进程的环境变量与额外 `PATH`（如 `DEVELOPER_DIR`、`JAVA_HOME`、`ANDROID_HOME`） |

### 2. 在本机终端启动守护进程（沙盒外）

```sh
python3 sim-bridge/sim-bridge.py --daemon
```

常用运维命令：

```sh
python3 sim-bridge/sim-bridge.py --stop           # 停止后台服务
tail -f ~/.gemini-sim-bridge/bridge.log           # 查看服务日志
```

### 3. 在沙盒内（或任意终端）通过 CLI 调用

```sh
# 检查服务状态
python3 sim-bridge/sim-bridge-cli.py health

# 列出已启动的 iOS 模拟器
python3 sim-bridge/sim-bridge-cli.py run simctl -- list devices booted

# 查看 Android 设备列表
python3 sim-bridge/sim-bridge-cli.py run adb -- devices -l

# 运行白名单里的自定义测试脚本
python3 sim-bridge/sim-bridge-cli.py run --cwd ~/Projects/my-app --timeout 1800 run-ios-tests.py -- --scheme MyApp

# 查询任务状态与尾部日志
python3 sim-bridge/sim-bridge-cli.py status <job_id> --tail 80

# 取消运行中的任务
python3 sim-bridge/sim-bridge-cli.py cancel <job_id>
```

> 提示：如果使用 Gemini 桌面端，请确保 `~/.gemini-sim-bridge`（或其父目录）在「已连接文件夹（Connected Folders）」中，Agent 即可直接通过 `sim-bridge-cli.py` 投递并读取测试日志。可通过环境变量 `SIM_BRIDGE_HOME` 或 `--home` 参数切换数据目录。

## 安全边界

- **仅限本机**：HTTP 仅绑定 `127.0.0.1`，不对外网或局域网暴露；Token 文件 `state.json` 权限为 `0600`，`inbox/` 与 `jobs/` 权限为 `0700`。
- **禁止任意命令**：不拼接 Shell 字符串，不在 `allowed_scripts` / `allowed_binaries` 中的工具一律拒绝；`cwd` 必须落在 `allowed_cwd_roots` 内。
- **不泄露凭据**：配置文件放在用户本地 `~/.gemini-sim-bridge/`，不要提交包含私人路径或敏感信息的 `config.json`。
