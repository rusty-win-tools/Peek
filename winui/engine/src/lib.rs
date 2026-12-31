pub mod archive {
    use crate as pulse_ui;
    pub fn check(path: &Path, ext: &str) -> Result<()> {
        let mut zip = archive(path)?;
        let mut left = EXPANDED;
        let entries: Vec<String> = match ext {
            "xlsx" => {
                let mut names = vec!["xl/worksheets/sheet1.xml".into()];
                if zip.index_for_name("xl/sharedStrings.xml").is_some() {
                    names.push("xl/sharedStrings.xml".into());
                }
                names
            }
            "docx" => vec!["word/document.xml".into()],
            "odt" | "ods" | "odp" => vec!["content.xml".into()],
            "pptx" => {
                let mut slides: Vec<u32> = zip
                    .file_names()
                    .filter_map(|name| {
                        name.strip_prefix("ppt/slides/slide")?
                            .strip_suffix(".xml")?
                            .parse()
                            .ok()
                    })
                    .collect();
                ensure!(!slides.is_empty(), "No readable PowerPoint slides.");
                slides.sort_unstable();
                slides
                    .into_iter()
                    .take(100)
                    .map(|i| format!("ppt/slides/slide{i}.xml"))
                    .collect()
            }
            _ => vec![],
        };
        for name in entries {
            let size = zip.by_name(&name)?.size();
            ensure!(
                size <= left,
                "Document XML exceeds the 8 MiB preview limit."
            );
            left -= size;
        }
        Ok(())
    }

    include!(r"..\..\..\src\archive.rs");
}

pub fn bytes(size: u64) -> String {
    let mut amount = size as f64;
    for unit in ["B", "KiB", "MiB", "GiB", "TiB", "PiB"] {
        if amount < 1024.0 {
            return if unit == "B" {
                format!("{size} B")
            } else {
                format!("{amount:.1} {unit}")
            };
        }
        amount /= 1024.0;
    }
    format!("{amount:.1} EiB")
}

pub mod formats {
    use std::path::PathBuf;

    pub enum Content {
        Text(Vec<String>),
        Table(Table),
    }

    #[derive(Default)]
    pub struct Table {
        pub columns: Vec<String>,
        pub rows: Vec<Vec<String>>,
        pub paths: Vec<PathBuf>,
    }

    pub fn lines(s: &str) -> (Vec<String>, bool) {
        let mut output = Vec::new();
        for mut line in s.lines() {
            loop {
                if output.len() == 50_000 {
                    return (output, true);
                }
                let split = line.floor_char_boundary(4096);
                output.push(line[..split].to_owned());
                if split == line.len() {
                    break;
                }
                line = &line[split..];
            }
        }
        (output, false)
    }
}
