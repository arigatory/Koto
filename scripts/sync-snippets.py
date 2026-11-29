#!/usr/bin/env python3
"""Keeps the code in the documentation equal to the code that compiles.

The samples mark their teaching fragments:

    #region snippet:aggregate
    ...
    #endregion

and a Markdown file asks for one by name:

    <!-- snippet:koto/aggregate -->
    ```csharp
    (replaced on every run)
    ```
    <!-- /snippet -->

`koto/…` comes from samples/Shop, `plain/…` from samples/Shop.WithoutKoto.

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
}

DOCUMENTS = [
    "README.md",
    "samples/README.md",
    "src/*/README.md",
    "skills/koto/SKILL.md",
    "skills/koto/references/*.md",
]

REGION = re.compile(r"^[ \t]*#region snippet:(?P<name>[\w-]+)[ \t]*\n(?P<body>.*?)^[ \t]*#endregion[^\n]*\n", re.S | re.M)
SLOT = re.compile(r"(?P<open><!-- snippet:(?P<name>[\w/-]+) -->\n)(?P<body>.*?)(?P<close><!-- /snippet -->)", re.S)


def collect() -> dict[str, str]:
    snippets: dict[str, str] = {}
    for prefix, directory in SOURCES.items():
        for source in sorted(directory.rglob("*.cs")):
            if {"bin", "obj"} & set(source.parts):
                continue
            for match in REGION.finditer(source.read_text(encoding="utf-8")):
                name = f"{prefix}/{match['name']}"
                if name in snippets:
                    sys.exit(f"snippet '{name}' is defined twice (second time in {source.relative_to(ROOT)})")
                snippets[name] = textwrap.dedent(match["body"]).strip("\n")
    return snippets


def render(document: Path, snippets: dict[str, str]) -> str:
    def fill(slot: re.Match[str]) -> str:
        name = slot["name"]
        if name not in snippets:
            sys.exit(f"{document.relative_to(ROOT)}: unknown snippet '{name}'. Known: {', '.join(sorted(snippets))}")
        return f"{slot['open']}```csharp\n{snippets[name]}\n```\n{slot['close']}"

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
