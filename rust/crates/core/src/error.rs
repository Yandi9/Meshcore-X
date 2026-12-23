use std::fmt;

/// What went wrong, in words for the user.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Error {
    NotConnected,
    Timeout,
    /// The radio's own error code.
    Refused(u8),
    /// The radio has this switched off.
    Disabled,
    Other(String),
}

pub type Result<T> = std::result::Result<T, Error>;

impl fmt::Display for Error {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        use meshcore::ErrorCode::*;
        f.write_str(match self {
            Self::NotConnected => "Not connected to a radio.",
            Self::Timeout => "The radio didn't answer in time.",
            Self::Disabled => "This is switched off in the radio's firmware.",
            Self::Other(s) => s,
            Self::Refused(c) => match meshcore::ErrorCode::from_byte(*c) {
                Some(UnsupportedCommand) => "The radio's firmware doesn't support this.",
                Some(NotFound) => "The radio doesn't know this contact or channel.",
                Some(TableFull) => "The radio's list is full.",
                Some(BadState) => "The radio can't do this right now.",
                Some(FileIo) => "The radio couldn't save this.",
                Some(IllegalArgument) => "The radio didn't accept the value.",
                None => return write!(f, "The radio reported error {c}."),
            },
        })
    }
}

impl std::error::Error for Error {}

impl From<rusqlite::Error> for Error {
    fn from(e: rusqlite::Error) -> Self {
        Self::Other(format!("The database couldn't be used: {e}"))
    }
}

pub fn other<T>(text: impl Into<String>) -> Result<T> {
    Err(Error::Other(text.into()))
}
