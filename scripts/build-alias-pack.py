#!/usr/bin/env python3
"""
Deterministic build-time compiler for WallArchivist/Assets/WorkshopAliasPack.json.gz.

Uses ONLY verified permissive-license upstream datasets (zero NC/SA/ODbL):
  1. DominikDoom/a1111-sd-webui-tagcomplete (tags/danbooru.csv)        — MIT License
  2. ffdkj/ffdkj-Danbooru_Tag-Chinese-English-Translation-Table        — MIT License
     (tag.sqlite: category 3 works + category 4 characters CN names)
  3. byzod/a1111-sd-webui-tagcomplete-CN (tags/Tags-zh-full-pack.csv)  — MIT License
  4. bangumi-data/bangumi-data (dist/data.json)                        — CC BY 4.0

Zero third-party pip dependencies (Python 3 standard library only).
"""

from __future__ import annotations

import argparse
import csv
import gzip
import io
import json
import os
import re
import sqlite3
import sys
import tempfile
import time
import unicodedata
import urllib.request
from pathlib import Path
from typing import Dict, Iterable, List, Optional, Sequence, Set, Tuple

PACK_SCHEMA_VERSION = 1

DEFAULT_SOURCES = {
    "danbooru_csv": "https://raw.githubusercontent.com/DominikDoom/a1111-sd-webui-tagcomplete/main/tags/danbooru.csv",
    "ffdkj_sqlite": "https://raw.githubusercontent.com/ffdkj/ffdkj-Danbooru_Tag-Chinese-English-Translation-Table/main/tag.sqlite",
    "byzod_cn_csv": "https://raw.githubusercontent.com/byzod/a1111-sd-webui-tagcomplete-CN/main/tags/Tags-zh-full-pack.csv",
    "bangumi_data": "https://raw.githubusercontent.com/bangumi-data/bangumi-data/master/dist/data.json",
}

# Danbooru generic/meta copyright or character tags that are NOT real works/characters for search expansion.
EXCLUDED_SLUGS: Set[str] = {
    "original",
    "crossover",
    "parody",
    "cosplay",
    "artist_name",
    "character_name",
    "copyright_name",
    "unnamed_character",
    "original_character",
    "oc",
    "none",
    "unknown",
    "virtual_youtuber",
    "hololive",
    "nijisanji",
    "vocaloid",
    "utau",
    "synthv",
    "cevio",
    "indie_virtual_youtuber",
    "kantai_collection_(cosplay)",
}

# Tokens that should never appear as standalone aliases.
NOISY_ALIAS_SUBSTRINGS: Tuple[str, ...] = (
    "cosplay",
    "parody",
    "r18",
    "r-18",
    "nsfw", "4k", "8k", "porn", "色情",
    "hentai",
    "eroge",
    "doujin",
    "wallpaper",
    "dynamic wallpaper",
    "动态壁纸",
    "壁纸",
    "同人",
    "cos",
    "待补充",
    "未知",
    "已删除",
    "转向错误",
    "角色名",
    "作品名",
)

# Short 2-char Latin/alphanumeric iconic character names that SHOULD be kept.
WHITELISTED_SHORT_ALIASES: Set[str] = {
    "2b", "9s", "a2", "cc", "c2", "k2", "m4", "bb", "ki", "em", "ys",
    "ba", "gi", "ff", "re", "dq", "sa", "op", "eva", "hsr", "zzz", "fgo", "nikke",
    "fn", "p5",
}

# Common suffixes in Danbooru character tags that are costume/variant qualifiers rather than work IDs.
NON_WORK_PAREN_QUALIFIERS: Set[str] = {
    "cosplay",
    "young",
    "adult",
    "child",
    "alter",
    "lily",
    "bride",
    "summer",
    "swimsuit",
    "casual",
    "dress",
    "school_uniform",
    "maid",
    "bunny",
    "santa",
    "halloween",
    "christmas",
    "new_year",
    "wedding",
    "formal",
    "race_queen",
    "idol",
    "magical_girl",
    "female",
    "male",
    "girl",
    "boy",
    "1st_costume",
    "2nd_costume",
    "3rd_costume",
    "4th_costume",
    "default",
    "original",
    "classic",
    "ver",
    "version",
    "skin",
    "outfit",
    "costume",
    "form",
    "mode",
    "phase",
    "stage",
    "ascension",
    "style",
    "series",
    "game",
    "anime",
    "manga",
    "novel",
    "movie",
    "ova",
    "character",
    "avatar",
    "player",
    "protagonist",
    "hero",
    "heroine",
    "mc",
    "cat",
    "dog",
    "fox",
    "wolf",
    "dragon",
    "angel",
    "demon",
    "witch",
    "knight",
    "princess",
    "queen",
    "king",
}

RE_CJK = re.compile(r"[\u3400-\u9fff\u3040-\u30ff\uac00-\ud7af]")
RE_HAN = re.compile(r"[\u3400-\u9fff]")
RE_KANA = re.compile(r"[\u3040-\u30ff]")
RE_LATIN = re.compile(r"[A-Za-z]")
RE_SEPARATORS = re.compile(r"[^\w]+", re.UNICODE)
RE_TRAILING_PAREN = re.compile(r"^(.+?)_\(([^()]+)\)$")
RE_DISPLAY_PAREN = re.compile(r"\s*[（(][^()（）]{1,48}[)）]\s*$")
# Split translation lists on Chinese delimiters, pipes, tabs, commas, or spaced slashes/semicolons,
# while preserving franchise titles like "Fate/Grand Order" and "Steins;Gate".
RE_CN_SPLIT = re.compile(r"(?:[／、,，；|\t]+|\s+/\s+|\s+;\s+|(?<=[\u3400-\u9fff])/(?=[\u3400-\u9fff]))")


def normalize_key(text: str) -> str:
    if not text:
        return ""
    norm = unicodedata.normalize("NFKC", text).lower()
    norm = norm.replace("_", " ")
    norm = RE_SEPARATORS.sub(" ", norm)
    return " ".join(norm.split())


def slug_to_display(slug: str) -> str:
    """Convert a Danbooru snake_case slug into a clean human-readable Latin title."""
    s = slug.strip()
    m = RE_TRAILING_PAREN.match(s)
    if m:
        s = m.group(1)
    s = s.replace("\\(", "(").replace("\\)", ")")
    s = s.replace("_", " ").strip()
    if not s:
        return ""
    # Preserve mixed-case acronyms or capitalize words nicely.
    words = s.split()
    out = []
    minor = {"of", "the", "and", "in", "on", "to", "no", "wa", "ga", "ni", "de", "wo", "a", "an", "for", "at", "by"}
    for idx, w in enumerate(words):
        if w.lower() in minor and idx > 0:
            out.append(w.lower())
        elif len(w) <= 3 and w.isalnum() and any(ch.isdigit() for ch in w):
            out.append(w.upper())
        elif w.islower():
            out.append(w.capitalize())
        else:
            out.append(w)
    return " ".join(out)


def clean_alias_text(raw: str) -> Optional[str]:
    if not raw:
        return None
    text = unicodedata.normalize("NFKC", raw).strip()
    if not text or len(text) > 72:
        return None
    if text.startswith("/") or text.startswith(":") or text.startswith("("):
        return None
    # Strip trailing parenthetical disambiguator like "芙莉莲(葬送的芙莉莲)" -> "芙莉莲"
    stripped = RE_DISPLAY_PAREN.sub("", text).strip()
    if stripped and len(stripped) >= 2:
        text = stripped
    # Replace underscores for Danbooru aliases
    if "_" in text and not RE_CJK.search(text):
        text = slug_to_display(text)
    else:
        text = " ".join(text.split())
    if not text:
        return None
    low = text.lower()
    for bad in NOISY_ALIAS_SUBSTRINGS:
        if bad in low:
            return None
    key = normalize_key(text)
    if not key:
        return None
    if not RE_CJK.search(text):
        if len(key) < 3 and key not in WHITELISTED_SHORT_ALIASES:
            return None
        if key.isdigit():
            return None
    else:
        if len(key) < 2:
            return None
    return text


def split_cn_translations(raw_cn: str) -> List[str]:
    if not raw_cn:
        return []
    results: List[str] = []
    for part in RE_CN_SPLIT.split(raw_cn):
        cleaned = clean_alias_text(part)
        if cleaned:
            results.append(cleaned)
    return results


def dedupe_aliases(primary: str, candidates: Iterable[str], limit: int = 8) -> List[str]:
    seen_keys: Set[str] = set()
    p_key = normalize_key(primary)
    if p_key:
        seen_keys.add(p_key)

    # Order aliases to ensure cross-script diversity: CN -> Latin -> Kana -> other
    han_list: List[str] = []
    latin_list: List[str] = []
    kana_list: List[str] = []
    other_list: List[str] = []

    for cand in candidates:
        cleaned = clean_alias_text(cand)
        if not cleaned:
            continue
        k = normalize_key(cleaned)
        if not k or k in seen_keys:
            continue
        seen_keys.add(k)
        if RE_KANA.search(cleaned):
            kana_list.append(cleaned)
        elif RE_HAN.search(cleaned):
            han_list.append(cleaned)
        elif RE_LATIN.search(cleaned):
            latin_list.append(cleaned)
        else:
            other_list.append(cleaned)

    # Round-robin across script buckets so every entry retains multilingual coverage within `limit`.
    merged: List[str] = []
    buckets = [han_list, latin_list, kana_list, other_list]
    while len(merged) < limit and any(buckets):
        for b in buckets:
            if b and len(merged) < limit:
                merged.append(b.pop(0))
    return merged


def fetch_bytes(url: str, retries: int = 4, timeout: int = 30) -> bytes:
    last_err: Optional[Exception] = None
    for attempt in range(retries):
        try:
            req = urllib.request.Request(
                url,
                headers={"User-Agent": "WallArchivist-AliasPackBuilder/1.3 (+https://github.com/cloverprof/WallArchivist)"},
            )
            with urllib.request.urlopen(req, timeout=timeout) as resp:
                return resp.read()
        except Exception as exc:
            last_err = exc
            time.sleep(0.8 * (attempt + 1))
    raise RuntimeError(f"Failed to download {url}: {last_err}")


def load_danbooru_csv(raw_bytes: bytes) -> Tuple[Dict[str, Tuple[int, List[str]]], Dict[str, Tuple[int, List[str]]]]:
    """Parse DominikDoom danbooru.csv into (works_by_slug, chars_by_slug)."""
    works: Dict[str, Tuple[int, List[str]]] = {}
    chars: Dict[str, Tuple[int, List[str]]] = {}
    text = raw_bytes.decode("utf-8-sig", errors="replace")
    reader = csv.reader(io.StringIO(text))
    for row in reader:
        if len(row) < 3:
            continue
        slug = row[0].strip().lower()
        if not slug or slug in EXCLUDED_SLUGS:
            continue
        try:
            cat = int(row[1])
            count = int(row[2])
        except ValueError:
            continue
        if cat not in (3, 4) or count < 100:
            continue
        aliases_raw = row[3] if len(row) >= 4 else ""
        aliases = [a.strip() for a in aliases_raw.split(",") if a.strip()] if aliases_raw else []
        if cat == 3:
            works[slug] = (count, aliases)
        else:
            chars[slug] = (count, aliases)
    return works, chars


def load_byzod_cn_csv(raw_bytes: bytes) -> Dict[str, List[str]]:
    """Parse byzod Tags-zh-full-pack.csv (MIT) into slug -> [cn_names]."""
    cn_map: Dict[str, List[str]] = {}
    text = raw_bytes.decode("utf-8-sig", errors="replace")
    reader = csv.reader(io.StringIO(text))
    for row in reader:
        if len(row) < 2:
            continue
        slug = row[0].strip().lower()
        cn_val = row[1].strip()
        if not slug or not cn_val:
            continue
        parts = split_cn_translations(cn_val)
        if parts:
            cn_map.setdefault(slug, []).extend(parts)
    return cn_map


def load_ffdkj_sqlite(raw_bytes: bytes, min_post_count: int = 100) -> Tuple[Dict[str, Tuple[int, List[str]]], Dict[str, Tuple[int, List[str]]]]:
    """Parse ffdkj tag.sqlite (MIT) into category 3 works & category 4 characters with CN translations."""
    works_cn: Dict[str, Tuple[int, List[str]]] = {}
    chars_cn: Dict[str, Tuple[int, List[str]]] = {}
    with tempfile.NamedTemporaryFile(prefix="ffdkj_", suffix=".sqlite", delete=False) as tmp:
        tmp.write(raw_bytes)
        tmp_path = tmp.name
    try:
        conn = sqlite3.connect(tmp_path)
        try:
            cur = conn.cursor()
            cur.execute("SELECT name FROM sqlite_master WHERE type='table'")
            tables = [r[0] for r in cur.fetchall()]
            target_table = None
            for t in tables:
                cur.execute(f"PRAGMA table_info({t})")
                cols = {r[1].lower() for r in cur.fetchall()}
                if {"name", "category", "cn_name", "post_count"}.issubset(cols):
                    target_table = t
                    break
            if not target_table:
                return works_cn, chars_cn
            cur.execute(
                f"SELECT name, category, cn_name, post_count FROM {target_table} "
                f"WHERE category IN (3, 4) AND post_count >= ?",
                (min_post_count,),
            )
            for name, cat, cn_name, post_count in cur.fetchall():
                if not name:
                    continue
                slug = str(name).strip().lower()
                if not slug or slug in EXCLUDED_SLUGS:
                    continue
                cnt = int(post_count or 0)
                cn_terms = split_cn_translations(str(cn_name or ""))
                if cat == 3:
                    works_cn[slug] = (cnt, cn_terms)
                elif cat == 4:
                    chars_cn[slug] = (cnt, cn_terms)
        finally:
            conn.close()
    finally:
        try:
            os.remove(tmp_path)
        except OSError:
            pass
    return works_cn, chars_cn


def load_bangumi_data(raw_bytes: bytes) -> List[Dict[str, object]]:
    """Parse bangumi-data dist/data.json (CC BY 4.0) into normalized anime work records."""
    doc = json.loads(raw_bytes.decode("utf-8-sig"))
    items = doc.get("items") if isinstance(doc, dict) else []
    records: List[Dict[str, object]] = []
    if not isinstance(items, list):
        return records
    for item in items:
        if not isinstance(item, dict):
            continue
        native = str(item.get("title") or "").strip()
        trans = item.get("titleTranslate") or {}
        if not isinstance(trans, dict):
            trans = {}
        zh_hans = [str(x).strip() for x in (trans.get("zh-Hans") or []) if x]
        zh_hant = [str(x).strip() for x in (trans.get("zh-Hant") or []) if x]
        en_list = [str(x).strip() for x in (trans.get("en") or []) if x]
        if not native and not zh_hans and not en_list:
            continue
        # Only keep works that actually provide multilingual crosswalk value (>= 2 distinct names)
        all_names = [n for n in (zh_hans + en_list + ([native] if native else []) + zh_hant) if n]
        distinct_keys = {normalize_key(n) for n in all_names if normalize_key(n)}
        if len(distinct_keys) < 2:
            continue
        records.append({
            "native": native,
            "zh_hans": zh_hans,
            "zh_hant": zh_hant,
            "en": en_list,
            "sites_count": len(item.get("sites") or []),
        })
    return records


def build_pack(
    danbooru_works: Dict[str, Tuple[int, List[str]]],
    danbooru_chars: Dict[str, Tuple[int, List[str]]],
    ffdkj_works: Dict[str, Tuple[int, List[str]]],
    ffdkj_chars: Dict[str, Tuple[int, List[str]]],
    byzod_cn: Dict[str, List[str]],
    bangumi_items: Sequence[Dict[str, object]],
    max_works: int = 1800,
    max_chars: int = 6500,
    min_work_posts: int = 300,
    min_char_posts: int = 250,
    max_aliases_per_entry: int = 7,
) -> Dict[str, object]:
    """Compile normalized, deduplicated, compact pack structure."""
    # 1. Merge Danbooru + ffdkj works (category 3)
    work_records: Dict[str, Dict[str, object]] = {}
    all_work_slugs = set(danbooru_works.keys()) | set(ffdkj_works.keys())
    for slug in all_work_slugs:
        if slug in EXCLUDED_SLUGS or slug.endswith("_(series)") and slug[:-9] in all_work_slugs:
            continue
        d_cnt, d_aliases = danbooru_works.get(slug, (0, []))
        f_cnt, f_cn = ffdkj_works.get(slug, (0, []))
        post_count = max(d_cnt, f_cnt)
        if post_count < min_work_posts:
            continue
        cn_terms = list(f_cn) + list(byzod_cn.get(slug, []))
        en_display = slug_to_display(slug)
        primary = cn_terms[0] if cn_terms else en_display
        if not primary:
            continue
        raw_aliases: List[str] = []
        if cn_terms:
            raw_aliases.extend(cn_terms)
        if en_display:
            raw_aliases.append(en_display)
        raw_aliases.extend(d_aliases)
        aliases = dedupe_aliases(primary, raw_aliases, limit=max_aliases_per_entry)
        work_records[slug] = {
            "id": slug,
            "n": primary,
            "a": aliases,
            "p": post_count,
        }

    # Build lookup from normalized work title -> slug for enriching with bangumi-data (CC BY 4.0)
    work_key_to_slug: Dict[str, str] = {}
    for slug, wrec in work_records.items():
        for cand in [wrec["n"]] + list(wrec["a"]):
            k = normalize_key(str(cand))
            if k and k not in work_key_to_slug:
                work_key_to_slug[k] = slug

    # 2. Enrich existing works with bangumi-data JP/zh-Hans/zh-Hant/EN titles, and add popular anime works
    bgm_added = 0
    # Sort bangumi items by number of streaming/info sites (good popularity proxy) then title for determinism
    sorted_bgm = sorted(
        bangumi_items,
        key=lambda x: (-int(x.get("sites_count", 0)), str(x.get("native", ""))),
    )
    for item in sorted_bgm:
        native = str(item.get("native") or "")
        zh_hans = list(item.get("zh_hans") or [])
        zh_hant = list(item.get("zh_hant") or [])
        en_list = list(item.get("en") or [])
        sites_count = int(item.get("sites_count", 0))

        matched_slug = None
        for probe in en_list + zh_hans + ([native] if native else []):
            k = normalize_key(probe)
            if k in work_key_to_slug:
                matched_slug = work_key_to_slug[k]
                break

        if matched_slug is not None:
            wrec = work_records[matched_slug]
            # Prefer zh-Hans as primary display name if existing primary is Latin-only
            if zh_hans and not RE_HAN.search(str(wrec["n"])):
                old_primary = str(wrec["n"])
                new_primary = clean_alias_text(zh_hans[0]) or old_primary
                wrec["n"] = new_primary
                extra = [old_primary] + list(wrec["a"]) + zh_hans[1:] + en_list + ([native] if native else []) + zh_hant
            else:
                extra = list(wrec["a"]) + zh_hans + en_list + ([native] if native else []) + zh_hant
            wrec["a"] = dedupe_aliases(str(wrec["n"]), extra, limit=max_aliases_per_entry)
            for cand in [wrec["n"]] + list(wrec["a"]):
                k = normalize_key(str(cand))
                if k and k not in work_key_to_slug:
                    work_key_to_slug[k] = matched_slug
        elif sites_count >= 5 and bgm_added < 500 and zh_hans and (en_list or native):
            primary = clean_alias_text(zh_hans[0])
            if not primary:
                continue
            slug_base = normalize_key(en_list[0] if en_list else primary).replace(" ", "_")[:48]
            if not slug_base:
                continue
            slug = f"bgm_{slug_base}"
            if slug in work_records:
                continue
            extra = zh_hans[1:] + en_list + ([native] if native else []) + zh_hant
            aliases = dedupe_aliases(primary, extra, limit=max_aliases_per_entry)
            if not aliases:
                continue
            # Modest popularity weight below blockbuster Danbooru works
            work_records[slug] = {
                "id": slug,
                "n": primary,
                "a": aliases,
                "p": 500 + sites_count * 120,
            }
            for cand in [primary] + aliases:
                k = normalize_key(cand)
                if k and k not in work_key_to_slug:
                    work_key_to_slug[k] = slug
            bgm_added += 1

    # Select top `max_works` deterministically by popularity (tie-break by slug)
    # Prefer works that actually have >= 1 alias (multilingual crosswalk value)
    ranked_works = sorted(
        (w for w in work_records.values() if w["a"]),
        key=lambda w: (-int(w["p"]), str(w["id"])),
    )[:max_works]
    kept_work_ids: Set[str] = {str(w["id"]) for w in ranked_works}

    # Build normalized work-slug resolver for character_(work) linking
    work_slug_aliases: Dict[str, str] = {}
    for w in ranked_works:
        wid = str(w["id"])
        work_slug_aliases[wid] = wid
        if wid.endswith("_(series)"):
            work_slug_aliases.setdefault(wid[:-9], wid)
        # Also map normalized aliases (e.g., "genshin_impact" or "fate_grand_order")
        for cand in [w["n"]] + list(w["a"]):
            k = normalize_key(str(cand)).replace(" ", "_")
            if k:
                work_slug_aliases.setdefault(k, wid)

    # 3. Merge Danbooru + ffdkj characters (category 4)
    char_candidates: List[Dict[str, object]] = []
    all_char_slugs = set(danbooru_chars.keys()) | set(ffdkj_chars.keys())
    for slug in all_char_slugs:
        if slug in EXCLUDED_SLUGS:
            continue
        d_cnt, d_aliases = danbooru_chars.get(slug, (0, []))
        f_cnt, f_cn = ffdkj_chars.get(slug, (0, []))
        post_count = max(d_cnt, f_cnt)
        if post_count < min_char_posts:
            continue

        # Parse character_(work) edge
        work_id = ""
        m = RE_TRAILING_PAREN.match(slug)
        if m:
            qual = m.group(2).strip().lower()
            if qual in NON_WORK_PAREN_QUALIFIERS:
                # Skip alternate costume variants if base character exists
                base_slug = m.group(1)
                if base_slug in all_char_slugs:
                    continue
            else:
                if qual in kept_work_ids:
                    work_id = qual
                elif qual in work_slug_aliases:
                    work_id = work_slug_aliases[qual]
                else:
                    norm_q = normalize_key(qual).replace(" ", "_")
                    if norm_q in work_slug_aliases:
                        work_id = work_slug_aliases[norm_q]

        cn_terms = list(f_cn) + list(byzod_cn.get(slug, []))
        en_display = slug_to_display(slug)
        primary = cn_terms[0] if cn_terms else en_display
        if not primary:
            continue

        raw_aliases: List[str] = []
        if cn_terms:
            raw_aliases.extend(cn_terms)
        if en_display:
            raw_aliases.append(en_display)
        raw_aliases.extend(d_aliases)
        aliases = dedupe_aliases(primary, raw_aliases, limit=max_aliases_per_entry)
        if not aliases:
            continue

        entry: Dict[str, object] = {
            "n": primary,
            "a": aliases,
            "p": post_count,
        }
        if work_id:
            entry["w"] = work_id
        char_candidates.append(entry)

    # Deduplicate characters that collapse to the same (work, normalized primary) keeping highest post_count
    char_candidates.sort(key=lambda c: (-int(c["p"]), str(c.get("w", "")), str(c["n"])))
    deduped_chars: List[Dict[str, object]] = []
    seen_char_pairs: Set[Tuple[str, str]] = set()
    for c in char_candidates:
        pair = (str(c.get("w", "")), normalize_key(str(c["n"])))
        if not pair[1] or pair in seen_char_pairs:
            continue
        seen_char_pairs.add(pair)
        deduped_chars.append(c)
        if len(deduped_chars) >= max_chars:
            break

    return {
        "v": PACK_SCHEMA_VERSION,
        "w": ranked_works,
        "c": deduped_chars,
    }


# Preserve source IDs and popularity. Prefer familiar search spellings to long subtitles.
WORK_ALIASES = {
    "genshin_impact": ["Genshin Impact", "Genshin", "げんしん", "GI", "Yuanshen", "YS"],
    "touhou": ["Touhou Project", "東方Project", "とうほう"],
    "blue_archive": ["Blue Archive", "ブルーアーカイブ", "BA", "ブルアカ"],
    "honkai:_star_rail": ["Honkai: Star Rail", "崩壊：スターレイル", "崩铁", "星铁", "星穹铁道", "HSR", "Star Rail"],
    "zenless_zone_zero": ["Zenless Zone Zero", "ゼンレスゾーンゼロ", "ZZZ", "ゼンゼロ"],
    "wuthering_waves": ["Wuthering Waves", "鳴潮", "めいちょう", "WuWa", "Mingchao"],
    "arknights": ["Arknights", "アークナイツ"],
    "azur_lane": ["Azur Lane", "アズールレーン"],
    "bocchi_the_rock!": ["Bocchi the Rock", "ぼっち・ざ・ろっく", "Bocchi", "ぼざろ"],
    "sousou_no_frieren": ["Frieren", "フリーレン", "芙莉莲", "葬送のフリーレン", "Sousou no Frieren", "FLL"],
    "fate/grand_order": ["FGO", "命运冠位指定", "フェイト・グランドオーダー"],
    "re:zero_kara_hajimeru_isekai_seikatsu": ["Re:Zero", "リゼロ", "从零开始的异世界生活"],
    "cyberpunk_(series)": ["Cyberpunk 2077", "赛博朋克2077", "赛博朋克", "サイバーパンク", "边缘行者", "Edgerunners"],
    "cyberpunk:_edgerunners": ["Edgerunners", "边缘行者", "サイバーパンク エッジランナーズ"],
    "k-on!": ["K-On!", "けいおん!"],
    "final_fantasy": ["Final Fantasy", "ファイナルファンタジー", "FF"],
    "resident_evil": ["Resident Evil", "バイオハザード", "RE"],
    "dragon_quest": ["Dragon Quest", "ドラゴンクエスト", "DQ"],
    "one_piece": ["One Piece", "ワンピース", "OP"],
    "sword_art_online": ["Sword Art Online", "ソードアート・オンライン", "SAO", "SA"],
    "goddess_of_victory:_nikke": ["NIKKE", "胜利女神", "妮姬", "勝利の女神", "Goddess of Victory: Nikke"],
    "oshi_no_ko": ["Oshi no Ko", "推しの子", "我推的孩子"],
    "make_heroine_ga_oo_sugiru!": ["败犬女主", "Makeine", "負けヒロインが多すぎる!", "败犬女主太多了!", "Make Heroine ga Oo Sugiru!"],
    "reverse:1999": ["重返未来1999", "重返未来", "Reverse: 1999", "リバース:1999"],
    "persona_5": ["Persona 5", "P5", "P5R", "ペルソナ5", "女神异闻录5"],
    "apex_legends": ["Apex Legends", "Apex", "Apex英雄", "エーペックスレジェンズ"],
}

# High-frequency modern works absent from the older upstream snapshot.
CURATED_EXTRA_WORKS: Tuple[Dict[str, object], ...] = (
    {
        "id": "black_myth:_wukong",
        "n": "黑神话:悟空",
        "a": ["黑神话", "Black Myth: Wukong", "Wukong", "黒神話:悟空", "黑悟空"],
        "p": 12000,
    },
)

# Key by the original name and verify the Latin alias before linking a homonym.
CHAR_ALIASES = {
    "初音未来": (None, ["Hatsune Miku", "初音ミク", "初音", "Miku", "ミク", "Chuyin Weilai"]),
    "镜音铃": (None, ["Kagamine Rin", "鏡音リン"]),
    "镜音连": (None, ["Kagamine Len", "鏡音レン"]),
    "博丽灵梦": ("touhou", ["Hakurei Reimu", "博麗霊夢", "灵梦", "Reimu", "はくれいれいむ"]),
    "雾雨魔理沙": ("touhou", ["Kirisame Marisa", "霧雨魔理沙", "魔理沙", "Marisa", "きりさめまりさ"]),
    "琪露诺": ("touhou", ["Cirno", "チルノ"]),
    "十六夜咲夜": ("touhou", ["Izayoi Sakuya", "咲夜", "Sakuya", "いざよいさくや"]),
    "芙兰朵露·斯卡蕾特": ("touhou", ["Flandre Scarlet", "フランドール・スカーレット", "Flandre"]),
    "蕾米莉亚·斯卡蕾特": ("touhou", ["Remilia Scarlet", "レミリア・スカーレット", "Remilia"]),
    "雷电将军": ("genshin_impact", ["Raiden Shogun", "雷電将軍", "雷电影", "Raiden Ei", "らいでんしょうぐん"]),
    "芙宁娜": ("genshin_impact", ["Furina", "フリーナ", "芙芙", "FN"]),
    "派蒙": ("genshin_impact", ["Paimon", "パイモン"]),
    "纳西妲": ("genshin_impact", ["Nahida", "ナヒーダ"]),
    "守岸人": ("wuthering_waves", ["Shorekeeper", "ショアキーパー"]),
    "芙莉莲": ("sousou_no_frieren", ["Frieren", "フリーレン", "芙莉蓮", "Fulilian"]),
    "菲伦": ("sousou_no_frieren", ["Fern", "フェルン", "菲倫"]),
    "后藤一里": ("bocchi_the_rock!", ["Gotoh Hitori", "後藤ひとり", "波奇", "ぼっち"]),
    "山田凉": ("bocchi_the_rock!", ["Yamada Ryo", "山田リョウ"]),
    "喜多郁代": ("bocchi_the_rock!", ["Kita Ikuyo", "きたいくよ"]),
    "伊地知虹夏": ("bocchi_the_rock!", ["Ijichi Nijika", "いじちにじか"]),
    "雷姆": ("re:zero_kara_hajimeru_isekai_seikatsu", ["Rem", "レム", "蕾姆"]),
    "阿尔托莉雅·潘德拉贡": ("fate/grand_order", ["Artoria Pendragon", "Saber", "阿尔托莉雅", "セイバー", "アルトリア・ペンドラゴン"]),
    "流萤": ("honkai:_star_rail", ["Firefly", "ホタル"]),
    "卡芙卡": ("honkai:_star_rail", ["Kafka", "カフカ"]),
}


def enrich_pack(pack, rules):
    """Apply the same deterministic overlay to a cached v1 snapshot or a fresh build."""
    if pack["v"] != PACK_SCHEMA_VERSION:
        raise ValueError("Expected v1 alias pack")
    works = {w["id"]: w for w in pack["w"]}
    for extra in CURATED_EXTRA_WORKS:
        wid = str(extra["id"])
        if wid not in works:
            entry = {
                "id": wid,
                "n": str(extra["n"]),
                "a": dedupe_aliases(str(extra["n"]), list(extra["a"])),
                "p": int(extra["p"]),
            }
            pack["w"].append(entry)
            works[wid] = entry
        else:
            w = works[wid]
            w["n"] = str(extra["n"])
            w["a"] = dedupe_aliases(w["n"], [*extra["a"], *w["a"]])
    for work_id, aliases in WORK_ALIASES.items():
        if work_id not in works:
            continue
        work = works[work_id]
        if work_id == "bocchi_the_rock!":
            work["n"] = "孤独摇滚"
        elif work_id == "cyberpunk_(series)":
            work["n"] = "赛博朋克"
        elif work_id == "oshi_no_ko":
            work["n"] = "我推的孩子"
        elif work_id == "apex_legends":
            work["n"] = "Apex英雄"
        bad = {"one_piece": {"一拳超人"}, "fate/grand_order": {"命运", "大订单"}}
        original = [a for a in work["a"] if a not in bad.get(work_id, ())]
        work["a"] = dedupe_aliases(work["n"], [*aliases, *original])

    # Reuse native spellings only for unambiguous work and character identities.
    local = {}
    by_name = {}
    for w in works.values():
        by_name.setdefault(w["n"], []).append(w["id"])
    for work in rules["works"]:
        ids = by_name.get(work["name"], [])
        if len(ids) != 1:
            continue
        for char in work.get("characters", []):
            local.setdefault(char["name"], []).append((ids[0], char.get("aliases", [])))

    for char in pack["c"]:
        name = char["n"]
        extras = []
        if name in CHAR_ALIASES:
            work_id, aliases = CHAR_ALIASES[name]
            if aliases[0] in char["a"]:
                extras.extend(aliases)
                if work_id in works:
                    char["w"] = work_id
        matches = local.get(name, [])
        if len(matches) == 1:
            work_id, aliases = matches[0]
            if char.get("w", work_id) == work_id and set(aliases).intersection(char["a"]):
                char["w"] = work_id
                extras.extend(a for a in aliases if RE_KANA.search(a))
        if extras:
            char["a"] = dedupe_aliases(name, [*extras, *char["a"]])
    return pack


def write_pack_gz(pack: Dict[str, object], output_path: Path) -> Tuple[int, int]:
    output_path.parent.mkdir(parents=True, exist_ok=True)
    raw_json = json.dumps(pack, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
    buf = io.BytesIO()
    with gzip.GzipFile(filename="", mode="wb", fileobj=buf, compresslevel=9, mtime=0) as gz:
        gz.write(raw_json)
    compressed = buf.getvalue()
    output_path.write_bytes(compressed)
    return len(raw_json), len(compressed)


def main(argv: Optional[Sequence[str]] = None) -> int:
    parser = argparse.ArgumentParser(description="Compile WallArchivist offline WorkshopAliasPack.json.gz")
    parser.add_argument(
        "--output",
        type=Path,
        default=Path(__file__).resolve().parent.parent / "WallArchivist" / "Assets" / "WorkshopAliasPack.json.gz",
        help="Output .json.gz path",
    )
    parser.add_argument("--cache-dir", type=Path, default=None, help="Optional directory to cache downloaded raw sources")
    parser.add_argument("--max-works", type=int, default=1800)
    parser.add_argument("--max-chars", type=int, default=6500)
    parser.add_argument("--min-work-posts", type=int, default=300)
    parser.add_argument("--min-char-posts", type=int, default=250)
    parser.add_argument("--base-pack", type=Path, help="Re-enrich an existing v1 pack offline")
    args = parser.parse_args(argv)
    rules_path = Path(__file__).resolve().parents[1] / "WallArchivist/Assets/ClassificationRules.json"
    rules = json.loads(rules_path.read_text(encoding="utf-8-sig"))
    if args.base_pack:
        pack = json.loads(gzip.decompress(args.base_pack.read_bytes()))
        print(write_pack_gz(enrich_pack(pack, rules), args.output))
        return 0

    def get_source(key: str, filename: str) -> bytes:
        if args.cache_dir is not None:
            args.cache_dir.mkdir(parents=True, exist_ok=True)
            cached = args.cache_dir / filename
            if cached.exists() and cached.stat().st_size > 0:
                return cached.read_bytes()
            data = fetch_bytes(DEFAULT_SOURCES[key])
            cached.write_bytes(data)
            return data
        return fetch_bytes(DEFAULT_SOURCES[key])

    print("[1/4] Fetching DominikDoom danbooru.csv (MIT)...")
    danbooru_works, danbooru_chars = load_danbooru_csv(get_source("danbooru_csv", "danbooru.csv"))
    print(f"      Parsed {len(danbooru_works):,} works, {len(danbooru_chars):,} chars")

    print("[2/4] Fetching ffdkj tag.sqlite (MIT)...")
    ffdkj_works, ffdkj_chars = load_ffdkj_sqlite(get_source("ffdkj_sqlite", "ffdkj_tag.sqlite"))
    print(f"      Parsed {len(ffdkj_works):,} works, {len(ffdkj_chars):,} chars with CN")

    print("[3/4] Fetching byzod Tags-zh-full-pack.csv (MIT)...")
    byzod_cn = load_byzod_cn_csv(get_source("byzod_cn_csv", "byzod_cn.csv"))
    print(f"      Parsed {len(byzod_cn):,} CN translations")

    print("[4/4] Fetching bangumi-data dist/data.json (CC BY 4.0)...")
    bangumi_items = load_bangumi_data(get_source("bangumi_data", "bangumi_data.json"))
    print(f"      Parsed {len(bangumi_items):,} multilingual anime titles")

    pack = build_pack(
        danbooru_works=danbooru_works,
        danbooru_chars=danbooru_chars,
        ffdkj_works=ffdkj_works,
        ffdkj_chars=ffdkj_chars,
        byzod_cn=byzod_cn,
        bangumi_items=bangumi_items,
        max_works=args.max_works,
        max_chars=args.max_chars,
        min_work_posts=args.min_work_posts,
        min_char_posts=args.min_char_posts,
    )
    raw_bytes, gz_bytes = write_pack_gz(enrich_pack(pack, rules), args.output)
    linked_chars = sum(1 for c in pack["c"] if "w" in c)
    print(
        f"Built {args.output}: {len(pack['w']):,} works, {len(pack['c']):,} chars "
        f"({linked_chars:,} linked to works), {raw_bytes:,} B raw -> {gz_bytes:,} B gz"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
