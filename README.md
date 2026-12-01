# gemini-approve

macOS 上的 Gemini Task 模式辅助工具。它读本机辅助功能树，根据配置处理 Gemini 内联确认卡；不注入 Gemini，也不访问网络。**启用后，配置允许的卡片会直接发送批准动作**，包括可能修改或删除文件的工具调用。`denyLabels` 过滤的是**按钮文案**，不是工具要执行的命令。首次使用建议先跑 `--dry-run`；只希望允许一次时，将 `allowLabels` 缩窄到 `允许一次` / `Allow once`。

## 安装

目标是 Apple Silicon、macOS 15 及以上。Gemini UI 识别规则基于仓库原先支持的 `com.google.GeminiMacOS` 1.150.3.1601；新版 Gemini 如果改变辅助功能树，工具可能会跳过不认识的卡片。

```sh
# 从源码安装（需要 Xcode Command Line Tools）
./install.sh

# 从 Releases 的预编译压缩包解压后安装（不需要编译器）
./install.sh --prebuilt
```

安装器保留已有配置，将程序装到 `~/.local/share/gemini-approve/`，并加载 `com.geminiapprove.agent`。在系统设置 › 隐私与安全性 › 辅助功能添加该目录下的 `gemini-approve`。默认临时签名，重编译后可能需要重新授权；可以通过 `CODESIGN_IDENTITY` 指定固定证书。

```sh
tail -f ~/Library/Logs/gemini-approve.log
./uninstall.sh         # 停止并移除 LaunchAgent
./uninstall.sh --purge # 一并移除程序和配置
```

## 状态机怎么工作

- **观察 → 等待按压 → 验证。** 只处理已知选中会话内、符合内联卡结构的确认控件：识别同一组中的批准和拒绝按钮及卡片正文；批准按钮还必须可用且在窗口和滚动区内。延迟后重新核对会话、卡片和视口；发生变化就丢弃旧动作，等下一次稳定观察。同一时间只处理一张卡。
- **诊断不是否决权。** 树读不完整（Gemini 会对某些 `AXGroup` 稳定返回 `AXChildren:-25200`）或 `AXIdentifier` 读失败，只当"这条证据缺失"，不当"这个窗口不可用"；能不能动手只看具体证据：卡片正文一致、允许按钮仍在窗口内且可用。
- **动作和结果分开。** `AXPress` 明确拒绝时不进入成功验证；可能已送达的请求以界面观察为准。只有在同一个窗口、同一会话，并连续读到卡片消失后，才记为“已确认卡片消失”；视口位置只作旁证，读不到不会因此拒按，也不会因此卡住后续重试。这不是服务端回执。不完整的 AX 快照、界面切换、按钮变灰不能当成成功。确认同一张卡仍在时，至少等 8 秒才允许重试；结果不明时不盲重试。被静音的卡片只要真的消失过就解除静音，所以同一个命令重跑不会被永久忽略。
- **跟进 → 确认到达 → 处理 → 切回。** 侧边栏的「需要注意」只用来选目标，不表示有确认卡。按下目标后，要看到原窗口实际选中目标会话才继续。目标有多张卡时逐张处理；只有输入需求而无卡时延长退避。输入框里有未发送的草稿也会照样切换；用户已换会话、原会话不可点时不强行切回。切换超时就放弃此次会话访问，不把迟到的切换当作已确认到达。
- **窗口身份会变。** 切换会话时 Gemini 可能重建窗口元素，所以"是否到达"按"哪个窗口正显示目标会话"判断，不绑定窗口元素的身份；到达预算 15 秒，超时后 20 秒再试一次，而不是冷却两分钟。
- **进程和窗口生命周期。** 退出 Gemini 后只等待，不启动应用。关窗默认重开窗口并改为隐藏（`windowlessRecovery: "hide"`，可设为 `off` 只等待），只对仍在后台运行的原 PID 动手；重开优先用 AppleEvent，没有自动化权限就回退 `open -g -b com.google.GeminiMacOS`，不需要任何 TCC 授权，也不会把 Gemini 唤到前台。AX 读不到窗口列表不等于关了窗口；恢复结果迟到或用户已开始操作时不会隐藏窗口。

`observe` 和 `watch` 共享同一状态机。前者用 AX 事件唤醒并轮询兜底，后者只轮询。两者的 `--dry-run` 都不按、不切会话、不重开窗口；只能观察当下已打开的会话。普通 `--once` 要确认一次卡片消失才退出；若为此切过会话，会先完成或放弃恢复。`--dry-run --once` 找到一个可按候选即退出。

## 配置

修改 `~/.local/share/gemini-approve/config.json` 后，用 `launchctl kickstart -k gui/$(id -u)/com.geminiapprove.agent` 重启。源码默认值见 `config.json`。无效类型或超界数值会阻止启动，避免悄悄落回比预期更宽的审批规则。

| 键 | 默认 | 作用 |
|---|---|---|
| `allowLabels` / `preferLabels` | 见 `config.json` | 精确匹配批准文案；一张卡有多个允许项时按优先级选一个 |
| `denyLabels` | 拒绝 / 删除 / 取消等 | 添加要跳过的按钮文案；内置规则不会被覆盖 |
| `rejectLabels` | `拒绝` / `不允许` / `Deny` / `Don't allow` | 确认卡的拒绝控件标记，不会被按下 |
| `pressDelay` / `followDelay` | 都为 `[0.4, 1.2]` | 分别在按压、切入和切回前随机取值（秒）。等待结束后重新核对界面；即使设为零，仍至少间隔 120 毫秒重新读取。升级安装会保留旧配置中的数值。 |
| `follow` / `switchBack` | 都为 `true` | 是否跟进徽标、是否恢复原会话 |
| `followCooldown` / `followIdleBackoff` | `120` / `600` | 普通跟进与未发现卡片后的退避（秒） |
| `attentionMarkers` | `需要注意` / `Needs attention` | 匹配侧边栏行的状态字段，不匹配会话标题 |
| `windowlessRecovery` | `hide` | 关窗后重开并隐藏；`off` 只等待 |
| `intervalMs` / `maxDepth` | `700` / `40` | 空闲轮询间隔和 AX 树深度上限 |

## 本地开发与排查

```sh
./test.sh                         # 无需 Gemini 或辅助功能权限
./build.sh                        # 编译并验证签名，再更新 dist/gemini-approve
./dist/gemini-approve observe --dry-run --verbose
./dist/gemini-approve dump --filter 允许
```

- `ApprovalMachine.swift`：状态迁移、超时、退避与动作意图；不依赖 macOS AX。
- `InterfaceModel.swift`：从快照提取会话、输入框和确认卡。
- `WindowRecovery.swift`：处理窗口缺失、后台恢复及恢复后的隐藏条件。
- `Accessibility.swift`：读取真实 AX 树、订阅事件，并在实际发出动作前复查元素。
- `gemini-approve.swift`：配置、命令行和单线程调度。

`--verbose` 会记录 AX 扫描、发现徽标到切换复核、切换请求到确认选中、确认选中到首张可按卡片、发现卡片到按压复核及 AX 动作调用的耗时。没有待确认卡时不会产生按压阶段日志。

`dump --all` 会打印当前窗口的辅助功能内容，可能包含私密会话，不要直接分享输出。若按钮名字没变但结构不再匹配，不应扩大 `allowLabels` 来绕过结构校验。

MIT
