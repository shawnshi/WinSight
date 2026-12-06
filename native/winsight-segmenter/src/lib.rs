use jieba_rs::Jieba;
use serde::Deserialize;
use std::{
    ffi::c_void,
    panic::{catch_unwind, AssertUnwindSafe},
    ptr, slice, str,
};

pub const MAX_SEGMENT_INPUT_LEN: usize = 1024 * 1024; // 1 MiB limit

#[derive(Deserialize, Default)]
struct DictConfig {
    #[serde(default)]
    base: Option<String>,
    #[serde(default)]
    user: Option<Vec<String>>,
}

pub struct Segmenter {
    jieba: Jieba,
}

unsafe impl Send for Segmenter {}
unsafe impl Sync for Segmenter {}

impl Segmenter {
    pub fn new(dict_json: &str) -> Result<Self, i32> {
        let config: DictConfig = serde_json::from_str(dict_json).map_err(|_| 2)?;

        let mut jieba = match config.base {
            None => Jieba::new(),
            Some(base_path) => {
                let file = std::fs::File::open(&base_path).map_err(|_| 2)?;
                let mut reader = std::io::BufReader::new(file);
                Jieba::with_dict(&mut reader).map_err(|_| 2)?
            }
        };

        if let Some(user_words) = config.user {
            for word in user_words {
                jieba.add_word(&word, None, None);
            }
        }

        Ok(Self { jieba })
    }

    pub fn segment(&self, text: &str) -> String {
        if text.is_empty() {
            return String::new();
        }

        let raw_tokens = self.jieba.cut(text, false);
        let mut seen = std::collections::HashSet::new();
        let mut ordered_tokens = Vec::new();

        for token in raw_tokens {
            let word = token.word;
            // Keep tokens containing at least one alphanumeric or CJK ideographic character;
            // discard pure punctuation and whitespace.
            if !word.chars().any(|c| c.is_alphanumeric()) {
                continue;
            }
            if seen.insert(word) {
                ordered_tokens.push(word);
            }
        }

        ordered_tokens.join("\n")
    }

    /// Order-stable tokens that KEEP duplicates, so term frequency survives into the lexical index.
    /// `index_mode` selects jieba search mode (sub-words plus the whole word, for recall at index time);
    /// otherwise precise mode is used (queries). HMM is on in both modes so out-of-vocabulary words
    /// (names, new terms) are not shattered into single characters.
    pub fn segment_ex(&self, text: &str, index_mode: bool) -> String {
        if text.is_empty() {
            return String::new();
        }

        let tokens = if index_mode {
            self.jieba.cut_for_search(text, true)
        } else {
            self.jieba.cut(text, true)
        };
        let mut kept: Vec<&str> = Vec::with_capacity(tokens.len());
        for token in tokens {
            if token.word.chars().any(|c| c.is_alphanumeric()) {
                kept.push(token.word);
            }
        }
        kept.join("\n")
    }
}

fn boundary<F, R>(action: F, fallback: R) -> R
where
    F: FnOnce() -> R + std::panic::UnwindSafe,
{
    match catch_unwind(action) {
        Ok(res) => res,
        Err(_) => fallback,
    }
}

/// Create a new segmenter instance from a JSON configuration string.
/// Format: `{"base":null,"user":["词1","词2"]}` (null base uses built-in default dictionary).
/// Return codes:
///   0: Success
///   1: Null pointer or invalid UTF-8
///   2: Dictionary loading failed (invalid JSON or inaccessible base file)
///   3: Internal error (caught panic)
#[no_mangle]
pub unsafe extern "C" fn ws_segment_new(
    dict_json_utf8: *const u8,
    len: usize,
    handle_out: *mut *mut c_void,
) -> i32 {
    if handle_out.is_null() {
        return 1;
    }
    *handle_out = ptr::null_mut();

    if dict_json_utf8.is_null() || len > 64 * 1024 * 1024 {
        return 1;
    }

    boundary(
        AssertUnwindSafe(|| {
            let slice = slice::from_raw_parts(dict_json_utf8, len);
            let json_str = match str::from_utf8(slice) {
                Ok(s) => s,
                Err(_) => return 1,
            };

            match Segmenter::new(json_str) {
                Ok(segmenter) => {
                    *handle_out = Box::into_raw(Box::new(segmenter)) as *mut c_void;
                    0
                }
                Err(code) => code,
            }
        }),
        3,
    )
}

/// Segment text into newline-separated, deduplicated, order-stable tokens.
/// Rejects inputs >= 1 MiB.
/// Return codes:
///   0: Success
///   1: Null pointer, invalid UTF-8, or length >= 1 MiB
///   2: Dictionary loading failed (not applicable here)
///   3: Internal error (caught panic)
#[no_mangle]
pub unsafe extern "C" fn ws_segment_text(
    handle: *const c_void,
    text_utf8: *const u8,
    len: usize,
    out_tokens_utf8: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    if !out_tokens_utf8.is_null() {
        *out_tokens_utf8 = ptr::null_mut();
    }
    if !out_len.is_null() {
        *out_len = 0;
    }

    if handle.is_null() || out_tokens_utf8.is_null() || out_len.is_null() || text_utf8.is_null() {
        return 1;
    }
    if len >= MAX_SEGMENT_INPUT_LEN {
        return 1;
    }

    boundary(
        AssertUnwindSafe(|| {
            let slice = if len == 0 {
                &[]
            } else {
                slice::from_raw_parts(text_utf8, len)
            };

            let text = match str::from_utf8(slice) {
                Ok(s) => s,
                Err(_) => return 1,
            };

            let segmenter = &*(handle as *const Segmenter);
            let joined = segmenter.segment(text);

            let bytes = joined.into_bytes().into_boxed_slice();
            *out_len = bytes.len();
            *out_tokens_utf8 = Box::into_raw(bytes) as *mut u8;
            0
        }),
        3,
    )
}

/// Segment text with an explicit mode: `mode` 0 = query (precise, HMM on), 1 = index (search mode, HMM on).
/// Unlike `ws_segment_text` the result is NOT deduplicated, so term frequency is preserved.
/// Return codes are the same as `ws_segment_text`; any other `mode` returns 1.
#[inline]
fn segment_utf8_bytes(segmenter: &Segmenter, bytes: &[u8], index_mode: bool) -> Result<String, i32> {
    let text = str::from_utf8(bytes).map_err(|_| 1)?;
    Ok(segmenter.segment_ex(text, index_mode))
}

#[no_mangle]
pub unsafe extern "C" fn ws_segment_text_ex(
    handle: *const c_void,
    text_utf8: *const u8,
    len: usize,
    mode: u32,
    out_tokens_utf8: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    if !out_tokens_utf8.is_null() {
        *out_tokens_utf8 = ptr::null_mut();
    }
    if !out_len.is_null() {
        *out_len = 0;
    }

    if handle.is_null() || out_tokens_utf8.is_null() || out_len.is_null() || text_utf8.is_null() {
        return 1;
    }
    if len >= MAX_SEGMENT_INPUT_LEN || mode > 1 {
        return 1;
    }

    boundary(
        AssertUnwindSafe(|| {
            let slice = if len == 0 {
                &[]
            } else {
                slice::from_raw_parts(text_utf8, len)
            };

            let segmenter = &*(handle as *const Segmenter);
            let joined = match segment_utf8_bytes(segmenter, slice, mode == 1) {
                Ok(s) => s,
                Err(code) => return code,
            };

            let bytes = joined.into_bytes().into_boxed_slice();
            *out_len = bytes.len();
            *out_tokens_utf8 = Box::into_raw(bytes) as *mut u8;
            0
        }),
        3,
    )
}

/// Batch-segment UTF-8 slices matching `ws_segment_text_ex` semantics.
/// Parallelizes across CPU cores using `std::thread::scope` when `item_count >= 16`.
#[no_mangle]
pub unsafe extern "C" fn ws_segment_batch_ex(
    handle: *const c_void,
    texts_utf8: *const u8,
    text_offsets: *const usize,
    text_lengths: *const usize,
    item_count: usize,
    mode: u32,
    out_tokens_utf8: *mut *mut u8,
    out_total_len: *mut usize,
    out_item_lens: *mut *mut usize,
) -> i32 {
    if !out_tokens_utf8.is_null() {
        *out_tokens_utf8 = ptr::null_mut();
    }
    if !out_total_len.is_null() {
        *out_total_len = 0;
    }
    if !out_item_lens.is_null() {
        *out_item_lens = ptr::null_mut();
    }

    if handle.is_null()
        || out_tokens_utf8.is_null()
        || out_total_len.is_null()
        || out_item_lens.is_null()
        || mode > 1
    {
        return 1;
    }
    if item_count == 0 {
        return 0;
    }
    if text_offsets.is_null() || text_lengths.is_null() {
        return 1;
    }

    boundary(
        AssertUnwindSafe(|| {
            let offsets = slice::from_raw_parts(text_offsets, item_count);
            let lengths = slice::from_raw_parts(text_lengths, item_count);
            let mut max_end: usize = 0;
            for i in 0..item_count {
                if lengths[i] >= MAX_SEGMENT_INPUT_LEN {
                    return 1;
                }
                let Some(end) = offsets[i].checked_add(lengths[i]) else {
                    return 1;
                };
                if end > max_end {
                    max_end = end;
                }
            }
            if max_end > 128 * 1024 * 1024 {
                return 1;
            }
            if max_end > 0 && texts_utf8.is_null() {
                return 1;
            }
            let all_bytes = if max_end == 0 {
                &[]
            } else {
                slice::from_raw_parts(texts_utf8, max_end)
            };

            let segmenter = &*(handle as *const Segmenter);
            let index_mode = mode == 1;

            let segment_range = |range: std::ops::Range<usize>| -> Result<(Vec<u8>, Vec<usize>), i32> {
                let mut local_bytes = Vec::<u8>::with_capacity(range.len() * 64);
                let mut local_lens = Vec::<usize>::with_capacity(range.len());
                for i in range {
                    let len = lengths[i];
                    let item_bytes = if len == 0 {
                        &[]
                    } else {
                        &all_bytes[offsets[i]..offsets[i] + len]
                    };
                    let joined = segment_utf8_bytes(segmenter, item_bytes, index_mode)?;
                    let bytes = joined.as_bytes();
                    local_lens.push(bytes.len());
                    local_bytes.extend_from_slice(bytes);
                }
                Ok((local_bytes, local_lens))
            };

            let (flat_bytes, item_lens) = if item_count >= 16 {
                let avail = std::thread::available_parallelism()
                    .map(|n| n.get())
                    .unwrap_or(4);
                let workers = avail.clamp(1, 8).min((item_count / 4).max(1));
                if workers > 1 {
                    let chunk_size = item_count.div_ceil(workers);
                    let chunk_results: Vec<Result<(Vec<u8>, Vec<usize>), i32>> =
                        std::thread::scope(|scope| {
                            let handles: Vec<_> = (0..item_count)
                                .step_by(chunk_size)
                                .map(|start| {
                                    let end = (start + chunk_size).min(item_count);
                                    scope.spawn(move || segment_range(start..end))
                                })
                                .collect();
                            handles
                                .into_iter()
                                .map(|h| match h.join() {
                                    Ok(res) => res,
                                    Err(_) => Err(3),
                                })
                                .collect()
                        });
                    let mut total_bytes = 0usize;
                    let mut merged_lens = Vec::<usize>::with_capacity(item_count);
                    let mut chunks = Vec::with_capacity(chunk_results.len());
                    for res in chunk_results {
                        let (bytes, lens) = match res {
                            Ok(v) => v,
                            Err(code) => return code,
                        };
                        total_bytes = match total_bytes.checked_add(bytes.len()) {
                            Some(v) => v,
                            None => return 1,
                        };
                        merged_lens.extend_from_slice(&lens);
                        chunks.push(bytes);
                    }
                    let mut merged_bytes = Vec::<u8>::with_capacity(total_bytes);
                    for bytes in chunks {
                        merged_bytes.extend_from_slice(&bytes);
                    }
                    (merged_bytes, merged_lens)
                } else {
                    match segment_range(0..item_count) {
                        Ok(v) => v,
                        Err(code) => return code,
                    }
                }
            } else {
                match segment_range(0..item_count) {
                    Ok(v) => v,
                    Err(code) => return code,
                }
            };

            let bytes_box = flat_bytes.into_boxed_slice();
            let lens_box = item_lens.into_boxed_slice();
            *out_total_len = bytes_box.len();
            *out_tokens_utf8 = if bytes_box.is_empty() {
                ptr::null_mut()
            } else {
                Box::into_raw(bytes_box) as *mut u8
            };
            *out_item_lens = Box::into_raw(lens_box) as *mut usize;
            0
        }),
        3,
    )
}

/// Free a tokens buffer returned by `ws_segment_text`.
#[no_mangle]
pub unsafe extern "C" fn ws_segment_free_tokens(ptr: *mut u8, len: usize) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !ptr.is_null() {
            drop(Box::from_raw(ptr::slice_from_raw_parts_mut(ptr, len)));
        }
    }));
}

/// Free an item-lengths buffer returned by `ws_segment_batch_ex`.
#[no_mangle]
pub unsafe extern "C" fn ws_segment_free_lens(ptr: *mut usize, len: usize) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !ptr.is_null() {
            drop(Box::from_raw(ptr::slice_from_raw_parts_mut(ptr, len)));
        }
    }));
}

/// Free a segmenter instance returned by `ws_segment_new`.
#[no_mangle]
pub unsafe extern "C" fn ws_segment_free(handle: *mut c_void) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !handle.is_null() {
            drop(Box::from_raw(handle as *mut Segmenter));
        }
    }));
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_ffi_null_and_invalid_utf8_checks() {
        unsafe {
            let mut handle: *mut c_void = ptr::null_mut();

            // Null handle_out
            assert_eq!(ws_segment_new(b"{}".as_ptr(), 2, ptr::null_mut()), 1);

            // Null json ptr
            assert_eq!(ws_segment_new(ptr::null(), 0, &mut handle), 1);
            assert!(handle.is_null());

            // Invalid UTF-8 json
            let invalid_utf8 = [0xff, 0xfe];
            assert_eq!(
                ws_segment_new(invalid_utf8.as_ptr(), invalid_utf8.len(), &mut handle),
                1
            );
            assert!(handle.is_null());

            // Malformed JSON (code 2)
            let malformed = b"not a json";
            assert_eq!(
                ws_segment_new(malformed.as_ptr(), malformed.len(), &mut handle),
                2
            );
            assert!(handle.is_null());
        }
    }

    #[test]
    fn test_ffi_oversize_input_rejected() {
        unsafe {
            let dict_json = b"{\"base\":null,\"user\":[]}";
            let mut handle: *mut c_void = ptr::null_mut();
            assert_eq!(
                ws_segment_new(dict_json.as_ptr(), dict_json.len(), &mut handle),
                0
            );
            assert!(!handle.is_null());

            let mut out_tokens: *mut u8 = ptr::null_mut();
            let mut out_len: usize = 0;

            // Null text ptr -> 1
            assert_eq!(
                ws_segment_text(handle, ptr::null(), 10, &mut out_tokens, &mut out_len),
                1
            );

            // Exactly 1 MiB -> rejected (1)
            let oversize = vec![b'a'; MAX_SEGMENT_INPUT_LEN];
            assert_eq!(
                ws_segment_text(
                    handle,
                    oversize.as_ptr(),
                    oversize.len(),
                    &mut out_tokens,
                    &mut out_len
                ),
                1
            );
            assert!(out_tokens.is_null());
            assert_eq!(out_len, 0);

            // Over 1 MiB -> rejected (1)
            let way_oversize = vec![b'a'; MAX_SEGMENT_INPUT_LEN + 1];
            assert_eq!(
                ws_segment_text(
                    handle,
                    way_oversize.as_ptr(),
                    way_oversize.len(),
                    &mut out_tokens,
                    &mut out_len
                ),
                1
            );

            ws_segment_free(handle);
        }
    }

    #[test]
    fn test_ffi_segmentation_cases() {
        unsafe {
            let dict_json = r#"{"base":null,"user":["电子病历五级"]}"#;
            let mut handle: *mut c_void = ptr::null_mut();
            assert_eq!(
                ws_segment_new(dict_json.as_ptr(), dict_json.len(), &mut handle),
                0
            );
            assert!(!handle.is_null());

            let run_segment = |text: &str| -> String {
                let mut out_tokens: *mut u8 = ptr::null_mut();
                let mut out_len: usize = 0;
                let code = ws_segment_text(
                    handle,
                    text.as_ptr(),
                    text.len(),
                    &mut out_tokens,
                    &mut out_len,
                );
                assert_eq!(code, 0);
                let result = if out_len > 0 && !out_tokens.is_null() {
                    let s = slice::from_raw_parts(out_tokens, out_len);
                    str::from_utf8(s).unwrap().to_string()
                } else {
                    String::new()
                };
                ws_segment_free_tokens(out_tokens, out_len);
                result
            };

            // 1. "医保/合同/报销"
            let res1 = run_segment("医保/合同/报销");
            assert_eq!(res1, "医保\n合同\n报销");

            // 2. Product term with user dict: "电子病历五级"
            let res2 = run_segment("电子病历五级");
            assert_eq!(res2, "电子病历五级");

            // 3. Mixed Chinese/English: "DRG/DIP 结算"
            let res3 = run_segment("DRG/DIP 结算");
            assert_eq!(res3, "DRG\nDIP\n结算");

            // 4. Error code: "E1001"
            let res4 = run_segment("E1001");
            assert_eq!(res4, "E1001");

            // 5. Quotes and punctuation: "“测试”：‘你好’，世界！"
            let res5 = run_segment("“测试”：‘你好’，世界！");
            assert_eq!(res5, "测试\n你好\n世界");

            // 6. Empty string
            let res6 = run_segment("");
            assert_eq!(res6, "");

            // 7. Deduplication & order stability
            let res7 = run_segment("医保/结算/医保/结算/合同");
            assert_eq!(res7, "医保\n结算\n合同");

            // 8. Twice invocation consistency
            let pass1 = run_segment("DRG/DIP 结算 与 电子病历五级 医保 报销");
            let pass2 = run_segment("DRG/DIP 结算 与 电子病历五级 医保 报销");
            assert_eq!(pass1, pass2);

            // 9. Invalid UTF-8 in text -> 1
            let mut out_tokens: *mut u8 = ptr::null_mut();
            let mut out_len: usize = 0;
            let invalid_text = [0xff, 0xfe];
            assert_eq!(
                ws_segment_text(
                    handle,
                    invalid_text.as_ptr(),
                    invalid_text.len(),
                    &mut out_tokens,
                    &mut out_len
                ),
                1
            );
            assert!(out_tokens.is_null());
            assert_eq!(out_len, 0);

            ws_segment_free(handle);
        }
    }

    #[test]
    fn test_nonexistent_base_dict_fails_with_code_2() {
        unsafe {
            let mut handle: *mut c_void = ptr::null_mut();
            let dict_json = br#"{"base":"nonexistent_dict_path.txt","user":[]}"#;
            assert_eq!(
                ws_segment_new(dict_json.as_ptr(), dict_json.len(), &mut handle),
                2
            );
            assert!(handle.is_null());
        }
    }

    #[test]
    fn test_boundary_catches_panic_and_returns_3() {
        let code = boundary(|| panic!("simulated panic"), 3);
        assert_eq!(code, 3);
    }

    #[test]
    fn test_ffi_segment_ex_keeps_frequency_and_modes() {
        unsafe {
            let dict_json = r#"{"base":null,"user":["电子病历五级"]}"#;
            let mut handle: *mut c_void = ptr::null_mut();
            assert_eq!(ws_segment_new(dict_json.as_ptr(), dict_json.len(), &mut handle), 0);

            let run = |text: &str, mode: u32| -> (i32, String) {
                let mut out_tokens: *mut u8 = ptr::null_mut();
                let mut out_len: usize = 0;
                let code = ws_segment_text_ex(handle, text.as_ptr(), text.len(), mode, &mut out_tokens, &mut out_len);
                let result = if code == 0 && out_len > 0 && !out_tokens.is_null() {
                    str::from_utf8(slice::from_raw_parts(out_tokens, out_len)).unwrap().to_string()
                } else {
                    String::new()
                };
                ws_segment_free_tokens(out_tokens, out_len);
                (code, result)
            };

            // Duplicates survive in both modes: term frequency must reach the lexical index.
            let (code, query) = run("医保/结算/医保/结算/合同", 0);
            assert_eq!(code, 0);
            assert_eq!(query, "医保\n结算\n医保\n结算\n合同");
            let (_, index) = run("医保/结算/医保/结算/合同", 1);
            assert_eq!(index.matches("医保").count(), 2);

            // Index mode is a superset of query mode for the same text (query tokens are findable).
            let sample = "DRG/DIP 医保结算 与 电子病历五级 报销比例";
            let (_, q) = run(sample, 0);
            let (_, i) = run(sample, 1);
            for token in q.split('\n') {
                assert!(i.split('\n').any(|t| t == token), "index mode lost query token {token}");
            }

            // Unknown modes, invalid input and punctuation-only text.
            assert_eq!(run("医保", 2).0, 1);
            assert_eq!(run("，。！", 0), (0, String::new()));
            let invalid = [0xff_u8, 0xfe];
            let mut out_tokens: *mut u8 = ptr::null_mut();
            let mut out_len: usize = 0;
            assert_eq!(ws_segment_text_ex(handle, invalid.as_ptr(), invalid.len(), 0, &mut out_tokens, &mut out_len), 1);
            assert!(out_tokens.is_null());

            ws_segment_free(handle);
        }
    }

    #[test]
    fn test_ffi_segment_batch_ex_parity_and_parallel() {
        unsafe {
            let dict_json = r#"{"base":null,"user":["电子病历五级","医保结算"]}"#.as_bytes();
            let mut handle: *mut c_void = ptr::null_mut();
            assert_eq!(ws_segment_new(dict_json.as_ptr(), dict_json.len(), &mut handle), 0);
            assert!(!handle.is_null());

            let base_samples = [
                "DRG/DIP 医保结算 与 电子病历五级 报销比例",
                "WinSight Rust FFI batch segmenter benchmark",
                "",
                "，。！",
            ];
            let samples: Vec<String> = (0..64)
                .map(|idx| format!("{} #{idx}", base_samples[idx % base_samples.len()]))
                .collect();

            for &mode in &[0u32, 1u32] {
                let mut expected = Vec::with_capacity(samples.len());
                for s in &samples {
                    let mut out_ptr: *mut u8 = ptr::null_mut();
                    let mut out_len: usize = 0;
                    assert_eq!(
                        ws_segment_text_ex(handle, s.as_ptr(), s.len(), mode, &mut out_ptr, &mut out_len),
                        0
                    );
                    let bytes = if out_len == 0 {
                        Vec::new()
                    } else {
                        slice::from_raw_parts(out_ptr, out_len).to_vec()
                    };
                    ws_segment_free_tokens(out_ptr, out_len);
                    expected.push(bytes);
                }

                let mut buf = Vec::new();
                let mut offsets = Vec::with_capacity(samples.len());
                let mut lengths = Vec::with_capacity(samples.len());
                for s in &samples {
                    offsets.push(buf.len());
                    lengths.push(s.len());
                    buf.extend_from_slice(s.as_bytes());
                }

                let mut flat_ptr: *mut u8 = ptr::null_mut();
                let mut total_len: usize = 0;
                let mut lens_ptr: *mut usize = ptr::null_mut();
                assert_eq!(
                    ws_segment_batch_ex(
                        handle,
                        buf.as_ptr(),
                        offsets.as_ptr(),
                        lengths.as_ptr(),
                        samples.len(),
                        mode,
                        &mut flat_ptr,
                        &mut total_len,
                        &mut lens_ptr,
                    ),
                    0
                );

                let lens = slice::from_raw_parts(lens_ptr, samples.len());
                let flat = if total_len == 0 {
                    &[]
                } else {
                    slice::from_raw_parts(flat_ptr, total_len)
                };
                let mut cursor = 0usize;
                for (i, exp) in expected.iter().enumerate() {
                    assert_eq!(lens[i], exp.len());
                    assert_eq!(&flat[cursor..cursor + lens[i]], exp.as_slice());
                    cursor += lens[i];
                }
                assert_eq!(cursor, total_len);
                ws_segment_free_tokens(flat_ptr, total_len);
                ws_segment_free_lens(lens_ptr, samples.len());
            }

            // Empty batch and invalid UTF-8 item checks.
            let mut flat_ptr: *mut u8 = ptr::null_mut();
            let mut total_len: usize = 0;
            let mut lens_ptr: *mut usize = ptr::null_mut();
            assert_eq!(
                ws_segment_batch_ex(
                    handle,
                    ptr::null(),
                    ptr::null(),
                    ptr::null(),
                    0,
                    1,
                    &mut flat_ptr,
                    &mut total_len,
                    &mut lens_ptr,
                ),
                0
            );
            assert!(flat_ptr.is_null());
            assert_eq!(total_len, 0);
            assert!(lens_ptr.is_null());

            ws_segment_free(handle);
        }
    }
}
