//! Char-boundary-safe helpers shared by truncation, task card and masking.

/// Token cost function (e.g. `&|s| estimator.estimate(s)`). Must be monotonic in prefix/suffix length.
pub type CostFn<'a> = &'a dyn Fn(&str) -> usize;

/// Longest prefix of `s` (on a char boundary) whose cost is `<= budget`.
pub fn prefix_within<'s>(s: &'s str, budget: usize, cost: CostFn) -> &'s str {
    let bounds: Vec<usize> = s.char_indices().map(|(i, _)| i).chain([s.len()]).collect();
    let (mut lo, mut hi) = (0usize, bounds.len() - 1);
    while lo < hi {
        let mid = (lo + hi).div_ceil(2);
        if cost(&s[..bounds[mid]]) <= budget {
            lo = mid;
        } else {
            hi = mid - 1;
        }
    }
    &s[..bounds[lo]]
}

/// Longest suffix of `s` (on a char boundary) whose cost is `<= budget`.
pub fn suffix_within<'s>(s: &'s str, budget: usize, cost: CostFn) -> &'s str {
    let bounds: Vec<usize> = s.char_indices().map(|(i, _)| i).chain([s.len()]).collect();
    // Candidate start indices, from longest suffix (index 0) to empty (index len).
    let (mut lo, mut hi) = (0usize, bounds.len() - 1);
    while lo < hi {
        let mid = (lo + hi) / 2;
        if cost(&s[bounds[mid]..]) <= budget {
            hi = mid;
        } else {
            lo = mid + 1;
        }
    }
    &s[bounds[lo]..]
}

/// First `max_chars` chars of `s`, with `…` appended when cut.
pub fn clip_chars(s: &str, max_chars: usize) -> String {
    match s.char_indices().nth(max_chars) {
        Some((i, _)) => format!("{}…", &s[..i]),
        None => s.to_string(),
    }
}

/// `s` flattened to a single line (newlines become spaces) and clipped to `max_chars`.
pub fn one_line(s: &str, max_chars: usize) -> String {
    let flat: String = s.split_whitespace().collect::<Vec<_>>().join(" ");
    clip_chars(&flat, max_chars)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn chars(s: &str) -> usize {
        s.chars().count()
    }

    #[test]
    fn prefix_and_suffix_respect_char_boundaries() {
        let s = "ab中文cd";
        assert_eq!(prefix_within(s, 3, &chars), "ab中");
        assert_eq!(suffix_within(s, 3, &chars), "文cd");
        assert_eq!(prefix_within(s, 0, &chars), "");
        assert_eq!(suffix_within(s, 100, &chars), s);
        assert_eq!(clip_chars("中文字符", 2), "中文…");
        assert_eq!(one_line("a\n  b", 10), "a b");
    }
}
