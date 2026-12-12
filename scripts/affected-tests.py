#!/usr/bin/env python3
"""The test projects a change can break: the ones that reference a changed project, directly or through others.

    python3 scripts/affected-tests.py              changes not committed yet (staged, unstaged, untracked)
    python3 scripts/affected-tests.py <ref>        the same plus the commits since <ref> (e.g. main)

Prints one test project path per line. A change outside any project (Directory.Build.props, Koto.slnx, tests/Shared
linked into several projects…) that can touch every project prints all of them; a change only to docs, the skill or
scripts prints nothing; so does a change to a README.
"""
from __future__ import annotations

import re
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent

# Files that build every project: a change to them can break any test.
EVERYTHING = {"Directory.Build.props", "Directory.Packages.props", "Koto.slnx", "global.json", "NuGet.config",
              "src/Directory.Build.props", "tests/Directory.Build.props"}


def git(*args: str) -> list[str]:
    out = subprocess.run(["git", *args], cwd=ROOT, check=True, capture_output=True, text=True).stdout
    return [line for line in out.splitlines() if line]


def changed_files(since: str | None) -> set[str]:
    files = set(git("diff", "--name-only", "HEAD"))
    files |= set(git("ls-files", "--others", "--exclude-standard"))
    if since:
        base = git("merge-base", since, "HEAD")[0]
        files |= set(git("diff", "--name-only", base, "HEAD"))
    return files


def references(msbuild: Path) -> set[Path]:
    """What a project file, or a file it imports, names: projects, compiled and copied files, the imports."""
    refs = set()
    text = msbuild.read_text().replace("$(MSBuildThisFileDirectory)", "")
    for element, value in re.findall(r'<(ProjectReference|Compile|None|Import)\s+(?:Include|Project)="([^"$]+)"', text):
        path = (msbuild.parent / value.replace("\\", "/")).resolve()
        refs.add(path)
        if element == "Import" and path.is_file():
            refs |= references(path)
    return refs


def projects() -> dict[Path, set[Path]]:
    """Every project of the repository with the projects and the linked files it compiles."""
    result: dict[Path, set[Path]] = {}
    for csproj in ROOT.glob("**/*.csproj"):
        if any(part in {"bin", "obj", ".claude"} for part in csproj.relative_to(ROOT).parts):
            continue
        result[csproj.resolve()] = references(csproj)
    return result


def main() -> int:
    since = sys.argv[1] if len(sys.argv) > 1 else None
    files = changed_files(since)
    graph = projects()
    tests = sorted(p for p in graph if "Microsoft.NET.Test.Sdk" in p.read_text())

    if any(f in EVERYTHING for f in files):
        print("\n".join(str(t.relative_to(ROOT)) for t in tests))
        return 0

    touched: set[Path] = set()
    for name in files:
        if name.endswith(".md"):    # a package README changes no test
            continue
        path = (ROOT / name).resolve()
        owner = next((p for p in graph if p.parent in path.parents), None)
        if owner is not None:
            touched.add(owner)
        # A file linked into projects (<Compile Include="..\Shared\…">) belongs to each of them.
        touched |= {p for p, refs in graph.items() if path in refs}

    def reaches(project: Path, seen: set[Path]) -> bool:
        if project in touched:
            return True
        for ref in graph.get(project, ()):
            if ref.suffix == ".csproj" and ref not in seen:
                seen.add(ref)
                if reaches(ref, seen):
                    return True
        return False

    for test in tests:
        if reaches(test, set()):
            print(test.relative_to(ROOT))
    return 0


if __name__ == "__main__":
    sys.exit(main())
