加一个 `/model next` 命令：只为**下一个任务**指定模型，用一次之后恢复自动路由。

用法：`/model next <main|fast|auto|模型名>`

- `main`：下一个任务用主模型；`fast`：用快速模型（没有配置快速模型时报错"没有配置快速模型"）；其他名字：直接用这个模型名。参数忽略首尾空白和大小写。
- `auto`（或不带参数）：取消已经设置的指定，恢复自动路由。
- 指定只作用于下一次 `begin_task`，那个任务不再按提示词分类，之后的任务照常自动路由。生效时的模型提示写成 `[model] <模型>（用户用 /model next 指定）`。
- 命令执行后打印一行确认，比如 `下一个任务的模型：fast（仅一次，之后恢复自动路由）`。

实现要求：在 `src/model/routing.rs` 的 `ModelRouter` 上加公开方法

```rust
pub fn pin_next_task(&self, which: &str) -> std::result::Result<String, String>
```

返回实际指定的模型名（`auto` 时返回一句说明），错误时返回给用户看的错误信息；在 `src/commands/model.rs` 里接上 `/model next` 子命令，并更新 `/model` 的帮助文字。