<p align="center"><img src="docs/images/banner.svg" width="100%" alt="Examples of an image, a CSV table and a PDF page in Peek"></p>
<h1 align="center"><img src="docs/images/icon.svg" width="40" height="40" align="middle" alt=""> Rusty Peek</h1>
<p align="center">Look inside a file from Explorer without launching its usual app.</p>
<p align="center"><a href="#windows-downloads">Install</a> &middot; <a href="#preview-formats">Preview formats</a> &middot; <a href="#shortcuts">Shortcuts</a> &middot; <a href="#privacy-and-limits">Privacy</a> &middot; <a href="#build-from-source">Build</a> &middot; <a href="https://github.com/rusty-win-tools/Peek/blob/main/docs/images/icon.ico?raw=true">Windows icon</a></p>

Peek is a native Rust preview window for Windows 10 and 11. Select a photo,
spreadsheet and PDF together, press <kbd>Ctrl</kbd> + <kbd>Alt</kbd> + <kbd>Space</kbd>,
then use the arrow keys to step through them.

## Windows downloads

Choose the download that matches **Settings > System > About > System type**. No GitHub account is required.

| Your PC | Installer | Portable |
| --- | --- | --- |
| Intel or AMD (x64) | [Install x64](https://github.com/rusty-win-tools/Peek/releases/latest/download/Peek-windows-x64.msi) | [x64 ZIP](https://github.com/rusty-win-tools/Peek/releases/latest/download/Peek-windows-x64.zip) |
| Windows on Arm (ARM64) | [Install ARM64](https://github.com/rusty-win-tools/Peek/releases/latest/download/Peek-windows-arm64.msi) | [ARM64 ZIP](https://github.com/rusty-win-tools/Peek/releases/latest/download/Peek-windows-arm64.zip) |

- **Installer:** Close the app before updating. Run the MSI, then open **Rusty Peek** from Start. It installs for your account only. Uninstall in **Settings > Apps** without removing your data or portable copies.
- **Portable:** Extract the ZIP to a folder and run `Peek.exe`. No setup is required.

The [latest release](https://github.com/rusty-win-tools/Peek/releases/latest) includes standalone executables and checksums.
To verify an MSI, ZIP or EXE, open PowerShell in your download folder and run
`Get-FileHash .\Peek-windows-x64.msi -Algorithm SHA256`, replacing the filename with yours.
Compare the hash with the entry for that filename in `SHA256SUMS.txt` from the same release.

Leave Peek running for the Explorer shortcut. You can also drop a folder or
select up to 256 items at once. **Queue** lets you revisit a file or locate
it in Explorer. **Details** shows the full path, size and timestamps.
To open a particular selection from PowerShell:

```powershell
.\Peek.exe .\sunset.png .\trail.csv .\field-notes.pdf
```

## Preview formats

| Files | What you see |
| --- | --- |
| JPEG, PNG, BMP, WebP, TIFF, ICO, GIF, SVG, DDS, TGA, HDR, QOI, PNM | Fit, zoom or view decoded pixels at 100%. GIF previews are still images. |
| PDF | Pages rendered by Windows, with zoom and a page selector. |
| Audio and video | Playback, seeking and volume using installed Windows Media Foundation codecs. |
| DOCX, PPTX, ODT, ODS, ODP, XLSX | Document or slide text, or cached values from the first Excel sheet. No macros or formulas run. |
| CSV, TSV, JSON, source and logs | Searchable tables or numbered text, including formatted JSON and BOM-marked UTF-16. |
| ZIP, EPUB, JAR, APK, NuGet and folders | Entries and sizes. Archive listings do not extract files. |
| Binary or unsupported files | **Hex view** shows the first 128 KiB. Try it if a protected document cannot be rendered. |

Office previews show content rather than the exact page layout. Changing views
stops media playback.

## Shortcuts

| Keys | Action |
| --- | --- |
| <kbd>Ctrl</kbd> + <kbd>Alt</kbd> + <kbd>Space</kbd> | Preview the selection in File Explorer. |
| <kbd>Ctrl</kbd> + <kbd>O</kbd> | Choose files. |
| <kbd>Left</kbd> / <kbd>Right</kbd> | Move to the previous or next file. |
| <kbd>PgUp</kbd> / <kbd>PgDn</kbd> | Turn PDF pages. |
| <kbd>Ctrl</kbd> + <kbd>F</kbd> | Filter rows or lines. |
| <kbd>Space</kbd> | Play or pause media. |
| <kbd>Ctrl</kbd> + <kbd>B</kbd> / <kbd>Esc</kbd> | Toggle the sidebar / minimize Peek. |

## Privacy and limits

Peek keeps the queue in memory, not in a persistent file history. One worker
loads previews, replacing pending requests as you move through the queue.

Raster input is limited to 96 MiB and 32 megapixels. Display textures are at
most 3072 pixels per side. SVG input is limited to 4 MiB and linked or embedded
images are omitted. Text previews stop at 2 MiB or 50,000 rows; tables and
folders show up to 5,000 entries. Document XML is limited to 8 MiB. ZIP64 and
oversized archive metadata are not expanded.

## Worksets and offline guide

Open **Worksets** from the sidebar or press **Ctrl+Alt+J**. Search page names,
saved worksets and the built-in guide. Press Enter to open the first matching page.
Choose **Build**, add pages in the order you use them, rearrange the steps and
save a named workset. Reopen it under **Saved** and choose a step to go there.
Press **Ctrl+Alt+J** again to pick up at the next step. A step changes the view;
it never automatically runs a command. Up to 24 worksets are stored locally in
`worksets.txt` alongside appearance settings.

To reuse inputs, drop them into the app first. **Attach last drop** adds up to
64 local paths to a draft. Saving records the paths in plain text, not the files
or unsaved changes. Review the list and use **Open inputs in this view** to send
it through the normal drop handler. Existing format and item limits still apply.
Removing a workset never removes source files.

## WinUI 3 preview

The optional WinUI 3 interface uses a local Rust engine. It stores its own settings
and Worksets under `%LOCALAPPDATA%\Rusty\Peek.WinUI`. The release downloads
still use the original interface; some features and shortcuts differ.

From the repository root, with the .NET 10 SDK, Windows App Runtime 2, stable Rust
for MSVC, Visual C++ tools and the Windows SDK:

```powershell
dotnet build .\winui\RustyPeek.csproj -c Release -r win-x64
cargo test --locked --release --manifest-path .\winui\engine\Cargo.toml
```

Open `RustyPeek.exe` in the build output. Keep `rusty-peek-engine.exe` and
the other output files beside it. Press **Ctrl+Alt+J** for Worksets and help.

## Build from source

Install [stable Rust](https://rustup.rs) with rustfmt and Clippy, Visual Studio
C++ desktop tools, the Windows SDK and Media Foundation. Run `.\release.ps1`
in PowerShell to check formatting, run tests and Clippy, and verify the native
executable in `dist\Peek-windows-<arch>.zip`. The UI crate is included.

For a cross-build, install the matching Rust target and MSVC libraries and pass
`-Architecture arm64` or `-Architecture x64`. Tests are compiled but not run
when cross-building. GitHub Actions checks pull requests and `main` on both
native architectures. Passing `main` builds publish a versioned GitHub Release.
[Microsoft Store packaging and submission](https://github.com/rusty-win-tools/Peek/blob/main/store/README.md)
are paused.

### Build the Windows installer

From the repository root in PowerShell 7.3 or later, with the .NET 8 SDK or newer:

```powershell
.\release.ps1 -Architecture x64
.\installer\build.ps1 -Architecture x64
```

Use `arm64` in both commands for Windows on Arm. The installer script restores WiX 5.0.2
in a temporary folder and checks the packaged executable against the ZIP before writing
the MSI to `dist`.
