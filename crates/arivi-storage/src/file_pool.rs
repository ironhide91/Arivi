//! A small cache of open files, so that a torrent with thousands of files does
//! not need thousands of handles. libtorrent keeps 40 by default.

use std::collections::HashMap;
use std::fs::File;
use std::sync::{Arc, Mutex, PoisonError};

#[derive(Default)]
struct Inner {
    /// file index -> (handle, tick of last use)
    files: HashMap<u32, (Arc<File>, u64)>,
    tick: u64,
}

pub(crate) struct FilePool {
    max_open: usize,
    inner: Mutex<Inner>,
}

impl FilePool {
    pub(crate) fn new(max_open: usize) -> Self {
        Self {
            max_open: max_open.max(1),
            inner: Mutex::default(),
        }
    }

    fn lock(&self) -> std::sync::MutexGuard<'_, Inner> {
        // The cache holds no invariant a panic could break, so poisoning is harmless.
        self.inner.lock().unwrap_or_else(PoisonError::into_inner)
    }

    /// Returns the cached handle or opens one. The file is opened without holding the
    /// lock, so a slow open does not stall other files; if two threads race, one handle wins.
    pub(crate) fn get_or_open<E>(
        &self,
        key: u32,
        open: impl FnOnce() -> Result<File, E>,
    ) -> Result<Arc<File>, E> {
        {
            let mut inner = self.lock();
            inner.tick += 1;
            let tick = inner.tick;
            if let Some(entry) = inner.files.get_mut(&key) {
                entry.1 = tick;
                return Ok(Arc::clone(&entry.0));
            }
        }
        let file = Arc::new(open()?);
        let mut inner = self.lock();
        inner.tick += 1;
        let tick = inner.tick;
        if let Some(entry) = inner.files.get_mut(&key) {
            entry.1 = tick;
            return Ok(Arc::clone(&entry.0));
        }
        while inner.files.len() >= self.max_open {
            // Dropping our `Arc` is safe: users of that handle keep it open until done.
            let oldest = inner
                .files
                .iter()
                .min_by_key(|(_, (_, used))| *used)
                .map(|(k, _)| *k);
            match oldest {
                Some(k) => inner.files.remove(&k),
                None => break,
            };
        }
        inner.files.insert(key, (Arc::clone(&file), tick));
        Ok(file)
    }

    pub(crate) fn len(&self) -> usize {
        self.lock().files.len()
    }

    pub(crate) fn handles(&self) -> Vec<Arc<File>> {
        self.lock()
            .files
            .values()
            .map(|(file, _)| Arc::clone(file))
            .collect()
    }

    pub(crate) fn clear(&self) {
        self.lock().files.clear();
    }
}
