命令跑起来时，控制台会把输出逐行直播出来，有时候太吵了。加一个配置项 `live_output`：

- 布尔值，默认 `true`（保持现在的行为）。设为 `false` 时，命令运行期间不再逐行显示输出（`AgentEvent::Output` 不打印），只看结束时的摘要。
- 可以写在配置文件顶层，也可以写在某个 profile 里（profile 里的值优先），和 `show_reasoning` 一样处理；不要再把它报成不支持的键。
- 它只影响显示，所以项目里的 `.cove.json` 即使未受信任也可以设置它（属于安全键）。
- 运行中用 `/model`、`/config` 等方式重新加载设置时，新值要同步生效。

实现上：`Settings` 增加公开字段 `pub live_output: bool`；`src/app/ui.rs` 提供 `pub fn set_live_output(live: bool)`，启动时和重新加载设置时调用它。