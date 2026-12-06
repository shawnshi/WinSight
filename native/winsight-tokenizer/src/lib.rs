use std::{ffi::{c_char, CString}, panic::{catch_unwind, AssertUnwindSafe}, ptr, slice, str};
use tokenizers::Tokenizer;

fn error_string(message: &str) -> *mut c_char {
    CString::new(message.replace('\0', " "))
        .unwrap_or_else(|_| CString::new("tokenizer error").unwrap())
        .into_raw()
}

fn boundary(error: *mut *mut c_char, action: impl FnOnce() -> Result<(), String>) -> i32 {
    if error.is_null() { return 1; }
    unsafe { *error = ptr::null_mut(); }
    match catch_unwind(AssertUnwindSafe(action)) {
        Ok(Ok(())) => 0,
        Ok(Err(message)) => { unsafe { *error = error_string(&message); } 1 }
        Err(_) => { unsafe { *error = error_string("Rust tokenizer panic"); } 2 }
    }
}

// All pointers are caller-owned valid memory for the declared lengths; output slots must not alias.
// No network feature is compiled in. Tokenizer JSON and input text are strictly UTF-8.
#[no_mangle]
pub unsafe extern "C" fn ws_tokenizer_new(json: *const u8, len: usize,
    handle: *mut *mut Tokenizer, error: *mut *mut c_char) -> i32 {
    if !handle.is_null() { *handle = ptr::null_mut(); }
    boundary(error, || {
        if json.is_null() || handle.is_null() || len == 0 || len > 64 * 1024 * 1024 {
            return Err("Invalid tokenizer JSON buffer".into());
        }
        let bytes = slice::from_raw_parts(json, len);
        str::from_utf8(bytes).map_err(|e| e.to_string())?;
        let tokenizer = Tokenizer::from_bytes(bytes).map_err(|e| e.to_string())?;
        *handle = Box::into_raw(Box::new(tokenizer));
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn ws_tokenizer_encode(handle: *const Tokenizer,
    text: *const u8, len: usize, special: u8, ids: *mut *mut u32,
    count: *mut usize, error: *mut *mut c_char) -> i32 {
    if !ids.is_null() { *ids = ptr::null_mut(); }
    if !count.is_null() { *count = 0; }
    boundary(error, || {
        if handle.is_null() || text.is_null() || ids.is_null() || count.is_null() || len > 1024 * 1024 || special > 1 {
            return Err("Invalid tokenizer encode arguments".into());
        }
        if len == 0 && special == 0 {
            return Ok(());
        }
        let raw_bytes = if len == 0 { &[] } else { slice::from_raw_parts(text, len) };
        let text = str::from_utf8(raw_bytes).map_err(|e| e.to_string())?;
        let encoding = (*handle).encode(text, special == 1).map_err(|e| e.to_string())?;
        let tokens = encoding.get_ids().to_vec().into_boxed_slice();
        *count = tokens.len();
        *ids = Box::into_raw(tokens) as *mut u32;
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn ws_tokenizer_encode_batch(
    handle: *const Tokenizer,
    texts_ptr: *const u8,
    text_offsets: *const usize,
    text_lengths: *const usize,
    item_count: usize,
    special: u8,
    out_ids: *mut *mut u32,
    out_total_ids: *mut usize,
    out_token_counts: *mut *mut usize,
    error: *mut *mut c_char,
) -> i32 {
    if !out_ids.is_null() { *out_ids = ptr::null_mut(); }
    if !out_total_ids.is_null() { *out_total_ids = 0; }
    if !out_token_counts.is_null() { *out_token_counts = ptr::null_mut(); }
    boundary(error, || {
        if handle.is_null() || out_ids.is_null() || out_total_ids.is_null() || out_token_counts.is_null() || item_count > 4096 || special > 1 {
            return Err("Invalid batch tokenizer arguments".into());
        }
        if item_count == 0 {
            return Ok(());
        }
        if text_offsets.is_null() || text_lengths.is_null() {
            return Err("Null batch offset or length buffer".into());
        }
        let offsets = slice::from_raw_parts(text_offsets, item_count);
        let lengths = slice::from_raw_parts(text_lengths, item_count);
        let mut max_end: usize = 0;
        for i in 0..item_count {
            if lengths[i] > 1024 * 1024 {
                return Err("Tokenizer batch item exceeds 1 MiB".into());
            }
            let end = offsets[i].checked_add(lengths[i]).ok_or_else(|| "Offset overflow".to_string())?;
            if end > max_end {
                max_end = end;
            }
        }
        if max_end > 64 * 1024 * 1024 {
            return Err("Tokenizer batch total buffer exceeds 64 MiB".into());
        }
        if max_end > 0 && texts_ptr.is_null() {
            return Err("Null batch text buffer".into());
        }
        let all_bytes = if max_end == 0 { &[] } else { slice::from_raw_parts(texts_ptr, max_end) };

        let add_special = special == 1;
        let tokenizer = &*handle;
        let encode_range = |range: std::ops::Range<usize>| -> Result<(Vec<u32>, Vec<usize>), String> {
            let mut local_ids = Vec::<u32>::with_capacity(range.len() * 64);
            let mut local_counts = Vec::<usize>::with_capacity(range.len());
            for i in range {
                let len = lengths[i];
                if len == 0 && !add_special {
                    local_counts.push(0);
                    continue;
                }
                let item_bytes = if len == 0 { &[] } else { &all_bytes[offsets[i]..offsets[i] + len] };
                let text = str::from_utf8(item_bytes).map_err(|e| e.to_string())?;
                let encoding = tokenizer.encode(text, add_special).map_err(|e| e.to_string())?;
                let slice_ids = encoding.get_ids();
                if local_ids.len().saturating_add(slice_ids.len()) > 16 * 1024 * 1024 {
                    return Err("Tokenizer batch output exceeds 16M tokens".into());
                }
                local_counts.push(slice_ids.len());
                local_ids.extend_from_slice(slice_ids);
            }
            Ok((local_ids, local_counts))
        };

        let (flat_ids, counts) = if item_count >= 16 {
            let avail = std::thread::available_parallelism().map(|n| n.get()).unwrap_or(4);
            let workers = avail.clamp(1, 8).min((item_count / 4).max(1));
            if workers > 1 {
                let chunk_size = item_count.div_ceil(workers);
                let chunk_results: Vec<Result<(Vec<u32>, Vec<usize>), String>> = std::thread::scope(|scope| {
                    let handles: Vec<_> = (0..item_count)
                        .step_by(chunk_size)
                        .map(|start| {
                            let end = (start + chunk_size).min(item_count);
                            scope.spawn(move || encode_range(start..end))
                        })
                        .collect();
                    handles.into_iter().map(|h| match h.join() {
                        Ok(res) => res,
                        Err(_) => Err("Tokenizer batch worker panicked".into()),
                    }).collect()
                });
                let mut total_ids_len: usize = 0;
                let mut merged_counts = Vec::<usize>::with_capacity(item_count);
                let mut chunks = Vec::with_capacity(chunk_results.len());
                for res in chunk_results {
                    let (ids, c) = res?;
                    total_ids_len = total_ids_len
                        .checked_add(ids.len())
                        .ok_or_else(|| "Tokenizer batch output overflow".to_string())?;
                    if total_ids_len > 16 * 1024 * 1024 {
                        return Err("Tokenizer batch output exceeds 16M tokens".into());
                    }
                    merged_counts.extend_from_slice(&c);
                    chunks.push(ids);
                }
                let mut merged_ids = Vec::<u32>::with_capacity(total_ids_len);
                for ids in chunks {
                    merged_ids.extend_from_slice(&ids);
                }
                (merged_ids, merged_counts)
            } else {
                encode_range(0..item_count)?
            }
        } else {
            encode_range(0..item_count)?
        };

        let ids_box = flat_ids.into_boxed_slice();
        let counts_box = counts.into_boxed_slice();
        *out_total_ids = ids_box.len();
        *out_ids = if ids_box.is_empty() { ptr::null_mut() } else { Box::into_raw(ids_box) as *mut u32 };
        *out_token_counts = Box::into_raw(counts_box) as *mut usize;
        Ok(())
    })
}

// Each returned buffer/handle is released exactly once by its matching function; never by C free().
#[no_mangle]
pub unsafe extern "C" fn ws_tokenizer_free(handle: *mut Tokenizer) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !handle.is_null() { drop(Box::from_raw(handle)); }
    }));
}
#[no_mangle]
pub unsafe extern "C" fn ws_tokenizer_ids_free(ids: *mut u32, count: usize) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !ids.is_null() { drop(Box::from_raw(ptr::slice_from_raw_parts_mut(ids, count))); }
    }));
}
#[no_mangle]
pub unsafe extern "C" fn ws_tokenizer_counts_free(counts: *mut usize, count: usize) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !counts.is_null() { drop(Box::from_raw(ptr::slice_from_raw_parts_mut(counts, count))); }
    }));
}
#[no_mangle]
pub unsafe extern "C" fn ws_tokenizer_error_free(error: *mut c_char) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !error.is_null() { drop(CString::from_raw(error)); }
    }));
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn null_and_invalid_json_are_errors() {
        unsafe {
            let mut handle = ptr::null_mut(); let mut error = ptr::null_mut();
            assert_eq!(ws_tokenizer_new(ptr::null(), 0, &mut handle, &mut error), 1);
            assert!(handle.is_null()); assert!(!error.is_null()); ws_tokenizer_error_free(error);
            assert_eq!(ws_tokenizer_new(b"{}".as_ptr(), 2, &mut handle, &mut error), 1);
            assert!(handle.is_null()); ws_tokenizer_error_free(error);
        }
    }
    #[test]
    fn native_utf8_and_special_token_contract() {
        let path = std::env::var("WINSIGHT_TEST_TOKENIZER").expect("Set pinned tokenizer path");
        let json = std::fs::read(path).unwrap();
        unsafe {
            let mut handle = ptr::null_mut(); let mut error = ptr::null_mut();
            assert_eq!(ws_tokenizer_new(json.as_ptr(), json.len(), &mut handle, &mut error), 0);
            let mut ids = ptr::null_mut(); let mut count = 0;
            assert_eq!(ws_tokenizer_encode(handle, [0xff].as_ptr(), 1, 1, &mut ids, &mut count, &mut error), 1);
            assert!(ids.is_null()); assert_eq!(count, 0); ws_tokenizer_error_free(error);
            assert_eq!(ws_tokenizer_encode(handle, b"".as_ptr(), 0, 1, &mut ids, &mut count, &mut error), 0);
            assert_eq!(slice::from_raw_parts(ids, count), [2, 1]); ws_tokenizer_ids_free(ids, count);
            let text = "<|image>\u{4e2d}\u{6587}<|image|><image|>";
            assert_eq!(ws_tokenizer_encode(handle, text.as_ptr(), text.len(), 1, &mut ids, &mut count, &mut error), 0);
            let tokens = slice::from_raw_parts(ids, count);
            assert_eq!(tokens[0], 2); assert_eq!(tokens[tokens.len()-1], 1);
            assert!(tokens.contains(&255999)); assert!(tokens.contains(&258880)); assert!(tokens.contains(&258882));
            ws_tokenizer_ids_free(ids, count); ws_tokenizer_free(handle);
        }
    }
    #[test]
    fn batch_encode_matches_single_encode() {
        let path = std::env::var("WINSIGHT_TEST_TOKENIZER").expect("Set pinned tokenizer path");
        let json = std::fs::read(path).unwrap();
        let samples = [
            "WinSight DirectML Ryzen AI XDNA2",
            "医疗数智化转型语义检索与证据链审计",
            "",
            "<|image>中文<|image|><image|>",
        ];
        unsafe {
            let mut handle = ptr::null_mut();
            let mut error = ptr::null_mut();
            assert_eq!(ws_tokenizer_new(json.as_ptr(), json.len(), &mut handle, &mut error), 0);

            let mut expected = Vec::new();
            for s in &samples {
                let mut ids = ptr::null_mut();
                let mut count = 0;
                assert_eq!(ws_tokenizer_encode(handle, s.as_ptr(), s.len(), 1, &mut ids, &mut count, &mut error), 0);
                expected.push(slice::from_raw_parts(ids, count).to_vec());
                ws_tokenizer_ids_free(ids, count);
            }

            let mut buf = Vec::new();
            let mut offsets = Vec::new();
            let mut lengths = Vec::new();
            for s in &samples {
                offsets.push(buf.len());
                lengths.push(s.len());
                buf.extend_from_slice(s.as_bytes());
            }

            let mut flat_ids = ptr::null_mut();
            let mut total_ids = 0;
            let mut counts_ptr = ptr::null_mut();
            assert_eq!(
                ws_tokenizer_encode_batch(
                    handle,
                    buf.as_ptr(),
                    offsets.as_ptr(),
                    lengths.as_ptr(),
                    samples.len(),
                    1,
                    &mut flat_ids,
                    &mut total_ids,
                    &mut counts_ptr,
                    &mut error
                ),
                0
            );
            let counts = slice::from_raw_parts(counts_ptr, samples.len());
            let flat = if total_ids == 0 { &[] } else { slice::from_raw_parts(flat_ids, total_ids) };
            let mut cursor = 0;
            for (i, exp) in expected.iter().enumerate() {
                assert_eq!(counts[i], exp.len());
                assert_eq!(&flat[cursor..cursor + counts[i]], exp.as_slice());
                cursor += counts[i];
            }
            assert_eq!(cursor, total_ids);
            ws_tokenizer_ids_free(flat_ids, total_ids);
            ws_tokenizer_counts_free(counts_ptr, samples.len());
            ws_tokenizer_free(handle);
        }
    }

    #[test]
    fn batch_encode_parallel_matches_single_encode() {
        let path = std::env::var("WINSIGHT_TEST_TOKENIZER").expect("Set pinned tokenizer path");
        let json = std::fs::read(path).unwrap();
        let base = [
            "WinSight DirectML Ryzen AI XDNA2",
            "医疗数智化转型语义检索与证据链审计",
            "",
            "<|image>中文<|image|><image|>",
        ];
        let samples: Vec<String> = (0..64)
            .map(|i| if i % 4 == 2 { String::new() } else { format!("{} #{i}", base[i % base.len()]) })
            .collect();
        unsafe {
            let mut handle = ptr::null_mut();
            let mut error = ptr::null_mut();
            assert_eq!(ws_tokenizer_new(json.as_ptr(), json.len(), &mut handle, &mut error), 0);

            let mut expected = Vec::with_capacity(samples.len());
            for s in &samples {
                let mut ids = ptr::null_mut();
                let mut count = 0;
                assert_eq!(ws_tokenizer_encode(handle, s.as_ptr(), s.len(), 1, &mut ids, &mut count, &mut error), 0);
                expected.push(slice::from_raw_parts(ids, count).to_vec());
                ws_tokenizer_ids_free(ids, count);
            }

            let mut buf = Vec::new();
            let mut offsets = Vec::with_capacity(samples.len());
            let mut lengths = Vec::with_capacity(samples.len());
            for s in &samples {
                offsets.push(buf.len());
                lengths.push(s.len());
                buf.extend_from_slice(s.as_bytes());
            }

            let mut flat_ids = ptr::null_mut();
            let mut total_ids = 0;
            let mut counts_ptr = ptr::null_mut();
            assert_eq!(
                ws_tokenizer_encode_batch(
                    handle,
                    buf.as_ptr(),
                    offsets.as_ptr(),
                    lengths.as_ptr(),
                    samples.len(),
                    1,
                    &mut flat_ids,
                    &mut total_ids,
                    &mut counts_ptr,
                    &mut error
                ),
                0
            );
            let counts = slice::from_raw_parts(counts_ptr, samples.len());
            let flat = if total_ids == 0 { &[] } else { slice::from_raw_parts(flat_ids, total_ids) };
            let mut cursor = 0;
            for (i, exp) in expected.iter().enumerate() {
                assert_eq!(counts[i], exp.len());
                assert_eq!(&flat[cursor..cursor + counts[i]], exp.as_slice());
                cursor += counts[i];
            }
            assert_eq!(cursor, total_ids);
            ws_tokenizer_ids_free(flat_ids, total_ids);
            ws_tokenizer_counts_free(counts_ptr, samples.len());
            ws_tokenizer_free(handle);
        }
    }

    #[test]
    fn panic_becomes_error() {
        let mut error = ptr::null_mut();
        assert_eq!(boundary(&mut error, || panic!("injected")), 2);
        unsafe { ws_tokenizer_error_free(error); }
    }
}
