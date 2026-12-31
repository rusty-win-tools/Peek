use anyhow::{Context, Result, bail, ensure};
use chrono::{DateTime, Local};
use image::ImageFormat;
use rusty_peek_engine::{archive, bytes, formats::Content};
use serde_json::{Value, json};
use std::{fs::File, path::Path, time::SystemTime};

#[path = "decode.rs"]
mod decode;
#[path = "shell.rs"]
mod shell;

const PAGE: usize = 64;
const ARCHIVES: &[&str] = &[
    "zip", "docx", "xlsx", "pptx", "odt", "ods", "odp", "epub", "jar", "apk", "nupkg",
];
const MEDIA: &[&str] = &[
    "mp4", "mov", "mkv", "avi", "webm", "wmv", "m4v", "mp3", "wav", "m4a", "flac", "aac", "ogg",
    "wma", "opus",
];

fn extension(path: &Path) -> String {
    path.extension()
        .and_then(|s| s.to_str())
        .unwrap_or("")
        .to_ascii_lowercase()
}

fn check_inputs(request: &Value) -> Result<Value> {
    let paths = request["paths"]
        .as_array()
        .context("Choose local files or folders.")?;
    let existing = request["existing"].as_u64().unwrap_or_default();
    ensure!(
        (1..=256).contains(&paths.len()) && existing <= 256 - paths.len() as u64,
        "Choose up to 256 local files or folders, including queued items."
    );
    for item in paths {
        let path = Path::new(item.as_str().context("Choose a local file or folder.")?);
        let pins = shell::pin(path)?;
        let meta = pins.last().context("Missing item")?.metadata()?;
        if meta.is_dir() {
            ensure!(request["raw"] != true, "Choose files only for Hex view.");
            drop(
                std::fs::read_dir(path)
                    .with_context(|| format!("Cannot list {}", path.display()))?,
            );
            continue;
        }
        File::open(path).with_context(|| format!("Cannot read {}", path.display()))?;
        if request["raw"] == true {
            continue;
        }
        let ext = extension(path);
        let check = if ARCHIVES.contains(&ext.as_str()) {
            archive::check(path, &ext)
        } else if MEDIA.contains(&ext.as_str()) && meta.len() == 0 {
            Err(anyhow::anyhow!("Empty media file."))
        } else {
            decode::check(path, &ext, meta.len())
        };
        check.with_context(|| {
            format!(
                "Cannot preview {}. To inspect raw bytes, open it in Hex view.",
                path.display()
            )
        })?;
    }
    Ok(json!(true))
}

#[derive(serde::Serialize)]
struct Row<'a> {
    number: usize,
    cells: &'a [String],
    path: Option<&'a Path>,
}

#[derive(Default)]
pub struct Engine {
    content: Option<Content>,
    filtered: Option<(String, Vec<usize>)>,
    revision: u64,
    native_pins: Vec<File>,
    shortcut: shell::Shortcut,
}

fn date(time: std::io::Result<SystemTime>) -> String {
    time.map(|time| {
        DateTime::<Local>::from(time)
            .format("%Y-%m-%d %H:%M:%S")
            .to_string()
    })
    .unwrap_or_else(|_| "Unknown".into())
}

impl Engine {
    fn page(&mut self, r: &Value) -> Result<Value> {
        let content = self.content.as_ref().context("Load a preview first")?;
        let filter = r["filter"].as_str().unwrap_or("").to_lowercase();
        ensure!(filter.len() <= 1024, "Use a shorter filter");
        let (count, columns) = match content {
            Content::Text(lines) => (lines.len(), json!([])),
            Content::Table(table) => (table.rows.len(), json!(table.columns)),
        };
        let matches = |&i: &usize| {
            filter.is_empty()
                || match content {
                    Content::Text(lines) => lines[i].to_lowercase().contains(&filter),
                    Content::Table(table) => table.rows[i]
                        .iter()
                        .any(|cell| cell.to_lowercase().contains(&filter)),
                }
        };
        let indices = match &mut self.filtered {
            Some((applied, indices)) if *applied == filter => indices,
            Some((applied, indices))
                if filter.is_ascii() && filter.starts_with(applied.as_str()) =>
            {
                indices.retain(matches);
                *applied = filter;
                indices
            }
            _ => {
                let indices = (0..count).filter(matches).collect();
                &mut self.filtered.insert((filter, indices)).1
            }
        };
        let pages = indices.len().div_ceil(PAGE).max(1);
        let page = (r["page"].as_u64().unwrap_or_default() as usize).min(pages - 1);
        let rows: Vec<_> = indices
            .iter()
            .skip(page * PAGE)
            .take(PAGE)
            .map(|&i| match content {
                Content::Text(lines) => Row {
                    number: i + 1,
                    cells: std::slice::from_ref(&lines[i]),
                    path: None,
                },
                Content::Table(table) => Row {
                    number: i + 1,
                    cells: &table.rows[i],
                    path: table.paths.get(i).map(|p| p.as_path()),
                },
            })
            .collect();
        Ok(json!({"page":page,"pages":pages,"count":indices.len(),"columns":columns,"rows":rows}))
    }

    fn load(&mut self, r: &Value, op: &str) -> Result<Value> {
        self.native_pins.clear();
        self.content = None;
        self.filtered = None;
        self.revision += 1;
        let path = Path::new(r["path"].as_str().context("Choose a file or folder")?);
        let pins = shell::pin(path)?;
        let meta = pins.last().context("Missing item")?.metadata()?;
        let ext = extension(path);
        let mut data = json!({
            "path":path, "folder":meta.is_dir(), "size":bytes(meta.len()), "bytes":meta.len(),
            "created":date(meta.created()),"modified":date(meta.modified()),"readonly":meta.permissions().readonly(),
            "revision":self.revision,"limited":false,
        });
        if op == "info" || op == "native" {
            if op == "native" {
                self.native_pins = pins;
            }
            return Ok(data);
        }
        let (content, summary, limited) = if meta.is_dir() {
            ensure!(
                op != "hex",
                "Select a file, not a folder, for hexadecimal preview."
            );
            decode::folder(path)?
        } else if op == "hex" {
            decode::rows(path, &ext, true, meta.len())?
        } else if ext == "pdf" || MEDIA.contains(&ext.as_str()) {
            self.native_pins = pins;
            data["kind"] = json!(if ext == "pdf" { "pdf" } else { "media" });
            data["summary"] = json!(if ext == "pdf" {
                "PDF document"
            } else {
                "Windows media · playback on demand"
            });
            return Ok(data);
        } else if ext == "svg" || ImageFormat::from_extension(&ext).is_some() {
            let (png, info) = if let Some(format) = ImageFormat::from_extension(&ext) {
                ensure!(
                    meta.len() <= 96 << 20,
                    "Image exceeds the 96 MiB preview limit"
                );
                decode::raster(path, format)?
            } else {
                ensure!(meta.len() <= 4 << 20, "SVG exceeds the 4 MiB preview limit");
                decode::svg(path)?
            };
            data["kind"] = json!("image");
            data["png"] = Value::String(png);
            data["summary"] = json!(info);
            return Ok(data);
        } else if ARCHIVES.contains(&ext.as_str()) {
            archive::read(path, &ext)?
        } else {
            decode::rows(path, &ext, false, meta.len())?
        };
        self.content = Some(content);
        data["kind"] = json!("rows");
        data["summary"] = json!(summary);
        data["limited"] = json!(limited);
        data["view"] = self.page(r)?;
        Ok(data)
    }

    pub fn handle(&mut self, r: &Value) -> Result<Value> {
        match r["op"].as_str().context("A command is required")? {
            "checkInputs" => check_inputs(r),
            op @ ("load" | "hex" | "info" | "native") => self.load(r, op),
            "page" => {
                ensure!(
                    r["revision"].as_u64() == Some(self.revision),
                    "Choose the current file again."
                );
                self.page(r)
            }
            "release" => {
                if r["revision"].as_u64() == Some(self.revision) {
                    self.native_pins.clear();
                }
                Ok(json!(true))
            }
            "clear" => {
                self.native_pins.clear();
                self.content = None;
                self.filtered = None;
                self.revision += 1;
                Ok(json!(true))
            }
            "shortcut" => {
                self.shortcut.enable(r["enabled"] == true)?;
                Ok(json!(true))
            }
            "selection" => Ok(serde_json::to_value(self.shortcut.take()?)?),
            _ => bail!("Unknown Peek command"),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{fs, io::Write};

    #[test]
    fn paged_tables_filter_cells_and_reject_stale_results() -> Result<()> {
        let dir = tempfile::tempdir_in(env!("CARGO_MANIFEST_DIR"))?;
        let path = dir.path().join("table.csv");
        fs::write(
            &path,
            format!(
                "Name,Value\n{}Final,\"two, words\"\n",
                "row,value\n".repeat(75)
            ),
        )?;
        let mut engine = Engine::default();
        let data = engine.handle(&json!({"op":"load","path":path}))?;
        assert_eq!(data["view"]["pages"], 2);
        let request = json!({"op":"page","revision":data["revision"],"filter":"TWO"});
        let result = engine.handle(&request)?;
        assert_eq!(result["rows"][0]["number"], 76);
        assert_eq!(result["rows"][0]["cells"][1], "two, words");
        let refined = engine
            .handle(&json!({"op":"page","revision":data["revision"],"filter":"two, words"}))?;
        assert_eq!(refined["count"], 1);
        let broadened =
            engine.handle(&json!({"op":"page","revision":data["revision"],"filter":"row"}))?;
        assert_eq!(broadened["count"], 75);
        engine.handle(&json!({"op":"hex","path":path}))?;
        assert!(engine.handle(&request).is_err());
        Ok(())
    }

    #[test]
    fn archives_are_listed_not_extracted_and_binary_reads_are_bounded() -> Result<()> {
        let dir = tempfile::tempdir_in(env!("CARGO_MANIFEST_DIR"))?;
        let path = dir.path().join("items.zip");
        let mut zip = zip::ZipWriter::new(File::create(&path)?);
        zip.start_file("entry.txt", zip::write::SimpleFileOptions::default())?;
        zip.write_all(b"test")?;
        zip.finish()?;
        let mut engine = Engine::default();
        let data = engine.handle(&json!({"op":"load","path":path}))?;
        assert_eq!(data["view"]["rows"][0]["cells"][0], "entry.txt");
        assert!(!dir.path().join("entry.txt").exists());
        let binary = dir.path().join("raw.bin");
        fs::write(&binary, vec![0; 150_000])?;
        let data = engine.handle(&json!({"op":"load","path":binary}))?;
        assert_eq!(data["limited"], true);
        assert_eq!(data["view"]["count"], 8192);
        assert!(
            engine
                .handle(&json!({"op":"load","path":r"\\host\share\file"}))
                .is_err()
        );
        Ok(())
    }

    #[test]
    fn bounded_image_decoding_and_read_only_folder_navigation() -> Result<()> {
        let dir = tempfile::tempdir_in(env!("CARGO_MANIFEST_DIR"))?;
        let path = dir.path().join("tiny.png");
        image::DynamicImage::new_rgb8(4, 3).save(&path)?;
        let mut engine = Engine::default();
        let listing = engine.handle(&json!({"op":"load","path":dir.path()}))?;
        assert_eq!(listing["view"]["rows"][0]["path"], json!(path));
        let image = engine.handle(&json!({"op":"load","path":path}))?;
        assert!(image["png"].as_str().unwrap().starts_with("iVBOR"));
        assert_eq!(image["summary"], "4 × 3 pixels");
        Ok(())
    }

    #[test]
    fn validates_the_complete_batch_without_invalidating_the_current_preview() -> Result<()> {
        use std::os::windows::fs::OpenOptionsExt;
        let dir = tempfile::tempdir_in(env!("CARGO_MANIFEST_DIR"))?;
        let path = dir.path().join("keep.txt");
        let invalid = dir.path().join("broken.docx");
        let oversized = dir.path().join("large.svg");
        let busy = dir.path().join("busy.txt");
        fs::write(&path, b"Keep this line")?;
        fs::write(&invalid, b"not a zip")?;
        File::create(&oversized)?.set_len((4 << 20) + 1)?;
        fs::write(&busy, b"temporary")?;
        let held = fs::OpenOptions::new()
            .read(true)
            .share_mode(0)
            .open(&busy)?;
        let mut engine = Engine::default();
        let data = engine.handle(&json!({"op":"load","path":path}))?;
        for batch in [
            json!([]),
            json!([path, invalid]),
            json!([path, oversized]),
            json!([path, busy]),
            json!([path, r"\\host\share\file"]),
            json!([path, dir.path().join("missing")]),
        ] {
            assert!(
                engine
                    .handle(&json!({"op":"checkInputs","paths":batch}))
                    .is_err()
            );
        }
        drop(held);
        engine.handle(&json!({"op":"checkInputs","paths":[path,busy]}))?;
        assert!(
            engine
                .handle(&json!({"op":"checkInputs","raw":true,"paths":[path,dir.path()]}))
                .is_err()
        );
        assert!(
            engine
                .handle(&json!({"op":"checkInputs","existing":255,"paths":[dir.path(),path]}))
                .is_err()
        );
        engine.handle(&json!({"op":"checkInputs","paths":[dir.path(),path]}))?;
        engine.handle(&json!({"op":"checkInputs","raw":true,"paths":[invalid,oversized]}))?;
        let page = engine.handle(&json!({"op":"page","revision":data["revision"]}))?;
        assert_eq!(page["rows"][0]["cells"][0], "Keep this line");
        Ok(())
    }
}
