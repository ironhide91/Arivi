/// Why parsing failed.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
#[non_exhaustive]
pub enum ErrorKind {
    /// The input ended inside a value.
    #[error("unexpected end of input")]
    UnexpectedEof,
    /// A byte that cannot appear here.
    #[error("unexpected byte")]
    UnexpectedByte,
    /// Leading zero, `-0`, or no digits.
    #[error("invalid number")]
    InvalidNumber,
    /// A number too large to represent.
    #[error("number out of range")]
    Overflow,
    /// A dictionary key that is not a byte string.
    #[error("dictionary key is not a string")]
    NonStringKey,
    /// A dictionary key without a value.
    #[error("dictionary key has no value")]
    MissingValue,
    /// The same key twice in one dictionary.
    #[error("duplicate dictionary key")]
    DuplicateKey,
    /// Nesting beyond the depth limit.
    #[error("nesting too deep")]
    TooDeep,
    /// More values than the node limit.
    #[error("too many values")]
    TooManyNodes,
    /// Input of 4 GiB or more.
    #[error("input too large")]
    TooLarge,
    /// Bytes remain after the top-level value.
    #[error("trailing data")]
    TrailingData,
}

/// A parse error and the byte offset where it was found.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
#[error("{kind} at byte {offset}")]
pub struct Error {
    /// What went wrong.
    pub kind: ErrorKind,
    /// Position in the input.
    pub offset: usize,
}
