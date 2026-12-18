//! Small strongly typed values shared by all crates.

use std::fmt;
use std::ops::RangeInclusive;

/// The size of the blocks requested on the wire: 16 KiB.
pub const BLOCK_SIZE: u32 = 16 * 1024;

macro_rules! index_type {
    ($(#[$doc:meta])* $name:ident) => {
        $(#[$doc])*
        #[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash)]
        pub struct $name(u32);

        impl $name {
            /// Wraps a raw index.
            pub const fn new(index: u32) -> Self {
                Self(index)
            }

            /// The raw index.
            pub const fn get(self) -> u32 {
                self.0
            }

            /// The index as a `usize`, for slicing.
            pub const fn as_usize(self) -> usize {
                self.0 as usize
            }
        }

        impl fmt::Display for $name {
            fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
                self.0.fmt(f)
            }
        }
    };
}

index_type!(
    /// The position of a piece in a torrent. A separate type, so that a piece
    /// number cannot be passed where a file number is expected.
    PieceIndex
);
index_type!(
    /// The position of a file in a torrent's file list.
    FileIndex
);

/// How much a file is wanted: 0 (skip) to 7 (most wanted), as in libtorrent.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub struct FilePriority(u8);

impl FilePriority {
    /// Do not download.
    pub const SKIP: Self = Self(0);
    /// Download with the least urgency.
    pub const LOW: Self = Self(1);
    /// The default.
    pub const NORMAL: Self = Self(4);
    /// Download first.
    pub const HIGH: Self = Self(7);

    /// Returns `None` above 7.
    pub const fn new(level: u8) -> Option<Self> {
        if level <= 7 { Some(Self(level)) } else { None }
    }

    /// The level, 0 to 7.
    pub const fn get(self) -> u8 {
        self.0
    }
}

impl Default for FilePriority {
    fn default() -> Self {
        Self::NORMAL
    }
}

/// One priority for each file of a torrent.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct FilePriorities(Vec<FilePriority>);

impl FilePriorities {
    /// All files at normal priority.
    pub fn new(file_count: usize) -> Self {
        Self(vec![FilePriority::NORMAL; file_count])
    }

    /// Only the listed files are wanted (magnet `so=`); everything else is skipped.
    /// Indices past the end are ignored, so hostile ranges cost nothing.
    pub fn select_only(file_count: usize, selected: &[RangeInclusive<u32>]) -> Self {
        let mut all = vec![FilePriority::SKIP; file_count];
        for range in selected {
            let start = *range.start() as usize;
            let end = (*range.end() as usize).min(file_count.saturating_sub(1));
            if let Some(slice) = all.get_mut(start..=end) {
                slice.fill(FilePriority::NORMAL);
            }
        }
        Self(all)
    }

    /// The priority of a file.
    pub fn get(&self, file: FileIndex) -> Option<FilePriority> {
        self.0.get(file.as_usize()).copied()
    }

    /// Changes a file's priority; returns false if the file does not exist.
    pub fn set(&mut self, file: FileIndex, priority: FilePriority) -> bool {
        self.0
            .get_mut(file.as_usize())
            .map(|slot| *slot = priority)
            .is_some()
    }

    /// All priorities in file order.
    pub fn as_slice(&self) -> &[FilePriority] {
        &self.0
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn priority_range() {
        assert!(FilePriority::new(7).is_some());
        assert!(FilePriority::new(8).is_none());
    }

    #[test]
    fn select_only_clamps_hostile_ranges() {
        let p = FilePriorities::select_only(4, &[1..=2, 3..=u32::MAX, 9..=12]);
        let levels: Vec<_> = p.as_slice().iter().map(|p| p.get()).collect();
        assert_eq!(levels, [0, 4, 4, 4]);
        assert_eq!(
            FilePriorities::select_only(0, &[0..=u32::MAX])
                .as_slice()
                .len(),
            0
        );
    }
}
