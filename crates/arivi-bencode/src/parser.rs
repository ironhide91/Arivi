//! Iterative parser producing a flat, pre-order list of nodes.

use crate::{Error, ErrorKind, Limits};

#[derive(Debug, Clone, Copy)]
pub(crate) enum Kind {
    Int(i64),
    /// `payload` is where the string content starts, after `len:`.
    Bytes {
        payload: u32,
    },
    List,
    Dict,
}

#[derive(Debug, Clone, Copy)]
pub(crate) struct Node {
    pub(crate) kind: Kind,
    /// Span of the whole encoded value: `input[start..end]`.
    pub(crate) start: u32,
    pub(crate) end: u32,
    /// Index of the node that follows this value and all its children.
    pub(crate) next: u32,
}

struct Open {
    node: usize,
    is_dict: bool,
    children: usize,
}

fn err(kind: ErrorKind, offset: usize) -> Error {
    Error { kind, offset }
}

/// Positions fit in `u32` because `parse` rejects larger inputs up front.
fn pos32(pos: usize) -> u32 {
    pos as u32
}

/// Parses one value from the front of `input`.
pub(crate) fn parse(input: &[u8], limits: Limits) -> Result<Vec<Node>, Error> {
    if u32::try_from(input.len()).is_err() {
        return Err(err(ErrorKind::TooLarge, 0));
    }
    let mut nodes: Vec<Node> = Vec::new();
    let mut stack: Vec<Open> = Vec::new();
    let mut pos = 0;

    loop {
        let byte = *input.get(pos).ok_or(err(ErrorKind::UnexpectedEof, pos))?;

        if let (b'e', Some(open)) = (byte, stack.last()) {
            if open.is_dict && open.children % 2 != 0 {
                return Err(err(ErrorKind::MissingValue, pos));
            }
            pos += 1;
            let (index, is_dict) = (open.node, open.is_dict);
            nodes[index].end = pos32(pos);
            nodes[index].next = pos32(nodes.len());
            if is_dict {
                check_unique_keys(input, &nodes, index)?;
            }
            stack.pop();
        } else {
            if let Some(open) = stack.last_mut() {
                if open.is_dict && open.children % 2 == 0 && !byte.is_ascii_digit() {
                    return Err(err(ErrorKind::NonStringKey, pos));
                }
                open.children += 1;
            }
            if nodes.len() >= limits.max_nodes {
                return Err(err(ErrorKind::TooManyNodes, pos));
            }
            let start = pos;
            let kind = match byte {
                b'i' => {
                    let (value, end) = integer(input, pos + 1)?;
                    pos = end;
                    Kind::Int(value)
                }
                b'0'..=b'9' => {
                    let (payload, end) = string(input, pos)?;
                    pos = end;
                    Kind::Bytes {
                        payload: pos32(payload),
                    }
                }
                b'l' | b'd' => {
                    if stack.len() >= limits.max_depth {
                        return Err(err(ErrorKind::TooDeep, pos));
                    }
                    let is_dict = byte == b'd';
                    stack.push(Open {
                        node: nodes.len(),
                        is_dict,
                        children: 0,
                    });
                    pos += 1;
                    if is_dict { Kind::Dict } else { Kind::List }
                }
                _ => return Err(err(ErrorKind::UnexpectedByte, pos)),
            };
            let next = pos32(nodes.len() + 1);
            nodes.push(Node {
                kind,
                start: pos32(start),
                end: pos32(pos),
                next,
            });
            if matches!(kind, Kind::List | Kind::Dict) {
                continue;
            }
        }

        if stack.is_empty() {
            return Ok(nodes);
        }
    }
}

/// Reads ASCII digits starting at `pos`; returns the first digit index past them.
fn digits_end(input: &[u8], pos: usize) -> Result<usize, Error> {
    let len = input[pos..]
        .iter()
        .take_while(|b| b.is_ascii_digit())
        .count();
    if len == 0 || (len > 1 && input[pos] == b'0') {
        return Err(err(ErrorKind::InvalidNumber, pos));
    }
    Ok(pos + len)
}

fn expect(input: &[u8], pos: usize, wanted: u8) -> Result<(), Error> {
    match input.get(pos) {
        Some(&b) if b == wanted => Ok(()),
        Some(_) => Err(err(ErrorKind::UnexpectedByte, pos)),
        None => Err(err(ErrorKind::UnexpectedEof, pos)),
    }
}

/// Parses the part of `i<number>e` after the `i`.
fn integer(input: &[u8], pos: usize) -> Result<(i64, usize), Error> {
    let negative = input.get(pos) == Some(&b'-');
    let first = pos + usize::from(negative);
    if first >= input.len() {
        return Err(err(ErrorKind::UnexpectedEof, first));
    }
    let end = digits_end(input, first)?;
    if negative && input[first] == b'0' {
        return Err(err(ErrorKind::InvalidNumber, first));
    }
    expect(input, end, b'e')?;
    // Accumulate as a negative number so that i64::MIN fits.
    let mut value: i64 = 0;
    for &digit in &input[first..end] {
        value = value
            .checked_mul(10)
            .and_then(|v| v.checked_sub(i64::from(digit - b'0')))
            .ok_or(err(ErrorKind::Overflow, pos))?;
    }
    if !negative {
        value = value.checked_neg().ok_or(err(ErrorKind::Overflow, pos))?;
    }
    Ok((value, end + 1))
}

/// Parses `len:bytes`; returns where the content starts and ends.
fn string(input: &[u8], pos: usize) -> Result<(usize, usize), Error> {
    let colon = digits_end(input, pos)?;
    expect(input, colon, b':')?;
    let mut len: usize = 0;
    for &digit in &input[pos..colon] {
        len = len
            .checked_mul(10)
            .and_then(|l| l.checked_add(usize::from(digit - b'0')))
            .ok_or(err(ErrorKind::Overflow, pos))?;
    }
    let payload = colon + 1;
    if len > input.len() - payload {
        return Err(err(ErrorKind::UnexpectedEof, input.len()));
    }
    Ok((payload, payload + len))
}

/// Keys are normally sorted, which proves uniqueness without allocating.
/// Unsorted dictionaries are accepted, but then the keys are sorted to check.
fn check_unique_keys(input: &[u8], nodes: &[Node], dict: usize) -> Result<(), Error> {
    let keys = || {
        let mut index = dict + 1;
        std::iter::from_fn(move || {
            let key = nodes.get(index)?;
            let value = nodes.get(key.next as usize)?;
            index = value.next as usize;
            let Kind::Bytes { payload } = key.kind else {
                return None;
            };
            Some((
                &input[payload as usize..key.end as usize],
                key.start as usize,
            ))
        })
    };
    if keys().map(|k| k.0).is_sorted_by(|a, b| a < b) {
        return Ok(());
    }
    let mut all: Vec<_> = keys().collect();
    all.sort_unstable();
    match all.windows(2).find(|pair| pair[0].0 == pair[1].0) {
        Some(pair) => Err(err(ErrorKind::DuplicateKey, pair[1].1)),
        None => Ok(()),
    }
}
