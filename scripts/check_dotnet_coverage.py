#!/usr/bin/env python3
"""Fail when a Cobertura report has any uncovered hand-written code.

The .NET CI gate uses the runtime XPlat Code Coverage collector, which writes
one Cobertura XML file per test run. This checker treats line and branch rates
as hard requirements: every included package, class, and method must be at
100%, and every line inside a method must have at least one hit. The gate also
fixes the expected assembly set: each package in ``EXPECTED_PACKAGES`` must
appear in the reports, so a collector that omits an assembly fails instead of
reporting a partial 100%. Only documented generated code is skipped: EF
compiled models (a `CompiledModels` directory segment) and source-generator
output (`/obj/` or a leading `obj/`).
"""

from __future__ import annotations

import argparse
import re
import sys
import xml.etree.ElementTree as ET
from dataclasses import dataclass
from pathlib import Path

_CONDITION_PATTERN = re.compile(r"^\s*(\d+)%\s*\((\d+)\s*/\s*(\d+)\)\s*$")

# Every assembly the gate must measure, using the Cobertura package name the
# collector emits (the assembly name). A collector that silently omits an
# assembly must fail the gate instead of producing a partial 100% report.
EXPECTED_PACKAGES = (
    "OcFleet.Core",
    "OcFleet.Diagnostics",
    "fleetctl",
    "fleetd",
    "oc-fleet-engine",
    "BoardPrototype.Core",
    "BoardPrototype",
    "BoardFixture",
)


@dataclass
class Counts:
    lines_covered: int = 0
    lines_total: int = 0
    branches_covered: int = 0
    branches_total: int = 0
    methods_covered: int = 0
    methods_total: int = 0

    def add(self, other: "Counts") -> None:
        self.lines_covered += other.lines_covered
        self.lines_total += other.lines_total
        self.branches_covered += other.branches_covered
        self.branches_total += other.branches_total
        self.methods_covered += other.methods_covered
        self.methods_total += other.methods_total


def _is_full(rate: str | None) -> bool:
    if rate is None:
        return False
    try:
        return float(rate) >= 1.0 - 1e-9
    except ValueError:
        return False


def _percent(covered: int, total: int) -> float:
    return 100.0 if total == 0 else covered * 100.0 / total


def _format_metric(covered: int, total: int) -> str:
    return f"{_percent(covered, total):8.2f}% ({covered}/{total})"


def is_generated(filename: str | None) -> bool:
    """Return True for the only two documented generated-code families.

    EF compiled models live in a directory segment named ``CompiledModels``.
    Match the segment, not a substring, so hand-written files such as
    ``src/MyCompiledModels/Foo.cs`` are still counted.
    """
    path = (filename or "").replace("\\", "/")
    parts = path.split("/")
    return (
        "CompiledModels" in parts[:-1]
        or "/obj/" in path
        or path.startswith("obj/")
    )


def _condition_counts(line: ET.Element) -> tuple[int, int]:
    """Return (covered, total) branch counts for one Cobertura line."""
    if (line.attrib.get("branch") or "").lower() != "true":
        return (0, 0)
    match = _CONDITION_PATTERN.match(line.attrib.get("condition-coverage", ""))
    if match is None:
        return (0, 1)
    return (int(match.group(2)), int(match.group(3)))


def _line_counts(lines: list[ET.Element]) -> tuple[int, int, int, int]:
    covered_lines = 0
    branches_covered = 0
    branches_total = 0
    for line in lines:
        if int(line.attrib.get("hits", "0")) > 0:
            covered_lines += 1
        covered, total = _condition_counts(line)
        branches_covered += covered
        branches_total += total
    return (covered_lines, len(lines), branches_covered, branches_total)


def _check_method(
    cls: ET.Element, method: ET.Element, failures: list[str]
) -> bool:
    lines = method.findall("./lines/line")
    if not lines:
        return False

    name = method.attrib.get("name", "<unnamed>")
    class_name = cls.attrib.get("name", "<unnamed>")
    filename = cls.attrib.get("filename", "<unknown>")
    covered, total, branches_covered, branches_total = _line_counts(lines)
    uncovered = [
        line.attrib.get("number", "?")
        for line in lines
        if int(line.attrib.get("hits", "0")) == 0
    ]
    all_lines_hit = covered == total

    problems: list[str] = []
    if not all_lines_hit:
        problems.append(f"uncovered line(s): {', '.join(uncovered)}")
    if branches_covered < branches_total:
        problems.append(f"branch coverage {branches_covered}/{branches_total}")
    if not _is_full(method.attrib.get("line-rate")):
        problems.append(f"declared line-rate={method.attrib.get('line-rate', 'missing')}")
    if not _is_full(method.attrib.get("branch-rate")):
        problems.append(f"declared branch-rate={method.attrib.get('branch-rate', 'missing')}")

    if problems:
        failures.append(
            f"method {class_name}.{name} ({filename}): " + "; ".join(problems)
        )
    return all_lines_hit


def _check_class(cls: ET.Element, failures: list[str]) -> Counts:
    counts = Counts()
    filename = cls.attrib.get("filename", "")
    if is_generated(filename):
        return counts

    name = cls.attrib.get("name", "<unnamed>")
    lines = cls.findall("./lines/line")
    covered, total, branches_covered, branches_total = _line_counts(lines)
    counts.lines_covered = covered
    counts.lines_total = total
    counts.branches_covered = branches_covered
    counts.branches_total = branches_total

    problems: list[str] = []
    if covered < total:
        problems.append(f"line coverage {covered}/{total}")
    if branches_covered < branches_total:
        problems.append(f"branch coverage {branches_covered}/{branches_total}")
    if not _is_full(cls.attrib.get("line-rate")):
        problems.append(f"declared line-rate={cls.attrib.get('line-rate', 'missing')}")
    if not _is_full(cls.attrib.get("branch-rate")):
        problems.append(f"declared branch-rate={cls.attrib.get('branch-rate', 'missing')}")
    if problems:
        failures.append(f"class {name} ({filename}): " + "; ".join(problems))

    for method in cls.findall("./methods/method"):
        covered_method = _check_method(cls, method, failures)
        if method.findall("./lines/line"):
            counts.methods_total += 1
            if covered_method:
                counts.methods_covered += 1

    return counts


def _check_report(path: Path, failures: list[str]) -> tuple[dict[str, Counts], int]:
    packages: dict[str, Counts] = {}
    classes_seen = 0
    try:
        root = ET.parse(path).getroot()
    except (ET.ParseError, OSError) as error:
        failures.append(f"report {path}: cannot parse: {error}")
        return (packages, classes_seen)

    for package in root.findall("./packages/package"):
        name = package.attrib.get("name", "<unnamed>")
        counts = packages.setdefault(name, Counts())
        classes = package.findall("./classes/class")
        classes_seen += len(classes)
        # Package attributes include generated files, so aggregate only the
        # included classes instead of trusting the package-level rates.
        if not any(is_generated(cls.attrib.get("filename")) for cls in classes):
            problems: list[str] = []
            if not _is_full(package.attrib.get("line-rate")):
                problems.append(
                    f"declared line-rate={package.attrib.get('line-rate', 'missing')}"
                )
            if not _is_full(package.attrib.get("branch-rate")):
                problems.append(
                    f"declared branch-rate={package.attrib.get('branch-rate', 'missing')}"
                )
            if problems:
                failures.append(f"package {name}: " + "; ".join(problems))
        for cls in classes:
            counts.add(_check_class(cls, failures))
    return (packages, classes_seen)


def check_coverage(directory: Path) -> tuple[dict[str, Counts], list[str], list[Path]]:
    failures: list[str] = []
    reports = sorted(directory.rglob("*.cobertura.xml")) if directory.is_dir() else []
    if not reports:
        return ({}, [f"no *.cobertura.xml reports found under {directory}"], [])

    packages: dict[str, Counts] = {}
    classes_seen = 0
    for report in reports:
        report_packages, report_classes = _check_report(report, failures)
        classes_seen += report_classes
        for name, counts in report_packages.items():
            packages.setdefault(name, Counts()).add(counts)

    if not packages or classes_seen == 0:
        failures.append("no packages or classes parsed from coverage reports")

    measured = ", ".join(sorted(packages)) or "none"
    for name in EXPECTED_PACKAGES:
        if name not in packages:
            failures.append(
                f"expected package {name} missing from coverage reports; "
                f"the collector did not measure this assembly (measured: {measured})"
            )

    for name, counts in packages.items():
        problems: list[str] = []
        if counts.lines_covered < counts.lines_total:
            problems.append(f"line coverage {counts.lines_covered}/{counts.lines_total}")
        if counts.branches_covered < counts.branches_total:
            problems.append(
                f"branch coverage {counts.branches_covered}/{counts.branches_total}"
            )
        if counts.methods_covered < counts.methods_total:
            problems.append(
                f"method coverage {counts.methods_covered}/{counts.methods_total}"
            )
        if problems:
            failures.append(f"package {name}: " + "; ".join(problems))

    return (packages, failures, reports)


def _print_table(packages: dict[str, Counts], totals: Counts) -> None:
    header = f"{'Package':<24}{'Line':>22}{'Branch':>22}{'Method':>22}"
    print(header)
    print("-" * len(header))
    for name in sorted(packages):
        counts = packages[name]
        print(
            f"{name:<24}"
            f"{_format_metric(counts.lines_covered, counts.lines_total):>22}"
            f"{_format_metric(counts.branches_covered, counts.branches_total):>22}"
            f"{_format_metric(counts.methods_covered, counts.methods_total):>22}"
        )
    print("-" * len(header))
    print(
        f"{'Total':<24}"
        f"{_format_metric(totals.lines_covered, totals.lines_total):>22}"
        f"{_format_metric(totals.branches_covered, totals.branches_total):>22}"
        f"{_format_metric(totals.methods_covered, totals.methods_total):>22}"
    )


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        description="Enforce 100% line, branch, and method coverage in Cobertura reports."
    )
    parser.add_argument(
        "directory",
        nargs="?",
        default="artifacts/coverage",
        help="directory to search recursively for *.cobertura.xml (default: artifacts/coverage)",
    )
    args = parser.parse_args(argv)

    directory = Path(args.directory)
    packages, failures, reports = check_coverage(directory)
    if not reports:
        print(f"Coverage check failed: {failures[0]}", file=sys.stderr)
        return 1

    totals = Counts()
    for counts in packages.values():
        totals.add(counts)

    print(f"Coverage reports: {len(reports)}")
    _print_table(packages, totals)

    if failures:
        sys.stdout.flush()
        print("\nCoverage check failed:", file=sys.stderr)
        for failure in failures:
            print(f"  - {failure}", file=sys.stderr)
        return 1

    print("\nCoverage is 100% for every included package, class, and method.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
