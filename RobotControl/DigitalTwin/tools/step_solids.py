"""List the solids of a STEP file per module (read-only): module name, solid names in STEP order, and the colour the STEP gives.
    python step_solids.py <file.step> <out.json>
Used by convert_station.js: occt-import-js returns no names for solids (and only some colours), the STEP has both; the
meshes of one module come out of occt-import-js in the same order as the solids listed here."""
import json, re, sys, collections

src, dst = sys.argv[1], sys.argv[2]
txt = open(src, encoding="utf-8", errors="replace").read()
data = txt[txt.index("DATA;"):]
E = {}
for m in re.finditer(r"#(\d+)\s*=\s*(.*?);\s*(?=\n#|\nENDSEC)", data, re.S):
    E[int(m.group(1))] = re.sub(r"\s+", " ", m.group(2)).strip()


def typ(i):
    m = re.match(r"([A-Z_0-9]+)", E[i])
    return m.group(1) if m else ""


def refs(s):
    return [int(x) for x in re.findall(r"#(\d+)", s)]


BS = chr(92)
X2 = re.compile(re.escape(BS + "X2" + BS) + "([0-9A-F]+)" + re.escape(BS + "X0" + BS))


def unescape(s):                         # STEP X2 unicode escapes
    return X2.sub(lambda m: "".join(chr(int(m.group(1)[k:k + 4], 16)) for k in range(0, len(m.group(1)), 4)), s)


def colour_of(start):
    seen, stack = set(), [start]
    while stack:
        i = stack.pop()
        if i in seen or i not in E:
            continue
        seen.add(i)
        if typ(i) == "COLOUR_RGB":
            m = re.search(r"COLOUR_RGB \( '[^']*',\s*([-\d.eE+]+),\s*([-\d.eE+]+),\s*([-\d.eE+]+)", E[i])
            return [round(float(v), 4) for v in m.groups()]
        stack += refs(E[i])
    return None


solids = {i: unescape(re.match(r"MANIFOLD_SOLID_BREP \( '([^']*)'", e).group(1)) for i, e in E.items() if typ(i) == "MANIFOLD_SOLID_BREP"}
col = {}
for i in E:
    if typ(i) == "STYLED_ITEM":
        r = refs(E[i])
        if r and r[-1] in solids and len(r) > 1:
            col[r[-1]] = colour_of(r[0])


def prod_name(pd):
    for r in refs(E[pd]):
        if typ(r).startswith("PRODUCT_DEFINITION_FORMATION"):
            for q in refs(E[r]):
                if typ(q) == "PRODUCT":
                    return unescape(re.match(r"PRODUCT \( '([^']*)'", E[q]).group(1))


rep_name = {}
for i, e in E.items():
    if typ(i) == "SHAPE_DEFINITION_REPRESENTATION":
        pds, rp = refs(e)[:2]
        for r in refs(E[pds]):
            if typ(r) == "PRODUCT_DEFINITION":
                rep_name[rp] = prod_name(r)
for i, e in E.items():
    if typ(i) == "SHAPE_REPRESENTATION_RELATIONSHIP":
        a, b = refs(e)[:2]
        if a in rep_name and b not in rep_name:
            rep_name[b] = rep_name[a]
        if b in rep_name and a not in rep_name:
            rep_name[a] = rep_name[b]
modules = []
for i, e in E.items():
    if typ(i) in ("SHAPE_REPRESENTATION", "ADVANCED_BREP_SHAPE_REPRESENTATION"):
        m = re.match(r"[A-Z_]+ \( '[^']*', \(([^)]*)\)", e)
        items = [x for x in refs(m.group(1))] if m else []
        ss = [x for x in items if x in solids]
        if ss:
            modules.append({"module": rep_name.get(i), "solids": [{"name": solids[s], "color": col.get(s)} for s in ss]})
distinct = collections.Counter(tuple(s["color"] or ()) for m in modules for s in m["solids"])
json.dump({"modules": modules, "solid_count": len(solids), "distinct_colours": [[list(k), v] for k, v in distinct.items()]}, open(dst, "w"), indent=1)
print(len(solids), "solids,", len(modules), "module/part groups,", len(distinct), "distinct STEP colour(s):", dict(distinct))
