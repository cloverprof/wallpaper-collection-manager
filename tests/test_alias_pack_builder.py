"""Offline unit tests for scripts/build-alias-pack.py."""
from __future__ import annotations

import gzip
import importlib.util
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest


REPO_ROOT = Path(__file__).resolve().parents[1]
SCRIPT_PATH = REPO_ROOT / "scripts" / "build-alias-pack.py"


def load_builder_module():
    spec = importlib.util.spec_from_file_location("build_alias_pack", SCRIPT_PATH)
    module = importlib.util.module_from_spec(spec)
    assert spec and spec.loader
    spec.loader.exec_module(module)
    return module


class AliasPackBuilderTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.mod = load_builder_module()
        cls.assets = REPO_ROOT / "WallArchivist" / "Assets"
        cls.payload = (cls.assets / "WorkshopAliasPack.json.gz").read_bytes()
        cls.data = json.loads(gzip.decompress(cls.payload))

    def test_split_cn_preserves_slash_and_semicolon_titles(self):
        self.assertEqual(
            self.mod.split_cn_translations("Fate/Grand Order、命运-冠位指定"),
            ["Fate/Grand Order", "命运-冠位指定"],
        )
        self.assertEqual(
            self.mod.split_cn_translations("Steins;Gate / 命运石之门"),
            ["Steins;Gate", "命运石之门"],
        )

    def test_build_pack_extracts_work_char_edges_and_filters_noise(self):
        danbooru_csv = (
            b"genshin_impact,3,300000,\"genshin\"\n"
            b"original,3,999999,\"oc\"\n"
            b"hu_tao_(genshin_impact),4,45000,\"hutao,r18_hutao\"\n"
            b"1girl,0,5000000,\"female\"\n"
        )
        byzod_csv = (
            "genshin_impact,原神\n"
            "hu_tao_(genshin_impact),胡桃\n"
        ).encode("utf-8-sig")
        bangumi_json = json.dumps({
            "items": [
                {
                    "title": "原神インパクト",
                    "titleTranslate": {
                        "zh-Hans": ["原神"],
                        "en": ["Genshin Impact"],
                    },
                    "sites": [{"site": "bangumi"}, {"site": "bilibili"}],
                }
            ]
        }).encode("utf-8")

        d_works, d_chars = self.mod.load_danbooru_csv(danbooru_csv)
        byzod_cn = self.mod.load_byzod_cn_csv(byzod_csv)
        bgm = self.mod.load_bangumi_data(bangumi_json)

        pack = self.mod.build_pack(
            danbooru_works=d_works,
            danbooru_chars=d_chars,
            ffdkj_works={},
            ffdkj_chars={},
            byzod_cn=byzod_cn,
            bangumi_items=bgm,
            min_work_posts=100,
            min_char_posts=100,
        )

        self.assertEqual(pack["v"], 1)
        self.assertEqual(len(pack["w"]), 1)
        self.assertEqual(pack["w"][0]["id"], "genshin_impact")
        self.assertEqual(pack["w"][0]["n"], "原神")
        self.assertIn("Genshin Impact", pack["w"][0]["a"])
        self.assertIn("原神インパクト", pack["w"][0]["a"])

        self.assertEqual(len(pack["c"]), 1)
        self.assertEqual(pack["c"][0]["w"], "genshin_impact")
        self.assertEqual(pack["c"][0]["n"], "胡桃")
        self.assertIn("Hu Tao", pack["c"][0]["a"])
        self.assertFalse(any("r18" in a.lower() for a in pack["c"][0]["a"]))

        with TemporaryDirectory() as td:
            out = Path(td) / "pack.json.gz"
            raw_len, gz_len = self.mod.write_pack_gz(pack, out)
            self.assertGreater(raw_len, gz_len)
            reloaded = json.loads(gzip.decompress(out.read_bytes()).decode("utf-8"))
            self.assertEqual(reloaded, pack)

    def test_curated_names_kana_and_short_forms(self):
        cases = {
            "初音未来": {"初音", "初音ミク", "Hatsune Miku", "Miku"},
            "芙莉莲": {"Frieren", "フリーレン"},
            "博丽灵梦": {"博麗霊夢", "Reimu", "灵梦"},
            "雾雨魔理沙": {"霧雨魔理沙", "Marisa", "魔理沙"},
            "雷电将军": {"Raiden Shogun", "雷電将軍"},
            "芙宁娜": {"Furina", "フリーナ", "FN"},
            "守岸人": {"Shorekeeper", "ショアキーパー"},
            "蔚蓝档案": {"BA", "ブルーアーカイブ"},
            "崩坏:星穹铁道": {"崩铁", "星铁", "星穹铁道", "HSR", "崩壊:スターレイル"},
            "孤独摇滚": {"Bocchi", "ぼっち・ざ・ろっく"},
            "赛博朋克": {"Cyberpunk 2077", "赛博朋克2077", "边缘行者", "Edgerunners"},
            "胜利女神:妮姬": {"NIKKE", "胜利女神", "妮姬", "勝利の女神"},
            "我推的孩子": {"Oshi no Ko", "推しの子"},
            "黑神话:悟空": {"黑神话", "Black Myth: Wukong", "Wukong"},
            "败北女角太多了!": {"败犬女主", "Makeine", "負けヒロインが多すぎる!"},
            "重返未来:1999": {"重返未来1999", "重返未来", "Reverse: 1999"},
            "女神异闻录5": {"Persona 5", "P5", "ペルソナ5"},
            "Apex英雄": {"Apex Legends", "Apex"},
        }
        for name, aliases in cases.items():
            self.assertTrue(any(row["n"] == name and aliases.issubset(row["a"])
                                for row in self.data["w"] + self.data["c"]), name)

    def test_overlay_is_reproducible_offline(self):
        rules = json.loads((self.assets / "ClassificationRules.json").read_text(encoding="utf-8-sig"))
        fresh = {"v": 1, "w": [{"id": "genshin_impact", "n": "原神", "a": []}],
                 "c": [{"n": "雷电将军", "a": ["Raiden Shogun"]}]}
        self.mod.enrich_pack(fresh, rules)
        self.assertEqual(fresh["c"][0]["w"], "genshin_impact")
        self.assertIn("雷電将軍", fresh["c"][0]["a"])
        self.assertIn("GI", fresh["w"][0]["a"])
        enriched = self.mod.enrich_pack(json.loads(gzip.decompress(self.payload)), rules)
        self.assertEqual(enriched, self.data)
        with TemporaryDirectory() as td:
            path = Path(td) / "snapshot.gz"
            self.mod.write_pack_gz(enriched, path)
            first = path.read_bytes()
            self.mod.write_pack_gz(enriched, path)
            self.assertEqual(first, path.read_bytes())

    def test_whitelist_and_pack_hygiene(self):
        for alias in "ba gi ff re dq sa op eva hsr zzz fgo nikke fn p5".split():
            self.assertEqual(self.mod.clean_alias_text(alias), alias)
        self.assertIsNone(self.mod.clean_alias_text("xx"))
        works = {row["id"] for row in self.data["w"]}
        for row in self.data["c"]:
            if "w" in row:
                self.assertIn(row["w"], works)
        for row in self.data["w"] + self.data["c"]:
            for text in [row["n"], *row["a"]]:
                self.assertFalse(any(noise in text.lower() for noise in self.mod.NOISY_ALIAS_SUBSTRINGS), text)

    def test_bundled_pack_asset_is_valid_and_compact(self):
        pack_path = REPO_ROOT / "WallArchivist" / "Assets" / "WorkshopAliasPack.json.gz"
        self.assertTrue(pack_path.exists(), "WorkshopAliasPack.json.gz must exist in WallArchivist/Assets")
        size = pack_path.stat().st_size
        self.assertGreater(size, 50_000)
        self.assertLess(size, 420_000)
        data = json.loads(gzip.decompress(pack_path.read_bytes()).decode("utf-8"))
        self.assertEqual(data["v"], 1)
        self.assertGreaterEqual(len(data["w"]), 1000)
        self.assertGreaterEqual(len(data["c"]), 4000)


if __name__ == "__main__":
    unittest.main()
