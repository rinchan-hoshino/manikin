//! Lightweight cross-platform HTTP GET helper for GitHub Releases updater and voice pack assets.
//!
//! - Uses native WinHTTP (`Win32::Networking::WinHttp`) on Windows for HTTPS & system proxy support
//!   with zero external TLS/C dependencies.
//! - Uses pure stdlib `TcpStream` HTTP/1.1 for `http://` (loopback testing on macOS & Windows)
//!   and `curl` for `https://` on Unix/macOS.

use std::io::{Read, Write};
use std::net::TcpStream;
use std::time::Duration;
use thiserror::Error;

/// Error returned by [`http_get_bytes`] / [`http_get_bytes_with_progress`].
#[derive(Debug, Error)]
pub enum HttpError {
    #[error("Invalid URL '{0}'")]
    InvalidUrl(String),

    #[error("HTTP status {status} from {url}")]
    HttpStatus { url: String, status: u16 },

    #[error("Download exceeded maximum size ({max_bytes} bytes)")]
    SizeLimitExceeded { max_bytes: u64 },

    #[error("Network / I/O error: {0}")]
    Transport(String),
}

/// Downloads all bytes from `url` with a user-agent, optional `Accept` header, timeout,
/// and optional byte cap (`max_bytes`).
pub fn http_get_bytes(
    url: &str,
    user_agent: &str,
    accept: Option<&str>,
    timeout: Duration,
    max_bytes: Option<u64>,
) -> Result<Vec<u8>, HttpError> {
    http_get_bytes_with_progress(url, user_agent, accept, timeout, max_bytes, &mut |_, _| {})
}

/// Downloads bytes from `url` while streaming `(bytes_read, total_expected_bytes)` to `on_progress`.
pub fn http_get_bytes_with_progress(
    url: &str,
    user_agent: &str,
    accept: Option<&str>,
    timeout: Duration,
    max_bytes: Option<u64>,
    on_progress: &mut dyn FnMut(u64, Option<u64>),
) -> Result<Vec<u8>, HttpError> {
    let trimmed = url.trim();
    if trimmed.is_empty() {
        return Err(HttpError::InvalidUrl(url.to_owned()));
    }

    let lower = trimmed.to_ascii_lowercase();
    if lower.starts_with("http://") {
        return http_get_plain_tcp(trimmed, user_agent, accept, timeout, max_bytes, on_progress);
    }

    if !lower.starts_with("https://") {
        return Err(HttpError::InvalidUrl(trimmed.to_owned()));
    }

    #[cfg(target_os = "windows")]
    {
        winhttp_get_bytes(trimmed, user_agent, accept, timeout, max_bytes, on_progress)
    }

    #[cfg(not(target_os = "windows"))]
    {
        curl_get_bytes(trimmed, user_agent, accept, timeout, max_bytes, on_progress)
    }
}

/// Pure-Rust HTTP/1.1 GET over `std::net::TcpStream` (used for `http://127.0.0.1:...` local tests).
fn http_get_plain_tcp(
    url: &str,
    user_agent: &str,
    accept: Option<&str>,
    timeout: Duration,
    max_bytes: Option<u64>,
    on_progress: &mut dyn FnMut(u64, Option<u64>),
) -> Result<Vec<u8>, HttpError> {
    let rest = &url[7..]; // strip "http://"
    let (host_port, path) = match rest.find('/') {
        Some(idx) => (&rest[..idx], &rest[idx..]),
        None => (rest, "/"),
    };
    if host_port.is_empty() {
        return Err(HttpError::InvalidUrl(url.to_owned()));
    }
    let addr = if host_port.contains(':') {
        host_port.to_owned()
    } else {
        format!("{host_port}:80")
    };

    let mut stream = TcpStream::connect(&addr)
        .map_err(|e| HttpError::Transport(format!("connect {addr}: {e}")))?;
    let _ = stream.set_read_timeout(Some(timeout));
    let _ = stream.set_write_timeout(Some(timeout));

    let accept_hdr = accept.unwrap_or("*/*");
    let req = format!(
        "GET {path} HTTP/1.1\r\nHost: {host_port}\r\nUser-Agent: {user_agent}\r\nAccept: {accept_hdr}\r\nConnection: close\r\n\r\n"
    );
    stream
        .write_all(req.as_bytes())
        .map_err(|e| HttpError::Transport(format!("write request: {e}")))?;

    let mut raw_header = Vec::with_capacity(1024);
    let mut byte = [0u8; 1];
    let mut header_end = None;
    while raw_header.len() < 64 * 1024 {
        let n = stream
            .read(&mut byte)
            .map_err(|e| HttpError::Transport(format!("read header: {e}")))?;
        if n == 0 {
            break;
        }
        raw_header.push(byte[0]);
        if raw_header.len() >= 4 && &raw_header[raw_header.len() - 4..] == b"\r\n\r\n" {
            header_end = Some(raw_header.len() - 4);
            break;
        }
    }

    let Some(hdr_len) = header_end else {
        return Err(HttpError::Transport("incomplete HTTP response headers".into()));
    };
    let hdr_text = String::from_utf8_lossy(&raw_header[..hdr_len]);
    let mut lines = hdr_text.lines();
    let status_line = lines.next().unwrap_or("");
    let status: u16 = status_line
        .split_whitespace()
        .nth(1)
        .and_then(|s| s.parse::<u16>().ok())
        .ok_or_else(|| HttpError::Transport(format!("malformed status line: {status_line}")))?;

    let mut content_length: Option<u64> = None;
    let mut is_chunked = false;
    for line in lines {
        if let Some((k, v)) = line.split_once(':') {
            let key = k.trim();
            let val = v.trim();
            if key.eq_ignore_ascii_case("content-length") {
                content_length = val.parse::<u64>().ok();
            } else if key.eq_ignore_ascii_case("transfer-encoding")
                && val.to_ascii_lowercase().contains("chunked")
            {
                is_chunked = true;
            }
        }
    }

    if !(200..300).contains(&status) {
        return Err(HttpError::HttpStatus {
            url: url.to_owned(),
            status,
        });
    }

    let mut body = Vec::new();
    let mut buf = [0u8; 16 * 1024];
    loop {
        let n = stream
            .read(&mut buf)
            .map_err(|e| HttpError::Transport(format!("read body: {e}")))?;
        if n == 0 {
            break;
        }
        body.extend_from_slice(&buf[..n]);
        if let Some(cap) = max_bytes {
            if body.len() as u64 > cap {
                return Err(HttpError::SizeLimitExceeded { max_bytes: cap });
            }
        }
        on_progress(body.len() as u64, content_length);
    }

    if is_chunked {
        body = decode_chunked(&body)?;
    }

    on_progress(body.len() as u64, content_length.or(Some(body.len() as u64)));
    Ok(body)
}

fn decode_chunked(raw: &[u8]) -> Result<Vec<u8>, HttpError> {
    let mut out = Vec::new();
    let mut pos = 0usize;
    while pos < raw.len() {
        let Some(rel_end) = raw[pos..].windows(2).position(|w| w == b"\r\n") else {
            break;
        };
        let size_line = std::str::from_utf8(&raw[pos..pos + rel_end])
            .map_err(|_| HttpError::Transport("invalid chunk size UTF-8".into()))?;
        let size_hex = size_line.split(';').next().unwrap_or("").trim();
        let chunk_size = usize::from_str_radix(size_hex, 16)
            .map_err(|_| HttpError::Transport(format!("invalid chunk size '{size_hex}'")))?;
        pos += rel_end + 2;
        if chunk_size == 0 {
            break;
        }
        if pos + chunk_size > raw.len() {
            return Err(HttpError::Transport("truncated chunked body".into()));
        }
        out.extend_from_slice(&raw[pos..pos + chunk_size]);
        pos += chunk_size;
        if pos + 2 <= raw.len() && &raw[pos..pos + 2] == b"\r\n" {
            pos += 2;
        }
    }
    Ok(out)
}

#[cfg(not(target_os = "windows"))]
fn curl_get_bytes(
    url: &str,
    user_agent: &str,
    accept: Option<&str>,
    timeout: Duration,
    max_bytes: Option<u64>,
    on_progress: &mut dyn FnMut(u64, Option<u64>),
) -> Result<Vec<u8>, HttpError> {
    use std::process::Command;

    let mut cmd = Command::new("curl");
    cmd.arg("-fsSL")
        .arg("--max-time")
        .arg(timeout.as_secs().max(1).to_string())
        .arg("-A")
        .arg(user_agent);
    if let Some(a) = accept {
        cmd.arg("-H").arg(format!("Accept: {a}"));
    }
    cmd.arg(url);

    let output = cmd
        .output()
        .map_err(|e| HttpError::Transport(format!("spawn curl: {e}")))?;
    if !output.status.success() {
        let stderr = String::from_utf8_lossy(&output.stderr).trim().to_owned();
        return Err(HttpError::Transport(if stderr.is_empty() {
            format!("curl exited with status {}", output.status)
        } else {
            stderr
        }));
    }
    if let Some(cap) = max_bytes {
        if output.stdout.len() as u64 > cap {
            return Err(HttpError::SizeLimitExceeded { max_bytes: cap });
        }
    }
    let total = output.stdout.len() as u64;
    on_progress(total, Some(total));
    Ok(output.stdout)
}

#[cfg(target_os = "windows")]
fn winhttp_get_bytes(
    url: &str,
    user_agent: &str,
    accept: Option<&str>,
    timeout: Duration,
    max_bytes: Option<u64>,
    on_progress: &mut dyn FnMut(u64, Option<u64>),
) -> Result<Vec<u8>, HttpError> {
    use std::ffi::c_void;
    use windows::core::{PCWSTR, PWSTR};
    use windows::Win32::Networking::WinHttp::{
        WinHttpCloseHandle, WinHttpConnect, WinHttpCrackUrl, WinHttpOpen, WinHttpOpenRequest,
        WinHttpQueryDataAvailable, WinHttpQueryHeaders, WinHttpReadData, WinHttpReceiveResponse,
        WinHttpSendRequest, WinHttpSetTimeouts, URL_COMPONENTS, WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY,
        WINHTTP_FLAG_SECURE, WINHTTP_INTERNET_SCHEME, WINHTTP_OPEN_REQUEST_FLAGS,
        WINHTTP_QUERY_CONTENT_LENGTH, WINHTTP_QUERY_FLAG_NUMBER, WINHTTP_QUERY_STATUS_CODE,
    };

    struct WinHttpGuard(*mut c_void);
    impl Drop for WinHttpGuard {
        fn drop(&mut self) {
            if !self.0.is_null() {
                unsafe {
                    let _ = WinHttpCloseHandle(self.0);
                }
            }
        }
    }

    fn to_wide(s: &str) -> Vec<u16> {
        s.encode_utf16().chain(std::iter::once(0)).collect()
    }

    let url_wide = to_wide(url);
    let mut host_buf = vec![0u16; 256];
    let mut path_buf = vec![0u16; 2048];
    let mut comps = URL_COMPONENTS {
        dwStructSize: std::mem::size_of::<URL_COMPONENTS>() as u32,
        lpszHostName: PWSTR(host_buf.as_mut_ptr()),
        dwHostNameLength: host_buf.len() as u32,
        lpszUrlPath: PWSTR(path_buf.as_mut_ptr()),
        dwUrlPathLength: path_buf.len() as u32,
        ..Default::default()
    };

    unsafe {
        WinHttpCrackUrl(&url_wide[..url_wide.len() - 1], 0, &mut comps)
            .map_err(|e| HttpError::InvalidUrl(format!("{url}: {e}")))?;

        let host_slice = &host_buf[..comps.dwHostNameLength as usize];
        let mut host_nul = host_slice.to_vec();
        host_nul.push(0);

        let path_slice = &path_buf[..comps.dwUrlPathLength as usize];
        let path_nul = if path_slice.is_empty() {
            to_wide("/")
        } else {
            let mut v = path_slice.to_vec();
            v.push(0);
            v
        };

        let ua_wide = to_wide(user_agent);
        let session = WinHttpGuard(WinHttpOpen(
            PCWSTR(ua_wide.as_ptr()),
            WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY,
            PCWSTR::null(),
            PCWSTR::null(),
            0,
        ));
        if session.0.is_null() {
            return Err(HttpError::Transport("WinHttpOpen failed".into()));
        }

        let timeout_ms = timeout.as_millis().min(i32::MAX as u128) as i32;
        let _ = WinHttpSetTimeouts(session.0, timeout_ms, timeout_ms, timeout_ms, timeout_ms);

        let connect = WinHttpGuard(WinHttpConnect(
            session.0,
            PCWSTR(host_nul.as_ptr()),
            comps.nPort,
            0,
        ));
        if connect.0.is_null() {
            return Err(HttpError::Transport("WinHttpConnect failed".into()));
        }

        let verb_wide = to_wide("GET");
        let flags = if comps.nScheme == WINHTTP_INTERNET_SCHEME(2) {
            // INTERNET_SCHEME_HTTPS == 2
            WINHTTP_FLAG_SECURE
        } else {
            WINHTTP_OPEN_REQUEST_FLAGS(0)
        };
        let request = WinHttpGuard(WinHttpOpenRequest(
            connect.0,
            PCWSTR(verb_wide.as_ptr()),
            PCWSTR(path_nul.as_ptr()),
            PCWSTR::null(),
            PCWSTR::null(),
            std::ptr::null(),
            flags,
        ));
        if request.0.is_null() {
            return Err(HttpError::Transport("WinHttpOpenRequest failed".into()));
        }

        let extra_headers = accept.map(|a| to_wide(&format!("Accept: {a}\r\n")));
        let headers_slice = extra_headers.as_deref().map(|v| &v[..v.len() - 1]);

        WinHttpSendRequest(request.0, headers_slice, None, 0, 0, 0)
            .map_err(|e| HttpError::Transport(format!("WinHttpSendRequest: {e}")))?;

        WinHttpReceiveResponse(request.0, std::ptr::null_mut())
            .map_err(|e| HttpError::Transport(format!("WinHttpReceiveResponse: {e}")))?;

        let mut status_code: u32 = 0;
        let mut status_size = std::mem::size_of::<u32>() as u32;
        WinHttpQueryHeaders(
            request.0,
            WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
            PCWSTR::null(),
            Some(&mut status_code as *mut u32 as *mut c_void),
            &mut status_size,
            std::ptr::null_mut(),
        )
        .map_err(|e| HttpError::Transport(format!("WinHttpQueryHeaders(status): {e}")))?;

        if !(200..300).contains(&status_code) {
            return Err(HttpError::HttpStatus {
                url: url.to_owned(),
                status: status_code as u16,
            });
        }

        let mut content_len: u32 = 0;
        let mut content_len_size = std::mem::size_of::<u32>() as u32;
        let expected_total = if WinHttpQueryHeaders(
            request.0,
            WINHTTP_QUERY_CONTENT_LENGTH | WINHTTP_QUERY_FLAG_NUMBER,
            PCWSTR::null(),
            Some(&mut content_len as *mut u32 as *mut c_void),
            &mut content_len_size,
            std::ptr::null_mut(),
        )
        .is_ok()
            && content_len > 0
        {
            Some(content_len as u64)
        } else {
            None
        };

        let mut body = Vec::with_capacity(expected_total.unwrap_or(0).min(16 * 1024 * 1024) as usize);
        loop {
            let mut avail: u32 = 0;
            WinHttpQueryDataAvailable(request.0, &mut avail)
                .map_err(|e| HttpError::Transport(format!("WinHttpQueryDataAvailable: {e}")))?;
            if avail == 0 {
                break;
            }
            let chunk_len = avail.min(65536) as usize;
            let start = body.len();
            body.resize(start + chunk_len, 0);
            let mut read_bytes: u32 = 0;
            WinHttpReadData(
                request.0,
                body[start..].as_mut_ptr() as *mut c_void,
                chunk_len as u32,
                &mut read_bytes,
            )
            .map_err(|e| HttpError::Transport(format!("WinHttpReadData: {e}")))?;
            body.truncate(start + read_bytes as usize);

            if let Some(cap) = max_bytes {
                if body.len() as u64 > cap {
                    return Err(HttpError::SizeLimitExceeded { max_bytes: cap });
                }
            }
            on_progress(body.len() as u64, expected_total);
            if read_bytes == 0 {
                break;
            }
        }

        on_progress(body.len() as u64, expected_total.or(Some(body.len() as u64)));
        Ok(body)
    }
}
