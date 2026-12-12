"""The only hand-authored manifest is the SKILL.md header. No code is loaded from skills."""
import hashlib
import json
from pathlib import Path
import re

BUILTIN = Path(__file__).resolve().parents[1] / "Skills"
ID = re.compile(r"[a-z0-9][a-z0-9-]{0,63}\Z")
TARGET = "PIX 2611.19 / D3D12"
REFERENCE = "references/"
MAX_FILE = 96 * 1024


def text(path, base):
    # Never follow a junction out of the active skill tree.
    if (base.is_symlink() or base.is_junction() or
            not path.resolve().is_relative_to(base.resolve()) or path.stat().st_size > MAX_FILE):
        raise ValueError(f"不可加载资源 {path.name}")
    return path.read_text("utf-8-sig")


def header(raw):
    block, sep, body = raw.removeprefix("---\n").partition("\n---\n")
    if not raw.startswith("---\n") or not sep:
        raise ValueError("缺少 SKILL.md 清单")
    # Single-line scalar fields and inline JSON metadata work in both YAML and .NET.
    fields = {}
    for row in block.splitlines():
        key, _, val = row.partition(":")
        if key in fields:
            raise ValueError(f"重复字段 {key}")
        fields[key] = val.strip()
    fields["metadata"] = json.loads(fields.get("metadata", "{}"))
    return fields, body.strip()


def hit(phrase, query):
    phrase = phrase.casefold()
    if phrase.isascii() and re.fullmatch(r"[\w-]+", phrase):
        return bool(re.search(r"(?<![a-z0-9])" + re.escape(phrase) + r"(?![a-z0-9])", query))
    return phrase in query


def named(name, title, query):
    # A shorter Skill ID must not override another Skill's exclusion or priority.
    return bool(re.search(r"(?<![a-z0-9_-])" + re.escape(name) + r"(?![a-z0-9_-])", query)
                or (title and re.search("@" + re.escape(title.casefold()) + r"(?![a-z0-9_-])", query)))


class Catalog:
    def __init__(self, workspace):
        self.items, self.messages = {}, []
        self.content, self.pages = {}, {}
        for base, kind, pattern in [(BUILTIN, "pix", "*/SKILL.md"),
                                    (workspace / ".agents/skills", "re9", "re9-*/SKILL.md")]:
            for file in sorted(base.glob(pattern)):
                try:
                    self.read(file, base, kind)
                except (OSError, ValueError, TypeError, KeyError, AttributeError) as exc:
                    self.messages.append(f"{file.parent.name}: {exc}")

    def read(self, path, base, kind):
        raw = text(path, base)
        props, body = header(raw)
        name = props["name"]
        if not ID.fullmatch(name) or path.parent.name != name or name in self.items:
            raise ValueError("Skill 名称无效、重复或与目录不同")
        meta = props["metadata"].get("pix", {})
        if not all(isinstance(meta.get(k, ""), str) for k in ("title", "version", "compatibility", "risk")):
            raise ValueError("标题、版本、兼容性和风险必须为字符串")
        if kind == "re9" and (meta.get("schema") != 1 or meta.get("risk") != "read-only"):
            raise ValueError("需要只读取证清单 schema 1")
        if not props["description"] or not body:
            raise ValueError("缺少描述或工作步骤")
        refs = {p.stem: p for p in sorted((path.parent / "references").glob("*.md")) if ID.fullmatch(p.stem)}
        attrs = {}
        for key in ("include", "exclude", "requires", "recommends", "conflicts", "defaultReferences"):
            entries = meta.get(key, [])
            if not isinstance(entries, list) or not all(isinstance(x, str) and x.strip() for x in entries):
                raise ValueError(f"{key} 应为字符串数组")
            attrs[key] = entries
        for key in ("requires", "recommends", "conflicts", "defaultReferences"):
            if any(not ID.fullmatch(v) for v in attrs[key]):
                raise ValueError(f"{key} 需要有效的标识符")
        if not set(attrs["defaultReferences"]) <= refs.keys():
            raise ValueError("找不到默认参考页")
        self.pages[name] = (base, refs)
        self.content[name] = body
        self.items[name] = dict(id=name, skillset=kind, title=meta.get("title", name),
                                description=props["description"], version=meta.get("version", "1.0"),
                                compatibility=meta.get("compatibility", TARGET),
                                risk=meta.get("risk", "see-tool-permissions"), references=list(refs),
                                sha256=hashlib.sha256(raw.encode()).hexdigest(), **attrs)

    def describe(self, name):
        if name not in self.items:
            raise ValueError("未找到 Skill " + name)
        return self.items[name]

    def load(self, name, ref=None):
        self.describe(name)
        if not ref:
            return self.content[name]
        base, refs = self.pages[name]
        if ref not in refs:
            raise ValueError(f"没有参考页 {name}/{ref}")
        return text(refs[ref], base).strip()

    def search(self, query, topK=3):
        ranked = []
        query = query.casefold()
        excluded = []
        for name, info in self.items.items():
            positive = [key for key in info["include"] if hit(key, query)]
            explicit = named(name, info["title"], query)
            negative = [key for key in info["exclude"] if hit(key, query)]
            if negative and not explicit:
                if positive:
                    excluded.append(dict(id=name, reasons=negative))
                continue
            if explicit or positive:
                score = (100 if explicit else 0) + sum(2 + min(7, len(x)) for x in positive)
                ranked.append(dict(id=name, score=score, matched=positive, explicit=explicit,
                                   description=info["description"], compatible=info["compatibility"] == TARGET,
                                   risk=info["risk"]))
        ranked.sort(key=lambda x: (-x["score"], x["id"]))
        return dict(matches=ranked[:topK], excluded=excluded, warnings=self.messages)

    def activate(self, ids, budget=7000, references=None):
        order, visiting = [], []
        def visit(key):
            if key in order:
                return
            if key in visiting:
                raise ValueError("循环依赖 " + " → ".join(visiting + [key]))
            meta = self.describe(key)
            if meta["compatibility"] != TARGET:
                raise ValueError("PIX 版本或后端不匹配 " + key)
            visiting.append(key)
            for dep in meta["requires"]:
                visit(dep)
            visiting.pop()
            order.append(key)
        for name in ids:
            visit(name)
        conflicts = [(name, c) for name in order for c in self.items[name]["conflicts"] if c in order]
        if conflicts:
            return dict(activationOrder=[], conflicts=conflicts, loaded=[], warnings=self.messages)
        requested = [(n, None) for n in order]
        requested += [(n, ref) for n in order for ref in self.items[n]["defaultReferences"]]
        for value in references or []:
            name, sep, ref = value.partition("/")
            if name not in order or not sep or not ID.fullmatch(ref):
                raise ValueError("参考页须为已激活的 skill-id/page-id")
            requested.append((name, ref))
        used, loaded, omitted = 0, [], []
        for name, ref in dict.fromkeys(requested):
            body = self.load(name, ref)
            # Conservative upper bound on model tokens for UTF-8 content, metadata excluded.
            size = len(body.encode("utf-8"))
            if used + size > budget:
                if ref is None:
                    return dict(activationOrder=[], loaded=[], omitted=order, conflicts=[],
                                requiredBudget=sum(len(self.content[n].encode()) for n in order),
                                warnings=self.messages + ["预算不足，未激活不完整的依赖链。"])
                omitted.append(name + "/" + ref)
                continue
            used += size
            loaded.append(dict(id=name, reference=ref, risk=self.items[name]["risk"],
                               sha256=hashlib.sha256(body.encode()).hexdigest(), instructions=body))
        return dict(activationOrder=order, compatibility=TARGET, conflicts=[], loaded=loaded, omitted=omitted,
                    budgetBytes=budget, usedBytes=used, warnings=self.messages)
