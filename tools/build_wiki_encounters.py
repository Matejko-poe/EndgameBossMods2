"""Merge tools/wiki_import_data.py into Data/bosses.json (idempotent). Run from the plugin folder: python tools/build_wiki_encounters.py"""
import json, sys, re
sys.path.insert(0, 'tools')
from wiki_import_data import D
db = json.load(open('Data/bosses.json', encoding='utf-8'))
by = {e['id']: e for e in db['encounters']}
# older hand-written wiki-only entries are replaced by the richer import
for old in ('king_in_the_mists', 'executioner', 'count_geonor'):
    by.pop(old, None)
# wiki-only encounters: wiki cooldown is a lower bound, not a timer
for e in by.values():
    if not any(s.get('measured') for s in e['skills']):
        for s in e['skills']:
            if s.get('cooldownSec') is not None:
                s['wikiCooldownSec'] = s.pop('cooldownSec'); s['cooldownSec'] = None
def pretty(k): return re.sub(r'(?<=[a-z0-9])(?=[A-Z])', ' ', k)
for (id_, name, act, order, area, lvl, hint, slug, skills) in D:
    sk = []
    for tok in skills.split():
        sid, _, cd = tok.partition(':')
        sk.append({"key": sid, "name": pretty(sid), "kind": "unknown", "callout": None, "instruction": None,
                   "cooldownSec": None, "wikiCooldownSec": float(cd) if cd else None, "castSec": None,
                   "measured": False, "skillIdHint": sid, "timing": "unknown", "uberTiming": "unknown"})
    e = {"id": id_, "name": name, "act": act if isinstance(act, int) else None, "campaignOrder": order or None,
         "arena": area, "areaIds": [], "uberAreaIds": [], "uberAreaLevel": None, "manualOnly": True,
         "bossPathHints": [hint] if hint else [], "wikiMonsterLevel": lvl,
         "source": ("https://poe2db.tw/us/" + slug if slug else "https://poe2db.tw/us/Act_" + str(act)) + (" (skills with a stated cooldown only; cooldown = wiki lower bound, not measured)" if skills else " (name/area only; skill list not imported)"),
         "phases": [], "stages": [], "skills": sk, "immuneWindows": [], "hpTriggers": [], "introSec": None,
         "introUberSec": None, "soakPaths": [], "dangerPaths": [], "measuredRun": []}
    if not isinstance(act, int): e["content"] = act
    by[id_] = e
# order: measured first (act1 order), then by act/order
def key(e): return (e.get('act') or 9, e.get('campaignOrder') or 99, e['id'])
db['encounters'] = sorted(by.values(), key=key)
json.dump(db, open('Data/bosses.json', 'w', encoding='utf-8'), indent=2)
print(len(db['encounters']), 'encounters')
