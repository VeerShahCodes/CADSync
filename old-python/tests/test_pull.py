from pathlib import Path

from cadsync.models import FileState
from tests.conftest import read, states, write


def _shared_file(alice, bob, content="v1"):
    write(alice, "A.ipt", content)
    alice.commit(["A.ipt"], "add")
    bob.pull()


def test_pull_downloads_new_and_updated_files(alice, bob):
    write(alice, "Parts/A.ipt", "a1")
    write(alice, "Parts/B.ipt", "b1")
    alice.commit(["Parts/A.ipt", "Parts/B.ipt"], "add")
    res = bob.pull()
    assert sorted(res.done) == ["Parts/A.ipt", "Parts/B.ipt"]
    assert read(bob, "Parts/A.ipt") == "a1"

    write(alice, "Parts/A.ipt", "a2")
    alice.commit(["Parts/A.ipt"], "a2")
    assert states(bob)["Parts/A.ipt"] == "out_of_date"
    bob.pull()
    assert read(bob, "Parts/A.ipt") == "a2"
    assert set(states(bob).values()) == {"up_to_date"}


def test_pull_never_touches_local_changes(alice, bob):
    _shared_file(alice, bob)
    write(bob, "A.ipt", "bob's unsaved work")
    write(bob, "New.ipt", "new")
    res = bob.pull()
    assert res.done == []
    assert read(bob, "A.ipt") == "bob's unsaved work"


def test_conflict_is_skipped_by_default(alice, bob):
    _shared_file(alice, bob)
    write(alice, "A.ipt", "alice v2")
    alice.commit(["A.ipt"], "v2")
    write(bob, "A.ipt", "bob v2")
    [st] = bob.status()
    assert st.state == FileState.CONFLICT
    res = bob.pull()
    assert "A.ipt" in res.skipped and "Alice" in res.skipped["A.ipt"]
    assert read(bob, "A.ipt") == "bob v2"


def test_conflict_take_theirs_backs_up_local(alice, bob):
    _shared_file(alice, bob)
    write(alice, "A.ipt", "alice v2")
    alice.commit(["A.ipt"], "v2")
    write(bob, "A.ipt", "bob v2")
    res = bob.pull(resolutions={"A.ipt": "theirs"})
    assert res.done == ["A.ipt"]
    assert read(bob, "A.ipt") == "alice v2"
    [backup] = res.backups
    assert Path(backup).read_text() == "bob v2"
    assert ".cadsync" in backup
    assert states(bob) == {"A.ipt": "up_to_date"}


def test_conflict_keep_mine_becomes_modification(alice, bob, remote_dir):
    _shared_file(alice, bob)
    write(alice, "A.ipt", "alice v2")
    alice.commit(["A.ipt"], "v2")
    write(bob, "A.ipt", "bob v2")
    bob.pull(resolutions={"A.ipt": "mine"})
    assert states(bob) == {"A.ipt": "modified"}
    bob.commit(["A.ipt"], "bob wins")
    assert (remote_dir / "A.ipt").read_text() == "bob v2"
    # Alice's version is still in history.
    assert alice.status()[0].state == FileState.OUT_OF_DATE


def test_pull_skips_file_drive_has_not_finished_syncing(alice, bob, remote_dir):
    write(alice, "A.ipt", "v1")
    alice.commit(["A.ipt"], "add")
    (remote_dir / "A.ipt").write_text("partial")  # commit log synced, file not yet
    res = bob.pull()
    assert "syncing" in res.skipped["A.ipt"]
    assert not (bob.root / "A.ipt").exists()
    # No temp files left behind.
    assert [p.name for p in bob.root.iterdir() if p.name != ".cadsync"] == []


def test_pull_missing_remote_file_is_treated_as_not_synced(alice, bob, remote_dir):
    write(alice, "A.ipt", "v1")
    alice.commit(["A.ipt"], "add")
    (remote_dir / "A.ipt").unlink()
    res = bob.pull()
    assert "syncing" in res.skipped["A.ipt"]


def test_pull_specific_paths_only(alice, bob):
    write(alice, "A.ipt", "a")
    write(alice, "B.ipt", "b")
    alice.commit(["A.ipt", "B.ipt"], "add")
    bob.pull(["A.ipt"])
    assert (bob.root / "A.ipt").exists()
    assert not (bob.root / "B.ipt").exists()


def test_remote_delete_does_not_delete_modified_local(alice, bob):
    _shared_file(alice, bob)
    (alice.root / "A.ipt").unlink()
    alice.commit(["A.ipt"], "delete")
    write(bob, "A.ipt", "bob edits")
    [st] = bob.status()
    assert st.state == FileState.CONFLICT
    bob.pull()
    assert read(bob, "A.ipt") == "bob edits"


def test_same_change_on_both_sides_is_up_to_date(alice, bob):
    _shared_file(alice, bob)
    write(alice, "A.ipt", "same")
    alice.commit(["A.ipt"], "x")
    write(bob, "A.ipt", "same")
    assert states(bob) == {"A.ipt": "up_to_date"}
