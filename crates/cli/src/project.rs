//! The per-project configuration file: `<data-dir>/projects/<hash of the workspace
//! key>.toml`. Nothing is ever written into the workspace (0004 §1).

use std::path::{Path, PathBuf};

use serde::{Deserialize, Serialize};

#[derive(Debug, Default, Clone, PartialEq, Serialize, Deserialize)]
pub struct ProjectFile {
    /// The workspace this file belongs to (informational).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub workspace: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub check_build: Option<Vec<String>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub check_test: Option<Vec<String>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub conventions: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub base_url: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub window: Option<usize>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub slot: Option<i64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub check_timeout_secs: Option<u64>,
    /// Action schema mode: `flat` (default) or `oneof` (0006 D2).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub schema: Option<String>,
}

/// Where the project file of the workspace with comparison key `key` lives.
pub fn path(data_dir: &Path, key: &str) -> PathBuf {
    data_dir
        .join("projects")
        .join(format!("{:016x}.toml", cl_budget::count::stable_hash(key)))
}

pub fn load(path: &Path) -> Result<ProjectFile, String> {
    match std::fs::read_to_string(path) {
        Ok(text) => toml::from_str(&text).map_err(|e| format!("{}: {e}", path.display())),
        Err(err) if err.kind() == std::io::ErrorKind::NotFound => Ok(ProjectFile::default()),
        Err(err) => Err(format!("{}: {err}", path.display())),
    }
}

pub fn save(path: &Path, file: &ProjectFile) -> Result<(), String> {
    let text = toml::to_string_pretty(file).map_err(|e| e.to_string())?;
    if let Some(dir) = path.parent() {
        std::fs::create_dir_all(dir).map_err(|e| format!("{}: {e}", dir.display()))?;
    }
    cl_infra::persist::write_atomic(path, text.as_bytes(), true).map_err(|e| e.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn round_trip_and_missing_file() {
        let dir = tempfile::tempdir().unwrap();
        let p = path(dir.path(), "c:/work/repo");
        assert!(p.starts_with(dir.path().join("projects")));
        assert_eq!(load(&p).unwrap(), ProjectFile::default());
        let file = ProjectFile {
            check_test: Some(vec!["cargo".into(), "test".into()]),
            window: Some(32768),
            ..ProjectFile::default()
        };
        save(&p, &file).unwrap();
        assert_eq!(load(&p).unwrap(), file);
    }
}
