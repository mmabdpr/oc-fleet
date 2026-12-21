"""State-based unit tests for the local VM policy, audit records, and run lock."""

from __future__ import annotations

import base64
import json
import os
import stat
import sys
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from scripts.test_ui_vm import DEFAULT_ALLOWED, TempMixin  # noqa: E402
from ui_vm import audit, policy  # noqa: E402
from ui_vm.audit import (  # noqa: E402
    AuditSinkError,
    JsonlAuditLog,
    intent_record,
    outcome_record,
    run_audit_path,
    utc_timestamp,
)
from ui_vm.lock import VmRunLock  # noqa: E402
from ui_vm.model import CommandResult, UiVmError, redact_text  # noqa: E402
from ui_vm.policy import (  # noqa: E402
    PolicyFileReader,
    VmPolicyError,
    VmTargetPolicy,
    main_checkout_root,
    parse_policy,
    resolve_policy_path,
)


class VmPolicyTests(TempMixin, unittest.TestCase):
    def test_parse_policy_accepts_three_distinct_allowed_vms_with_one_selected(self) -> None:
        # Arrange
        document = {
            "driver": "parallels",
            "selected": "selected-vm",
            "allowed": ["selected-vm", "allowed-two", "allowed-three"],
        }

        # Act
        parsed = parse_policy(document)

        # Assert
        self.assertEqual(
            parsed,
            VmTargetPolicy(
                "parallels",
                "selected-vm",
                ("selected-vm", "allowed-two", "allowed-three"),
            ),
        )

    def test_parse_policy_rejects_non_object_document(self) -> None:
        # Act
        with self.assertRaises(VmPolicyError) as caught:
            parse_policy([])

        # Assert
        self.assertIn("must be a JSON object", str(caught.exception))

    def test_parse_policy_rejects_missing_or_extra_keys(self) -> None:
        # Act
        with self.assertRaises(VmPolicyError) as caught:
            parse_policy({"driver": "parallels", "selected": "selected-vm"})

        # Assert
        self.assertIn("exactly driver, selected, and allowed", str(caught.exception))

    def test_parse_policy_rejects_unsupported_driver(self) -> None:
        # Arrange
        document = {"driver": "qemu", "selected": "selected-vm", "allowed": list(DEFAULT_ALLOWED)}

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            parse_policy(document)

        # Assert
        self.assertIn("driver must be 'parallels'", str(caught.exception))

    def test_parse_policy_rejects_blank_selected(self) -> None:
        # Arrange
        document = {"driver": "parallels", "selected": "  ", "allowed": list(DEFAULT_ALLOWED)}

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            parse_policy(document)

        # Assert
        self.assertIn("selected must be a non-empty string", str(caught.exception))

    def test_parse_policy_rejects_non_string_selected(self) -> None:
        # Arrange
        document = {"driver": "parallels", "selected": 7, "allowed": list(DEFAULT_ALLOWED)}

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            parse_policy(document)

        # Assert
        self.assertIn("selected must be a non-empty string", str(caught.exception))

    def test_parse_policy_rejects_allowed_with_wrong_length(self) -> None:
        # Arrange
        document = {"driver": "parallels", "selected": "selected-vm", "allowed": ["selected-vm"]}

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            parse_policy(document)

        # Assert
        self.assertIn("allowed must list exactly 3 assigned VMs", str(caught.exception))

    def test_parse_policy_rejects_non_list_allowed(self) -> None:
        # Arrange
        document = {"driver": "parallels", "selected": "selected-vm", "allowed": "selected-vm"}

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            parse_policy(document)

        # Assert
        self.assertIn("allowed must list exactly 3 assigned VMs", str(caught.exception))

    def test_parse_policy_rejects_blank_allowed_entry(self) -> None:
        # Arrange
        document = {
            "driver": "parallels",
            "selected": "selected-vm",
            "allowed": ["selected-vm", "", "allowed-three"],
        }

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            parse_policy(document)

        # Assert
        self.assertIn("allowed entries must be non-empty strings", str(caught.exception))

    def test_parse_policy_rejects_duplicate_allowed_entries(self) -> None:
        # Arrange
        document = {
            "driver": "parallels",
            "selected": "selected-vm",
            "allowed": ["selected-vm", "allowed-two", "allowed-two"],
        }

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            parse_policy(document)

        # Assert
        self.assertIn("allowed VM names must be distinct", str(caught.exception))

    def test_parse_policy_rejects_selected_outside_allowed(self) -> None:
        # Arrange
        document = {
            "driver": "parallels",
            "selected": "selected-vm",
            "allowed": ["allowed-one", "allowed-two", "allowed-three"],
        }

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            parse_policy(document)

        # Assert
        self.assertIn("selected VM must be one of the allowed VMs", str(caught.exception))

    def test_git_marker_read_failure_is_fail_closed(self) -> None:
        # Arrange
        marker = self.make_temp()

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            policy._git_file_path(marker)

        # Assert
        self.assertIn("cannot read git marker", str(caught.exception))

    def test_git_marker_empty_file_is_rejected(self) -> None:
        # Arrange
        marker = self.make_temp() / ".git"
        marker.write_text("", encoding="utf-8")

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            policy._git_file_path(marker)

        # Assert
        self.assertIn("does not contain a gitdir path", str(caught.exception))

    def test_git_marker_without_gitdir_prefix_is_rejected(self) -> None:
        # Arrange
        marker = self.make_temp() / ".git"
        marker.write_text("not-a-gitdir\n", encoding="utf-8")

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            policy._git_file_path(marker)

        # Assert
        self.assertIn("does not contain a gitdir path", str(caught.exception))

    def test_git_marker_without_path_is_rejected(self) -> None:
        # Arrange
        marker = self.make_temp() / ".git"
        marker.write_text("gitdir:   \n", encoding="utf-8")

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            policy._git_file_path(marker)

        # Assert
        self.assertIn("empty gitdir path", str(caught.exception))

    def test_relative_gitdir_marker_resolves_from_marker_directory(self) -> None:
        # Arrange
        directory = self.make_temp()
        marker = directory / ".git"
        marker.write_text("gitdir: repo/.git\n", encoding="utf-8")

        # Act
        resolved = policy._git_file_path(marker)

        # Assert
        self.assertEqual(resolved, (directory / "repo" / ".git").resolve())

    def test_absolute_gitdir_marker_is_used_directly(self) -> None:
        # Arrange
        marker = self.make_temp() / ".git"
        marker.write_text("gitdir: /tmp/example-gitdir\n", encoding="utf-8")

        # Act
        resolved = policy._git_file_path(marker)

        # Assert
        self.assertEqual(resolved, Path("/tmp/example-gitdir").resolve())

    def test_main_checkout_root_returns_checkout_with_git_directory(self) -> None:
        # Arrange
        checkout = self.make_temp()
        (checkout / ".git").mkdir()

        # Act
        resolved = main_checkout_root(checkout)

        # Assert
        self.assertEqual(resolved, checkout.resolve())

    def test_main_checkout_root_walks_up_from_child_directory(self) -> None:
        # Arrange
        checkout = self.make_temp()
        (checkout / ".git").mkdir()
        child = checkout / "nested" / "child"
        child.mkdir(parents=True)

        # Act
        resolved = main_checkout_root(child)

        # Assert
        self.assertEqual(resolved, checkout.resolve())

    def test_main_checkout_root_falls_back_to_start_without_git_marker(self) -> None:
        # Arrange
        plain = self.make_temp()

        # Act
        resolved = main_checkout_root(plain)

        # Assert
        self.assertEqual(resolved, plain.resolve())

    def make_linked_worktree(self) -> tuple[Path, Path, Path]:
        base = self.make_temp()
        main = base / "main"
        gitdir = main / ".git" / "worktrees" / "linked"
        gitdir.mkdir(parents=True)
        (gitdir / "commondir").write_text("../..\n", encoding="utf-8")
        worktree = base / "linked"
        worktree.mkdir()
        (worktree / ".git").write_text(
            "gitdir: ../main/.git/worktrees/linked\n",
            encoding="utf-8",
        )
        return main, worktree, gitdir

    def test_main_checkout_root_resolves_linked_worktree_to_main_checkout(self) -> None:
        # Arrange
        main, worktree, _ = self.make_linked_worktree()

        # Act
        resolved = main_checkout_root(worktree)

        # Assert
        self.assertEqual(resolved, main.resolve())

    def test_main_checkout_root_rejects_linked_worktree_without_commondir(self) -> None:
        # Arrange
        base = self.make_temp()
        gitdir = base / "escaped-gitdir"
        gitdir.mkdir()
        worktree = base / "linked"
        worktree.mkdir()
        (worktree / ".git").write_text(f"gitdir: {gitdir}\n", encoding="utf-8")

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            main_checkout_root(worktree)

        # Assert
        self.assertIn("cannot resolve the main checkout", str(caught.exception))

    def test_main_checkout_root_rejects_empty_commondir(self) -> None:
        # Arrange
        base = self.make_temp()
        gitdir = base / "gitdir"
        gitdir.mkdir()
        (gitdir / "commondir").write_text("   \n", encoding="utf-8")
        worktree = base / "linked"
        worktree.mkdir()
        (worktree / ".git").write_text(f"gitdir: {gitdir}\n", encoding="utf-8")

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            main_checkout_root(worktree)

        # Assert
        self.assertIn("commondir", str(caught.exception))
        self.assertIn("is empty", str(caught.exception))

    def test_main_checkout_root_rejects_unreadable_commondir(self) -> None:
        # Arrange
        base = self.make_temp()
        gitdir = base / "gitdir"
        gitdir.mkdir()
        common_file = gitdir / "commondir"
        common_file.write_text("../..\n", encoding="utf-8")
        worktree = base / "linked"
        worktree.mkdir()
        marker_text = f"gitdir: {gitdir}\n"
        (worktree / ".git").write_text(marker_text, encoding="utf-8")

        class UnreadableCommonDir:
            def read_text(self, path: Path) -> str:
                if path.name == "commondir":
                    raise OSError("permission denied")
                return path.read_text(encoding="utf-8")

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            main_checkout_root(worktree, files=UnreadableCommonDir())

        # Assert
        self.assertIn("cannot read git commondir", str(caught.exception))

    def test_main_checkout_root_rejects_commondir_not_named_git(self) -> None:
        # Arrange
        base = self.make_temp()
        gitdir = base / "gitdir"
        gitdir.mkdir()
        common = base / "not-git"
        common.mkdir()
        (gitdir / "commondir").write_text(f"{common}\n", encoding="utf-8")
        worktree = base / "linked"
        worktree.mkdir()
        (worktree / ".git").write_text(f"gitdir: {gitdir}\n", encoding="utf-8")

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            main_checkout_root(worktree)

        # Assert
        self.assertIn("is not a .git directory", str(caught.exception))

    def test_resolve_policy_path_uses_default_in_main_checkout(self) -> None:
        # Arrange
        main = self.make_temp()

        # Act
        path = resolve_policy_path(main, {})

        # Assert
        self.assertEqual(path, main / ".fleet" / "vm-targets.json")

    def test_resolve_policy_path_rejects_relative_environment_override(self) -> None:
        # Arrange
        main = self.make_temp()

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            resolve_policy_path(main, {"OC_FLEET_VM_TARGETS": "local/policy.json"})

        # Assert
        self.assertIn("sole VM assignment authority", str(caught.exception))

    def test_resolve_policy_path_rejects_absolute_environment_override(self) -> None:
        # Arrange
        main = self.make_temp()
        override = self.make_temp() / "policy.json"

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            resolve_policy_path(main, {"OC_FLEET_VM_TARGETS": str(override)})

        # Assert
        self.assertIn("sole VM assignment authority", str(caught.exception))

    def test_resolve_policy_path_rejects_whitespace_environment_override(self) -> None:
        # Arrange
        main = self.make_temp()

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            resolve_policy_path(main, {"OC_FLEET_VM_TARGETS": "   "})

        # Assert
        self.assertIn("sole VM assignment authority", str(caught.exception))

    def test_resolve_policy_path_accepts_empty_environment_override_as_unset(self) -> None:
        # Arrange
        main = self.make_temp()

        # Act
        path = resolve_policy_path(main, {"OC_FLEET_VM_TARGETS": ""})

        # Assert
        self.assertEqual(path, main / ".fleet" / "vm-targets.json")

    def test_parse_policy_rejects_option_like_selected_name(self) -> None:
        # Arrange
        document = {"driver": "parallels", "selected": "--list", "allowed": list(DEFAULT_ALLOWED)}

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            parse_policy(document)

        # Assert
        self.assertIn("option-like VM name", str(caught.exception))

    def test_parse_policy_rejects_surrounding_whitespace_in_name(self) -> None:
        # Arrange
        document = {"driver": "parallels", "selected": " selected-vm ", "allowed": list(DEFAULT_ALLOWED)}

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            parse_policy(document)

        # Assert
        self.assertIn("whitespace or control characters", str(caught.exception))

    def test_parse_policy_accepts_embedded_ordinary_spaces_in_name(self) -> None:
        # Arrange
        names = ("Assigned VM One", "Assigned VM Two", "Assigned VM Three")
        document = {"driver": "parallels", "selected": names[0], "allowed": list(names)}

        # Act
        loaded = parse_policy(document)

        # Assert
        self.assertEqual(loaded.selected, "Assigned VM One")
        self.assertEqual(loaded.allowed, names)

    def test_parse_policy_rejects_non_space_internal_whitespace_in_name(self) -> None:
        # Arrange
        document = {
            "driver": "parallels",
            "selected": "Assigned\u00a0VM",
            "allowed": ["Assigned\u00a0VM", "Assigned VM Two", "Assigned VM Three"],
        }

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            parse_policy(document)

        # Assert
        self.assertIn("whitespace or control characters", str(caught.exception))

    def test_parse_policy_rejects_template_name(self) -> None:
        # Arrange
        document = {"driver": "parallels", "selected": "selected-vm", "allowed": ["base-template", "allowed-two", "allowed-three"]}

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            parse_policy(document)

        # Assert
        self.assertIn("template VM name", str(caught.exception))

    def test_policy_file_reader_loads_valid_file(self) -> None:
        # Arrange
        path = self.make_temp() / "vm-targets.json"
        path.write_text(
            json.dumps(
                {
                    "driver": "parallels",
                    "selected": "selected-vm",
                    "allowed": list(DEFAULT_ALLOWED),
                }
            ),
            encoding="utf-8",
        )
        reader = PolicyFileReader(path)

        # Act
        parsed = reader.load()

        # Assert
        self.assertEqual(parsed.selected, "selected-vm")

    def test_policy_file_reader_rejects_missing_file(self) -> None:
        # Arrange
        reader = PolicyFileReader(self.make_temp() / "missing.json")

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            reader.load()

        # Assert
        self.assertIn("cannot read VM target policy", str(caught.exception))

    def test_policy_file_reader_rejects_invalid_utf8(self) -> None:
        # Arrange
        path = self.make_temp() / "vm-targets.json"
        path.write_bytes(b"\xff\xfe")
        reader = PolicyFileReader(path)

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            reader.load()

        # Assert
        self.assertIn("cannot read VM target policy", str(caught.exception))

    def test_policy_file_reader_rejects_invalid_json(self) -> None:
        # Arrange
        path = self.make_temp() / "vm-targets.json"
        path.write_text("{not-json", encoding="utf-8")
        reader = PolicyFileReader(path)

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            reader.load()

        # Assert
        self.assertIn("is not valid JSON", str(caught.exception))

    def test_policy_file_reader_rejects_invalid_schema(self) -> None:
        # Arrange
        path = self.make_temp() / "vm-targets.json"
        path.write_text(
            json.dumps(
                {
                    "driver": "qemu",
                    "selected": "selected-vm",
                    "allowed": list(DEFAULT_ALLOWED),
                }
            ),
            encoding="utf-8",
        )
        reader = PolicyFileReader(path)

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            reader.load()

        # Assert
        self.assertIn("driver must be 'parallels'", str(caught.exception))

    def _policy_text(self, selected: str = "selected-vm") -> str:
        return json.dumps(
            {
                "driver": "parallels",
                "selected": selected,
                "allowed": list(DEFAULT_ALLOWED),
            }
        )

    def test_policy_file_reader_rejects_symlinked_policy_directory(self) -> None:
        # Arrange
        base = self.make_temp()
        outside = self.make_temp()
        (outside / "vm-targets.json").write_text(self._policy_text(), encoding="utf-8")
        alias = base / "policy"
        alias.symlink_to(outside, target_is_directory=True)
        reader = PolicyFileReader(alias / "vm-targets.json")

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            reader.load()

        # Assert
        self.assertIn("must not be a symlink", str(caught.exception))

    def test_policy_file_reader_rejects_non_directory_policy_parent(self) -> None:
        # Arrange
        base = self.make_temp()
        parent = base / "not-a-directory"
        parent.write_text("occupied", encoding="utf-8")
        reader = PolicyFileReader(parent / "vm-targets.json")

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            reader.load()

        # Assert
        self.assertIn("is not a directory", str(caught.exception))

    def test_policy_file_reader_rejects_symlinked_policy_file(self) -> None:
        # Arrange
        base = self.make_temp()
        real = base / "real.json"
        real.write_text(self._policy_text(), encoding="utf-8")
        link = base / "vm-targets.json"
        link.symlink_to(real)
        reader = PolicyFileReader(link)

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            reader.load()

        # Assert
        self.assertIn("must not be a symlink", str(caught.exception))

    def test_policy_file_reader_rejects_a_directory_policy_path(self) -> None:
        # Arrange
        path = self.make_temp() / "vm-targets.json"
        path.mkdir()
        reader = PolicyFileReader(path)

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            reader.load()

        # Assert
        self.assertIn("must be a regular file", str(caught.exception))

    def test_policy_file_reader_reloads_after_atomic_path_replacement(self) -> None:
        # Arrange
        base = self.make_temp()
        path = base / "vm-targets.json"
        path.write_text(self._policy_text("selected-vm"), encoding="utf-8")
        reader = PolicyFileReader(path)
        self.assertEqual(reader.load().selected, "selected-vm")
        replacement = base / "replacement.json"
        replacement.write_text(self._policy_text("allowed-two"), encoding="utf-8")
        os.replace(replacement, path)

        # Act
        loaded = reader.load()

        # Assert
        self.assertEqual(loaded.selected, "allowed-two")

    def test_policy_file_reader_rejects_a_symlink_replacement_after_loading(self) -> None:
        # Arrange
        base = self.make_temp()
        path = base / "vm-targets.json"
        path.write_text(self._policy_text(), encoding="utf-8")
        reader = PolicyFileReader(path)
        self.assertEqual(reader.load().selected, "selected-vm")
        outside = base / "outside.json"
        outside.write_text(self._policy_text("allowed-two"), encoding="utf-8")
        path.unlink()
        path.symlink_to(outside)

        # Act
        with self.assertRaises(VmPolicyError) as caught:
            reader.load()

        # Assert
        self.assertIn("must not be a symlink", str(caught.exception))


class AuditRecordTests(TempMixin, unittest.TestCase):
    def test_utc_timestamp_is_iso_utc_with_milliseconds_and_z_suffix(self) -> None:
        # Act
        stamp = utc_timestamp()

        # Assert
        self.assertRegex(stamp, r"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$")

    def test_run_audit_path_places_run_id_under_root(self) -> None:
        # Arrange
        root = self.make_temp()

        # Act
        path = run_audit_path(root, "run-42")

        # Assert
        self.assertEqual(path, root / "run-42.jsonl")

    def test_run_audit_path_rejects_path_separators_and_traversal(self) -> None:
        # Arrange
        root = self.make_temp()

        # Act
        with self.assertRaises(AuditSinkError) as caught:
            run_audit_path(root, "../escape")

        # Assert
        self.assertIn("not one path component", str(caught.exception))

    def test_run_audit_path_rejects_empty_and_period_run_ids(self) -> None:
        # Arrange
        root = self.make_temp()

        # Act
        with self.assertRaises(AuditSinkError) as caught:
            run_audit_path(root, "")

        # Assert
        self.assertIn("not one path component", str(caught.exception))

    def test_encode_stream_keeps_utf8_text_without_nul(self) -> None:
        # Act
        text, withheld, redacted = audit._encode_stream(b"safe text")

        # Assert
        self.assertEqual(text, "safe text")
        self.assertFalse(withheld)
        self.assertFalse(redacted)

    def test_encode_stream_withholds_opaque_invalid_utf8_bytes(self) -> None:
        # Act
        text, withheld, redacted = audit._encode_stream(b"\xff\x00raw")

        # Assert
        self.assertIsNone(text)
        self.assertTrue(withheld)
        self.assertFalse(redacted)

    def test_encode_stream_withholds_nul_text(self) -> None:
        # Act
        text, withheld, redacted = audit._encode_stream(b"a\x00b")

        # Assert
        self.assertIsNone(text)
        self.assertTrue(withheld)
        self.assertFalse(redacted)

    def test_encode_stream_redacts_credentials_before_logging(self) -> None:
        # Act
        text, withheld, redacted = audit._encode_stream(
            b"password=hunter2 Authorization: Bearer abc.def token: top-secret"
        )

        # Assert
        self.assertFalse(withheld)
        self.assertTrue(redacted)
        self.assertNotIn("hunter2", text or "")
        self.assertNotIn("abc.def", text or "")
        self.assertNotIn("top-secret", text or "")

    def test_encode_stream_redacts_escaped_multiword_json_document(self) -> None:
        # Arrange
        payload = b'{"password": "alpha \\"beta\\" gamma"}'

        # Act
        text, withheld, redacted = audit._encode_stream(payload)

        # Assert
        self.assertFalse(withheld)
        self.assertTrue(redacted)
        assert text is not None
        self.assertIn("<redacted>", text)
        for secret in ("alpha", "beta", "gamma"):
            self.assertNotIn(secret, text)

    def test_encode_stream_redacts_escaped_multiword_json_fragment(self) -> None:
        # Arrange
        payload = b'event {"token": "multi \\"word\\" secret"} end'

        # Act
        text, withheld, redacted = audit._encode_stream(payload)

        # Assert
        self.assertFalse(withheld)
        self.assertTrue(redacted)
        assert text is not None
        self.assertIn("<redacted>", text)
        for secret in ("multi", "word", "secret"):
            self.assertNotIn(secret, text)

    def test_encode_stream_withholds_ambiguous_nested_json_credentials(self) -> None:
        # Arrange
        payload = b'prefix {"password": {"nested": "secret"}}'

        # Act
        text, withheld, redacted = audit._encode_stream(payload)

        # Assert
        self.assertIsNone(text)
        self.assertTrue(withheld)
        self.assertFalse(redacted)

    def test_encode_stream_withholds_missing_json_credential_value(self) -> None:
        # Arrange
        payload = b'prefix {"password": }'

        # Act
        text, withheld, redacted = audit._encode_stream(payload)

        # Assert
        self.assertIsNone(text)
        self.assertTrue(withheld)
        self.assertFalse(redacted)

    def test_encode_stream_falls_back_when_json_document_is_malformed(self) -> None:
        # Arrange
        payload = b'{"password": "unterminated}'

        # Act
        text, withheld, redacted = audit._encode_stream(payload)

        # Assert
        self.assertFalse(withheld)
        self.assertTrue(redacted)
        assert text is not None
        self.assertIn("<redacted>", text)
        self.assertNotIn("unterminated", text)

    def test_encode_stream_preserves_unchanged_json_document_text(self) -> None:
        # Arrange
        payload = b'{ "State": "running" }'

        # Act
        text, withheld, redacted = audit._encode_stream(payload)

        # Assert
        self.assertEqual(text, payload.decode("utf-8"))
        self.assertFalse(withheld)
        self.assertFalse(redacted)

    def test_redact_text_replaces_ambiguous_credential_output(self) -> None:
        # Arrange
        text = 'prefix {"password": {"nested": "secret"}}'

        # Act
        redacted = redact_text(text)

        # Assert
        self.assertEqual(redacted, "<redacted>")

    def test_safe_stream_bytes_withholds_opaque_metadata(self) -> None:
        # Act
        safe = audit.safe_stream_bytes(b"\xffraw")

        # Assert
        self.assertEqual(safe, b"[withheld opaque output: 4 bytes]\n")

    def test_safe_stream_bytes_redacts_text(self) -> None:
        # Act
        safe = audit.safe_stream_bytes(b"token=secret-value")

        # Assert
        self.assertEqual(safe, b"token=<redacted>")

    def test_redact_argv_masks_flag_values_and_embedded_secrets(self) -> None:
        # Act
        redacted = audit.redact_argv(
            ["prlctl", "--password", "hunter2", "--api-key=abc", "https://user:pass@example.test/?token=xyz"]
        )

        # Assert
        self.assertEqual(redacted[0], "prlctl")
        self.assertEqual(redacted[1], "--password")
        self.assertEqual(redacted[2], "<redacted>")
        self.assertNotIn("abc", redacted[3])
        self.assertNotIn("pass", redacted[4])
        self.assertNotIn("xyz", redacted[4])

    def test_redact_argv_masks_multiword_values_until_next_option(self) -> None:
        # Act
        redacted = audit.redact_argv(
            ["tool", "--password", "multi", "word", "secret", "--verbose", "file.txt"]
        )

        # Assert
        self.assertEqual(
            redacted,
            ["tool", "--password", "<redacted>", "<redacted>", "<redacted>", "--verbose", "file.txt"],
        )

    def test_intent_record_contains_full_command_context(self) -> None:
        # Act
        record = intent_record(
            timestamp="2026-01-01T00:00:00.000Z",
            run_id="run-1",
            intent_id="0001",
            vm="selected-vm",
            operation="exec",
            host_argv=("prlctl", "exec", "selected-vm", "--current-user", "true"),
            guest_argv=("true",),
            pre_power="running",
            timeout=12.0,
        )

        # Assert
        self.assertEqual(record["event"], "intent")
        self.assertEqual(record["timestamp"], "2026-01-01T00:00:00.000Z")
        self.assertEqual(record["vm"], "selected-vm")
        self.assertEqual(record["operation"], "exec")
        self.assertEqual(record["guest_argv"], ["true"])
        self.assertEqual(
            record["host_argv"],
            ["prlctl", "exec", "selected-vm", "--current-user", "true"],
        )
        self.assertEqual(record["pre_power"], "running")
        self.assertEqual(record["timeout_seconds"], 12.0)
        self.assertIsNone(record["post_power"])
        self.assertIsNone(record["exit_code"])
        self.assertFalse(record["timed_out"])
        self.assertIsNone(record["stdout"])

    def test_intent_record_keeps_missing_guest_argv_null(self) -> None:
        # Act
        record = intent_record(
            timestamp="2026-01-01T00:00:00.000Z",
            run_id="run-1",
            intent_id="0002",
            vm="selected-vm",
            operation="query",
            host_argv=("prlctl",),
            guest_argv=None,
            pre_power="unknown",
            timeout=30.0,
        )

        # Assert
        self.assertIsNone(record["guest_argv"])

    def test_outcome_record_records_text_streams_and_duration(self) -> None:
        # Arrange
        result = CommandResult(("prlctl",), 0, b"stdout text", b"stderr text")

        # Act
        record = outcome_record(
            timestamp="2026-01-01T00:00:00.250Z",
            run_id="run-1",
            intent_id="0001",
            vm="selected-vm",
            operation="query",
            host_argv=("prlctl",),
            guest_argv=None,
            timeout=30.0,
            pre_power="unknown",
            post_power="running",
            exit_code=0,
            duration_ms=250,
            timed_out=False,
            result=result,
            error=None,
        )

        # Assert
        self.assertEqual(record["event"], "outcome")
        self.assertEqual(record["post_power"], "running")
        self.assertEqual(record["exit_code"], 0)
        self.assertEqual(record["duration_ms"], 250)
        self.assertEqual(record["stdout"], "stdout text")
        self.assertEqual(record["stderr"], "stderr text")
        self.assertIsNone(record["stdout_base64"])
        self.assertIsNone(record["stderr_base64"])

    def test_outcome_record_records_full_binary_streams_as_base64(self) -> None:
        # Arrange
        result = CommandResult(("prlctl",), 3, b"\xff\x00out", b"e\x00rr")

        # Act
        record = outcome_record(
            timestamp="2026-01-01T00:00:00.000Z",
            run_id="run-1",
            intent_id="0001",
            vm="selected-vm",
            operation="exec",
            host_argv=("prlctl",),
            guest_argv=("cat",),
            timeout=5.0,
            pre_power="running",
            post_power="running",
            exit_code=3,
            duration_ms=5,
            timed_out=False,
            result=result,
            error="exec exited with code 3",
        )

        # Assert
        self.assertIsNone(record["stdout"])
        self.assertIsNone(record["stderr"])
        self.assertIsNone(record["stdout_base64"])
        self.assertIsNone(record["stderr_base64"])
        self.assertTrue(record["stdout_withheld"])
        self.assertTrue(record["stderr_withheld"])
        self.assertEqual(record["stdout_bytes"], 5)
        self.assertEqual(record["stderr_bytes"], 4)
        self.assertEqual(record["error"], "exec exited with code 3")

    def test_outcome_record_redacts_credentials_in_streams_and_error(self) -> None:
        # Arrange
        result = CommandResult(("prlctl",), 0, b"password=hunter2", b"Authorization: Bearer token-value")

        # Act
        record = outcome_record(
            timestamp="2026-01-01T00:00:00.000Z",
            run_id="run-1",
            intent_id="0001",
            vm="selected-vm",
            operation="query",
            host_argv=("prlctl", "--password", "hunter2", "--token=abc"),
            guest_argv=("curl", "https://user:pass@example.test/?api_key=xyz"),
            timeout=None,
            pre_power="unknown",
            post_power="running",
            exit_code=0,
            duration_ms=1,
            timed_out=False,
            result=result,
            error="failed with password=hunter2",
        )

        # Assert
        text = json.dumps(record)
        for secret in ("hunter2", "token-value", "user:pass", "xyz", "abc"):
            self.assertNotIn(secret, text)
        self.assertTrue(record["stdout_redacted"])
        self.assertTrue(record["stderr_redacted"])
        self.assertIn("<redacted>", record["error"])

    def test_outcome_record_records_missing_result_as_null_streams(self) -> None:
        # Act
        record = outcome_record(
            timestamp="2026-01-01T00:00:00.000Z",
            run_id="run-1",
            intent_id="0001",
            vm="selected-vm",
            operation="exec",
            host_argv=("prlctl",),
            guest_argv=("true",),
            timeout=5.0,
            pre_power="unknown",
            post_power="unknown",
            exit_code=None,
            duration_ms=0,
            timed_out=False,
            result=None,
            error="transport failed",
        )

        # Assert
        self.assertIsNone(record["stdout"])
        self.assertIsNone(record["stdout_base64"])
        self.assertIsNone(record["stderr"])
        self.assertIsNone(record["stderr_base64"])
        self.assertIsNone(record["exit_code"])
        self.assertEqual(record["error"], "transport failed")


class RecordingAuditFiles:
    """Owned fault port for durable audit storage tests."""

    def __init__(
        self,
        *,
        fsync_fail_at: int | None = None,
        zero_progress: bool = False,
        partial_chunk: int | None = None,
        close_error: bool = False,
    ) -> None:
        self._real = audit.OsAuditFileSystem()
        self._fsync_fail_at = fsync_fail_at
        self._zero_progress = zero_progress
        self._partial_chunk = partial_chunk
        self._close_error = close_error
        self.fsync_calls = 0
        self.synced_directories: list[Path] = []
        self.closed: list[int] = []

    def exists(self, path: Path) -> bool:
        return self._real.exists(path)

    def is_dir(self, path: Path) -> bool:
        return self._real.is_dir(path)

    def mkdir(self, path: Path, mode: int) -> None:
        self._real.mkdir(path, mode)

    def fsync_directory(self, path: Path) -> None:
        self.synced_directories.append(path)
        self._real.fsync_directory(path)

    def open_exclusive(self, path: Path) -> int:
        return self._real.open_exclusive(path)

    def write(self, descriptor: int, payload: memoryview) -> int:
        if self._zero_progress:
            return 0
        if self._partial_chunk is not None:
            return self._real.write(
                descriptor, memoryview(bytes(payload[: self._partial_chunk]))
            )
        return self._real.write(descriptor, payload)

    def fsync(self, descriptor: int) -> None:
        self.fsync_calls += 1
        if self._fsync_fail_at == self.fsync_calls:
            raise OSError("disk full")
        self._real.fsync(descriptor)

    def close(self, descriptor: int) -> None:
        self.closed.append(descriptor)
        self._real.close(descriptor)
        if self._close_error:
            raise OSError("close failed")


class JsonlAuditLogTests(TempMixin, unittest.TestCase):
    def test_prepare_creates_private_directory_and_file(self) -> None:
        # Arrange
        directory = self.make_temp() / "audit"
        log = JsonlAuditLog(directory / "run-1.jsonl")

        # Act
        log.prepare()

        # Assert
        self.assertEqual(log.path, directory / "run-1.jsonl")
        self.assertTrue(log.path.is_file())
        self.assertEqual(stat.S_IMODE(directory.stat().st_mode), 0o700)
        self.assertEqual(stat.S_IMODE(log.path.stat().st_mode), 0o600)

    def test_prepare_refuses_existing_log_without_truncating(self) -> None:
        # Arrange
        path = self.make_temp() / "run-1.jsonl"
        path.write_text("existing prior run\n", encoding="utf-8")
        log = JsonlAuditLog(path)

        # Act
        with self.assertRaises(AuditSinkError) as caught:
            log.prepare()

        # Assert
        self.assertIn("cannot create fresh audit log", str(caught.exception))
        self.assertEqual(path.read_text(encoding="utf-8"), "existing prior run\n")

    def test_prepare_wraps_directory_creation_failure(self) -> None:
        # Arrange
        base = self.make_temp()
        parent_file = base / "not-a-directory"
        parent_file.write_text("occupied", encoding="utf-8")
        log = JsonlAuditLog(parent_file / "run-1.jsonl")

        # Act
        with self.assertRaises(AuditSinkError) as caught:
            log.prepare()

        # Assert
        self.assertIn("cannot create audit log directory", str(caught.exception))

    def test_record_before_prepare_is_rejected(self) -> None:
        # Arrange
        log = JsonlAuditLog(self.make_temp() / "run-1.jsonl")

        # Act
        with self.assertRaises(AuditSinkError) as caught:
            log.record({"event": "intent"})

        # Assert
        self.assertIn("must be prepared before recording", str(caught.exception))

    def test_record_writes_one_compact_json_line(self) -> None:
        # Arrange
        log = JsonlAuditLog(self.make_temp() / "run-1.jsonl")
        log.prepare()

        # Act
        log.record({"event": "intent", "note": "café"})

        # Assert
        raw = log.path.read_text(encoding="utf-8")
        self.assertEqual(raw, '{"event":"intent","note":"café"}\n')
        self.assertEqual(json.loads(raw), {"event": "intent", "note": "café"})

    def test_record_appends_second_record_preserving_first(self) -> None:
        # Arrange
        log = JsonlAuditLog(self.make_temp() / "run-1.jsonl")
        log.prepare()
        log.record({"event": "intent"})

        # Act
        log.record({"event": "outcome"})

        # Assert
        lines = log.path.read_text(encoding="utf-8").splitlines()
        self.assertEqual([json.loads(line)["event"] for line in lines], ["intent", "outcome"])

    def test_record_rejects_non_json_record(self) -> None:
        # Arrange
        log = JsonlAuditLog(self.make_temp() / "run-1.jsonl")
        log.prepare()

        # Act
        with self.assertRaises(AuditSinkError) as caught:
            log.record({"event": object()})

        # Assert
        self.assertIn("not JSON-serializable", str(caught.exception))

    def test_record_completes_partial_writes_without_losing_data(self) -> None:
        # Arrange
        files = RecordingAuditFiles(partial_chunk=2)
        log = JsonlAuditLog(self.make_temp() / "run-1.jsonl", files=files)
        log.prepare()

        # Act
        log.record({"event": "intent", "payload": "complete"})

        # Assert
        self.assertEqual(
            json.loads(log.path.read_text(encoding="utf-8")),
            {"event": "intent", "payload": "complete"},
        )

    def test_record_rejects_zero_progress_write(self) -> None:
        # Arrange
        files = RecordingAuditFiles(zero_progress=True)
        log = JsonlAuditLog(self.make_temp() / "run-1.jsonl", files=files)
        log.prepare()

        # Act
        with self.assertRaises(AuditSinkError) as caught:
            log.record({"event": "intent"})

        # Assert
        self.assertIn("could not durably append audit log", str(caught.exception))

    def test_record_wraps_fsync_failure(self) -> None:
        # Arrange
        files = RecordingAuditFiles(fsync_fail_at=2)
        log = JsonlAuditLog(self.make_temp() / "run-1.jsonl", files=files)
        log.prepare()

        # Act
        with self.assertRaises(AuditSinkError) as caught:
            log.record({"event": "intent"})

        # Assert
        self.assertIn("could not durably append audit log", str(caught.exception))
        self.assertIn("disk full", str(caught.exception))

    def test_prepare_fsyncs_new_parent_directories_and_containing_directory(self) -> None:
        # Arrange
        root = self.make_temp()
        files = RecordingAuditFiles()
        log = JsonlAuditLog(root / "nested" / "audit" / "run-1.jsonl", files=files)

        # Act
        log.prepare()

        # Assert
        self.assertEqual(files.synced_directories, [root, root / "nested", root / "nested" / "audit"])
        self.assertTrue(log.path.is_file())

    def test_prepare_fsync_failure_closes_descriptor_and_fails_closed(self) -> None:
        # Arrange
        files = RecordingAuditFiles(fsync_fail_at=1, close_error=True)
        log = JsonlAuditLog(self.make_temp() / "run-1.jsonl", files=files)

        # Act
        with self.assertRaises(AuditSinkError) as caught:
            log.prepare()

        # Assert
        self.assertIn("cannot create fresh audit log", str(caught.exception))
        self.assertIsNone(log._fd)
        self.assertEqual(len(files.closed), 1)

    def test_record_sanitizes_credentials_at_the_sink_boundary(self) -> None:
        # Arrange
        log = JsonlAuditLog(self.make_temp() / "run-1.jsonl")
        log.prepare()

        # Act
        log.record(
            {
                "event": "intent",
                "host_argv": ["prlctl", "--password", "hunter2", "--token=abc"],
                "error": "Authorization: Bearer secret-token password=swordfish",
            }
        )

        # Assert
        raw = log.path.read_text(encoding="utf-8")
        for secret in ("hunter2", "abc", "secret-token", "swordfish"):
            self.assertNotIn(secret, raw)
        parsed = json.loads(raw)
        self.assertEqual(parsed["host_argv"][2], "<redacted>")
        self.assertIn("<redacted>", parsed["error"])


class RecordingLockFileSystem:
    """Owned fault port for checkout-wide lock tests."""

    def __init__(self, *, lock_error: Exception | None = None, unlock_error: Exception | None = None) -> None:
        self._lock_error = lock_error
        self._unlock_error = unlock_error
        self.operations: list[tuple[str, object]] = []
        self._descriptor = 77

    def ensure_parent(self, directory: Path) -> None:
        self.operations.append(("ensure_parent", directory))

    def open_lock(self, path: Path) -> int:
        self.operations.append(("open", path))
        return self._descriptor

    def try_lock(self, descriptor: int) -> None:
        self.operations.append(("lock", descriptor))
        if self._lock_error is not None:
            raise self._lock_error

    def unlock(self, descriptor: int) -> None:
        self.operations.append(("unlock", descriptor))
        if self._unlock_error is not None:
            raise self._unlock_error

    def close(self, descriptor: int) -> None:
        self.operations.append(("close", descriptor))


class VmRunLockTests(TempMixin, unittest.TestCase):
    def test_acquire_creates_private_exclusive_lock_file(self) -> None:
        # Arrange
        directory = self.make_temp() / "locks"
        run_lock = VmRunLock(directory)
        self.addCleanup(run_lock.release)

        # Act
        run_lock.acquire()

        # Assert
        self.assertEqual(run_lock.path, directory / "ui-vm-run.lock")
        self.assertTrue(run_lock.path.is_file())
        self.assertEqual(stat.S_IMODE(directory.stat().st_mode), 0o700)
        self.assertEqual(stat.S_IMODE(run_lock.path.stat().st_mode), 0o600)

    def test_release_is_idempotent_after_first_release(self) -> None:
        # Arrange
        run_lock = VmRunLock(self.make_temp() / "locks")
        run_lock.acquire()
        run_lock.release()

        # Act
        second_release = run_lock.release()

        # Assert
        self.assertIsNone(second_release)
        self.assertIsNone(run_lock._fd)

    def test_second_checkout_wide_lock_fails_while_first_is_held(self) -> None:
        # Arrange
        directory = self.make_temp() / "locks"
        first = VmRunLock(directory)
        first.acquire()
        self.addCleanup(first.release)
        second = VmRunLock(directory)

        # Act
        with self.assertRaises(UiVmError) as caught:
            second.acquire()

        # Assert
        self.assertIn("another UI VM run is active in this checkout", str(caught.exception))
        self.assertEqual(first.path, second.path)
        self.assertIsNone(second._fd)

    def test_second_lock_acquires_after_first_releases(self) -> None:
        # Arrange
        directory = self.make_temp() / "locks"
        first = VmRunLock(directory)
        first.acquire()
        first.release()
        second = VmRunLock(directory)
        self.addCleanup(second.release)

        # Act
        second.acquire()

        # Assert
        self.assertIsNotNone(second._fd)

    def test_lock_is_checkout_wide_and_not_keyed_by_selected_vm(self) -> None:
        # Arrange
        directory = self.make_temp() / "locks"
        first = VmRunLock(directory)
        first.acquire()
        self.addCleanup(first.release)
        second = VmRunLock(directory)

        # Act
        with self.assertRaises(UiVmError):
            second.acquire()

        # Assert
        self.assertEqual(first.path, directory / "ui-vm-run.lock")
        self.assertEqual(list(directory.iterdir()), [first.path])

    def test_acquire_wraps_open_failure(self) -> None:
        # Arrange
        base = self.make_temp()
        parent_file = base / "not-a-directory"
        parent_file.write_text("occupied", encoding="utf-8")
        run_lock = VmRunLock(parent_file / "locks")

        # Act
        with self.assertRaises(UiVmError) as caught:
            run_lock.acquire()

        # Assert
        self.assertIn("could not open the checkout UI VM run lock", str(caught.exception))

    def test_acquire_wraps_nonblocking_flock_oserror(self) -> None:
        # Arrange
        files = RecordingLockFileSystem(lock_error=OSError("flock unavailable"))
        run_lock = VmRunLock(self.make_temp() / "locks", files=files)

        # Act
        with self.assertRaises(UiVmError) as caught:
            run_lock.acquire()

        # Assert
        self.assertIn("could not acquire the checkout UI VM run lock", str(caught.exception))
        self.assertIn(("close", 77), files.operations)
        self.assertIsNone(run_lock._fd)

    def test_release_wraps_unlock_failure_and_closes_descriptor(self) -> None:
        # Arrange
        files = RecordingLockFileSystem(unlock_error=OSError("unlock unavailable"))
        run_lock = VmRunLock(self.make_temp() / "locks", files=files)
        run_lock.acquire()

        # Act
        with self.assertRaises(UiVmError) as caught:
            run_lock.release()

        # Assert
        self.assertIn("could not release the checkout UI VM run lock", str(caught.exception))
        self.assertIn(("close", 77), files.operations)
        self.assertIsNone(run_lock._fd)

    def test_release_before_acquire_is_no_op(self) -> None:
        # Arrange
        run_lock = VmRunLock(self.make_temp() / "locks")

        # Act
        outcome = run_lock.release()

        # Assert
        self.assertIsNone(outcome)
        self.assertIsNone(run_lock._fd)
