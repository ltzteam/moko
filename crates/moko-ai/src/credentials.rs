use crate::AiError;

const SERVICE: &str = "com.moko.app";
const ACCOUNT: &str = "anthropic-api-key";

pub struct KeychainCredentials;

impl KeychainCredentials {
    fn entry() -> Result<keyring::Entry, AiError> {
        keyring::Entry::new(SERVICE, ACCOUNT).map_err(|error| AiError::new(error.to_string()))
    }

    pub fn save(api_key: &str) -> Result<(), AiError> {
        if api_key.trim().is_empty() {
            return Err(AiError::new("API key cannot be empty"));
        }
        Self::entry()?
            .set_password(api_key)
            .map_err(|error| AiError::new(error.to_string()))
    }

    pub fn api_key() -> Result<Option<String>, AiError> {
        match Self::entry()?.get_password() {
            Ok(key) => Ok(Some(key)),
            Err(keyring::Error::NoEntry) => Ok(None),
            Err(error) => Err(AiError::new(error.to_string())),
        }
    }

    pub fn clear() -> Result<(), AiError> {
        match Self::entry()?.delete_credential() {
            Ok(()) | Err(keyring::Error::NoEntry) => Ok(()),
            Err(error) => Err(AiError::new(error.to_string())),
        }
    }
}
