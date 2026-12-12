#!/usr/bin/env python3
"""Every name the skill shows in backticks is a name the code knows.

The skill is read by agents that write services: a type or a method it names and the library does not have
becomes a compile error in someone else's service. This script reads every inline code span (`…`) of
skills/koto/SKILL.md and skills/koto/references/*.md, outside fenced code blocks, and checks the names in it.

A span is a name reference when it is nothing but a C# reference, such as

    `Result`  `IDomainEventHandler<TEvent>`  `[NoHandler]`  `Result.Ok`  `AddKotoApplication()`
    `KotoApiOptions.Map<TException>`  `Errors.General.ValueIsRequired`

A span with a space, an operator or a statement (`return Result.Ok;`, `string?`) is code, not a reference, and is
skipped. In a reference every PascalCase segment outside the generic arguments must be known; an attribute
`[X]` is known as `X` or `XAttribute`. Generic arguments (`TEvent`, `TId`) are placeholders and are not checked.

A name is known when it appears in the code (comments and string literals removed) of src/ or samples/: what the
library declares, what the sample service declares (the recipes reuse `Order`, `OrderId`, …) and the framework
names the library itself compiles against (`TimeProvider`, `DbContext`). A name that lives only in a comment is not
known: that is how a removed type stays behind.

    python3 scripts/check-skill-names.py     exit 1 and print file:line name for every unknown name
"""
from __future__ import annotations

import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent

DOCUMENTS = ["skills/koto/SKILL.md", "skills/koto/references/*.md"]
# widget.md is about the koto-agent npm widget, another product: its names live in that repository.
NOT_CHECKED = {"skills/koto/references/widget.md"}
CODE = [ROOT / "src", ROOT / "samples"]

# Names the skill may show although no code in this repository uses them. Each one with the reason.
NOT_IN_CODE = {
    # Named to say they do not exist: "no `Unit`", "not `InvalidState`".
    "Unit": "Koto has no Unit type",
    "ErrorType": "Koto has no ErrorType enum",
    "EmailIsRequired": "a factory never returns 'required'",
    "InvalidState": "an error name the catalog must not use",
    # Framework members the library reaches only through other calls.
    "UseWolverine": "Wolverine's host builder call, where UseKotoDurableOutbox goes",
    "AddLogging": "Microsoft.Extensions.Logging registration, needed without the generic host",
    "GetDbConnection": "EF Core: the command's own connection for raw reads",
    "HotCold": "Marten's DaemonMode.HotCold",
    "User": "the ClaimsPrincipal property of an endpoint",
    # Wolverine's dead letter API, which the skill shows for replays; proven in
    # tests/Koto.Messaging.Wolverine.Postgres.Tests/Retries/OwnRetryPolicyTests.cs.
    "IMessageStore": "Wolverine's message store",
    "DeadLetters": "IMessageStore.DeadLetters",
    "ReplayMatchingAsync": "IMessageStore.DeadLetters.ReplayMatchingAsync",
    "Development": "the ASP.NET Core environment name, not code",
    # Wolverine's durability modes and saga type, named by the recovery line and the saga recipe of the skill.
    "Balanced": "Wolverine's DurabilityMode.Balanced, the default",
    "StaleNodeTimeout": "Wolverine's opts.Durability.StaleNodeTimeout",
    "Saga": "Wolverine's Saga base type, named as the road not to take",
    # The user's own code in a recipe that samples/Shop does not have.
    "MeetupFull": "the error-model example of Enrich<TError>: Shop enriches nothing",
    "Decide": "a synchronous method of the user's handler",
    "AwaitingHold": "the state of the intent in the saga recipe (saga probe), not in samples/Shop",
    "HoldRequested": "the integration event of the saga recipe (saga probe), not in samples/Shop",
}

FENCE = re.compile(r"^\s*(```|~~~)")
SPAN = re.compile(r"(?<!`)`([^`\n]+)`(?!`)")
SEGMENT = r"[A-Za-z_][A-Za-z0-9_]*(?:<[^<>]*(?:<[^<>]*>[^<>]*)*>)?(?:\(\))?"
REFERENCE = re.compile(rf"^\[?(?P<path>{SEGMENT}(?:\.{SEGMENT})*)\]?$")
GENERIC = re.compile(r"<[^<>]*(?:<[^<>]*>[^<>]*)*>")
PASCAL = re.compile(r"^[A-Z](?=[A-Za-z0-9]*[a-z])[A-Za-z0-9]*$")   # a capital, at least one lower-case letter: not KOTO001
COMMENT_OR_STRING = re.compile(
    r'//[^\n]*|/\*.*?\*/|@"(?:[^"]|"")*"|\$?"(?:\\.|[^"\\\n])*"|\'(?:\\.|[^\'\\\n])\'', re.S)
MSBUILD_PROPERTY = re.compile(r"<([A-Z][A-Za-z0-9]*)[\s>]")
FILE_NAME = re.compile(r"\.(cs|csproj|props|md|json|yml)$")
IDENTIFIER = re.compile(r"[A-Za-z_][A-Za-z0-9_]*")


def known_names() -> set[str]:
    names: set[str] = set()
    for project in [*ROOT.glob("src/**/*.csproj"), *ROOT.glob("src/**/*.props")]:
        names.update(MSBUILD_PROPERTY.findall(project.read_text(encoding="utf-8")))   # PackageReleaseNotes
    for directory in CODE:
        for source in directory.rglob("*.cs"):
            if {"bin", "obj"} & set(source.parts):
                continue
            code = COMMENT_OR_STRING.sub(" ", source.read_text(encoding="utf-8"))
            names.update(IDENTIFIER.findall(code))
    return names


def references(document: Path):
    """(line number, span, names to check) for every name reference outside fenced blocks."""
    fenced = False
    for number, line in enumerate(document.read_text(encoding="utf-8").splitlines(), start=1):
        if FENCE.match(line):
            fenced = not fenced
            continue
        if fenced:
            continue
        for span in SPAN.findall(line):
            reference = REFERENCE.match(span.strip())
            if not reference or FILE_NAME.search(span.strip()):   # `OrderErrors.cs` is a file
                continue
            segments = GENERIC.sub("", reference["path"]).replace("()", "").split(".")
            names = [segment for segment in segments if PASCAL.match(segment)]
            if names:
                yield number, span, names, span.strip().startswith("[")


def main() -> None:
    known = known_names() | set(NOT_IN_CODE)
    unknown: list[str] = []
    checked = 0
    for pattern in DOCUMENTS:
        for document in sorted(ROOT.glob(pattern)):
            if str(document.relative_to(ROOT)) in NOT_CHECKED:
                continue
            for number, span, names, attribute in references(document):
                checked += 1
                for name in names:
                    if name in known or (attribute and f"{name}Attribute" in known):
                        continue
                    unknown.append(f"{document.relative_to(ROOT)}:{number}: `{name}` (in `{span}`)")
    if unknown:
        sys.exit("Names in the skill that no code in src/ or samples/ has:\n  " + "\n  ".join(unknown)
                 + "\nFix the skill, or add the name to NOT_IN_CODE in scripts/check-skill-names.py with the reason.")
    print(f"skill names: {checked} references, all known")


if __name__ == "__main__":
    main()
