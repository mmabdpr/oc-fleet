"""Arrange-Act-Assert tests for the Cobertura coverage checker."""

from __future__ import annotations

import io
import sys
import tempfile
import unittest
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import check_dotnet_coverage as checker


def line(number: int, hits: int = 1, branch: bool = False, condition: str | None = None) -> str:
    attributes = f'number="{number}" hits="{hits}" branch="{branch}"'
    if condition is not None:
        attributes += f' condition-coverage="{condition}"'
    return f"<line {attributes} />"


def method(
    name: str,
    lines: list[str],
    line_rate: str = "1",
    branch_rate: str = "1",
) -> str:
    body = "".join(lines)
    return (
        f'<method name="{name}" signature="()" '
        f'line-rate="{line_rate}" branch-rate="{branch_rate}">'
        f"<lines>{body}</lines></method>"
    )


def class_element(
    name: str,
    filename: str,
    lines: list[str],
    methods: list[str],
    line_rate: str = "1",
    branch_rate: str = "1",
) -> str:
    return (
        f'<class name="{name}" filename="{filename}" '
        f'line-rate="{line_rate}" branch-rate="{branch_rate}">'
        f"<methods>{''.join(methods)}</methods>"
        f"<lines>{''.join(lines)}</lines></class>"
    )


def report(
    classes: list[str],
    package: str = "OcFleet.Core",
    omitted: tuple[str, ...] = (),
) -> str:
    packages = "".join(
        f'<package name="{name}" line-rate="1" branch-rate="1">'
        f"<classes>{''.join(classes) if name == package else ''}</classes>"
        "</package>"
        for name in checker.EXPECTED_PACKAGES
        if name not in omitted
    )
    return (
        '<?xml version="1.0" encoding="utf-8"?>'
        '<coverage line-rate="1" branch-rate="1" version="1.9" timestamp="0">'
        f"<packages>{packages}</packages></coverage>"
    )


def run_checker(directory: Path) -> tuple[int, str, str]:
    stdout = io.StringIO()
    stderr = io.StringIO()
    with redirect_stdout(stdout), redirect_stderr(stderr):
        code = checker.main([str(directory)])
    return (code, stdout.getvalue(), stderr.getvalue())


class CheckDotnetCoverageTests(unittest.TestCase):
    def test_full_report_passes(self) -> None:
        # Arrange
        covered_line = line(10)
        fixture = report(
            [
                class_element(
                    "OcFleet.Core.Foo",
                    "src/Foo.cs",
                    [covered_line],
                    [method("Bar", [covered_line])],
                )
            ]
        )

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "coverage.cobertura.xml").write_text(fixture, encoding="utf-8")

            # Act
            code, stdout, stderr = run_checker(root)

        # Assert
        self.assertEqual(0, code, stderr)
        self.assertIn("100.00%", stdout)
        self.assertIn("Coverage is 100%", stdout)

    def test_missing_expected_package_fails(self) -> None:
        # Arrange
        covered_line = line(10)
        fixture = report(
            [
                class_element(
                    "OcFleet.Core.Foo",
                    "src/Foo.cs",
                    [covered_line],
                    [method("Bar", [covered_line])],
                )
            ],
            omitted=("fleetd",),
        )

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "coverage.cobertura.xml").write_text(fixture, encoding="utf-8")

            # Act
            code, _, stderr = run_checker(root)

        # Assert
        self.assertEqual(1, code)
        self.assertIn(
            "expected package fleetd missing from coverage reports", stderr
        )
        self.assertNotIn("expected package OcFleet.Core missing", stderr)

    def test_missing_app_assembly_package_fails(self) -> None:
        # Arrange
        covered_line = line(10)
        fixture = report(
            [
                class_element(
                    "BoardPrototype.Core.BoardClient",
                    "apps/board-prototype/BoardPrototype.Core/BoardClient.cs",
                    [covered_line],
                    [method("LoadInitial", [covered_line])],
                )
            ],
            package="BoardPrototype.Core",
            omitted=("BoardPrototype.Core",),
        )

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "coverage.cobertura.xml").write_text(fixture, encoding="utf-8")

            # Act
            code, _, stderr = run_checker(root)

        # Assert
        self.assertEqual(1, code)
        self.assertIn(
            "expected package BoardPrototype.Core missing from coverage reports",
            stderr,
        )

    def test_expected_packages_include_all_app_assemblies(self) -> None:
        # Arrange
        expected = {
            "BoardPrototype.Core",
            "BoardPrototype",
            "BoardFixture",
        }

        # Act
        actual = set(checker.EXPECTED_PACKAGES)

        # Assert
        self.assertTrue(expected.issubset(actual))

    def test_below_100_line_coverage_fails(self) -> None:
        # Arrange
        covered_line = line(10)
        uncovered_line = line(11, hits=0)
        fixture = report(
            [
                class_element(
                    "OcFleet.Core.Foo",
                    "src/Foo.cs",
                    [covered_line, uncovered_line],
                    [method("Bar", [covered_line, uncovered_line], line_rate="0.5")],
                    line_rate="0.5",
                )
            ]
        )

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "coverage.cobertura.xml").write_text(fixture, encoding="utf-8")

            # Act
            code, _, stderr = run_checker(root)

        # Assert
        self.assertEqual(1, code)
        self.assertIn("class OcFleet.Core.Foo", stderr)
        self.assertIn("line coverage 1/2", stderr)

    def test_below_100_branch_coverage_fails(self) -> None:
        # Arrange
        branching_line = line(10, branch=True, condition="50% (1/2)")
        fixture = report(
            [
                class_element(
                    "OcFleet.Core.Foo",
                    "src/Foo.cs",
                    [branching_line],
                    [method("Bar", [branching_line], branch_rate="0.5")],
                    branch_rate="0.5",
                )
            ]
        )

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "coverage.cobertura.xml").write_text(fixture, encoding="utf-8")

            # Act
            code, _, stderr = run_checker(root)

        # Assert
        self.assertEqual(1, code)
        self.assertIn("branch coverage 1/2", stderr)

    def test_method_with_uncovered_line_fails(self) -> None:
        # Arrange
        covered_line = line(10)
        uncovered_line = line(20, hits=0)
        fixture = report(
            [
                class_element(
                    "OcFleet.Core.Foo",
                    "src/Foo.cs",
                    [covered_line, uncovered_line],
                    [
                        method("Covered", [covered_line]),
                        method("Uncovered", [uncovered_line], line_rate="0", branch_rate="1"),
                    ],
                    line_rate="0.5",
                )
            ]
        )

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "coverage.cobertura.xml").write_text(fixture, encoding="utf-8")

            # Act
            code, _, stderr = run_checker(root)

        # Assert
        self.assertEqual(1, code)
        self.assertIn("method OcFleet.Core.Foo.Uncovered", stderr)
        self.assertIn("uncovered line(s): 20", stderr)

    def test_generated_compiled_models_and_obj_paths_are_ignored(self) -> None:
        # Arrange
        covered_line = line(10)
        generated_model = class_element(
            "OcFleet.Core.CompiledModels.GeneratedModel",
            "OcFleet.Core/CompiledModels/GeneratedModel.cs",
            [line(99, hits=0)],
            [method("Create", [line(99, hits=0)], line_rate="0")],
            line_rate="0",
            branch_rate="0",
        )
        generated_source = class_element(
            "OcFleet.Core.GeneratedRegex",
            "obj/Release/net11.0/generated/Regex.g.cs",
            [line(42, hits=0)],
            [method("Match", [line(42, hits=0)], line_rate="0")],
            line_rate="0",
            branch_rate="0",
        )
        hand_written = class_element(
            "OcFleet.Core.Foo",
            "src/Foo.cs",
            [covered_line],
            [method("Bar", [covered_line])],
        )
        fixture = report([generated_model, generated_source, hand_written])

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "coverage.cobertura.xml").write_text(fixture, encoding="utf-8")

            # Act
            code, stdout, stderr = run_checker(root)

        # Assert
        self.assertEqual(0, code, stderr)
        self.assertIn("Coverage is 100%", stdout)
        self.assertIn("100.00% (1/1)", stdout)

    def test_report_without_packages_fails(self) -> None:
        # Arrange
        fixture = (
            '<?xml version="1.0" encoding="utf-8"?>'
            '<coverage line-rate="1" branch-rate="1" version="1.9" timestamp="0">'
            "<packages /></coverage>"
        )

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "coverage.cobertura.xml").write_text(fixture, encoding="utf-8")

            # Act
            code, _, stderr = run_checker(root)

        # Assert
        self.assertEqual(1, code)
        self.assertIn("no packages or classes parsed from coverage reports", stderr)

    def test_compiled_models_substring_does_not_hide_hand_written_code(self) -> None:
        # Arrange
        covered_line = line(10)
        uncovered_line = line(11, hits=0)
        hand_written = class_element(
            "OcFleet.Core.HandWritten",
            "src/MyCompiledModels/Foo.cs",
            [covered_line, uncovered_line],
            [method("Bar", [covered_line, uncovered_line], line_rate="0.5")],
            line_rate="0.5",
        )
        generated_model = class_element(
            "OcFleet.Core.CompiledModels.GeneratedModel",
            "OcFleet.Core/CompiledModels/GeneratedModel.cs",
            [line(99, hits=0)],
            [method("Create", [line(99, hits=0)], line_rate="0")],
            line_rate="0",
            branch_rate="0",
        )
        fixture = report([hand_written, generated_model])

        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "coverage.cobertura.xml").write_text(fixture, encoding="utf-8")

            # Act
            code, _, stderr = run_checker(root)

        # Assert
        self.assertEqual(1, code)
        self.assertIn(
            "class OcFleet.Core.HandWritten (src/MyCompiledModels/Foo.cs)", stderr
        )
        self.assertNotIn("GeneratedModel", stderr)

    def test_missing_report_fails(self) -> None:
        # Arrange
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)

            # Act
            code, _, stderr = run_checker(root)

        # Assert
        self.assertEqual(1, code)
        self.assertIn("no *.cobertura.xml reports found", stderr)


if __name__ == "__main__":
    unittest.main()
