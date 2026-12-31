use super::shell;
use anyhow::{Context, Result, ensure};
use base64::{Engine, engine::general_purpose::STANDARD};
use image::{ImageDecoder, ImageFormat, ImageReader};
use resvg::{tiny_skia, usvg};
use rusty_peek_engine::{
    bytes,
    formats::{self, Content, Table},
};
use std::{
    fmt::Write as _,
    fs::{self, File},
    io::{self, BufReader, Cursor, Read, Seek},
    os::windows::fs::MetadataExt,
    path::{Path, PathBuf},
};

const TEXT: usize = 2 << 20;
const HEX: usize = 128 << 10;

fn prefix(path: &Path, max: usize) -> Result<Vec<u8>> {
    let mut data = Vec::new();
    File::open(path)?.take(max as u64).read_to_end(&mut data)?;
    Ok(data)
}

fn text(input: &[u8], partial: bool) -> Option<String> {
    let s = if input.starts_with(&[255, 254]) || input.starts_with(&[254, 255]) {
        let units: Vec<_> = input[2..]
            .as_chunks::<2>()
            .0
            .iter()
            .map(|pair| {
                if input[0] == 255 {
                    u16::from_le_bytes(*pair)
                } else {
                    u16::from_be_bytes(*pair)
                }
            })
            .collect();
        String::from_utf16_lossy(&units)
    } else {
        let data = input.strip_prefix(&[0xef, 0xbb, 0xbf]).unwrap_or(input);
        if data.contains(&0) {
            return None;
        }
        match std::str::from_utf8(data) {
            Ok(value) => value.to_owned(),
            Err(e) if partial && e.error_len().is_none() => {
                std::str::from_utf8(&data[..e.valid_up_to()])
                    .ok()?
                    .to_owned()
            }
            _ => return None,
        }
    };
    if s.chars()
        .take(4096)
        .filter(|c| c.is_control() && !c.is_whitespace())
        .count()
        > 3
    {
        return None;
    }
    Some(s.replace("\r\n", "\n").replace('\r', "\n"))
}

fn hex(input: &[u8]) -> Vec<String> {
    input
        .chunks(16)
        .enumerate()
        .map(|(i, row)| {
            let mut output = format!("{:08X}   ", i * 16);
            for b in row {
                let _ = write!(output, "{b:02X} ");
            }
            output.push_str(&"   ".repeat(16 - row.len()));
            output.push_str("  ");
            output.extend(row.iter().map(|b| {
                if (32..127).contains(b) {
                    *b as char
                } else {
                    '.'
                }
            }));
            output
        })
        .collect()
}

fn table(text: &str, delimiter: u8) -> Result<(Content, String, bool)> {
    let mut input = csv::ReaderBuilder::new()
        .has_headers(false)
        .flexible(true)
        .delimiter(delimiter)
        .from_reader(text.as_bytes());
    let mut partial = false;
    let mut table = Table::default();
    for (i, record) in input.records().enumerate() {
        if i > 5000 {
            partial = true;
            break;
        }
        let record = record?;
        partial |= record.len() > 64;
        let row: Vec<_> = record
            .iter()
            .take(64)
            .map(|cell| {
                let end = cell.floor_char_boundary(1024);
                partial |= end < cell.len();
                cell[..end].replace(['\n', '\r'], " ")
            })
            .collect();
        if i == 0 {
            table.columns = row;
            continue;
        }
        while table.columns.len() < row.len() {
            table
                .columns
                .push(format!("Column {}", table.columns.len() + 1));
        }
        table.rows.push(row);
    }
    let summary = format!(
        "Table · {} rows · {} columns",
        table.rows.len(),
        table.columns.len()
    );
    Ok((Content::Table(table), summary, partial))
}

struct BoundedJson(Vec<u8>);
impl io::Write for BoundedJson {
    fn write(&mut self, buf: &[u8]) -> io::Result<usize> {
        if buf.len() + self.0.len() > TEXT {
            return Err(io::Error::other("Pretty JSON exceeds preview limit"));
        }
        self.0.extend_from_slice(buf);
        Ok(buf.len())
    }
    fn flush(&mut self) -> io::Result<()> {
        Ok(())
    }
}

pub fn rows(path: &Path, ext: &str, raw: bool, size: u64) -> Result<(Content, String, bool)> {
    let input = prefix(path, if raw { HEX } else { TEXT })?;
    let partial = size > input.len() as u64;
    if !raw && let Some(mut decoded) = text(&input, partial) {
        if matches!(ext, "csv" | "tsv") {
            let (content, summary, short) =
                table(&decoded, if ext == "csv" { b',' } else { b'\t' })?;
            return Ok((content, summary, partial || short));
        }
        if ext == "json"
            && !partial
            && let Ok(value) = serde_json::from_str::<serde_json::Value>(&decoded)
        {
            let mut output = BoundedJson(vec![]);
            if serde_json::to_writer_pretty(&mut output, &value).is_ok() {
                decoded = String::from_utf8(output.0)?;
            }
        }
        let (lines, short) = formats::lines(&decoded);
        let info = format!("Text · {} lines", lines.len());
        return Ok((Content::Text(lines), info, partial || short));
    }
    let info = if raw {
        "Hexadecimal"
    } else {
        "Binary · Hexadecimal"
    };
    Ok((
        Content::Text(hex(&input[..input.len().min(HEX)])),
        info.into(),
        size > HEX as u64,
    ))
}

pub fn folder(path: &Path) -> Result<(Content, String, bool)> {
    let mut table = Table {
        columns: vec!["Name".into(), "Type".into(), "Size".into()],
        ..Default::default()
    };
    let mut entries = vec![];
    let mut partial = false;
    for (i, result) in fs::read_dir(path)?.enumerate() {
        if i == 5000 {
            partial = true;
            break;
        }
        let Ok((child, meta)) = result.and_then(|item| item.metadata().map(|meta| (item, meta)))
        else {
            partial = true;
            continue;
        };
        if !shell::ordinary(meta.file_attributes()) || child.file_name().to_str().is_none() {
            partial = true;
            continue;
        }
        entries.push((
            !meta.is_dir(),
            child.file_name().to_string_lossy().into_owned(),
            meta.len(),
            child.path(),
        ));
    }
    entries.sort_unstable();
    for (file, name, size, path) in entries {
        table.paths.push(path);
        table.rows.push(vec![
            name,
            if file { "File" } else { "Folder" }.into(),
            if file { bytes(size) } else { String::new() },
        ]);
    }
    let info = format!("Folder · {} entries", table.rows.len());
    Ok((Content::Table(table), info, partial))
}

fn raster_decoder<R: io::BufRead + Seek + 'static>(
    input: R,
    format: ImageFormat,
) -> Result<impl ImageDecoder> {
    let mut reader = ImageReader::new(input);
    reader.set_format(format);
    reader = reader.with_guessed_format()?;
    let mut limits = image::Limits::default();
    limits.max_alloc = Some(160 << 20);
    limits.max_image_width = Some(32768);
    limits.max_image_height = Some(32768);
    reader.limits(limits);
    let decoder = reader.into_decoder()?;
    let (w, h) = decoder.dimensions();
    ensure!(
        w > 0
            && h > 0
            && u64::from(w) * u64::from(h) <= 32_000_000
            && decoder.total_bytes() <= 144 << 20,
        "Image exceeds the 32 MP preview limit."
    );
    Ok(decoder)
}

pub fn check(path: &Path, ext: &str, size: u64) -> Result<()> {
    if ext == "svg" {
        ensure!(size <= 4 << 20, "SVG exceeds the 4 MiB preview limit.");
        let input = prefix(path, (4 << 20) + 1)?;
        ensure!(
            input.len() <= 4 << 20,
            "SVG exceeds the 4 MiB preview limit."
        );
        let mut options = usvg::Options::default();
        options.image_href_resolver.resolve_string = Box::new(|_, _| None);
        options.image_href_resolver.resolve_data = Box::new(|_, _, _| None);
        usvg::Tree::from_str(std::str::from_utf8(&input)?, &options)?;
    } else if let Some(format) = ImageFormat::from_extension(ext) {
        ensure!(size <= 96 << 20, "Image exceeds the 96 MiB preview limit.");
        raster_decoder(BufReader::new(File::open(path)?), format)?;
    } else if ext == "pdf" {
        ensure!(
            prefix(path, 1024)?.windows(5).any(|v| v == b"%PDF-"),
            "Missing PDF header."
        );
    }
    Ok(())
}

pub fn raster(path: &Path, format: ImageFormat) -> Result<(String, String)> {
    let input = prefix(path, (96 << 20) + 1)?;
    ensure!(
        input.len() <= 96 << 20,
        "Image exceeds the 96 MiB preview limit."
    );
    let mut decoder = raster_decoder(Cursor::new(input), format)?;
    let orientation = decoder.orientation().ok();
    let mut img = image::DynamicImage::from_decoder(decoder)?;
    if let Some(orientation) = orientation {
        img.apply_orientation(orientation)
    }
    let info = format!("{} × {} pixels", img.width(), img.height());
    if img.width() > 3072 || img.height() > 3072 {
        img = img.thumbnail(3072, 3072)
    }
    let mut data = Cursor::new(Vec::new());
    img.into_rgba8().write_to(&mut data, ImageFormat::Png)?;
    Ok((STANDARD.encode(data.into_inner()), info))
}

pub fn svg(path: &Path) -> Result<(String, String)> {
    let input = prefix(path, (4 << 20) + 1)?;
    ensure!(
        input.len() <= 4 << 20,
        "SVG exceeds the 4 MiB preview limit."
    );
    let mut options = usvg::Options::default();
    options.image_href_resolver.resolve_string = Box::new(|_, _| None);
    options.image_href_resolver.resolve_data = Box::new(|_, _, _| None);
    if let Some(windir) = std::env::var_os("WINDIR") {
        let fonts = PathBuf::from(windir).join("Fonts");
        for file in ["segoeui.ttf", "arial.ttf", "times.ttf", "consola.ttf"] {
            let _ = options.fontdb_mut().load_font_file(fonts.join(file));
        }
    }
    options.font_family = "Segoe UI".to_owned();
    let tree = usvg::Tree::from_str(std::str::from_utf8(&input)?, &options)?;
    let size = tree.size();
    let factor = (2048. / size.width().max(size.height())).min(4.);
    let w = (size.width() * factor).ceil().clamp(1., 2048.) as u32;
    let h = (size.height() * factor).ceil().clamp(1., 2048.) as u32;
    let mut pixels = tiny_skia::Pixmap::new(w, h).context("Invalid SVG size")?;
    resvg::render(
        &tree,
        tiny_skia::Transform::from_scale(factor, factor),
        &mut pixels.as_mut(),
    );
    Ok((
        STANDARD.encode(pixels.encode_png()?),
        format!("Vector · {} × {}", size.width(), size.height()),
    ))
}
