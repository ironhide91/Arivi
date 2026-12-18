//! Bencode parsing and encoding (BEP 3).
//!
//! [`parse`] borrows from the input and returns a [`Document`]; [`Value`] is the
//! owned form used to build and [`encode`] data.
//!
//! ```
//! let input = b"d4:infod4:name1:aee";
//! let doc = arivi_bencode::parse(input)?;
//! let info = doc.root().get(b"info").ok_or("no info")?;
//! assert_eq!(info.raw(), b"d4:name1:ae"); // the exact bytes to hash
//! # Ok::<(), Box<dyn std::error::Error>>(())
//! ```

#![forbid(unsafe_code)]

mod decoder;
mod encoder;
mod error;
mod parser;
mod value;

pub use decoder::{DictIter, Document, Limits, ListIter, Ref, parse, parse_prefix, parse_with};
pub use encoder::{encode, encode_into};
pub use error::{Error, ErrorKind};
pub use value::Value;
