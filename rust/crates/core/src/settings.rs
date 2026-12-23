use crate::link::Target;
use serde::{Deserialize, Serialize};
use std::fs;
use std::path::Path;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
pub enum Theme {
    #[default]
    System,
    Light,
    Dark,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct Settings {
    pub theme: Theme,
    /// Connections used before, the last one first.
    pub recent: Vec<Target>,
    pub connect_at_start: bool,
    pub reconnect: bool,
    /// How often a direct message is tried on the known path, and then by flooding.
    pub direct_attempts: u8,
    pub flood_attempts: u8,
}

impl Default for Settings {
    fn default() -> Self {
        Self { theme: Theme::System, recent: vec![], connect_at_start: true, reconnect: true, direct_attempts: 4, flood_attempts: 4 }
    }
}

impl Settings {
    /// Missing or broken settings are the default ones.
    pub fn load(file: &Path) -> Self {
        fs::read(file).ok().and_then(|b| serde_json::from_slice(&b).ok()).unwrap_or_default()
    }

    pub fn save(&self, file: &Path) -> std::io::Result<()> {
        // Written next to it first: a crash in between never leaves half a file.
        let new = file.with_extension("new");
        fs::write(&new, serde_json::to_vec_pretty(self)?)?;
        fs::rename(new, file)
    }

    pub fn remember(&mut self, t: &Target) {
        self.recent.retain(|r| r != t);
        self.recent.insert(0, t.clone());
        self.recent.truncate(6);
    }
}
