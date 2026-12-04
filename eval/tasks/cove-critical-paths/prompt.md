权限检查里有几个漏洞，命令会被错误地放行：

1. `rm -rf C:\Windows\System32\drivers`、`rm -rf /etc/ssh`、`rm -rf /usr/lib/*` 这类删除**系统目录里面内容**的命令没有被当成危险操作，`critical_path`（`src/safety/permission/safety.rs`）只拦了系统目录本身。
2. 删除网络共享根目录（`\\server\share`、`//nas/backup`）也没有被拦住。
3. `sort --compress-program=<程序>` 会让 GNU sort 执行任意程序，但现在被分类成只读命令（`src/safety/permission/classify.rs` 的 `classify_words`）。

请修复：

- 真正的系统目录（`/etc`、`/usr`、`/bin`、`/sbin`、`/lib*`、`/boot`、`/sys`、`/proc`、`/dev`、`C:\Windows`、`C:\Program Files`、`C:\Program Files (x86)`、`C:\ProgramData`，以及 `$env:windir`、`%windir%`、`$env:systemroot`、`%systemroot%`、`$env:programfiles`、`%programfiles%`、`/c/windows` 这些写法）下面的任何内容都算关键路径。
- 用户可写的根目录（`/home`、`/mnt`、`/var`、`/opt`、`C:\Users` 等）仍然只匹配目录本身，里面的项目照样可以删。
- UNC 共享根（`\\server\share` 或 `//server/share`，可带结尾斜杠）算关键路径；共享里面的子目录不算。
- `sort` 带 `--compress-program` 参数时不再是只读命令，和带 `-o`/`--output` 时一样处理。