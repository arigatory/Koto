#!/usr/bin/env python3
"""Keeps the code in the documentation equal to the code that compiles.

The samples mark their teaching fragments:

    #region snippet:aggregate
    ...
    #endregion

A fragment may lie inside a bigger one (the markers of the inner one do not show in the outer).

and a Markdown file asks for one by name:

    <!-- snippet:koto/aggregate -->
    ```csharp
    (replaced on every run)
    ```
    <!-- /snippet -->

`koto/…` comes from samples/Shop, `bonus/…` from samples/Bonus, `plain/…` from samples/Shop.WithoutKoto, and `reply/…` is a whole file of
samples/Shop.Behaviour.Tests/Replies — an answer of the shop that a scenario compares with the real one.

    python3 scripts/sync-snippets.py            rewrite the Markdown files
    python3 scripts/sync-snippets.py --check    fail when a file is out of date (CI)
    python3 scripts/sync-snippets.py --json F   also write every snippet to F (used by the landing site)
"""
from __future__ import annotations

import json
import re
import sys
import textwrap
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent

SOURCES = {
    "koto": ROOT / "samples" / "Shop",
    "plain": ROOT / "samples" / "Shop.WithoutKoto",
    "bonus": ROOT / "samples" / "Bonus",
}

DOCUMENTS = [
    "README.md",
    "samples/README.md",
    "src/*/README.md",
    "skills/koto/SKILL.md",
    "skills/koto/references/*.md",
]

REPLIES = ROOT / "samples" / "Shop.Behaviour.Tests" / "Replies"

OPEN = re.compile(r"^[ \t]*#region snippet:(?P<name>[\w-]+)[ \t]*$")
CLOSE = re.compile(r"^[ \t]*#endregion\b")
ANY_REGION = re.compile(r"^[ \t]*#region\b")
SLOT = re.compile(r"(?P<open><!-- snippet:(?P<name>[\w/-]+) -->\n)(?P<body>.*?)(?P<close><!-- /snippet -->)", re.S)


def collect() -> dict[str, str]:
    snippets: dict[str, str] = {}
    for prefix, directory in SOURCES.items():
        for source in sorted(directory.rglob("*.cs")):
            if {"bin", "obj"} & set(source.parts):
                continue
            for name, body in fragments(source):
                name = f"{prefix}/{name}"
                if name in snippets:
                    sys.exit(f"snippet '{name}' is defined twice (second time in {source.relative_to(ROOT)})")
                snippets[name] = body
    for reply in sorted(REPLIES.glob("*.json")):
        snippets[f"reply/{reply.stem}"] = reply.read_text(encoding="utf-8").strip("\n")
    return snippets


def fragments(source: Path) -> list[tuple[str, str]]:
    """The marked fragments of one file. Every open fragment collects the lines up to its own #endregion."""
    found: list[tuple[str, str]] = []
    open_fragments: list[tuple[str | None, list[str]]] = []   # name is None for an ordinary #region
    for line in source.read_text(encoding="utf-8").splitlines():
        opening = OPEN.match(line)
        if opening or ANY_REGION.match(line):
            open_fragments.append((opening["name"] if opening else None, []))
            if opening:
                continue
        elif CLOSE.match(line) and open_fragments:
            name, lines = open_fragments.pop()
            if name is not None:
                found.append((name, textwrap.dedent("\n".join(lines)).strip("\n")))
                continue
        for name, lines in open_fragments:
            if name is not None:
                lines.append(line)
    if any(name is not None for name, _ in open_fragments):
        sys.exit(f"{source.relative_to(ROOT)}: a snippet region is not closed")
    return found


def render(document: Path, snippets: dict[str, str]) -> str:
    def fill(slot: re.Match[str]) -> str:
        name = slot["name"]
        if name not in snippets:
            sys.exit(f"{document.relative_to(ROOT)}: unknown snippet '{name}'. Known: {', '.join(sorted(snippets))}")
        language = "json" if name.startswith("reply/") else "csharp"
        return f"{slot['open']}```{language}\n{snippets[name]}\n```\n{slot['close']}"

    return SLOT.sub(fill, document.read_text(encoding="utf-8"))


def main() -> None:
    arguments = sys.argv[1:]
    check = "--check" in arguments
    snippets = collect()

    if "--json" in arguments:
        target = Path(arguments[arguments.index("--json") + 1])
        target.write_text(json.dumps(snippets, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    stale = []
    for pattern in DOCUMENTS:
        for document in sorted(ROOT.glob(pattern)):
            current = document.read_text(encoding="utf-8")
            updated = render(document, snippets)
            if updated == current:
                continue
            stale.append(str(document.relative_to(ROOT)))
            if not check:
                document.write_text(updated, encoding="utf-8")

    if check and stale:
        sys.exit("Snippets are out of date in: " + ", ".join(stale) + "\nRun: python3 scripts/sync-snippets.py")
    print(("out of date: " if check else "updated: ") + (", ".join(stale) or "nothing"))


if __name__ == "__main__":
    main()
