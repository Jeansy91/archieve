//! Keeps the computer from going to sleep while something is installed.

/// As long as it lives, Windows stays awake. The screen may still switch off.
#[cfg(windows)]
pub struct Awake(windows_sys::Win32::Foundation::HANDLE);

// SAFETY: a handle may be used and closed on any thread.
#[cfg(windows)]
unsafe impl Send for Awake {}

#[cfg(windows)]
impl Awake {
    /// If Windows refuses, the installation goes on without.
    pub fn new() -> Self {
        use windows_sys::Win32::System::{
            Power::{PowerCreateRequest, PowerRequestSystemRequired, PowerSetRequest},
            SystemServices::POWER_REQUEST_CONTEXT_VERSION,
            Threading::{POWER_REQUEST_CONTEXT_SIMPLE_STRING, REASON_CONTEXT, REASON_CONTEXT_0},
        };

        let mut reason: Vec<u16> = "Archieve installiert ein Spiel."
            .encode_utf16()
            .chain([0])
            .collect();
        let context = REASON_CONTEXT {
            Version: POWER_REQUEST_CONTEXT_VERSION,
            Flags: POWER_REQUEST_CONTEXT_SIMPLE_STRING,
            Reason: REASON_CONTEXT_0 {
                SimpleReasonString: reason.as_mut_ptr(),
            },
        };
        // SAFETY: the context and its text live during the call, which copies them.
        let request = unsafe { PowerCreateRequest(&context) };
        // SAFETY: an invalid handle only makes the call fail.
        unsafe { PowerSetRequest(request, PowerRequestSystemRequired) };
        Self(request)
    }
}

#[cfg(windows)]
impl Drop for Awake {
    fn drop(&mut self) {
        use windows_sys::Win32::{
            Foundation::{CloseHandle, INVALID_HANDLE_VALUE},
            System::Power::{PowerClearRequest, PowerRequestSystemRequired},
        };

        if self.0 != INVALID_HANDLE_VALUE {
            // SAFETY: the handle is our own and closed only here.
            unsafe {
                PowerClearRequest(self.0, PowerRequestSystemRequired);
                CloseHandle(self.0);
            }
        }
    }
}

#[cfg(not(windows))]
pub struct Awake;

#[cfg(not(windows))]
impl Awake {
    pub fn new() -> Self {
        Self
    }
}
