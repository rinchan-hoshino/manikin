//! Build script for `manikin-app`: embeds the official K-Lab geometric `Manikin.ico`
//! and Per-Monitor V2 DPI awareness manifest into the Windows PE executable via a pure-Rust
//! Win32 `.res` resource file (zero external `rc.exe` / `windres` / `llvm-rc` dependency,
//! works identically with `cargo-xwin` `lld-link` and MSVC `link.exe`).

use std::env;
use std::fs;
use std::path::{Path, PathBuf};

const RT_ICON: u16 = 3;
const RT_GROUP_ICON: u16 = 14;
const RT_MANIFEST: u16 = 24;

const DPI_MANIFEST_XML: &str = r#"<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
  <assemblyIdentity version="1.0.0.0" processorArchitecture="amd64" name="KLab.Manikin" type="win32"/>
  <description>Manikin Native Studio Workbench</description>
  <application xmlns="urn:schemas-microsoft-com:asm.v3">
    <windowsSettings>
      <dpiAware xmlns="http://schemas.microsoft.com/SMI/2005/WindowsSettings">true/pm</dpiAware>
      <dpiAwareness xmlns="http://schemas.microsoft.com/SMI/2016/WindowsSettings">PerMonitorV2, PerMonitor</dpiAwareness>
    </windowsSettings>
  </application>
</assembly>
"#;

fn main() {
    println!("cargo:rerun-if-changed=assets/Manikin.ico");
    println!("cargo:rerun-if-changed=build.rs");

    if env::var("CARGO_CFG_TARGET_OS").as_deref() != Ok("windows") {
        return;
    }

    let manifest_dir = PathBuf::from(env::var("CARGO_MANIFEST_DIR").expect("CARGO_MANIFEST_DIR"));
    let out_dir = PathBuf::from(env::var("OUT_DIR").expect("OUT_DIR"));
    let ico_path = manifest_dir.join("assets").join("Manikin.ico");

    let ico_bytes = fs::read(&ico_path)
        .unwrap_or_else(|err| panic!("failed to read {}: {err}", ico_path.display()));
    let res_bytes = build_win32_res(&ico_bytes, DPI_MANIFEST_XML.as_bytes())
        .unwrap_or_else(|err| panic!("failed to compile Win32 resource from Manikin.ico: {err}"));

    let res_path = out_dir.join("manikin_app.res");
    fs::write(&res_path, &res_bytes)
        .unwrap_or_else(|err| panic!("failed to write {}: {err}", res_path.display()));

    emit_link_arg(&res_path);
}

fn emit_link_arg(res_path: &Path) {
    println!("cargo:rustc-link-arg-bins={}", res_path.display());
}

fn read_u16_le(buf: &[u8], off: usize) -> Result<u16, String> {
    let slice = buf
        .get(off..off + 2)
        .ok_or_else(|| format!("unexpected EOF reading u16 at {off}"))?;
    Ok(u16::from_le_bytes([slice[0], slice[1]]))
}

fn read_u32_le(buf: &[u8], off: usize) -> Result<u32, String> {
    let slice = buf
        .get(off..off + 4)
        .ok_or_else(|| format!("unexpected EOF reading u32 at {off}"))?;
    Ok(u32::from_le_bytes([slice[0], slice[1], slice[2], slice[3]]))
}

/// Appends a single Win32 `.res` resource entry with numeric `res_type` and numeric `res_id`,
/// padded to a 4-byte boundary.
fn push_res_entry(out: &mut Vec<u8>, res_type: u16, res_id: u16, data: &[u8]) {
    // Standard 32-byte header when both Type and Name are 16-bit numeric ordinals:
    //   DataSize (u32)
    //   HeaderSize (u32) = 32
    //   Type: 0xFFFF (u16), res_type (u16)
    //   Name: 0xFFFF (u16), res_id (u16)
    //   DataVersion (u32) = 0
    //   MemoryFlags (u16) = 0x1030 (MOVEABLE | PURE | DISCARDABLE)
    //   LanguageId (u16) = 0x0409 (en-US)
    //   Version (u32) = 0
    //   Characteristics (u32) = 0
    out.extend_from_slice(&(data.len() as u32).to_le_bytes());
    out.extend_from_slice(&32u32.to_le_bytes());
    out.extend_from_slice(&0xFFFFu16.to_le_bytes());
    out.extend_from_slice(&res_type.to_le_bytes());
    out.extend_from_slice(&0xFFFFu16.to_le_bytes());
    out.extend_from_slice(&res_id.to_le_bytes());
    out.extend_from_slice(&0u32.to_le_bytes());
    out.extend_from_slice(&0x1030u16.to_le_bytes());
    out.extend_from_slice(&0x0409u16.to_le_bytes());
    out.extend_from_slice(&0u32.to_le_bytes());
    out.extend_from_slice(&0u32.to_le_bytes());
    out.extend_from_slice(data);
    while out.len() % 4 != 0 {
        out.push(0);
    }
}

fn build_win32_res(ico_bytes: &[u8], manifest_xml: &[u8]) -> Result<Vec<u8>, String> {
    if ico_bytes.len() < 6 {
        return Err("ICO file too short".to_owned());
    }
    let reserved = read_u16_le(ico_bytes, 0)?;
    let ico_type = read_u16_le(ico_bytes, 2)?;
    let count = read_u16_le(ico_bytes, 4)?;
    if reserved != 0 || ico_type != 1 || count == 0 {
        return Err(format!(
            "invalid ICO header (reserved={reserved}, type={ico_type}, count={count})"
        ));
    }

    let mut out = Vec::with_capacity(ico_bytes.len() + manifest_xml.len() + 512);
    // 32-byte Win32 32-bit RES file signature header.
    out.extend_from_slice(&0u32.to_le_bytes()); // DataSize = 0
    out.extend_from_slice(&32u32.to_le_bytes()); // HeaderSize = 32
    out.extend_from_slice(&0xFFFFu16.to_le_bytes());
    out.extend_from_slice(&0x0000u16.to_le_bytes());
    out.extend_from_slice(&0xFFFFu16.to_le_bytes());
    out.extend_from_slice(&0x0000u16.to_le_bytes());
    out.extend_from_slice(&[0u8; 16]);

    // Build RT_GROUP_ICON payload alongside individual RT_ICON entries.
    let mut group_icon = Vec::with_capacity(6 + (count as usize) * 14);
    group_icon.extend_from_slice(&0u16.to_le_bytes());
    group_icon.extend_from_slice(&1u16.to_le_bytes());
    group_icon.extend_from_slice(&count.to_le_bytes());

    for idx in 0..count {
        let dir_off = 6 + (idx as usize) * 16;
        let entry = ico_bytes
            .get(dir_off..dir_off + 16)
            .ok_or_else(|| format!("truncated ICO directory entry {idx}"))?;
        let bytes_in_res = read_u32_le(entry, 8)? as usize;
        let image_off = read_u32_le(entry, 12)? as usize;
        let image_end = image_off
            .checked_add(bytes_in_res)
            .ok_or_else(|| format!("overflow in ICO entry {idx}"))?;
        let img_data = ico_bytes
            .get(image_off..image_end)
            .ok_or_else(|| format!("ICO entry {idx} points past EOF"))?;

        let icon_id = idx + 1;
        push_res_entry(&mut out, RT_ICON, icon_id, img_data);

        // GRPICONDIRENTRY: first 12 bytes identical to ICONDIRENTRY + 2-byte nID.
        group_icon.extend_from_slice(&entry[0..12]);
        group_icon.extend_from_slice(&icon_id.to_le_bytes());
    }

    push_res_entry(&mut out, RT_GROUP_ICON, 1, &group_icon);
    push_res_entry(&mut out, RT_MANIFEST, 1, manifest_xml);
    Ok(out)
}
