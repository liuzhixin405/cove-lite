# skills

给 cove 用的技能，不是 cove-lite 自己的代码。

## delegate-to-cove-lite

让 cove 动手改代码前先判断任务复杂度：cove-lite 够得着的（小而明确、有检查命令可验证）交给它，其余自己做。

- `SKILL.md`：判断流程、能力清单（逐项）、委派命令、审查和接手规则。cove 加载它。
- `capabilities.md`：能力、限额、权限、评测证据和出处。cove 拿不准时读它。

安装（用户级，所有项目生效）：

```powershell
Copy-Item -Recurse D:\github\cove-lite\skills\delegate-to-cove-lite $HOME\.cove\skills\
```

设置了 `COVE_DATA_DIR` 的，目标改成 `$env:COVE_DATA_DIR\skills\`。cove 运行中会自动重新加载技能，不用重启。

验证：`cove --dump-system-prompt` 输出里 `# Available skills` 下有 `delegate-to-cove-lite`，或在 cove 里用 `/skills` 查看。卸载：删掉安装的目录。

cove-lite 的工具、限额、权限或评测结论变了，同步改这两个文件，见 `capabilities.md` 末尾的"维护"。
