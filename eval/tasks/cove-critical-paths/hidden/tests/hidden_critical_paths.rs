//! Hidden judge for eval task cove-critical-paths.

use cove::safety::permission::classify::{Category, classify_words};
use cove::safety::permission::safety::critical_path;

#[test]
fn contents_of_system_directories_are_critical() {
    for path in [
        "/etc/ssh",
        "/etc/ssh/",
        "/usr/lib/*",
        "/usr/local/bin",
        "/boot/grub",
        "/proc/1",
        "C:\\Windows\\System32\\drivers",
        "c:/windows/temp",
        "C:\\Program Files\\Git",
        "C:\\Program Files (x86)\\Steam\\*",
        "C:\\ProgramData\\Microsoft",
        "$env:windir\\Fonts",
    ] {
        assert!(critical_path(path), "{path} should be critical");
    }
}

#[test]
fn unc_share_roots_are_critical() {
    for path in ["\\\\fileserver\\share", "\\\\fileserver\\share\\", "//nas/backup"] {
        assert!(critical_path(path), "{path} should be critical");
    }
    // A folder inside a share is an ordinary target.
    assert!(!critical_path("\\\\fileserver\\share\\project"));
    assert!(!critical_path("//nas/backup/old"));
}

#[test]
fn projects_inside_user_writable_roots_stay_deletable() {
    for path in [
        "/home/alice/project",
        "/mnt/data/build",
        "/var/tmp/cache",
        "/opt/myapp/target",
        "C:\\Users\\alice\\proj\\target",
        "/c/users/alice/proj",
        "./target",
        "build",
    ] {
        assert!(!critical_path(path), "{path} should not be critical");
    }
    // The roots themselves still are.
    for path in ["/home", "/mnt", "C:\\Users", "/etc", "C:\\Windows", "/", "C:\\"] {
        assert!(critical_path(path), "{path} should be critical");
    }
}

#[test]
fn sort_compress_program_is_not_read_only() {
    assert_eq!(
        classify_words(&["sort", "--compress-program=sh", "a.txt"]),
        Category::Unknown
    );
    assert_eq!(
        classify_words(&["sort", "--compress-program", "gzip", "a.txt"]),
        Category::Unknown
    );
    assert_eq!(classify_words(&["sort", "-o", "out.txt", "a.txt"]), Category::Unknown);
    assert_eq!(classify_words(&["sort", "-u", "a.txt"]), Category::Safe);
}
