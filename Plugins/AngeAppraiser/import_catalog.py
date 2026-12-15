"""Build the embedded natural-affix catalogue from a matching RePoE snapshot."""
import gzip
import json
from pathlib import Path
from urllib.request import urlopen

EQUIPMENT = set('Rings|Amulets|Belts|Tower Shields|Helmets|Body Armours|Boots|Gloves|One Hand Axes|Two Hand Axes|One Hand Maces|Two Hand Maces|Spears|Claws|Quarterstaves|Flails|Wands|Staves|Bows|Crossbows|Sceptres|Traps|Talismans|Targes|Crest Shields|Bucklers|Foci|Quivers|Daggers|One Hand Swords|Two Hand Swords'.split('|'))


def build(mods, bases, items):
    abyss = {}
    weapons = {}
    for key, mod in mods.items():
        if mod['domain'] == 'desecrated' and mod['generation_type'] in ('prefix', 'suffix'):
            stats = mod['stats']
            abyss[key] = dict(Family=mod['type'], Prefix=mod['generation_type']=='prefix',
                              Rank=0, Count=0, Min=[s['min'] for s in stats], Max=[s['max'] for s in stats],
                              Stats=[s['id'] for s in stats])
    groups = {}
    for category in sorted(EQUIPMENT):
        for pool in bases[category].values():
            affixes = {}
            for side in ('prefix', 'suffix'):
                for family, ids in pool['mods'].get(side, {}).items():
                    levels = sorted(set(ids.values()), reverse=True)
                    for key, level in ids.items():
                        stats = mods[key]['stats']
                        affixes[key] = dict(Family=family, Prefix=side == 'prefix',
                                            Rank=levels.index(level)+1, Count=len(levels),
                                            Min=[s['min'] for s in stats], Max=[s['max'] for s in stats],
                                            Stats=[s['id'] for s in stats])
            if affixes:
                signature = (category, json.dumps(affixes, sort_keys=True))
                group = groups.setdefault(signature, dict(Category=category, Bases=[], Affixes=affixes))
                group['Bases'].extend(pool['bases'])
                for path in pool['bases']:
                    p = items[path].get('properties') or {}
                    if p.get('attack_time') and p.get('physical_damage_max'):
                        weapons[path] = dict(Low=p['physical_damage_min'], High=p['physical_damage_max'], Time=p['attack_time'])
    return dict(Pools=list(groups.values()), Abyss=abyss, Weapons=weapons)


def save(groups, directory):
    data = json.dumps(groups, separators=(',', ':'), sort_keys=True).encode()
    (directory / 'catalog.json.gz').write_bytes(gzip.compress(data, mtime=0))


if __name__ == '__main__':
    def load(name):
        with urlopen(f'https://repoe-fork.github.io/poe2/{name}.min.json', timeout=60) as response:
            return json.load(response)
    save(build(load('mods'), load('mods_by_base'), load('base_items')), Path(__file__).parent)
