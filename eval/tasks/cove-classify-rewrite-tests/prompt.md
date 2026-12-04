`src/safety/permission/classify.rs` 里的 `may_rewrite_sources(command, dialect)` 是新加的，还没有任何测试。它判断一条命令行（即使本身可以自动批准）会不会改写项目源码，用来决定之前的检查结果还能不能算数。

请在 `classify.rs` 已有的 `#[cfg(test)] mod tests` 里给它补单元测试，覆盖它的约定：

- 返回 true：`cargo fmt`、`cargo fix`、带 `--fix` 的 `cargo clippy`、`go fmt`、`go fix`、带 `-w`（或 `-w=...`）的 `gofmt`/`shfmt`、不带 `--check` 也不带 `--emit` 的 `rustfmt`；整行里任意一条简单命令命中即可（如 `cargo test && cargo fmt`），`timeout` 这类前缀要能识别。
- 返回 false：只读或只检查的命令，比如 `cargo test`、`cargo clippy`（不带 `--fix`）、`go vet`、`go test`、不带 `-w` 的 `gofmt`/`shfmt`、`rustfmt --check`、`rustfmt --emit ...`，以及无关命令。

只加测试，不要改 `may_rewrite_sources` 本身的实现。改完后 `cargo test --lib safety::permission` 要通过。