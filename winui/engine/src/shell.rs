use anyhow::{Context, Result, ensure};
use std::{
    fs::{File, OpenOptions},
    io,
    os::windows::fs::{MetadataExt, OpenOptionsExt},
    path::{Component, Path, PathBuf, Prefix},
    ptr::null_mut,
};
use windows::{
    Win32::{
        System::{Com::*, Ole::IOleWindow, Variant::VARIANT},
        UI::{Shell::*, WindowsAndMessaging::IsWindowVisible},
    },
    core::Interface,
};
use windows_sys::Win32::{
    Storage::FileSystem::*,
    System::WindowsProgramming::{DRIVE_CDROM, DRIVE_FIXED, DRIVE_RAMDISK, DRIVE_REMOVABLE},
    UI::{Input::KeyboardAndMouse::*, WindowsAndMessaging::*},
};

pub fn ordinary(attrs: u32) -> bool {
    attrs
        & (FILE_ATTRIBUTE_OFFLINE
            | FILE_ATTRIBUTE_REPARSE_POINT
            | FILE_ATTRIBUTE_RECALL_ON_OPEN
            | FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS)
        == 0
}

pub fn pin(path: &Path) -> Result<Vec<File>> {
    let Some(Component::Prefix(prefix)) = path.components().next() else {
        anyhow::bail!("Choose an absolute path on a local drive");
    };
    let Prefix::Disk(letter) = prefix.kind() else {
        anyhow::bail!("Network and device paths are not previewed");
    };
    let text = path.to_str().context("Choose a Unicode path")?;
    ensure!(
        path.is_absolute()
            && text.encode_utf16().count() <= 4096
            && !text.chars().any(char::is_control)
            && !text.contains('/')
            && !text[2..].contains(':')
            && !text
                .split('\\')
                .any(|part| part.ends_with(['.', ' ']) || part.contains('\0')),
        "Choose a standard local path without streams or relative components"
    );
    for component in text[3..].split('\\') {
        let stem = component
            .split('.')
            .next()
            .unwrap_or_default()
            .trim_end()
            .to_ascii_uppercase();
        let port = ["LPT", "COM"].iter().any(|prefix| {
            stem.strip_prefix(prefix).is_some_and(|suffix| {
                suffix.chars().count() == 1 && "0123456789¹²³".contains(suffix)
            })
        });
        ensure!(
            !matches!(
                stem.as_str(),
                "NUL" | "CON" | "PRN" | "AUX" | "CONIN$" | "CONOUT$"
            ) && !port,
            "Device names are not previewed"
        );
    }
    let root = [letter as u16, 58, 92, 0];
    ensure!(
        matches!(
            unsafe { GetDriveTypeW(root.as_ptr()) },
            DRIVE_FIXED | DRIVE_REMOVABLE | DRIVE_CDROM | DRIVE_RAMDISK
        ),
        "Choose a local drive"
    );
    let mut pins = vec![];
    let mut ancestors: Vec<_> = path.ancestors().collect();
    ancestors.reverse();
    for ancestor in ancestors {
        let handle = OpenOptions::new()
            .access_mode(FILE_READ_ATTRIBUTES)
            .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE)
            .custom_flags(
                FILE_FLAG_BACKUP_SEMANTICS
                    | FILE_FLAG_OPEN_REPARSE_POINT
                    | FILE_FLAG_OPEN_NO_RECALL,
            )
            .open(ancestor)
            .with_context(|| format!("Cannot open {}", ancestor.display()))?;
        let meta = handle.metadata()?;
        ensure!(
            ordinary(meta.file_attributes())
                && (meta.is_dir() || (ancestor == path && meta.is_file())),
            "Links, junctions and offline files are not previewed"
        );
        pins.push(handle);
    }
    Ok(pins)
}

#[derive(Default)]
pub struct Shortcut(bool);

impl Shortcut {
    pub fn enable(&mut self, on: bool) -> Result<()> {
        if self.0 == on {
            return Ok(());
        }
        let result = unsafe {
            if on {
                RegisterHotKey(
                    null_mut(),
                    1,
                    MOD_CONTROL | MOD_ALT | MOD_NOREPEAT,
                    VK_SPACE as u32,
                )
            } else {
                UnregisterHotKey(null_mut(), 1)
            }
        };
        if result == 0 {
            return Err(io::Error::last_os_error()).context("Ctrl+Alt+Space is unavailable");
        }
        self.0 = on;
        Ok(())
    }

    pub fn take(&self) -> Result<Vec<PathBuf>> {
        let mut event = MSG::default();
        if !self.0
            || unsafe { PeekMessageW(&mut event, null_mut(), WM_HOTKEY, WM_HOTKEY, PM_REMOVE) } == 0
        {
            return Ok(vec![]);
        }
        let foreground = unsafe { GetForegroundWindow() } as isize;
        selected(foreground)
    }
}

impl Drop for Shortcut {
    fn drop(&mut self) {
        let _ = self.enable(false);
    }
}

struct ComScope;
impl Drop for ComScope {
    fn drop(&mut self) {
        unsafe { CoUninitialize() };
    }
}

fn selected(foreground: isize) -> Result<Vec<PathBuf>> {
    let mut paths = vec![];
    unsafe {
        CoInitializeEx(None, COINIT_APARTMENTTHREADED).ok()?;
        let _com = ComScope;
        let windows: IShellWindows = CoCreateInstance(&ShellWindows, None, CLSCTX_ALL)?;
        for i in 0..windows.Count()? {
            let Ok(item) = windows.Item(&VARIANT::from(i)) else {
                continue;
            };
            let Ok(browser) = item.cast::<IWebBrowserApp>() else {
                continue;
            };
            if !browser.HWND().is_ok_and(|window| window.0 == foreground) {
                continue;
            }
            let service: IServiceProvider = item.cast()?;
            let shell: IShellBrowser = service.QueryService(&SID_STopLevelBrowser)?;
            let view = shell.QueryActiveShellView()?;
            if let Ok(hwnd) = view.cast::<IOleWindow>()?.GetWindow()
                && !IsWindowVisible(hwnd).as_bool()
            {
                continue;
            }
            let files = view.cast::<IFolderView2>()?.GetSelection(false)?;
            let count = files.GetCount()?;
            ensure!(count <= 256, "Choose up to 256 items in Explorer.");
            for j in 0..count {
                let path = files
                    .GetItemAt(j)?
                    .GetDisplayName(SIGDN_FILESYSPATH)
                    .context("Every selected item needs a local file system path.")?;
                ensure!(!path.is_null(), "Explorer did not provide a path.");
                let text = path.to_string();
                CoTaskMemFree(Some(path.as_ptr().cast()));
                paths.push(PathBuf::from(text?));
            }
            break;
        }
    }
    ensure!(
        !paths.is_empty(),
        "Select files in an active File Explorer tab."
    );
    Ok(paths)
}
