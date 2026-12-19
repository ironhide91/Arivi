//! File name rules of the operating system the files are written to.

use arivi_core::CaseRule;

/// A family of file systems with its own naming rules.
///
/// The rules are pure functions of this value, so the Windows rules can be tested
/// on any machine.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Platform {
    /// Linux and other Unix: only `/` and NUL are special.
    Unix,
    /// macOS: case-insensitive by default.
    MacOs,
    /// Windows: reserved names, forbidden characters, case-insensitive.
    Windows,
}

impl Platform {
    /// The platform this program was built for.
    pub const fn current() -> Self {
        if cfg!(windows) {
            Self::Windows
        } else if cfg!(target_os = "macos") {
            Self::MacOs
        } else {
            Self::Unix
        }
    }

    /// Whether names differing only in case are the same file. Case-insensitive
    /// file systems that also ignore Unicode normalisation are not modelled.
    pub const fn case_rule(self) -> CaseRule {
        match self {
            Self::Unix => CaseRule::Sensitive,
            Self::MacOs | Self::Windows => CaseRule::Insensitive,
        }
    }

    /// Turns a (core-sanitised) name into one this platform can create.
    pub fn on_disk_component(self, name: &str) -> String {
        match self {
            Self::Unix | Self::MacOs => name.to_owned(),
            Self::Windows => windows_component(name),
        }
    }
}

fn windows_component(name: &str) -> String {
    let mut out: String = name
        .chars()
        .map(|c| {
            if matches!(c, '<' | '>' | ':' | '"' | '|' | '?' | '*') {
                '_'
            } else {
                c
            }
        })
        .collect();
    // Windows silently strips trailing dots and spaces, which would merge names.
    let kept = out.trim_end_matches(['.', ' ']).len();
    let stripped = out.len() - kept;
    out.truncate(kept);
    out.extend(std::iter::repeat_n('_', stripped));
    if is_reserved_device_name(&out) {
        out.insert(0, '_');
    }
    out
}

/// `CON`, `NUL`, `COM1`... are devices, with or without an extension.
fn is_reserved_device_name(name: &str) -> bool {
    let stem = name.split('.').next().unwrap_or("").trim_end_matches(' ');
    let upper = stem.to_uppercase();
    match upper.as_str() {
        "CON" | "PRN" | "AUX" | "NUL" | "CONIN$" | "CONOUT$" => true,
        _ => {
            let numbered = upper
                .strip_prefix("COM")
                .or_else(|| upper.strip_prefix("LPT"));
            numbered.is_some_and(|n| {
                matches!(
                    n,
                    "1" | "2" | "3" | "4" | "5" | "6" | "7" | "8" | "9" | "¹" | "²" | "³"
                )
            })
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn win(name: &str) -> String {
        Platform::Windows.on_disk_component(name)
    }

    #[test]
    fn windows_forbidden_characters() {
        assert_eq!(win("a<b>c:d\"e|f?g*h"), "a_b_c_d_e_f_g_h");
        assert_eq!(win("report.txt"), "report.txt");
        assert_eq!(win("日本語.txt"), "日本語.txt");
    }

    #[test]
    fn windows_trailing_dots_and_spaces() {
        assert_eq!(win("file."), "file_");
        assert_eq!(win("file. ."), "file___");
        assert_eq!(win("file "), "file_");
        assert_eq!(win(".hidden"), ".hidden");
    }

    #[test]
    fn windows_reserved_names() {
        for reserved in [
            "CON",
            "con",
            "Nul.txt",
            "aux.tar.gz",
            "COM1",
            "lpt9.log",
            "COM¹",
            "CONIN$",
            "con .txt",
        ] {
            assert!(
                win(reserved).starts_with('_'),
                "{reserved} -> {}",
                win(reserved)
            );
        }
        for fine in [
            "CONSOLE",
            "COM0",
            "COM10",
            "LPT",
            "console.txt",
            "xCON",
            "NULL",
        ] {
            assert_eq!(win(fine), fine);
        }
    }

    #[test]
    fn unix_and_macos_keep_names() {
        assert_eq!(Platform::Unix.on_disk_component("CON:x*"), "CON:x*");
        assert_eq!(Platform::MacOs.on_disk_component("a:b"), "a:b");
    }

    #[test]
    fn case_rules() {
        assert_eq!(Platform::Unix.case_rule(), CaseRule::Sensitive);
        assert_eq!(Platform::Windows.case_rule(), CaseRule::Insensitive);
    }
}
