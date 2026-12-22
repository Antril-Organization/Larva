"""
What Weave knows of HTML (roadmap W1): its elements, attributes, values, events and ARIA, generated from the sources
that publish them, so nothing of HTML is written by hand. It runs when the data is updated (by hand or the weekly
workflow), never on the user's machine, and writes:

    Larva.Views/Data/html.json   the data (format 1, below), with the version of each source
    Larva.Views/Data/NOTICE      where each part comes from, and its license

    python -I tools/html-data/generate.py fetch <folder>        downloads the newest sources into <folder>
    python -I tools/html-data/generate.py build <folder> [out]  writes the data from them (out: Larva.Views/Data)
    python -I tools/html-data/generate.py diff <old> <new>      what changed between two html.json, in Markdown; exit
                                                                code 10 when more than the sources' versions changed

The sources (fetch takes the newest of each):
    WHATWG HTML, its indices (elements, categories, attributes and their values, event handlers, events): CC BY 4.0
    ARIA in HTML (W3C): each element's implicit role and the roles allowed on it; W3C Software and Document License
    @webref/elements, @webref/events, @webref/idl: element interfaces, the events each interface gets, inheritance; MIT
    @mdn/browser-compat-data: deprecated, experimental, the MDN page of each element and attribute; CC0
    web-features: Baseline (since when an element or attribute works in every major browser); Apache-2.0
MDN's own text is not copied (its license, CC BY-SA, would bind the data); its pages are linked instead.

html.json (keys sorted; one element, attribute or event per line, so the weekly diff reads well):
    sources        [{name, version, license, url}]
    elements       name -> {description, categories, parents, children, attributes: [names], interface, empty?,
                            obsolete?, compat?, aria?: [{when?, role?, roles? | anyRole?, allowed}],
                            attributeCompat?: name -> compat}  (obsolete: only in BCD, no longer in HTML)
    attributes     [{name, elements: [names] | ["*"] (every element), description, value}]
    global         name -> compat (the global attributes BCD knows; their definitions are in attributes, with "*")
    handlers       name -> {elements, description}  (onclick and the others)
    categories     name -> {elements, exceptions}
    events         type -> [{interface, targets: [interfaces], bubbles?}]
    roles          [names]: the ARIA roles there are (ARIA in HTML's table)
    ariaAttributes [names]: aria-label and the others (what webref's IDL reflects)
    foreign        [names]: the elements of SVG and MathML, as written (linearGradient)
    interfaces     name -> parent  (HTMLAnchorElement -> HTMLElement -> Element -> Node -> EventTarget)
    value          {kind, text, values?, open?, empty?, min?, max?}: kind is enum, tokens, boolean, url, urls,
                   integer, number, idref, idrefs, hashref, language, mime, media, color, text or other; text is
                   WHATWG's wording; values the keywords (enum, tokens), open when other values are allowed too
    compat         {mdn?, deprecated?, experimental?, baseline?, since?}: mdn is the page under
                   https://developer.mozilla.org/docs/ (an attribute without one: its element's page, #name),
                   baseline "high" or "low" (absent: not Baseline), since the date it became Baseline (low)
    empty          the element holds nothing (its content model); not the syntax's void elements, which have no end tag
                   (iframe and template are empty, and are not void)
    aria           role: the implicit role (semantics: ARIA in HTML's words, when it says more); roles: the roles allowed on it, or anyRole; neither when it depends on more
                   than the element (allowed says on what, in ARIA in HTML's words)
"""

import io
import json
import os
import re
import sys
import tarfile
import urllib.request
from html.parser import HTMLParser

SOURCES = [
    # name, where, license, url (the page or package)
    ("WHATWG HTML", "https://html.spec.whatwg.org/multipage/indices.html", "CC BY 4.0", "https://html.spec.whatwg.org/"),
    ("ARIA in HTML", "https://www.w3.org/TR/html-aria/", "W3C Software and Document License", "https://www.w3.org/TR/html-aria/"),
    ("@webref/elements", "npm", "MIT", "https://github.com/w3c/webref"),
    ("@webref/events", "npm", "MIT", "https://github.com/w3c/webref"),
    ("@webref/idl", "npm", "MIT", "https://github.com/w3c/webref"),
    ("@mdn/browser-compat-data", "npm", "CC0-1.0", "https://github.com/mdn/browser-compat-data"),
    ("web-features", "npm", "Apache-2.0", "https://github.com/web-platform-dx/web-features"),
]
PAGES = {"WHATWG HTML": "indices.html", "ARIA in HTML": "html-aria.html"}
MDN = "https://developer.mozilla.org/docs/"
AGENT = "larva-html-data (+https://github.com/Antril-Organization/Larva)"


def folder_of(package):
    return package.replace("@", "").replace("/", "-")


# ── fetch ────────────────────────────────────────────────────────────────────

def get(url):
    request = urllib.request.Request(url, headers={"User-Agent": AGENT})
    with urllib.request.urlopen(request, timeout=120) as response:
        return response.read()


def fetch(folder):
    os.makedirs(folder, exist_ok=True)
    for name, where, _, _ in SOURCES:
        if where == "npm":
            latest = json.loads(get(f"https://registry.npmjs.org/{name}/latest"))
            data = get(latest["dist"]["tarball"])
            target = os.path.join(folder, folder_of(name))
            with tarfile.open(fileobj=io.BytesIO(data), mode="r:gz") as archive:
                archive.extractall(target, filter="data")
        else:
            with open(os.path.join(folder, PAGES[name]), "wb") as file:
                file.write(get(where))
    for name, version in versions_of(folder).items():
        print(f"{name}: {version}")


def versions_of(folder):
    """Each source's version: a package's, or the date a specification says it was published on."""
    versions = {}
    for name, where, _, _ in SOURCES:
        if where == "npm":
            versions[name] = load(package(folder, name, "package.json"))["version"]
        else:
            with open(os.path.join(folder, PAGES[name]), encoding="utf-8") as file:
                text = file.read()
            dated = re.search(r'class="?dt-published"?\s+datetime="([^"]+)"', text) or \
                re.search(r"class=\"?pubdate\"?>([^<]+)<", text)
            versions[name] = dated.group(1).strip() if dated else None
    return versions


# ── reading the pages' tables ────────────────────────────────────────────────

class Tables(HTMLParser):
    """Every table's rows and cells as text (a <br> as a line break); MDN's support boxes left out."""

    def __init__(self):
        super().__init__(convert_charrefs=True)
        self.tables = []
        self.cell = None
        self.skip = 0  # depth inside an MDN annotation

    def handle_starttag(self, tag, attributes):
        attributes = dict(attributes)
        if self.skip:
            if tag == "div":
                self.skip += 1
            return
        if tag == "div" and "mdn-anno" in (attributes.get("class") or ""):
            self.skip = 1
        elif tag == "table":
            self.tables.append({"id": attributes.get("id"), "rows": []})
            self.cell = None
        elif not self.tables:
            return
        elif tag == "tr":
            self.tables[-1]["rows"].append([])
            self.cell = None
        elif tag in ("td", "th"):
            if not self.tables[-1]["rows"]:
                self.tables[-1]["rows"].append([])
            self.cell = [""]
            self.tables[-1]["rows"][-1].append(self.cell)
        elif tag == "br" and self.cell is not None:
            self.cell[0] += "\n"

    def handle_endtag(self, tag):
        if self.skip:
            if tag == "div":
                self.skip -= 1
            return
        if tag in ("td", "th", "tr", "table"):
            self.cell = None

    def handle_data(self, data):
        if self.cell is not None and not self.skip:
            self.cell[0] += data


def tables(path):
    parser = Tables()
    with open(path, encoding="utf-8") as file:
        parser.feed(file.read())
    return [[[clean(cell[0]) for cell in row] for row in table["rows"]] for table in parser.tables]


def clean(text):
    return re.sub(r"\s+", " ", text.replace("\u00a0", " ")).strip()


def table(all_tables, *header):
    """The table whose first row starts with these headers."""
    for rows in all_tables:
        if rows and [h.rstrip("\u2020 ").strip() for h in rows[0][: len(header)]] == list(header):
            return rows[1:]
    raise SystemExit(f"no table with the headers {header}: the page changed")


def items(cell):
    """A cell's list (a; b; c), without the footnote marks."""
    if cell in ("", "—", "\u2014", "n/a"):
        return []
    return [i.strip().rstrip("*").strip() for i in cell.split(";") if i.strip()]


def element_names(cell):
    """The elements a cell names: h1, h2…; MathML math → math; SVG svg → svg."""
    names = []
    for part in re.split(r"[;,]", cell):
        part = part.strip().rstrip("*").strip()
        if part.startswith(("MathML ", "SVG ")):
            part = part.split(" ", 1)[1]
        if part:
            names.append(part)
    return names


# ── values ───────────────────────────────────────────────────────────────────

def value_of(text, input_types):
    value = {"text": text}
    lower = text.lower()
    quoted = re.findall(r'"([^"]*)"', text)
    if text.startswith('"'):
        value["kind"] = "enum"
        value["values"] = quoted
        rest = re.sub(r'"[^"]*"', "", text)
        if "the empty string" in rest:
            value["empty"] = True
        if re.search(r"[a-z]", rest.replace("the empty string", "")):
            value["open"] = True
    elif lower == "boolean attribute":
        value["kind"] = "boolean"
    elif lower == "input type keyword":
        value["kind"] = "enum"
        value["values"] = input_types
    elif "space-separated tokens" in lower and "consisting of ids" in lower:
        value["kind"] = "idrefs"
    elif "tokens" in lower and "url" in lower:
        value["kind"] = "urls"
    elif "tokens" in lower and quoted:
        value["kind"] = "tokens"
        value["values"] = quoted
    elif "tokens" in lower:
        value["kind"] = "tokens"
    elif "url" in lower:
        value["kind"] = "url"
    elif lower.startswith("id"):
        value["kind"] = "idref"
    elif "hash-name reference" in lower:
        value["kind"] = "hashref"
    elif re.match(r"valid (non-negative )?integer", lower):  # not "a valid date string… or valid non-negative integer"
        value["kind"] = "integer"
        if "non-negative" in lower:
            value["min"] = 0
        if "greater than zero" in lower:
            value["min"] = 1
        if (between := re.search(r"between (\d+) and (\d+)", lower)):
            value["min"], value["max"] = int(between.group(1)), int(between.group(2))
    elif "floating-point number" in lower and "list" not in lower:
        value["kind"] = "number"
        if "greater than zero" in lower:
            value["open"] = True  # "any" too
    elif "bcp 47" in lower:
        value["kind"] = "language"
        if "empty string" in lower:
            value["empty"] = True
    elif lower == "valid mime type string":
        value["kind"] = "mime"
    elif "media query" in lower:
        value["kind"] = "media"
    elif "css <color>" in lower:
        value["kind"] = "color"
    elif lower.rstrip("*") == "text":
        value["kind"] = "text"
    else:
        value["kind"] = "other"
    return value


# ── compat: BCD and Baseline ─────────────────────────────────────────────────

def compat_of(entry, baselines, key):
    compat = {}
    info = (entry or {}).get("__compat") or {}
    if (url := info.get("mdn_url")) and url.startswith(MDN):
        compat["mdn"] = url[len(MDN):]
    status = info.get("status") or {}
    if status.get("deprecated"):
        compat["deprecated"] = True
    if status.get("experimental"):
        compat["experimental"] = True
    if (baseline := baselines.get(key)) and baseline.get("baseline"):
        compat["baseline"] = baseline["baseline"]
        if baseline.get("baseline_low_date"):
            compat["since"] = baseline["baseline_low_date"].lstrip("\u2264")
    return compat


def baselines_of(features):
    by_key = {}
    for feature in features.values():
        status = feature.get("status") or {}
        for key, own in (status.get("by_compat_key") or {}).items():
            by_key[key] = own
    return by_key


# ── ARIA in HTML ─────────────────────────────────────────────────────────────

def aria_of(rows, known, valid):
    """element -> [{when?, role?, allowed}] from the table of implicit semantics and allowed roles."""
    aria = {}
    for row in rows:
        if len(row) < 3:
            continue
        subject, implicit, allowed = row[0], row[1], row[2]
        subject = re.sub(r"^(MathML|SVG) ", "", subject)
        name, _, when = subject.partition(" ")
        if name not in known:
            continue
        names = [name]
        if (last := re.fullmatch(r"to h(\d)", when)):  # h1 to h6
            names, when = [f"h{i}" for i in range(int(name[1:]), int(last.group(1)) + 1)], ""
        entry = {"allowed": allowed}
        roles = roles_of(allowed, valid)
        if roles == "any":
            entry["anyRole"] = True
        elif roles is not None:
            entry["roles"] = roles
        if when:
            entry["when"] = when
        if (role := re.match(r"role=([a-z-]+)\b", implicit)) and implicit.count("role=") == 1:
            entry["role"] = role.group(1)
            if implicit != role.group(0):
                entry["semantics"] = implicit
        elif implicit and not implicit.lower().startswith("no corresponding role"):
            entry["semantics"] = implicit
        for each in names:
            aria.setdefault(each, []).append(entry)
    return aria


def roles_of(text, valid):
    """The roles ARIA in HTML allows, from its wording: "any", a list, or None when it depends on more."""
    words = lambda part: [w for w in re.split(r",\s*|\s+or\s+|\s+", part) if re.fullmatch(r"[a-z][a-z-]*", w)]
    if text.startswith("Any role"):
        return "any"
    if (only := re.match(r"No role other than ([a-z-]+)", text)):
        roles = [only.group(1)]
    elif text.startswith("No role"):
        if text.startswith("No role if"):
            return None
        roles = []
    elif (listed := re.match(r"(?:Roles?|The following roles are allowed, but are NOT RECOMMENDED):\s*([^.(]*)", text)):
        roles = words(listed.group(1).split(";")[0])
    else:
        return None
    roles += re.findall(r"\(([a-z-]+) is also allowed", text)
    if (dpub := re.search(r"DPub Roles?:\s*([^.]*?)(?:\s+Global|\s+Otherwise|\.|$)", text)):
        roles += words(dpub.group(1))
    return sorted({role for role in roles if role in valid or role.startswith("doc-")})


# ── build ────────────────────────────────────────────────────────────────────

def load(folder, *path):
    with open(os.path.join(folder, *path), encoding="utf-8") as file:
        return json.load(file)


def package(folder, name, *path):
    return os.path.join(folder, folder_of(name), "package", *path)


def build(folder, out):
    versions = versions_of(folder)
    index = tables(os.path.join(folder, PAGES["WHATWG HTML"]))
    bcd = load(package(folder, "@mdn/browser-compat-data", "data.json"))["html"]
    baselines = baselines_of(load(package(folder, "web-features", "data.json"))["features"])
    input_types = sorted(k[len("type_"):] for k in bcd["elements"]["input"] if k.startswith("type_"))

    # Elements: WHATWG's list, then what BCD alone still knows (obsolete elements, so a validator can say so).
    elements = {}
    for row in table(index, "Element", "Description", "Categories"):
        names = element_names(row[0])
        if row[0] == "autonomous custom elements":
            continue
        attributes = [a for a in items(row[5]) if a != "globals"]
        for name in names:
            element = {
                "description": row[1],
                "categories": items(row[2]),
                "parents": items(row[3]),
                "children": items(row[4]),
                "attributes": attributes,
                "interface": row[6].split(" ")[0],
            }
            if element["children"] == ["empty"]:
                element["empty"] = True
            elements[name] = element
    for name, entry in bcd["elements"].items():
        if name not in elements:
            elements[name] = {"obsolete": True}
        if (compat := compat_of(entry, baselines, f"html.elements.{name}")):
            elements[name]["compat"] = compat
        own = {}
        for attribute, child in entry.items():
            if attribute.startswith("__") or (name == "input" and attribute.startswith("type_")):
                continue
            if (compat := compat_of(child, baselines, f"html.elements.{name}.{attribute}")):
                own[attribute] = compat
            known = elements[name].setdefault("attributes", [])
            if attribute not in known and not attribute.startswith(("data_", "aria_")) and "_" not in attribute:
                known.append(attribute)  # obsolete attributes (align, bgcolor…), so a validator can tell them
        if own:
            elements[name]["attributeCompat"] = own
    for element in elements.values():
        if "attributes" in element:
            element["attributes"] = sorted(set(element["attributes"]))

    # The interfaces: WHATWG's and webref's, and what each inherits (from the IDL).
    for spec in os.listdir(package(folder, "@webref/elements")):
        if spec.endswith(".json") and spec != "package.json":
            for item in load(package(folder, "@webref/elements", spec)).get("elements", []):
                if item.get("name") in elements and item.get("interface") and "interface" not in elements[item["name"]]:
                    elements[item["name"]]["interface"] = item["interface"]
    parents = {}
    idl = package(folder, "@webref/idl")
    for file in sorted(os.listdir(idl)):
        if file.endswith(".idl"):
            with open(os.path.join(idl, file), encoding="utf-8") as text:
                for match in re.finditer(r"^\s*interface\s+(\w+)\s*:\s*(\w+)\s*\{", text.read(), re.M):
                    parents[match.group(1)] = match.group(2)

    # Attributes, globals and event handlers.
    attributes = []
    for row in table(index, "Attribute", "Element(s)", "Description", "Value"):
        if row[3] == "Event handler content attribute":
            continue
        names = ["*"] if row[1] == "HTML elements" else [
            n for n in (re.sub(r"\s*\(.*\)$", "", e) for e in items(row[1])) if n in elements]
        if not names:
            continue  # form-associated custom elements only
        attributes.append({"name": row[0], "elements": names, "description": row[2],
                           "value": value_of(row[3], input_types)})
    handlers = {}
    for rows in index:
        if rows and rows[0][:2] == ["Attribute", "Element(s)"] and any(r[3] == "Event handler content attribute" for r in rows[1:]):
            for row in rows[1:]:
                if row[3] == "Event handler content attribute":
                    handlers[row[0]] = {"elements": ["*"] if row[1] == "HTML elements" else items(row[1]),
                                        "description": row[2]}
    global_attributes = {}
    for name, entry in bcd["global_attributes"].items():
        if name in ("data_attributes",):
            continue
        global_attributes[name] = compat_of(entry, baselines, f"html.global_attributes.{name}")

    categories = {}
    for row in table(index, "Category", "Elements", "Elements with exceptions"):
        categories[row[0]] = {"elements": element_names(row[1].replace("autonomous custom elements", "").replace("Text", "")),
                              "exceptions": items(row[2])}

    # Events: those an HTML document's interfaces get (webref), so on:click knows its event's interface.
    def chain(interface):
        seen = []
        while interface and interface not in seen:
            seen.append(interface)
            interface = parents.get(interface)
        return seen
    html_interfaces = set()
    for element in elements.values():
        html_interfaces.update(chain(element.get("interface")))
    html_interfaces.update(("Window", "Document"))
    events = {}
    for event in load(package(folder, "@webref/events", "events.json")):
        targets = sorted({t["target"] for t in event.get("targets", []) if t.get("target") in html_interfaces})
        if not targets or not event.get("interface"):
            continue
        entry = {"interface": event["interface"], "targets": targets}
        if any(t.get("bubbles") for t in event.get("targets", []) if t.get("target") in html_interfaces):
            entry["bubbles"] = True
        if entry not in events.setdefault(event["type"], []):
            events[event["type"]].append(entry)
    interfaces = {}
    needed = set(html_interfaces)
    for entries in events.values():
        for entry in entries:
            needed.update(chain(entry["interface"]))
    for name in sorted(needed):
        if name in parents:
            interfaces[name] = parents[name]

    aria_tables = tables(os.path.join(folder, PAGES["ARIA in HTML"]))
    # "img or image" is two roles.
    roles = {role for row in table(aria_tables, "Role", "Kind of content") for role in row[0].split(" or ")}
    roles |= {"none", "presentation", "generic"}
    aria = aria_of(table(aria_tables, "HTML element"), elements, roles)
    with open(os.path.join(idl, "wai-aria.idl"), encoding="utf-8") as text:
        aria_attributes = sorted(set(re.findall(r'Reflect="(aria-[a-z]+)"', text.read())))
    if not aria_attributes:
        raise SystemExit("no aria-* attributes in wai-aria.idl: the file changed")
    foreign = set()
    for spec in os.listdir(package(folder, "@webref/elements")):
        if re.match(r"(SVG|svg-|mathml|filter-effects|css-masking)", spec):
            foreign.update(e["name"] for e in load(package(folder, "@webref/elements", spec)).get("elements", []))
    for name, entries in aria.items():
        elements[name]["aria"] = entries

    data = {
        "format": 1,
        "sources": [{"name": n, "version": versions.get(n), "license": l, "url": u} for n, _, l, u in SOURCES],
        "elements": elements,
        "attributes": sorted(attributes, key=lambda a: (a["name"], a["elements"])),
        "global": global_attributes,
        "handlers": handlers,
        "categories": categories,
        "events": events,
        "interfaces": interfaces,
        "roles": sorted(roles | {a["role"] for entries in aria.values() for a in entries if "role" in a}),
        "ariaAttributes": aria_attributes,
        "foreign": sorted(foreign),
    }
    os.makedirs(out, exist_ok=True)
    with open(os.path.join(out, "html.json"), "w", encoding="utf-8", newline="\n") as file:
        file.write(write(data))
    with open(os.path.join(out, "NOTICE"), "w", encoding="utf-8", newline="\n") as file:
        file.write(notice(data["sources"]))
    print(f"{len(elements)} elements, {len(attributes)} attributes, {len(handlers)} handlers, {len(events)} events")


def write(data):
    """JSON with one entry of each top-level table per line: small, and a diff names what changed."""
    one = lambda v: json.dumps(v, ensure_ascii=False, sort_keys=True, separators=(",", ":"))
    lines = ["{"]
    keys = list(data)
    for i, key in enumerate(keys):
        value = data[key]
        end = "," if i < len(keys) - 1 else ""
        if isinstance(value, dict) and value:
            lines.append(f"{one(key)}:{{")
            names = sorted(value)
            lines += [f"{one(n)}:{one(value[n])}" + ("," if j < len(names) - 1 else "") for j, n in enumerate(names)]
            lines.append("}" + end)
        elif isinstance(value, list) and value:
            lines.append(f"{one(key)}:[")
            lines += [one(v) + ("," if j < len(value) - 1 else "") for j, v in enumerate(value)]
            lines.append("]" + end)
        else:
            lines.append(f"{one(key)}:{one(value)}{end}")
    lines.append("}")
    return "\n".join(lines) + "\n"


def notice(sources):
    lines = ["html.json is generated by tools/html-data/generate.py from these sources:", ""]
    for source in sources:
        version = f" ({source['version']})" if source["version"] else ""
        lines.append(f"- {source['name']}{version}: {source['url']}, {source['license']}")
    lines += ["",
              "WHATWG HTML: Copyright © WHATWG (Apple, Google, Mozilla, Microsoft). This work is licensed under a",
              "Creative Commons Attribution 4.0 International License (https://creativecommons.org/licenses/by/4.0/).",
              "The descriptions of elements and attributes and the wording of their values are taken from its indices.",
              "",
              "ARIA in HTML: Copyright © World Wide Web Consortium. Used under the W3C Software and Document License",
              "(https://www.w3.org/copyright/software-license/).",
              "",
              "MDN's pages are linked, not copied. browser-compat-data is CC0; web-features is Apache-2.0; webref is MIT.",
              ""]
    return "\n".join(lines)


# ── diff ─────────────────────────────────────────────────────────────────────

def changes(old, new):
    """What changed from one html.json to another, as Markdown lines (none: only what nobody reads changed)."""
    lines = []

    def section(title, items):
        if items:
            lines.append(f"### {title}")
            lines.extend(f"- {item}" for item in items)
            lines.append("")

    def status(compat):
        compat = compat or {}
        words = [w for w in ("deprecated", "experimental") if compat.get(w)]
        words.append(f"Baseline {compat['baseline']}" if compat.get("baseline") else "not Baseline")
        return ", ".join(words)

    def compared(kind, before, after, describe):
        out = []
        for name in sorted(set(after) - set(before)):
            out.append(f"{kind} `{name}` added".lstrip() + (f" ({describe(after[name])})" if describe(after[name]) else ""))
        for name in sorted(set(before) - set(after)):
            out.append(f"{kind} `{name}` removed".lstrip())
        return out

    versions = [f"{s['name']}: {b.get(s['name'], '—')} → {s['version']}" for s in new["sources"]
                for b in [{x["name"]: x["version"] for x in old["sources"]}] if b.get(s["name"]) != s["version"]]
    section("Sources", versions)

    current = lambda e: {n: v for n, v in e.items() if not v.get("obsolete")}
    items = compared("element", current(old["elements"]), current(new["elements"]), lambda e: e.get("description", ""))
    for name in sorted(set(old["elements"]) & set(new["elements"])):
        before, after = old["elements"][name], new["elements"][name]
        if before.get("obsolete") != after.get("obsolete") and name in current(old["elements"]):
            items.append(f"`{name}` is obsolete now")
        if status(before.get("compat")) != status(after.get("compat")):
            items.append(f"`{name}`: {status(before.get('compat'))} → {status(after.get('compat'))}")
        if before.get("aria") != after.get("aria"):
            items.append(f"`{name}`: its ARIA semantics changed")
        for attribute in sorted(set(before.get("attributeCompat", {})) | set(after.get("attributeCompat", {}))):
            a, b = before.get("attributeCompat", {}).get(attribute), after.get("attributeCompat", {}).get(attribute)
            if a is not None and b is not None and status(a) != status(b):
                items.append(f"`{name} {attribute}`: {status(a)} → {status(b)}")
    section("Elements", items)

    key = lambda a: f"{a['name']} on {', '.join(a['elements'])}"
    before = {key(a): a for a in old["attributes"]}
    after = {key(a): a for a in new["attributes"]}
    items = compared("attribute", before, after, lambda a: a["value"]["text"])
    for name in sorted(set(before) & set(after)):
        a, b = before[name]["value"], after[name]["value"]
        if a.get("values") != b.get("values"):
            gained = [v for v in b.get("values", []) if v not in a.get("values", [])]
            lost = [v for v in a.get("values", []) if v not in b.get("values", [])]
            items.append(f"`{name}`: " + "; ".join(filter(None, [
                "gains " + ", ".join(f'"{v}"' for v in gained) if gained else "",
                "loses " + ", ".join(f'"{v}"' for v in lost) if lost else ""])))
        elif a != b:
            items.append(f"`{name}`: {a['text']} → {b['text']}")
    for name in sorted(set(old["global"]) & set(new["global"])):
        if status(old["global"][name]) != status(new["global"][name]):
            items.append(f"global `{name}`: {status(old['global'][name])} → {status(new['global'][name])}")
    items += compared("global", old["global"], new["global"], lambda c: "")
    items += compared("handler", old["handlers"], new["handlers"], lambda h: "")
    section("Attributes", items)

    for title, table_name in (("ARIA roles", "roles"), ("ARIA attributes", "ariaAttributes"), ("SVG and MathML elements", "foreign")):
        before, after = (dict.fromkeys(data.get(table_name, []), {}) for data in (old, new))
        section(title, compared("", before, after, lambda _: ""))
    section("Events", compared("event", old["events"], new["events"], lambda e: ", ".join(sorted({x["interface"] for x in e}))))
    return lines


def main(args):
    if len(args) >= 2 and args[0] == "fetch":
        fetch(args[1])
    elif len(args) == 3 and args[0] == "diff":
        with open(args[1], encoding="utf-8") as old, open(args[2], encoding="utf-8") as new:
            before, after = json.load(old), json.load(new)
        lines = changes(before, after)
        sys.stdout.reconfigure(encoding="utf-8")
        print("\n".join(lines) if lines else "Nothing changed but what the data does not show (its order or its wording).")
        drop = lambda data: {k: v for k, v in data.items() if k != "sources"}
        return 10 if drop(before) != drop(after) else 0
    elif len(args) >= 2 and args[0] == "build":
        root = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
        build(args[1], args[2] if len(args) > 2 else os.path.join(root, "Larva.Views", "Data"))
    else:
        print(__doc__.strip().split("\n\n")[1], file=sys.stderr)
        return 2
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
