//! A complete `.torrent` file.

use arivi_bencode::Ref;

use crate::metadata::{Info, Limits, TorrentError};

/// A parsed `.torrent`: the `info` dictionary plus the outer metadata.
#[derive(Debug, Clone)]
pub struct Torrent {
    info: Info,
    trackers: Vec<Vec<String>>,
    web_seeds: Vec<String>,
    nodes: Vec<(String, u16)>,
    comment: Option<String>,
    created_by: Option<String>,
    creation_date: Option<i64>,
}

impl Torrent {
    /// Parses a `.torrent` file. Bytes after the dictionary, such as a stray
    /// newline, are ignored as other clients do.
    pub fn from_bytes(data: &[u8]) -> Result<Self, TorrentError> {
        Self::from_bytes_with(data, &Limits::default())
    }

    /// Like [`Torrent::from_bytes`] with explicit limits.
    pub fn from_bytes_with(data: &[u8], limits: &Limits) -> Result<Self, TorrentError> {
        let (doc, _) = arivi_bencode::parse_prefix(data, limits.bencode)?;
        let root = doc.root();
        if root.entries().is_none() {
            return Err(TorrentError::NotADictionary);
        }
        let info = Info::from_ref(
            root.get(b"info").ok_or(TorrentError::Field("info"))?,
            limits,
        )?;
        Ok(Self {
            info,
            trackers: trackers(root),
            web_seeds: web_seeds(root),
            nodes: nodes(root),
            comment: string(root, b"comment"),
            created_by: string(root, b"created by"),
            creation_date: root.get(b"creation date").and_then(Ref::as_int),
        })
    }

    /// The `info` dictionary.
    pub fn info(&self) -> &Info {
        &self.info
    }

    /// Tracker URLs in tiers (BEP 12). Not yet validated as URLs.
    pub fn trackers(&self) -> &[Vec<String>] {
        &self.trackers
    }

    /// HTTP seed URLs (BEP 19), without duplicates.
    pub fn web_seeds(&self) -> &[String] {
        &self.web_seeds
    }

    /// DHT bootstrap nodes.
    pub fn nodes(&self) -> &[(String, u16)] {
        &self.nodes
    }

    /// The free-form comment.
    pub fn comment(&self) -> Option<&str> {
        self.comment.as_deref()
    }

    /// The creating program.
    pub fn created_by(&self) -> Option<&str> {
        self.created_by.as_deref()
    }

    /// Creation time in seconds since 1970.
    pub fn creation_date(&self) -> Option<i64> {
        self.creation_date
    }
}

fn string(dict: Ref<'_, '_>, key: &[u8]) -> Option<String> {
    let text = dict.get(key)?.as_bytes()?;
    Some(String::from_utf8_lossy(text).into_owned())
}

/// A URL string with surrounding whitespace removed; `None` if empty or not UTF-8.
fn url(value: Ref<'_, '_>) -> Option<String> {
    let text = std::str::from_utf8(value.as_bytes()?).ok()?.trim();
    (!text.is_empty()).then(|| text.to_owned())
}

/// `announce-list` wins over `announce` (BEP 12).
fn trackers(root: Ref<'_, '_>) -> Vec<Vec<String>> {
    let mut tiers: Vec<Vec<String>> = Vec::new();
    for tier in root
        .get(b"announce-list")
        .and_then(Ref::list)
        .into_iter()
        .flatten()
    {
        let urls: Vec<String> = match tier.list() {
            Some(list) => list.filter_map(url).collect(),
            None => url(tier).into_iter().collect(),
        };
        if !urls.is_empty() {
            tiers.push(urls);
        }
    }
    if tiers.is_empty() {
        tiers.extend(root.get(b"announce").and_then(url).map(|u| vec![u]));
    }
    tiers
}

fn web_seeds(root: Ref<'_, '_>) -> Vec<String> {
    let Some(value) = root.get(b"url-list") else {
        return Vec::new();
    };
    let found: Vec<String> = match value.list() {
        Some(list) => list.filter_map(url).collect(),
        None => url(value).into_iter().collect(),
    };
    let mut unique: Vec<String> = Vec::with_capacity(found.len());
    for seed in found {
        if !unique.contains(&seed) {
            unique.push(seed);
        }
    }
    unique
}

fn nodes(root: Ref<'_, '_>) -> Vec<(String, u16)> {
    let list = root.get(b"nodes").and_then(Ref::list);
    list.into_iter()
        .flatten()
        .filter_map(|node| {
            let mut parts = node.list()?;
            let host = parts.next()?.as_str()?.to_owned();
            let port = u16::try_from(parts.next()?.as_int()?)
                .ok()
                .filter(|&p| p != 0)?;
            Some((host, port))
        })
        .collect()
}
