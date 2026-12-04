//! Workspace boundary (0008 §1). New for cove-lite, built on the copied `paths` and
//! `persist`.
//!
//! [`Workspace::resolve`] turns a path the model gave into a [`ResolvedPath`] whose real
//! location (symbolic links followed, `..` applied) is inside the workspace root, or
//! refuses it. Comparisons go through [`crate::paths::key`], so Windows verbatim
//! prefixes (`\\?\`) and letter case do not matter. A path that does not exist yet (a new
//! file) is resolved through its nearest existing ancestor. [`Workspace::write`] checks
//! the path again just before writing and only replaces files atomically (0004 §6),
//! which guards against accidents, not against an adversary: this is no sandbox.

use std::path::{Component, Path, PathBuf};

use crate::paths;

/// Why a path was refused or could not be resolved.
#[derive(Debug, thiserror::Error)]
pub enum PathError {
    /// The real location is outside the workspace (`..`, an absolute path elsewhere, a
    /// symbolic link pointing out, or a dangling link whose target cannot be checked).
    #[error("路径不在工作区内：{path}")]
    OutsideWorkspace { path: String },
    /// The path is inside a `.git` directory (or is a `.git` entry), which is never written.
    #[error("不允许修改 .git 目录下的文件：{path}")]
    GitInternal { path: String },
    #[error("{path}: {source}")]
    Io {
        path: String,
        #[source]
        source: std::io::Error,
    },
}

impl From<PathError> for crate::domain::Error {
    fn from(err: PathError) -> Self {
        match err {
            PathError::Io { path, source } => crate::domain::Error::Io(std::io::Error::new(
                source.kind(),
                format!("{path}: {source}"),
            )),
            other => crate::domain::Error::Workspace(other.to_string()),
        }
    }
}

fn io_error(path: &Path, source: std::io::Error) -> PathError {
    PathError::Io {
        path: paths::display(path),
        source,
    }
}

/// A path checked to be inside the workspace.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ResolvedPath {
    abs: PathBuf,
    rel: String,
    exists: bool,
}

impl ResolvedPath {
    /// The real absolute path (canonical; may carry `\\?\` on Windows; usable with `std::fs`).
    pub fn abs(&self) -> &Path {
        &self.abs
    }

    /// Relative to the workspace root, `/`-separated; empty for the root itself.
    pub fn rel(&self) -> &str {
        &self.rel
    }

    /// Whether the path existed when it was resolved.
    pub fn exists(&self) -> bool {
        self.exists
    }

    /// The absolute path as users write it (no `\\?\`).
    pub fn display(&self) -> String {
        paths::display(&self.abs)
    }

    /// The comparison key of the real path (see [`paths::key`]).
    pub fn key(&self) -> String {
        paths::key(&self.abs)
    }
}

/// The directory tree cove-lite may change.
#[derive(Clone, Debug)]
pub struct Workspace {
    root: PathBuf,
    key: String,
}

impl Workspace {
    /// Opens the workspace at `root`, which must be an existing directory; it is
    /// canonicalized once here.
    pub fn open(root: impl AsRef<Path>) -> Result<Self, PathError> {
        let root = root.as_ref();
        let canonical = std::fs::canonicalize(root).map_err(|err| io_error(root, err))?;
        if !canonical.is_dir() {
            return Err(io_error(
                root,
                std::io::Error::new(std::io::ErrorKind::NotADirectory, "not a directory"),
            ));
        }
        Ok(Self {
            key: paths::key(&canonical),
            root: canonical,
        })
    }

    /// The canonical root.
    pub fn root(&self) -> &Path {
        &self.root
    }

    /// Whether the real (already canonical) path `path` is the root or below it.
    pub fn contains(&self, path: &Path) -> bool {
        self.contains_key(&paths::key(path))
    }

    fn contains_key(&self, key: &str) -> bool {
        key == self.key
            || key
                .strip_prefix(self.key.as_str())
                .is_some_and(|rest| rest.starts_with('/'))
    }

    /// Resolves `user_path` (relative to the root, or absolute inside the workspace).
    /// The longest existing prefix is canonicalized (following symbolic links); the
    /// rest, which does not exist yet, is appended with `.` and `..` applied. The result
    /// must lie inside the workspace.
    pub fn resolve(&self, user_path: impl AsRef<Path>) -> Result<ResolvedPath, PathError> {
        let user_path = user_path.as_ref();
        let refused = || PathError::OutsideWorkspace {
            path: user_path.display().to_string(),
        };
        let candidate = if user_path.is_absolute() {
            user_path.to_path_buf()
        } else {
            // On Windows `\x` (rooted, no drive) and `D:x` (drive-relative) are not
            // absolute; joining keeps their root or drive, and the check below decides.
            self.root.join(user_path)
        };
        let components: Vec<Component> = candidate.components().collect();
        let mut split = components.len();
        let (base, exists) = loop {
            let prefix: PathBuf = components[..split].iter().collect();
            if prefix.as_os_str().is_empty() {
                return Err(refused());
            }
            match std::fs::canonicalize(&prefix) {
                Ok(real) => break (real, split == components.len()),
                Err(err) => {
                    // A link that exists but whose target does not: its target is unknown.
                    if std::fs::symlink_metadata(&prefix)
                        .is_ok_and(|meta| meta.file_type().is_symlink())
                    {
                        return Err(refused());
                    }
                    if split == 0 {
                        return Err(io_error(&candidate, err));
                    }
                    split -= 1;
                }
            }
        };
        let mut abs = base;
        for component in &components[split..] {
            match component {
                Component::Normal(name) => abs.push(name),
                Component::CurDir => {}
                Component::ParentDir => {
                    if !abs.pop() {
                        return Err(refused());
                    }
                }
                Component::Prefix(_) | Component::RootDir => return Err(refused()),
            }
        }
        let key = paths::key(&abs);
        if !self.contains_key(&key) {
            return Err(refused());
        }
        let rel = abs
            .components()
            .skip(self.root.components().count())
            .map(|part| part.as_os_str().to_string_lossy().into_owned())
            .collect::<Vec<_>>()
            .join("/");
        Ok(ResolvedPath { abs, rel, exists })
    }

    /// Whether `path` is a `.git` entry or inside one (any depth, so nested repositories
    /// count too). On Windows the comparison ignores case and the trailing dots, spaces
    /// and `:stream` suffixes Windows ignores.
    pub fn is_git_internal(&self, path: &ResolvedPath) -> bool {
        path.rel.split('/').any(|part| {
            if cfg!(windows) {
                let name = part.split(':').next().unwrap_or(part);
                name.trim_end_matches(['.', ' '])
                    .eq_ignore_ascii_case(".git")
            } else {
                part == ".git"
            }
        })
    }

    /// Checks that `path` may be written: still resolves to the same real location (a
    /// link swapped in since does not redirect the write) and is not git-internal.
    pub fn check_writable(&self, path: &ResolvedPath) -> Result<ResolvedPath, PathError> {
        if self.is_git_internal(path) {
            return Err(PathError::GitInternal {
                path: path.rel.clone(),
            });
        }
        let again = self.resolve(&path.abs)?;
        if again.key() != path.key() {
            return Err(PathError::OutsideWorkspace {
                path: path.rel.clone(),
            });
        }
        if self.is_git_internal(&again) {
            return Err(PathError::GitInternal { path: again.rel });
        }
        Ok(again)
    }

    /// Writes `bytes` to `path` (0004 §6 step 4): checks it again
    /// ([`check_writable`](Self::check_writable)), creates missing parent directories, then
    /// replaces the file atomically ([`crate::persist::replace_file`]). Returns the
    /// directories it created, outermost first, for the checkpoint.
    pub fn write(&self, path: &ResolvedPath, bytes: &[u8]) -> Result<Vec<PathBuf>, PathError> {
        let target = self.check_writable(path)?;
        if std::fs::symlink_metadata(&target.abs).is_ok_and(|meta| meta.is_dir()) {
            return Err(io_error(
                &target.abs,
                std::io::Error::new(std::io::ErrorKind::IsADirectory, "is a directory"),
            ));
        }
        let created = crate::persist::create_dirs(&target.abs)
            .map_err(|err| to_path_error(&target.abs, err))?;
        // The new directories are real ones inside the workspace, but check once more
        // that nothing on the way was swapped for a link in the meantime.
        let target = self.check_writable(&target)?;
        crate::persist::replace_file(&target.abs, bytes)
            .map_err(|err| to_path_error(&target.abs, err))?;
        Ok(created)
    }
}

fn to_path_error(path: &Path, err: crate::domain::Error) -> PathError {
    match err {
        crate::domain::Error::Io(source) => io_error(path, source),
        other => io_error(path, std::io::Error::other(other.to_string())),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn setup() -> (tempfile::TempDir, Workspace) {
        let dir = tempfile::tempdir().unwrap();
        let root = dir.path().join("ws");
        std::fs::create_dir_all(root.join("src")).unwrap();
        std::fs::write(root.join("src").join("main.rs"), "fn main() {}").unwrap();
        std::fs::create_dir_all(root.join(".git")).unwrap();
        std::fs::write(dir.path().join("outside.txt"), "secret").unwrap();
        let workspace = Workspace::open(&root).unwrap();
        (dir, workspace)
    }

    #[test]
    fn relative_paths_resolve_inside() {
        let (_dir, ws) = setup();
        let file = ws.resolve("src/main.rs").unwrap();
        assert!(file.exists());
        assert_eq!(file.rel(), "src/main.rs");
        assert!(ws.contains(file.abs()));
        let dotted = ws.resolve("./src/../src/main.rs").unwrap();
        assert_eq!(dotted.key(), file.key());
        assert_eq!(ws.resolve(".").unwrap().rel(), "");
    }

    #[test]
    fn parent_escapes_are_refused() {
        let (_dir, ws) = setup();
        for path in [
            "../outside.txt",
            "src/../../outside.txt",
            "new/../../x",
            "..",
        ] {
            assert!(
                matches!(ws.resolve(path), Err(PathError::OutsideWorkspace { .. })),
                "{path}"
            );
        }
    }

    #[test]
    fn absolute_paths_must_be_inside() {
        let (dir, ws) = setup();
        let outside = dir.path().join("outside.txt");
        assert!(matches!(
            ws.resolve(&outside),
            Err(PathError::OutsideWorkspace { .. })
        ));
        // A sibling whose name starts with the root's name is not inside it.
        std::fs::create_dir_all(dir.path().join("ws2")).unwrap();
        assert!(matches!(
            ws.resolve(dir.path().join("ws2").join("a")),
            Err(PathError::OutsideWorkspace { .. })
        ));
        // Inside, spelled without canonicalization (no `\\?\`, other case on Windows).
        let plain = paths::plain(ws.root()).join("src").join("main.rs");
        assert_eq!(ws.resolve(&plain).unwrap().rel(), "src/main.rs");
        if cfg!(windows) {
            let upper = PathBuf::from(paths::display(ws.root()).to_uppercase()).join("SRC/MAIN.RS");
            let resolved = ws.resolve(&upper).unwrap();
            assert_eq!(resolved.rel().to_lowercase(), "src/main.rs");
            let verbatim = ws.root().join("src").join("main.rs");
            assert!(verbatim.to_string_lossy().starts_with(r"\\?\"));
            assert!(ws.resolve(&verbatim).is_ok());
        }
    }

    #[test]
    fn new_nested_files_resolve_through_the_nearest_existing_ancestor() {
        let (_dir, ws) = setup();
        let new = ws.resolve("src/a/b/new.rs").unwrap();
        assert!(!new.exists());
        assert_eq!(new.rel(), "src/a/b/new.rs");
        assert!(new.abs().starts_with(ws.root()));
        let created = ws.write(&new, b"x").unwrap();
        assert_eq!(created.len(), 2);
        assert_eq!(std::fs::read(new.abs()).unwrap(), b"x");
        assert!(ws.resolve("src/a/b/new.rs").unwrap().exists());
    }

    #[test]
    fn git_internal_paths_are_detected_and_not_written() {
        let (_dir, ws) = setup();
        for path in [".git/config", ".git", "sub/.git/HEAD"] {
            let resolved = ws.resolve(path).unwrap();
            assert!(ws.is_git_internal(&resolved), "{path}");
            assert!(matches!(
                ws.write(&resolved, b"x"),
                Err(PathError::GitInternal { .. })
            ));
        }
        assert!(!ws.is_git_internal(&ws.resolve(".gitignore").unwrap()));
        assert!(!ws.is_git_internal(&ws.resolve("src/git/x").unwrap()));
        if cfg!(windows) {
            assert!(ws.is_git_internal(&ws.resolve(".GIT/config").unwrap()));
        }
    }

    /// A directory link: a symlink on Unix, a junction (no privilege needed) on Windows.
    fn link_dir(target: &Path, link: &Path) -> bool {
        #[cfg(unix)]
        return std::os::unix::fs::symlink(target, link).is_ok();
        #[cfg(windows)]
        {
            crate::persist::junction(target, link).unwrap();
            true
        }
    }

    #[test]
    fn links_whose_real_path_escapes_are_refused() {
        let (dir, ws) = setup();
        let outside = dir.path().join("elsewhere");
        std::fs::create_dir_all(&outside).unwrap();
        std::fs::write(outside.join("f.txt"), "x").unwrap();
        if !link_dir(&outside, &ws.root().join("escape")) {
            return;
        }
        assert!(matches!(
            ws.resolve("escape/f.txt"),
            Err(PathError::OutsideWorkspace { .. })
        ));
        assert!(matches!(
            ws.resolve("escape/new.txt"),
            Err(PathError::OutsideWorkspace { .. })
        ));
        // A link that stays inside the workspace is fine and resolves to its target.
        if link_dir(&ws.root().join("src"), &ws.root().join("inner")) {
            assert_eq!(ws.resolve("inner/main.rs").unwrap().rel(), "src/main.rs");
        }
    }

    #[test]
    fn a_link_swapped_in_after_resolving_is_caught_before_writing() {
        let (dir, ws) = setup();
        let outside = dir.path().join("elsewhere");
        std::fs::create_dir_all(&outside).unwrap();
        let resolved = ws.resolve("later/f.txt").unwrap();
        if !link_dir(&outside, &ws.root().join("later")) {
            return;
        }
        assert!(matches!(
            ws.write(&resolved, b"x"),
            Err(PathError::OutsideWorkspace { .. })
        ));
        assert!(!outside.join("f.txt").exists());
    }

    #[cfg(unix)]
    #[test]
    fn dangling_links_are_refused() {
        let (dir, ws) = setup();
        std::os::unix::fs::symlink(dir.path().join("nowhere"), ws.root().join("dangling")).unwrap();
        assert!(matches!(
            ws.resolve("dangling"),
            Err(PathError::OutsideWorkspace { .. })
        ));
    }
}
