use bytes::Bytes;
use std::collections::{HashMap, VecDeque};

#[derive(Clone, Debug)]
pub struct CachedAudio {
    pub data: Bytes,
    pub content_type: String,
}

/// Acotado en cantidad y bytes (LRU simple) para que seek y powerbay_waveform lean en RAM sin redescargar.
pub struct AudioCache {
    max_items: usize,
    max_bytes: usize,
    total_bytes: usize,
    order: VecDeque<String>,
    items: HashMap<String, CachedAudio>,
}

impl AudioCache {
    pub fn new(max_items: usize, max_bytes: usize) -> Self {
        Self {
            max_items,
            max_bytes,
            total_bytes: 0,
            order: VecDeque::new(),
            items: HashMap::new(),
        }
    }

    pub fn get(&mut self, key: &str) -> Option<CachedAudio> {
        let entry = self.items.get(key)?.clone();
        self.touch(key);
        Some(entry)
    }

    pub fn insert(&mut self, key: String, audio: CachedAudio) {
        if audio.data.len() > self.max_bytes {
            return;
        }
        if let Some(old) = self.items.remove(&key) {
            self.total_bytes = self.total_bytes.saturating_sub(old.data.len());
            self.order.retain(|k| k != &key);
        }
        while self.items.len() >= self.max_items || self.total_bytes + audio.data.len() > self.max_bytes {
            let Some(oldest) = self.order.pop_front() else {
                break;
            };
            if let Some(removed) = self.items.remove(&oldest) {
                self.total_bytes = self.total_bytes.saturating_sub(removed.data.len());
            }
        }
        self.total_bytes += audio.data.len();
        self.order.push_back(key.clone());
        self.items.insert(key, audio);
    }

    fn touch(&mut self, key: &str) {
        self.order.retain(|k| k != key);
        self.order.push_back(key.to_string());
    }
}

/// Parsea `Range: bytes=start-end` contra `len`. None si la cabecera es inválida o insatisfactible.
pub fn parse_byte_range(header: &str, len: usize) -> Option<(usize, usize)> {
    if len == 0 {
        return None;
    }
    let spec = header.trim().strip_prefix("bytes=")?;
    let first = spec.split(',').next()?.trim();
    let (a, b) = first.split_once('-')?;
    if a.is_empty() {
        let suffix: usize = b.parse().ok()?;
        if suffix == 0 {
            return None;
        }
        let start = len.saturating_sub(suffix);
        return Some((start, len - 1));
    }
    let start: usize = a.parse().ok()?;
    if start >= len {
        return None;
    }
    let end = if b.is_empty() {
        len - 1
    } else {
        let e: usize = b.parse().ok()?;
        if e < start {
            return None;
        }
        e.min(len - 1)
    };
    Some((start, end))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn cache_evicts_oldest_when_full() {
        let mut c = AudioCache::new(2, 1024);
        c.insert("a".into(), CachedAudio { data: Bytes::from_static(b"111"), content_type: "audio/flac".into() });
        c.insert("b".into(), CachedAudio { data: Bytes::from_static(b"222"), content_type: "audio/flac".into() });
        assert!(c.get("a").is_some()); // "a" pasa a ser el más reciente
        c.insert("c".into(), CachedAudio { data: Bytes::from_static(b"333"), content_type: "audio/flac".into() });
        assert!(c.get("b").is_none());
        assert!(c.get("a").is_some());
        assert!(c.get("c").is_some());
    }

    #[test]
    fn parses_valid_and_invalid_ranges() {
        assert_eq!(parse_byte_range("bytes=0-99", 500), Some((0, 99)));
        assert_eq!(parse_byte_range("bytes=100-", 500), Some((100, 499)));
        assert_eq!(parse_byte_range("bytes=-50", 500), Some((450, 499)));
        assert_eq!(parse_byte_range("bytes=400-9999", 500), Some((400, 499)));
        assert_eq!(parse_byte_range("bytes=500-600", 500), None);
        assert_eq!(parse_byte_range("items=0-10", 500), None);
    }
}
