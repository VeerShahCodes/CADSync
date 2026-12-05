import json

import pytest

from cadsync.backend import FolderBackend
from cadsync.fsutil import sha256_file
from cadsync.models import FileState
from cadsync.repo import CommitError
from tests.conftest import BOB, read, states, write


def test_new_file_commit_and_teammate_sees_it(alice, bob, remote_dir):
    write(alice, "Parts/Bracket.ipt", "v1")
    assert states(alice) == {"Parts/Bracket.ipt": "new"}

    result = alice.commit(["Parts/Bracket.ipt"], "Add bracket")
    assert (remote_dir / "Parts/Bracket.ipt").read_text() == "v1"
    assert states(alice) == {"Parts/Bracket.ipt": "up_to_date"}

    [st] = bob.status()
    assert st.state == FileState.OUT_OF_DATE
    assert st.describe() == "Out of date (new on remote)"
    assert st.last_commit.id == result.commit.id
    assert st.last_commit.author_name == "Alice"


def test_commit_file_format(alice, remote_dir):
    write(alice, "A.ipt", "hello")
    c = alice.commit(["A.ipt"], "  First part\n\nDetails  ").commit
    files = list((remote_dir / ".cadsync" / "commits").glob("*.json"))
    assert len(files) == 1
    assert files[0].name.endswith(f"_{c.id}.json")
    data = json.loads(files[0].read_text())
    assert data["format_version"] == 1
    assert data["author_name"] == "Alice"
    assert data["machine"] == "Alice-PC"
    assert data["message"] == "First part\n\nDetails"
    assert data["parent"] is None
    assert data["timestamp"].endswith("Z")
    assert data["files"] == [
        {
            "path": "A.ipt",
            "action": "added",
            "hash": sha256_file(alice.root / "A.ipt"),
            "previous_hash": None,
            "size": 5,
        }
    ]


def test_modify_archives_previous_version(alice, remote_dir):
    write(alice, "A.ipt", "v1")
    c1 = alice.commit(["A.ipt"], "v1").commit
    h1 = c1.files[0].hash
    alice.lock(["A.ipt"])
    write(alice, "A.ipt", "v2")
    assert states(alice) == {"A.ipt": "modified"}
    c2 = alice.commit(["A.ipt"], "v2").commit

    assert c2.parent == c1.id
    assert c2.files[0].action.value == "modified"
    assert c2.files[0].previous_hash == h1
    assert (remote_dir / ".cadsync" / "versions" / h1[:2] / h1).read_text() == "v1"
    assert (remote_dir / "A.ipt").read_text() == "v2"


def test_delete_is_committed(alice, bob, remote_dir):
    write(alice, "A.ipt", "v1")
    alice.commit(["A.ipt"], "add")
    bob.pull()
    (alice.root / "A.ipt").unlink()
    assert states(alice) == {"A.ipt": "deleted"}
    c = alice.commit(["A.ipt"], "remove").commit
    assert c.files[0].action.value == "deleted"
    assert not (remote_dir / "A.ipt").exists()
    assert alice.status() == []

    [st] = bob.status()
    assert st.state == FileState.OUT_OF_DATE and st.remote_deleted
    bob.pull()
    assert not (bob.root / "A.ipt").exists()
    assert bob.status() == []


def test_commit_requires_message(alice):
    write(alice, "A.ipt", "x")
    with pytest.raises(CommitError, match="message is required"):
        alice.commit(["A.ipt"], "   ")


def test_commit_nothing_changed(alice):
    write(alice, "A.ipt", "x")
    alice.commit(["A.ipt"], "add")
    with pytest.raises(CommitError, match="no changes"):
        alice.commit(["A.ipt"], "again")


def test_commit_releases_locks_unless_kept(alice):
    write(alice, "A.ipt", "v1")
    alice.commit(["A.ipt"], "add")
    alice.lock(["A.ipt"])
    write(alice, "A.ipt", "v2")
    alice.commit(["A.ipt"], "v2", keep_locks=True)
    assert alice.status()[0].locked_by_me
    write(alice, "A.ipt", "v3")
    alice.commit(["A.ipt"], "v3")
    assert alice.status()[0].lock is None


def test_cannot_commit_file_locked_by_someone_else(alice, bob):
    write(alice, "A.ipt", "v1")
    alice.commit(["A.ipt"], "add")
    bob.pull()
    assert bob.lock(["A.ipt"]).ok
    write(alice, "A.ipt", "v2")
    with pytest.raises(CommitError, match="locked by Bob"):
        alice.commit(["A.ipt"], "sneaky")


def test_cannot_commit_over_newer_remote_version(alice, bob):
    write(alice, "A.ipt", "v1")
    alice.commit(["A.ipt"], "add")
    bob.pull()
    write(alice, "A.ipt", "alice v2")
    alice.commit(["A.ipt"], "alice v2")
    write(bob, "A.ipt", "bob v2")
    assert states(bob) == {"A.ipt": "conflict"}
    with pytest.raises(CommitError, match="conflict"):
        bob.commit(["A.ipt"], "bob v2")
    assert read(alice, "A.ipt") == "alice v2"


def test_unlocked_edit_warning(alice):
    write(alice, "A.ipt", "v1")
    alice.commit(["A.ipt"], "add")
    write(alice, "A.ipt", "v2")
    [st] = alice.status()
    assert st.unlocked_edit
    pre = alice.preflight_commit(["A.ipt"])
    assert not pre.blocking
    assert any("without locking" in str(w) for w in pre.warnings)
    result = alice.commit(["A.ipt"], "v2")
    assert result.warnings


def test_new_files_have_no_unlocked_warning(alice):
    write(alice, "A.ipt", "v1")
    assert not alice.preflight_commit(["A.ipt"]).warnings


def test_assembly_without_new_parts_warning(alice):
    write(alice, "Intake/Intake.iam", "asm")
    write(alice, "Intake/Roller.ipt", "part")
    pre = alice.preflight_commit(["Intake/Intake.iam"])
    assert any("Roller.ipt" in str(w) for w in pre.warnings)
    pre = alice.preflight_commit(["Intake/Intake.iam", "Intake/Roller.ipt"])
    assert not pre.warnings


def test_commit_folder_takes_changed_files(alice):
    write(alice, "Intake/A.ipt", "a")
    write(alice, "Intake/B.ipt", "b")
    write(alice, "Other/C.ipt", "c")
    c = alice.commit(["Intake"], "intake").commit
    assert sorted(f.path for f in c.files) == ["Intake/A.ipt", "Intake/B.ipt"]


def test_absolute_paths_accepted(alice):
    p = write(alice, "Sub/A.ipt", "a")
    c = alice.commit([str(p)], "abs").commit
    assert c.files[0].path == "Sub/A.ipt"


def test_untracked_remote_file_blocks_commit(alice, remote_dir):
    (remote_dir / "A.ipt").write_text("someone dropped this in Drive")
    write(alice, "A.ipt", "mine")
    with pytest.raises(CommitError, match="doesn't track"):
        alice.commit(["A.ipt"], "add")


def test_remote_still_syncing_blocks_commit(alice, remote_dir):
    write(alice, "A.ipt", "v1")
    alice.commit(["A.ipt"], "add")
    (remote_dir / "A.ipt").write_text("half-synced garbage")
    alice.lock(["A.ipt"])
    write(alice, "A.ipt", "v2")
    with pytest.raises(CommitError, match="syncing"):
        alice.commit(["A.ipt"], "v2")


def test_interrupted_commit_can_be_retried(alice, remote_dir, monkeypatch):
    write(alice, "A.ipt", "a1")
    write(alice, "B.ipt", "b1")
    backend = alice.backend
    real_write = FolderBackend.write_commit

    def crash(self, commit):
        raise OSError("network drive disappeared")

    monkeypatch.setattr(FolderBackend, "write_commit", crash)
    with pytest.raises(OSError):
        alice.commit(["A.ipt", "B.ipt"], "both")
    # Files were copied but no commit was recorded: nobody sees a partial commit.
    assert backend.list_commits() == []
    assert (remote_dir / "A.ipt").exists()

    monkeypatch.setattr(FolderBackend, "write_commit", real_write)
    c = alice.commit(["A.ipt", "B.ipt"], "both").commit
    assert len(c.files) == 2
    assert all(s.state == FileState.UP_TO_DATE for s in alice.status())


def test_timestamp_is_after_latest_even_with_clock_skew(alice, bob, monkeypatch):
    import cadsync.repo as repo_mod

    write(alice, "A.ipt", "a")
    c1 = alice.commit(["A.ipt"], "a").commit
    monkeypatch.setattr(repo_mod, "now_iso", lambda: "2000-01-01T00:00:00.000Z")
    write(bob, "B.ipt", "b")
    c2 = bob.commit(["B.ipt"], "b").commit
    assert c2.timestamp > c1.timestamp
    assert [c.id for c in alice.history()] == [c2.id, c1.id]


def test_status_detects_change_with_same_size(alice):
    """The hash cache must not hide a change just because the size is the same."""
    import os

    p = write(alice, "A.ipt", "aaaa")
    alice.commit(["A.ipt"], "a")
    st = p.stat()
    p.write_text("bbbb")
    os.utime(p, ns=(st.st_atime_ns, st.st_mtime_ns + 1_000_000))
    assert states(alice) == {"A.ipt": "modified"}


def test_case_insensitive_paths(alice, bob):
    write(alice, "Parts/Bracket.ipt", "v1")
    alice.commit(["Parts/Bracket.ipt"], "add")
    write(bob, "parts/bracket.IPT", "v1")
    [st] = bob.status()
    assert st.state == FileState.UP_TO_DATE
    assert st.locked_by_me is False and BOB.name == "Bob"
