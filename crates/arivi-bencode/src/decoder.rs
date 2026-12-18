//! Borrowed access to parsed input.

use std::collections::BTreeMap;

use crate::parser::{self, Kind, Node};
use crate::{Error, ErrorKind, Value};

/// Hard ceiling on depth: [`Ref::to_value`] and encoding recurse.
const DEPTH_CEILING: usize = 512;

/// Resource limits for untrusted input. Defaults match libtorrent's `bdecode`.
#[derive(Debug, Clone, Copy)]
pub struct Limits {
    /// Maximum nesting of lists and dictionaries (capped at 512).
    pub max_depth: usize,
    /// Maximum number of values, dictionary keys included.
    pub max_nodes: usize,
}

impl Default for Limits {
    fn default() -> Self {
        Self {
            max_depth: 100,
            max_nodes: 2_000_000,
        }
    }
}

/// A parsed value tree that borrows its input.
#[derive(Debug)]
pub struct Document<'a> {
    input: &'a [u8],
    nodes: Vec<Node>,
}

/// Parses exactly one value; trailing bytes are an error.
pub fn parse(input: &[u8]) -> Result<Document<'_>, Error> {
    parse_with(input, Limits::default())
}

/// Like [`parse`] with explicit limits.
pub fn parse_with(input: &[u8], limits: Limits) -> Result<Document<'_>, Error> {
    let (doc, used) = parse_prefix(input, limits)?;
    if used != input.len() {
        return Err(Error {
            kind: ErrorKind::TrailingData,
            offset: used,
        });
    }
    Ok(doc)
}

/// Parses one value from the front and returns how many bytes it used.
/// Metadata exchange (BEP 9) appends raw data after a dictionary.
pub fn parse_prefix(input: &[u8], mut limits: Limits) -> Result<(Document<'_>, usize), Error> {
    limits.max_depth = limits.max_depth.min(DEPTH_CEILING);
    let nodes = parser::parse(input, limits)?;
    let used = nodes[0].end as usize;
    Ok((Document { input, nodes }, used))
}

impl<'a> Document<'a> {
    /// The top-level value.
    pub fn root(&self) -> Ref<'_, 'a> {
        Ref {
            doc: self,
            index: 0,
        }
    }
}

/// A cheap, copyable cursor to one value. `'d` borrows the document,
/// `'a` the input, so returned byte slices can outlive the document.
#[derive(Debug, Clone, Copy)]
pub struct Ref<'d, 'a> {
    doc: &'d Document<'a>,
    index: usize,
}

impl<'d, 'a> Ref<'d, 'a> {
    fn node(self) -> Node {
        self.doc.nodes[self.index]
    }

    fn at(self, index: usize) -> Self {
        Self {
            doc: self.doc,
            index,
        }
    }

    /// The exact encoded bytes of this value, as needed for info hashes.
    pub fn raw(self) -> &'a [u8] {
        let node = self.node();
        &self.doc.input[node.start as usize..node.end as usize]
    }

    /// Where this value's encoding sits in the input.
    pub fn range(self) -> std::ops::Range<usize> {
        let node = self.node();
        node.start as usize..node.end as usize
    }

    /// The integer, if this is one.
    pub fn as_int(self) -> Option<i64> {
        match self.node().kind {
            Kind::Int(value) => Some(value),
            _ => None,
        }
    }

    /// The content, if this is a byte string.
    pub fn as_bytes(self) -> Option<&'a [u8]> {
        let node = self.node();
        match node.kind {
            Kind::Bytes { payload } => Some(&self.doc.input[payload as usize..node.end as usize]),
            _ => None,
        }
    }

    /// The content, if this is a UTF-8 byte string.
    pub fn as_str(self) -> Option<&'a str> {
        std::str::from_utf8(self.as_bytes()?).ok()
    }

    /// Iterates the elements, if this is a list.
    pub fn list(self) -> Option<ListIter<'d, 'a>> {
        let node = self.node();
        matches!(node.kind, Kind::List).then(|| ListIter {
            at: self.at(self.index + 1),
            end: node.next as usize,
        })
    }

    /// Iterates key and value pairs in input order, if this is a dictionary.
    pub fn entries(self) -> Option<DictIter<'d, 'a>> {
        let node = self.node();
        matches!(node.kind, Kind::Dict).then(|| {
            DictIter(ListIter {
                at: self.at(self.index + 1),
                end: node.next as usize,
            })
        })
    }

    /// Looks up a dictionary key by linear scan, as libtorrent does.
    pub fn get(self, key: &[u8]) -> Option<Self> {
        self.entries()?.find(|(k, _)| *k == key).map(|(_, v)| v)
    }

    /// Copies this value into an owned tree.
    pub fn to_value(self) -> Value {
        if let Some(value) = self.as_int() {
            Value::Int(value)
        } else if let Some(bytes) = self.as_bytes() {
            Value::Bytes(bytes.to_vec())
        } else if let Some(items) = self.list() {
            Value::List(items.map(Ref::to_value).collect())
        } else {
            let entries = self.entries().into_iter().flatten();
            let map: BTreeMap<_, _> = entries.map(|(k, v)| (k.to_vec(), v.to_value())).collect();
            Value::Dict(map)
        }
    }
}

/// Iterator over list elements.
#[derive(Debug, Clone)]
pub struct ListIter<'d, 'a> {
    at: Ref<'d, 'a>,
    end: usize,
}

impl<'d, 'a> Iterator for ListIter<'d, 'a> {
    type Item = Ref<'d, 'a>;

    fn next(&mut self) -> Option<Self::Item> {
        if self.at.index >= self.end {
            return None;
        }
        let item = self.at;
        self.at.index = item.node().next as usize;
        Some(item)
    }
}

/// Iterator over dictionary entries.
#[derive(Debug, Clone)]
pub struct DictIter<'d, 'a>(ListIter<'d, 'a>);

impl<'d, 'a> Iterator for DictIter<'d, 'a> {
    type Item = (&'a [u8], Ref<'d, 'a>);

    fn next(&mut self) -> Option<Self::Item> {
        let key = self.0.next()?.as_bytes()?;
        Some((key, self.0.next()?))
    }
}
