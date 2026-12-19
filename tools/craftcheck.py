# -*- coding: utf-8 -*-
"""Checks that all parts of a craft are connected to each other.
  python -I craftcheck.py <file.craft>

What it checks:
  1. every part except the root has exactly one parent (its id appears in one `link` of another part);
  2. every part is reachable from the root through links — nothing is floating;
  3. (warning) node attachments are mutual: if A has `attN = top, B`, then B refers back to A;
  4. attN/srfN references point to existing parts;
  5. (warning) attached nodes coincide in space, using node positions from the file. For procedural
     parts KSP writes stale positions, so the exact gap check is done by the bridge in game: `kspdbg.py check`.
Exit code 1 if an error is found. Read-only.
"""
import math
import re
import sys

sys.stdout.reconfigure(encoding="utf-8", errors="replace")


def parse_craft(path):
    parts, cur, depth = [], None, 0
    for raw in open(path, encoding="utf-8-sig", errors="replace"):
        line = raw.strip()
        if line == "PART" and depth == 0:
            cur = {"links": [], "att": [], "srf": [], "kv": {}}
            continue
        if line == "{":
            depth += 1
            continue
        if line == "}":
            depth -= 1
            if depth == 0 and cur is not None:
                parts.append(cur)
                cur = None
            continue
        if cur is None or depth != 1 or "=" not in line:
            continue
        k, v = [x.strip() for x in line.split("=", 1)]
        if k == "link":
            cur["links"].append(v)
        elif k in ("attN", "srfN"):
            node, _, other = v.partition(",")
            other = other.strip()
            local = None
            if k == "srfN":   # «srfAttach,Id,Collider,…»
                other = other.split(",")[0].strip()
            elif "|" in other:   # KSP 1.12: "Id_x|y|z_dx|dy|dz_…" — the part's own node position follows the Id
                head, _, rest = other.partition("|")
                pid, _, x = head.rpartition("_")
                try:
                    local = [float(x)] + [float(t) for t in rest.split("_")[0].split("|")[:2]]
                except ValueError:
                    local = None
                other = "" if pid.startswith("Null") else pid
            cur["att" if k == "attN" else "srf"].append((node.strip(), other, local))
        else:
            cur["kv"].setdefault(k, v)
    return parts


def vec(s):
    return [float(x) for x in s.split(",")[:3]]


def quat_rot(q, v):
    x, y, z, w = q
    vx, vy, vz = v
    # v' = q * v * q^-1
    tx = 2 * (y * vz - z * vy)
    ty = 2 * (z * vx - x * vz)
    tz = 2 * (x * vy - y * vx)
    return [vx + w * tx + (y * tz - z * ty),
            vy + w * ty + (z * tx - x * tz),
            vz + w * tz + (x * ty - y * tx)]


def main():
    if len(sys.argv) < 2:
        print(__doc__)
        return 2
    parts = parse_craft(sys.argv[1])
    ids = [p["kv"].get("part", "?") for p in parts]
    byid = {i: p for i, p in zip(ids, parts)}
    errs, warns = [], []
    if not parts:
        print("деталей нет")
        return 1

    parents = {}
    for i, p in zip(ids, parts):
        for ch in p["links"]:
            if ch not in byid:
                errs.append(f"{i}: link на несуществующую деталь {ch}")
            parents.setdefault(ch, []).append(i)
    orphans = [i for i in ids if not parents.get(i)]
    root = orphans[0] if len(orphans) == 1 else ids[0]   # root: the part without a parent (usually the first in the file)
    for i in ids:
        if i == root:
            continue
        ps = parents.get(i, [])
        if not ps:
            errs.append(f"{i}: ни к чему не прикреплена (нет родителя)")
        elif len(ps) > 1:
            errs.append(f"{i}: несколько родителей {ps}")
    if parents.get(root):
        errs.append(f"корень {root} сам числится чьим-то ребёнком")

    seen, stack = set(), [root]
    while stack:
        x = stack.pop()
        if x in seen:
            continue
        seen.add(x)
        stack.extend(byid[x]["links"] if x in byid else [])
    lost = [i for i in ids if i not in seen]
    if lost:
        errs.append(f"не достижимы от корня: {lost}")

    for i, p in zip(ids, parts):
        for node, other, local in p["att"]:
            if not other:
                continue
            if other not in byid:
                errs.append(f"{i}: attN {node} указывает на несуществующую {other}")
                continue
            back = [o for _, o, _l in byid[other]["att"] if o == i]
            if not back:
                warns.append(f"{i}: attN {node} → {other}, но {other} не ссылается обратно")
            linked = other in p["links"] or i in byid[other]["links"]
            if not linked:
                warns.append(f"{i}: узел {node} касается {other}, но держится деталь за другую (так бывает и в стоковых аппаратах)")
            back = [(n, l) for n, o, l in byid[other]["att"] if o == i]
            if local is not None and back and back[0][1] is not None:
                try:
                    qa = [float(x) for x in p["kv"]["rot"].split(",")[:4]]
                    qb = [float(x) for x in byid[other]["kv"]["rot"].split(",")[:4]]
                    wa = [a + b for a, b in zip(vec(p["kv"]["pos"]), quat_rot(qa, local))]
                    wb = [a + b for a, b in zip(vec(byid[other]["kv"]["pos"]), quat_rot(qb, back[0][1]))]
                    d = math.dist(wa, wb)
                    if d > 0.05:
                        # for procedural parts (tanks, fairings, adapters, struts) the game writes stale node positions
                        # to the file, so this is only a hint; the exact check is in game: bridge `check`
                        warns.append(f"{i}.{node} ↔ {other}.{back[0][0]}: по записанным узлам расхождение {d:.3f} м")
                except (KeyError, ValueError) as e:
                    warns.append(f"{i}↔{other}: не смог посчитать расстояние ({e})")
        for node, other, local in p["srf"]:
            if other not in byid:
                errs.append(f"{i}: srfN указывает на несуществующую {other}")
            elif other not in parents.get(i, []) and i not in parents.get(other, []):
                warns.append(f"{i}: поверхностное крепление к {other} без связи родитель-ребёнок")

    print(f"деталей: {len(parts)}, корень: {root}, соединены от корня: {len(seen)}")
    for w in warns:
        print("ПРЕДУПРЕЖДЕНИЕ:", w)
    for e in errs:
        print("ОШИБКА:", e)
    print("ИТОГ:", "все детали соединены" if not errs else f"ошибок {len(errs)}")
    return 1 if errs else 0


if __name__ == "__main__":
    sys.exit(main())
