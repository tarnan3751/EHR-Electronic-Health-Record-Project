//! What the app keeps in the OS credential store (the login Keychain on macOS, Credential Manager on Windows, the
//! Secret Service on Linux, such as GNOME Keyring): the local database's key, 32 random bytes from the OS made on first
//! launch, and the session from the last sign-in (sync.rs). Neither goes to disk beside the database. Both are kept
//! under the app's identifier, as its data folder is (tauri.conf.json): renaming it starts the app empty (the expansion
//! plan's step 20).

use keyring_core::{Entry, Error};

use crate::api::Session;

/// The app's identifier (tauri.conf.json), which names its entries in the credential store.
pub const SERVICE: &str = "io.github.tarnan3751.swiftchart";
const USER: &str = "local-database-key";
const SESSION_USER: &str = "server-session";

/// Said of a credential store that can't be used; the store's own error goes to the detail line (sync::detail).
pub const UNOPENED: &str = "This computer's password store can't be opened.";

fn unopened(error: Error) -> String {
    crate::sync::detail("use the credential store", &error.to_string());
    UNOPENED.to_owned()
}

/// Reads the key from the credential store. Only a new database can start with a new key.
pub fn load(database_exists: bool) -> Result<[u8; 32], String> {
    use_platform_store().map_err(unopened)?;
    let entry = Entry::new(SERVICE, USER).map_err(unopened)?;

    match entry.get_password() {
        Ok(hex) => {
            let mut bytes = [0; 32];
            hex::decode_to_slice(hex.trim(), &mut bytes).map_err(|_| {
                format!("the {SERVICE} entry in the credential store isn't a database key")
            })?;
            Ok(bytes)
        }
        Err(Error::NoEntry) if database_exists => {
            Err("The local database key is missing.".to_owned())
        }
        Err(Error::NoEntry) => {
            let mut bytes = [0; 32];
            getrandom::fill(&mut bytes)
                .map_err(|error| format!("random number source: {error}"))?;
            entry.set_password(&hex::encode(bytes)).map_err(unopened)?;
            Ok(bytes)
        }
        Err(error) => Err(unopened(error)),
    }
}

/// The entry that keeps the local database's key, in the store load() chose, for the remote wipe to delete (wipe.rs).
pub fn key_entry() -> Result<Entry, String> {
    Entry::new(SERVICE, USER).map_err(unopened)
}

/// The entry that keeps the session, in the store load() chose.
pub fn session_entry() -> Result<Entry, String> {
    Entry::new(SERVICE, SESSION_USER).map_err(unopened)
}

/// The session kept in `entry`, or none: signed out, or an entry this app can't read, which the next sign-in replaces.
pub fn read_session(entry: &Entry) -> Option<Session> {
    serde_json::from_str(&entry.get_password().ok()?).ok()
}

pub fn save_session(entry: &Entry, session: &Session) -> Result<(), String> {
    let json = serde_json::to_string(session).expect("a Session always serializes");
    entry.set_password(&json).map_err(unopened)
}

/// Deletes the entry: the session at sign-out, or the key at the remote wipe. One that isn't there is deleted already.
pub fn delete(entry: &Entry) -> Result<(), String> {
    match entry.delete_credential() {
        Ok(()) | Err(Error::NoEntry) => Ok(()),
        Err(error) => Err(unopened(error)),
    }
}

#[cfg(target_os = "macos")]
fn use_platform_store() -> keyring_core::Result<()> {
    keyring_core::set_default_store(apple_native_keyring_store::keychain::Store::new()?);
    Ok(())
}

#[cfg(windows)]
fn use_platform_store() -> keyring_core::Result<()> {
    keyring_core::set_default_store(windows_native_keyring_store::Store::new()?);
    Ok(())
}

/// The Secret Service over the session's D-Bus, in its default (login) collection. With no provider running, such as
/// GNOME Keyring or KDE Wallet, this fails, and so does opening the database.
#[cfg(target_os = "linux")]
fn use_platform_store() -> keyring_core::Result<()> {
    keyring_core::set_default_store(dbus_secret_service_keyring_store::Store::new()?);
    Ok(())
}

#[cfg(test)]
mod tests {
    /// The credential store's entries are named by the app's identifier, as its data folder is: change both together.
    #[test]
    fn the_entries_are_named_by_the_apps_identifier() {
        let config: serde_json::Value =
            serde_json::from_str(include_str!("../tauri.conf.json")).unwrap();
        assert_eq!(config["identifier"], super::SERVICE);
    }
}
