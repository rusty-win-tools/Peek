# Peek

Open `Peek.exe`, drop a folder or up to 256 files, or supply paths as command-line arguments. With Peek running, select files in a File Explorer tab and press **Ctrl+Alt+Space**. Use **Ctrl+O** for the picker, Left/Right to switch files, **Queue** to revisit items, **Ctrl+F** to filter rows or lines, **Ctrl+B** to collapse the rail and Esc to minimize.

## Preview support

- JPEG, PNG, BMP, WebP, TIFF, ICO, GIF (still), SVG, DDS, TGA, HDR, QOI and PNM. Fit, zoom, or use 100% for decoded pixels. Raster previews accept up to 96 MiB and 32 MP; the displayed texture is bounded to 3072 pixels per side. SVG previews omit linked or embedded images.
- Windows PDF pages with Page Up/Down, page selection and zoom. Protected or unsupported documents can fall back to Hex view.
- Audio and video using the installed Windows Media Foundation codecs. Press Play or Space, seek and adjust volume in Peek. Switching views stops playback.
- Word and PowerPoint text, OpenDocument text, the first Excel worksheet (cached values), CSV and TSV. No macros or formulas run. These are content previews, not Office layout emulation.
- ZIP, EPUB, JAR, APK and NuGet listings without extraction. ZIP64 and oversized metadata are not expanded. Document XML is limited to 8 MiB.
- UTF-8 and BOM-marked UTF-16, JSON formatting, source and logs. Text is limited to 2 MiB or 50,000 rows. Tables and folders show up to 5,000 entries. Hex view shows the first 128 KiB of any file.

The queue is in memory, not a persistent history. A single preview worker processes the latest request; changing selection replaces stale pending work.

## Build

Use Windows 10/11 x64 with Media Foundation, stable Rust MSVC, Visual Studio C++ Build Tools and the Windows SDK. `.\release.ps1` checks, tests, builds and verifies `dist\Peek-windows-x64.zip`. The `ui` crate is local to this repository.
