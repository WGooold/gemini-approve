# gemini-approve

让 Gemini 桌面版（macOS）在 Task 模式里**不再每步都等你点"允许"**。

它不修改 Gemini，不做注入，不碰网络。只是一个本机的辅助功能（Accessibility）小工具：
看到确认卡片就替你按下「允许」，卡片出现在别的会话里就先切过去、按完再切回来。

```
[22:21:28] follow → sidebar.conversation.c_15b2…  “…” 需要注意
[22:21:29] pressed 「允许」 trigger=follow
```

## 支持范围

| 项 | 值 |
|---|---|
| 芯片 | **Apple Silicon（arm64）**，Intel 不支持 |
| 系统 | macOS 15 及以上（在 macOS 27.2.1 上验证） |
| Gemini 桌面版 | **1.150.3.1601**（`com.google.GeminiMacOS`，构建代号 Janus） |
| 编译依赖 | Xcode Command Line Tools（`swiftc`） |

只在上述版本上验证过。Gemini 换版本后按钮的 `AXIdentifier` 或卡片结构若变化，需要重新对一次（方法见文末“排查”）。

## 安装

### 方式一：下载预编译包（不需要 Xcode）

到 [Releases](https://github.com/WGooold/gemini-approve/releases) 下载 `gemini-approve-*-macos-arm64.zip`，解压后：

```sh
./install.sh --prebuilt
```

### 方式二：从源码编译

```sh
git clone https://github.com/WGooold/gemini-approve.git
cd gemini-approve
./install.sh              # 需要 Xcode Command Line Tools：xcode-select --install
```

`install.sh` 会编译、安装到 `~/.local/share/gemini-approve/`、写入并加载 LaunchAgent（登录自启、崩溃自动拉起），然后**自动打开辅助功能设置页**。

最后一步必须手动，macOS 不允许程序化授权：

> 系统设置 › 隐私与安全性 › 辅助功能 › **+** › `~/.local/share/gemini-approve/gemini-approve`

（在文件选择框里按 `Cmd+Shift+G` 粘贴路径。加完不需要重启，脚本会自己继续。）

如果你本机有代码签名证书，建议这么装：

```sh
CODESIGN_IDENTITY="Apple Development: you@example.com (XXXXXXXXXX)" ./install.sh
```

默认是 ad-hoc 签名，改动重新编译后签名指纹变化，辅助功能授权会失效、需要重新添加；用固定证书签名则后续重编译都能保留授权。

## 确认它真的在跑

```sh
tail -f ~/Library/Logs/gemini-approve.log
```

就绪的样子：

```
config=/Users/you/.local/share/gemini-approve/config.json
observe 启动 pid=12345 订阅=48 allow=["允许", "允许一次", ...]
```

如果停在「未获辅助功能权限，等待授权」，说明上面那步没做，或加的是别处的旧文件（例如重编译过）。删掉列表里那条再加一次。

## 它什么时候会动手

只按这几件事同时成立的按钮：

1. 按钮文案（或 `AXIdentifier` 去掉 `tab_stop_` 前缀后）**完全等于**允许列表里的词，默认 `允许` / `允许一次` / `允许在此对话中使用` / `始终允许` / `Allow` / `Allow once` / `Allow for this chat` / `Always allow`；
2. 文案不命中跳过列表（`拒绝`、`不允许`、`删除`、`移除`、`Cancel`、`Delete` …）；
3. 按钮在窗口可见区域内且可用；
4. 卡片在**当前打开的会话**里；不在的话，靠侧边栏「需要注意」徽标判断是哪个会话，切过去按完再切回你原来那个（输入框有草稿时不切）；
5. **每轮只处理一张卡**：按完立刻重新观察，由下一次事件/轮询接手下一张。同时出现多张时不会拿着过期句柄成批乱按。
6. 冷却键是"卡片签名"（窗口 + 按钮文案 + 卡片容器文字），不是元素本身：同一张卡重排版后不会被重复按，不同卡片（命令不同）可以连续处理。
7. 同一张卡 60 秒内只按一次，按完复查卡片是否消失才算成功（SwiftUI 的 `AXPress` 返回值不可靠，只认结果）；没消失则 8 秒后重试并记日志。

每条按下前有 0.5–2.2 秒随机延迟：既要躲开卡片刚渲染完按钮还不可交互的瞬间，也让同意回执的时间分布不像机器。

## 状态兼容性（实测）

| Gemini 窗口状态 | 能否工作 |
|---|---|
| 前台 / 后台 / 其他 App 在前 | 可以，且不抢焦点 |
| ⌘H 隐藏 | 可以 |
| 最小化 | 可以 |
| ⌘W 关掉窗口 | 默认自动重开窗口并改为隐藏（`windowlessRecovery: "hide"`），想彻底退出请用 ⌘Q |

⌘Q 退出 App 后不会替你拉起，脚本会等它回来，日志每 5 秒一次。

## 配置

`~/.local/share/gemini-approve/config.json`，改完 `launchctl kickstart -k gui/$(id -u)/com.geminiapprove.agent` 生效。

| 键 | 默认 | 说明 |
|---|---|---|
| `allowLabels` | 见上 | 允许按钮文案（完全匹配） |
| `denyLabels` | 拒绝/删除/取消… | 命中即跳过，优先级高于 allow |
| `preferLabels` | — | 多个可按时优先选哪个 |
| `pressDelay` | `[0.5, 2.2]` | 按下前随机延迟（秒） |
| `followDelay` | `[0.4, 1.2]` | 切会话/切回的随机间隔 |
| `follow` | `true` | 是否允许自动切到“需要注意”的会话 |
| `switchBack` | `true` | 按完是否切回你原来的会话 |
| `followCooldown` | `120` | 同一会话的最小重试间隔（秒） |
| `followIdleBackoff` | `600` | 切过去却没有可按的卡片（它在等你打字）时，该会话的跳转退避时间（秒） |
| `attentionMarkers` | `需要注意 / Needs attention` | 侧边栏待处理徽标文案 |
| `composerHints` | `接下来做什么？/ Describe a task …` | 输入框占位符，用来判断有没有草稿 |
| `windowlessRecovery` | `hide` | 关窗后行为：`hide` 重开并隐藏，`off` 只记日志 |
| `intervalMs` | `700` | 慢轮询兜底间隔（正常靠 AXObserver 事件触发） |

命令行也能临时调：`gemini-approve observe --dry-run --verbose`（只看不按）、`--no-follow`、`--no-switch-back`、`--labels 允许,...`。

## 卸载

```sh
./uninstall.sh          # 停止并移除 LaunchAgent
./uninstall.sh --purge  # 再删掉程序和配置（辅助功能条目请手动移除）
```

## 风险

它会**自动批准 Gemini 的确认卡片**，包括可能覆盖或删除文件的操作。Gemini 自己的引导文案就写了它可能不经询问地改动文件。用之前请把 `denyLabels` 调到你放心的程度，或者先跑 `--dry-run` 观察一段时间。

辅助功能授权、`AXPress`、随机延迟都只在本机发生；脚本没有网络代码，也不读 Gemini 的数据。账号层面它和你手点「允许」走的是同一套回执，没有额外标记——但绕过确认本身是否算“按界面提示使用服务”，请自己判断。

## 排查

```sh
~/.local/share/gemini-approve/gemini-approve dump --all            # 整棵辅助功能树
~/.local/share/gemini-approve/gemini-approve dump --filter 允许     # 只看确认按钮
```

Gemini 改版后如果不按了，先跑上面第二条，把实际按钮的 `desc` / `id` 对照 `config.json` 的 `allowLabels` 改一下即可。

重新编译（`./build.sh`）会改变二进制，辅助功能授权需要重新添加一次。

## License

MIT
