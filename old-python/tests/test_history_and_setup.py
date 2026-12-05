import json

import pytest

from cadsync.backend import FolderBackend
from cadsync.cli import main as cli_main
from cadsync.config import AppConfig, load_config
from cadsync.models import FileState
from cadsync.repo import CADSyncError, Repository, compute_head, init_remote
from tests.conftest import ALICE, BOB, read, states, write


def _three_versions(alice):
    write(alice, "A.ipt", "v1")
    c1 = alice.commit(["A.ipt"], "one").commit
    write(alice, "A.ipt", "v2")
    c2 = alice.commit(["A.ipt"], "two").commit
    write(alice, "A.ipt", "v3")
    c3 = alice.commit(["A.ipt"], "three").commit
    return c1, c2, c3


def test_history_newest_first(alice):
    c1, c2, c3 = _three_versions(alice)
    assert [c.id for c in alice.history()] == [c3.id, c2.id, c1.id]
    assert [c.id for c, _ in alice.file_history("A.ipt")] == [c3.id, c2.id, c1.id]
    assert alice.find_commit(c2.id[:6]).id == c2.id


def test_restore_old_version_then_commit(alice, remote_dir):
    c1, _, _ = _three_versions(alice)
    res = alice.restore("A.ipt", c1.id)
    assert res.done == ["A.ipt"] and len(res.backups) == 1
    assert read(alice, "A.ipt") == "v1"
    assert states(alice) == {"A.ipt": "modified"}
    alice.commit(["A.ipt"], "Back to v1")
    assert (remote_dir / "A.ipt").read_text() == "v1"
    assert len(alice.history()) == 4


def test_restore_current_version_comes_from_working_file(alice, bob):
    _, _, c3 = _three_versions(alice)
    res = bob.restore("A.ipt", c3.id)
    assert res.done and read(bob, "A.ipt") == "v3"


def test_restore_deleted_file(alice):
    write(alice, "A.ipt", "keep me")
    alice.commit(["A.ipt"], "add")
    (alice.root / "A.ipt").unlink()
    c = alice.commit(["A.ipt"], "delete").commit
    with pytest.raises(CADSyncError, match="did not exist"):
        alice.restore("A.ipt", c.id)
    alice.restore("A.ipt", c.id, before=True)
    assert read(alice, "A.ipt") == "keep me"
    assert states(alice) == {"A.ipt": "new"}


def test_restore_same_version_is_noop(alice):
    _, _, c3 = _three_versions(alice)
    assert "already" in alice.restore("A.ipt", c3.id).skipped["A.ipt"]


def test_export_version(alice, tmp_path):
    _, c2, _ = _three_versions(alice)
    dest = alice.export_version("A.ipt", c2.id, tmp_path / "out" / "A@v2.ipt")
    assert dest.read_text() == "v2"
    assert read(alice, "A.ipt") == "v3"


def test_compute_head_replays_in_order(alice):
    write(alice, "A.ipt", "a")
    write(alice, "B.ipt", "b")
    alice.commit(["A.ipt", "B.ipt"], "add")
    (alice.root / "B.ipt").unlink()
    alice.commit(["B.ipt"], "rm")
    head = compute_head(alice.backend.list_commits())
    assert list(head) == ["a.ipt"]


def test_drive_conflict_copy_of_commit_is_deduplicated(alice, remote_dir):
    write(alice, "A.ipt", "a")
    alice.commit(["A.ipt"], "add")
    [f] = (remote_dir / ".cadsync" / "commits").glob("*.json")
    (f.parent / (f.stem + " (1).json")).write_text(f.read_text())
    assert len(FolderBackend(remote_dir).list_commits()) == 1


def test_unreadable_commit_file_is_skipped(alice, remote_dir):
    write(alice, "A.ipt", "a")
    alice.commit(["A.ipt"], "add")
    (remote_dir / ".cadsync" / "commits" / "20991231T000000000Z_partial.json").write_text("{trunc")
    assert len(FolderBackend(remote_dir).list_commits()) == 1


# -- setup / linking ---------------------------------------------------------


def test_init_remote_imports_existing_files(tmp_path):
    drive = tmp_path / "drive"
    write(drive, "Robot.ipj", "proj")
    write(drive, "Parts/A.ipt", "a")
    write(drive, "Parts/OldVersions/A.0001.ipt", "old")
    backend = FolderBackend(drive)
    c = init_remote(backend, ALICE, "Robot")
    assert sorted(f.path for f in c.files) == ["Parts/A.ipt", "Robot.ipj"]
    assert c.message.startswith("Initial import")
    meta = json.loads((drive / ".cadsync" / "remote.json").read_text())
    assert meta["project_name"] == "Robot" and meta["created_by"] == "Alice"
    # Running it again doesn't create a second import.
    assert init_remote(backend, ALICE, "Robot") is None


def test_linking_existing_local_copy(tmp_path):
    """A teammate's FreeFileSync copy: identical files are up to date, differences are conflicts."""
    drive = tmp_path / "drive"
    write(drive, "Same.ipt", "same")
    write(drive, "Changed.ipt", "remote")
    write(drive, "RemoteOnly.ipt", "r")
    init_remote(FolderBackend(drive), ALICE, "Robot")

    local = tmp_path / "bob"
    write(local, "Same.ipt", "same")
    write(local, "Changed.ipt", "bob's edit")
    write(local, "LocalOnly.ipt", "l")
    bob = Repository(local, FolderBackend(drive), BOB)
    assert states(bob) == {
        "Changed.ipt": "conflict",
        "LocalOnly.ipt": "new",
        "RemoteOnly.ipt": "out_of_date",
        "Same.ipt": "up_to_date",
    }


def test_status_requires_initialized_remote(tmp_path):
    from cadsync.backend import RemoteError

    (tmp_path / "plain").mkdir()
    (tmp_path / "local").mkdir()
    repo = Repository(tmp_path / "local", FolderBackend(tmp_path / "plain"), ALICE)
    with pytest.raises(RemoteError, match="not a CADSync remote"):
        repo.status()


# -- config + CLI smoke test -----------------------------------------------------


def test_config_roundtrip(tmp_path):
    cfg = load_config(tmp_path / "c.json")
    cfg.display_name = "Alex"
    cfg.save()
    again = load_config(tmp_path / "c.json")
    assert again.display_name == "Alex" and again.user_id == cfg.user_id


def test_cli_end_to_end(tmp_path, capsys):
    drive = tmp_path / "drive"
    drive.mkdir()
    local = tmp_path / "me"
    cfg = AppConfig(path=tmp_path / "cfg.json")

    assert cli_main(["set-name", "Alex"], cfg) == 0
    assert cli_main(["init-remote", str(drive), "--name", "Robot"], cfg) == 0
    assert cli_main(["add-project", "Robot", "--local", str(local), "--remote", str(drive)], cfg) == 0
    write(local, "Arm/Arm.ipt", "arm")
    capsys.readouterr()
    assert cli_main(["status"], cfg) == 0
    assert "Arm/Arm.ipt" in capsys.readouterr().out
    assert cli_main(["commit", "--all", "-m", "Add arm", "-y"], cfg) == 0
    assert (drive / "Arm/Arm.ipt").read_text() == "arm"
    assert cli_main(["lock", "Arm/Arm.ipt", "--note", "tweaking"], cfg) == 0
    capsys.readouterr()
    assert cli_main(["locks"], cfg) == 0
    assert "tweaking" in capsys.readouterr().out
    assert cli_main(["log"], cfg) == 0
    assert "Add arm" in capsys.readouterr().out
    assert cli_main(["status", "--json"], cfg) == 0
    data = json.loads(capsys.readouterr().out)
    assert data[0]["state"] == FileState.UP_TO_DATE.value and data[0]["locked_by_me"]
    assert cli_main(["commit", "-m", "nothing", "Arm/Arm.ipt"], cfg) == 1
    assert "no changes" in capsys.readouterr().err
