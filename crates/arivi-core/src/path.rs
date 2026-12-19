//! Safe file paths inside a torrent.
//!
//! A `.torrent` is untrusted, and its paths decide where files are written. Every
//! path component is sanitised on the way in, following libtorrent's rules, so a
//! [`TorrentPath`] can never climb out of the download directory by itself.
//! Platform-specific rules (Windows reserved names, case-insensitive file
//! systems) belong to the storage layer.

use std::borrow::Cow;
use std::collections::HashMap;
use std::fmt;

/// Longest component we keep, in bytes. Most file systems allow 255.
const MAX_COMPONENT_BYTES: usize = 240;
/// How far from the end of a long name an extension is searched for.
const EXTENSION_WINDOW: usize = 9;

/// A relative path made only of safe components.
///
/// Guarantees: at least one component; no component is empty, `.` or `..`,
/// or contains `/`, `\`, NUL, control characters or invisible text-direction
/// characters.
#[derive(Debug, Clone, PartialEq, Eq, Hash)]
pub struct TorrentPath(Vec<String>);

impl TorrentPath {
    /// Builds a path from components, or `None` if any is unsafe: no components, or
    /// a component that is empty, `.`, `..`, or contains `/`, `\\`, NUL or a control character.
    pub fn new(components: Vec<String>) -> Option<Self> {
        let safe = |c: &String| {
            !c.is_empty()
                && c != "."
                && c != ".."
                && !c.contains(['/', '\\', '\0'])
                && !c.chars().any(char::is_control)
        };
        (!components.is_empty() && components.iter().all(safe)).then_some(Self(components))
    }

    /// Builds a path from components that are already safe.
    pub(crate) fn from_safe(components: Vec<String>) -> Self {
        debug_assert!(!components.is_empty());
        Self(components)
    }

    /// The components, outermost directory first.
    pub fn components(&self) -> &[String] {
        &self.0
    }

    /// The last component.
    pub fn file_name(&self) -> &str {
        self.0.last().map_or("", String::as_str)
    }

    pub(crate) fn components_mut(&mut self) -> &mut Vec<String> {
        &mut self.0
    }
}

impl fmt::Display for TorrentPath {
    /// Components joined by `/`, which is for display; use `components` to build a real path.
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.0.join("/"))
    }
}

/// Whether names that differ only in case are the same file.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum CaseRule {
    /// `A` and `a` are different files (most Unix file systems).
    Sensitive,
    /// `A` and `a` are the same file (Windows, default macOS).
    Insensitive,
}

impl CaseRule {
    fn fold(self, name: &str) -> Cow<'_, str> {
        match self {
            Self::Sensitive => Cow::Borrowed(name),
            Self::Insensitive => Cow::Owned(name.to_lowercase()),
        }
    }
}

/// Characters that are dropped entirely.
fn is_filtered(c: char) -> bool {
    matches!(c,
        '/' | '\\' | '\0'
        | '\u{061c}' | '\u{200b}'..='\u{200f}' | '\u{202a}'..='\u{202e}'
        | '\u{2060}'..='\u{2064}' | '\u{2066}'..='\u{2069}' | '\u{feff}')
}

/// Characters replaced by `_`: C0 and C1 controls and DEL.
fn is_invalid(c: char) -> bool {
    c < ' ' || ('\u{7f}'..='\u{9f}').contains(&c)
}

/// Sanitises one raw path component.
///
/// `keep` decides what happens to a component that sanitises to nothing or to
/// only dots: `true` replaces it with `_`, `false` drops it (`None`).
/// Empty input always becomes `_`, because a file must have a name.
pub(crate) fn sanitize_component(raw: &[u8], keep: bool) -> Option<String> {
    if raw.is_empty() {
        return Some("_".to_owned());
    }
    let mut cleaned = String::with_capacity(raw.len());
    for chunk in raw.utf8_chunks() {
        for c in chunk.valid().chars() {
            if is_filtered(c) {
                continue;
            }
            cleaned.push(if is_invalid(c) { '_' } else { c });
        }
        if !chunk.invalid().is_empty() {
            cleaned.push('_');
        }
    }
    if cleaned.len() > MAX_COMPONENT_BYTES {
        cleaned = shorten(&cleaned);
    }
    if cleaned.len() <= 2 && cleaned.chars().all(|c| c == '.') {
        return keep.then(|| "_".to_owned());
    }
    Some(cleaned)
}

/// Cuts a long name to 240 bytes but keeps a short extension.
fn shorten(name: &str) -> String {
    let extension = name
        .rfind('.')
        .filter(|&dot| dot > 0 && name.len() - dot <= EXTENSION_WINDOW);
    let mut cut = extension.unwrap_or(name.len()).min(MAX_COMPONENT_BYTES);
    while !name.is_char_boundary(cut) {
        cut -= 1;
    }
    let mut short = name[..cut].to_owned();
    if let Some(dot) = extension {
        short.push_str(&name[dot..]);
    }
    short
}

/// `bar.txt` becomes `bar.1.txt`, `bar` becomes `bar.1`.
fn numbered(name: &str, n: usize) -> String {
    match name.rfind('.').filter(|&dot| dot > 0) {
        Some(dot) => format!("{}.{n}{}", &name[..dot], &name[dot..]),
        None => format!("{name}.{n}"),
    }
}

/// A directory tree of the paths placed so far.
#[derive(Default)]
struct Tree {
    nodes: Vec<TreeNode>,
}

#[derive(Default)]
struct TreeNode {
    children: HashMap<String, usize>,
    is_file: bool,
}

impl Tree {
    fn new() -> Self {
        Self {
            nodes: vec![TreeNode::default()],
        }
    }

    /// The index of the component that cannot be used as it is, if any:
    /// a file where a directory is needed, or a file or directory with the same name.
    fn clash(&self, components: &[String], case: CaseRule) -> Option<usize> {
        let mut node = 0;
        for (index, component) in components.iter().enumerate() {
            let &child = self.nodes[node]
                .children
                .get(case.fold(component).as_ref())?;
            let last = index + 1 == components.len();
            let taken = &self.nodes[child];
            if taken.is_file || (last && !taken.children.is_empty()) {
                return Some(index);
            }
            node = child;
        }
        None
    }

    fn insert_file(&mut self, components: &[String], case: CaseRule) {
        let mut node = 0;
        for component in components {
            node = match self.nodes[node].children.get(case.fold(component).as_ref()) {
                Some(&child) => child,
                None => {
                    let child = self.nodes.len();
                    self.nodes.push(TreeNode::default());
                    self.nodes[node]
                        .children
                        .insert(case.fold(component).into_owned(), child);
                    child
                }
            };
        }
        self.nodes[node].is_file = true;
    }
}

/// Renames paths so that no two collide and no file is also a directory.
///
/// Two files with the same path, or a file `a` next to `a/b`, cannot both exist on
/// disk. Later entries are renamed. The flag marks entries never written (padding).
/// With [`CaseRule::Insensitive`], names that differ only in case also collide.
pub fn resolve_conflicts<'a>(
    paths: impl Iterator<Item = (&'a mut TorrentPath, bool)>,
    case: CaseRule,
) {
    let mut tree = Tree::new();
    // Remember which suffix was used last, so that a thousand identical names
    // cost a thousand lookups instead of a million. Directories that had to be
    // renamed are renamed the same way for every file inside them.
    let mut file_suffix: HashMap<String, usize> = HashMap::new();
    let mut dir_suffix: HashMap<String, usize> = HashMap::new();
    for (path, skip) in paths {
        if skip {
            continue;
        }
        let components = path.components_mut();
        let last = components.len() - 1;
        let mut originals: Option<Vec<String>> = None;
        while let Some(index) = tree.clash(components, case) {
            let originals = originals.get_or_insert_with(|| components.clone());
            let key = originals[..=index].join("/");
            let suffix = if index == last {
                let n = file_suffix.entry(key).or_insert(0);
                *n += 1;
                *n
            } else {
                let n = dir_suffix.entry(key).or_insert(1);
                if components[index] != originals[index] {
                    *n += 1; // the name chosen earlier is taken as well
                }
                *n
            };
            components[index] = numbered(&originals[index], suffix);
        }
        tree.insert_file(components, case);
    }
}

#[cfg(test)]
mod tests {
    use std::collections::HashSet;

    use super::*;

    /// The first, simple implementation, kept as a test oracle.
    ///
    /// Two files with the same path, or a file `a` next to `a/b`, cannot both exist on
    /// disk. Later entries are renamed. `skip` marks entries never written (padding).
    pub(super) fn reference_resolve_conflicts<'a>(
        paths: impl Iterator<Item = (&'a mut TorrentPath, bool)>,
    ) {
        let mut files: HashSet<String> = HashSet::new();
        let mut dirs: HashSet<String> = HashSet::new();
        // Remember which suffix was used last, so that a thousand identical names
        // cost a thousand lookups instead of a million. Directories that had to be
        // renamed are renamed the same way for every file inside them.
        let mut file_suffix: HashMap<String, usize> = HashMap::new();
        let mut dir_suffix: HashMap<String, usize> = HashMap::new();
        for (path, skip) in paths {
            if skip {
                continue;
            }
            let components = path.components_mut();
            let originals = components.clone();
            let last = originals.len() - 1;
            loop {
                let clash = (1..originals.len())
                    .find(|&k| files.contains(&components[..k].join("/")))
                    .map(|k| k - 1)
                    .or_else(|| {
                        let full = components.join("/");
                        (files.contains(&full) || dirs.contains(&full)).then_some(last)
                    });
                let Some(index) = clash else { break };
                let key = originals[..=index].join("/");
                let suffix = if index == last {
                    let n = file_suffix.entry(key).or_insert(0);
                    *n += 1;
                    *n
                } else {
                    let n = dir_suffix.entry(key).or_insert(1);
                    if components[index] != originals[index] {
                        *n += 1; // the name chosen earlier is taken as well
                    }
                    *n
                };
                components[index] = numbered(&originals[index], suffix);
            }
            for k in 1..components.len() {
                dirs.insert(components[..k].join("/"));
            }
            files.insert(components.join("/"));
        }
    }

    fn clean(raw: &str, keep: bool) -> Option<String> {
        sanitize_component(raw.as_bytes(), keep)
    }

    #[test]
    fn traversal_is_neutralised() {
        assert_eq!(clean("..", true).as_deref(), Some("_"));
        assert_eq!(clean(".", true).as_deref(), Some("_"));
        assert_eq!(clean("..", false), None);
        assert_eq!(clean("a/../b", true).as_deref(), Some("a..b"));
        assert_eq!(clean("/", true).as_deref(), Some("_"));
        assert_eq!(clean("\\", false), None);
        assert_eq!(clean("..\\..\\etc", true).as_deref(), Some("....etc"));
        assert_eq!(clean("", false).as_deref(), Some("_"));
    }

    #[test]
    fn dots_inside_names_survive() {
        assert_eq!(clean("abc....def", true).as_deref(), Some("abc....def"));
        assert_eq!(clean("...", true).as_deref(), Some("..."));
        assert_eq!(clean(".hidden", true).as_deref(), Some(".hidden"));
    }

    #[test]
    fn spoofing_and_control_characters() {
        // right-to-left override makes "exe.txt" display backwards
        assert_eq!(clean("a\u{202e}txt.exe", true).as_deref(), Some("atxt.exe"));
        assert_eq!(clean("a\u{200b}b\u{feff}", true).as_deref(), Some("ab"));
        assert_eq!(
            clean("a\u{1}b\u{7f}c\u{85}", true).as_deref(),
            Some("a_b_c_")
        );
        assert_eq!(clean("a\0b", true).as_deref(), Some("ab"));
    }

    #[test]
    fn invalid_utf8_becomes_underscores() {
        assert_eq!(sanitize_component(b"a\xffb", true).as_deref(), Some("a_b"));
        assert_eq!(sanitize_component(b"\xc3", true).as_deref(), Some("_"));
    }

    #[test]
    fn long_names_keep_their_extension() {
        let name = format!("{}.mkv", "é".repeat(200));
        let short = clean(&name, true).expect("kept");
        assert!(short.len() <= MAX_COMPONENT_BYTES + EXTENSION_WINDOW);
        assert!(short.ends_with(".mkv"));
        let plain = clean(&"x".repeat(1000), true).expect("kept");
        assert_eq!(plain.len(), MAX_COMPONENT_BYTES);
        let odd = clean(&"é".repeat(300), true).expect("kept");
        assert!(odd.len() <= MAX_COMPONENT_BYTES);
    }

    #[test]
    fn conflicts_are_resolved() {
        let make =
            |parts: &[&str]| TorrentPath::from_safe(parts.iter().map(|p| (*p).into()).collect());
        let mut paths = [
            make(&["t", "bar.txt"]),
            make(&["t", "bar.txt"]),
            make(&["t", "bar.txt"]),
            make(&["t", "x"]),
            make(&["t", "x", "y"]),
            make(&["t", "x", "z"]),
            make(&[".pad", "5"]),
            make(&[".pad", "5"]),
        ];
        resolve_conflicts(
            paths.iter_mut().enumerate().map(|(i, p)| (p, i >= 6)),
            CaseRule::Sensitive,
        );
        let shown: Vec<_> = paths.iter().map(ToString::to_string).collect();
        assert_eq!(
            shown,
            [
                "t/bar.txt",
                "t/bar.1.txt",
                "t/bar.2.txt",
                "t/x",
                "t/x.1/y",
                "t/x.1/z",
                ".pad/5",
                ".pad/5"
            ]
        );
    }
}

#[cfg(test)]
mod oracle_tests {
    use super::*;
    use proptest::prelude::*;

    fn paths() -> impl Strategy<Value = Vec<Vec<String>>> {
        // A tiny alphabet and shallow depth make collisions between files and directories likely.
        let component = prop_oneof![
            Just("a"),
            Just("b"),
            Just("a.1"),
            Just("a.2"),
            Just("b.txt"),
            Just("c")
        ];
        prop::collection::vec(
            prop::collection::vec(component.prop_map(String::from), 1..4),
            1..30,
        )
    }

    proptest! {
        /// After resolving with case folding, no two paths are equal ignoring case,
        /// and no file is a directory of another, ignoring case.
        #[test]
        fn insensitive_results_never_collide(input in paths()) {
            let mixed: Vec<Vec<String>> = input
                .iter()
                .enumerate()
                .map(|(i, p)| p.iter().map(|c| if i % 2 == 0 { c.to_uppercase() } else { c.clone() }).collect())
                .collect();
            let mut list: Vec<_> = mixed.into_iter().map(TorrentPath::from_safe).collect();
            resolve_conflicts(list.iter_mut().map(|p| (p, false)), CaseRule::Insensitive);
            let mut files = std::collections::HashSet::new();
            let mut dirs = std::collections::HashSet::new();
            for path in &list {
                let parts: Vec<String> = path.components().iter().map(|c| c.to_lowercase()).collect();
                prop_assert!(files.insert(parts.join("/")), "case-insensitive duplicate {path}");
                for k in 1..parts.len() { dirs.insert(parts[..k].join("/")); }
            }
            prop_assert!(dirs.is_disjoint(&files));
        }
        #[test]
        fn tree_matches_the_simple_implementation(input in paths(), pads in prop::collection::vec(any::<bool>(), 30)) {
            let make = || input.iter().cloned().map(TorrentPath::from_safe).collect::<Vec<_>>();
            let (mut fast, mut slow) = (make(), make());
            resolve_conflicts(fast.iter_mut().zip(pads.iter().copied()), CaseRule::Sensitive);
            super::tests::reference_resolve_conflicts(slow.iter_mut().zip(pads.iter().copied()));
            prop_assert_eq!(fast, slow);
        }
    }
}
