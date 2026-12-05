from cadsync.models import Lock
from tests.conftest import write


def _shared(alice, bob):
    write(alice, "A.ipt", "v1")
    alice.commit(["A.ipt"], "add")
    bob.pull()


def test_lock_and_unlock(alice, bob, remote_dir):
    _shared(alice, bob)
    res = alice.lock(["A.ipt"], note="resizing")
    assert res.done == ["A.ipt"] and res.ok
    [st] = bob.status()
    assert st.locked_by_other and st.lock.user_name == "Alice" and st.lock.note == "resizing"
    assert st.lock_text() == "Locked by Alice"
    assert alice.status()[0].locked_by_me

    assert alice.unlock(["A.ipt"]).done == ["A.ipt"]
    assert bob.status()[0].lock is None
    assert list((remote_dir / ".cadsync" / "locks").iterdir()) == []


def test_cannot_lock_file_locked_by_other(alice, bob):
    _shared(alice, bob)
    alice.lock(["A.ipt"])
    res = bob.lock(["A.ipt"])
    assert not res.ok and "Alice" in res.errors["A.ipt"]


def test_lock_twice_is_harmless(alice):
    write(alice, "A.ipt", "v1")
    alice.commit(["A.ipt"], "add")
    alice.lock(["A.ipt"])
    res = alice.lock(["A.ipt"])
    assert res.ok and "already" in res.skipped["A.ipt"]


def test_cannot_unlock_someone_elses_lock_without_force(alice, bob):
    _shared(alice, bob)
    alice.lock(["A.ipt"])
    res = bob.unlock(["A.ipt"])
    assert not res.ok
    assert alice.status()[0].locked_by_me
    res = bob.unlock(["A.ipt"], force=True)
    assert res.ok and any("Broke Alice" in w for w in res.warnings)
    assert alice.status()[0].lock is None


def test_simultaneous_lock_earliest_wins(alice, bob):
    """Simulate a Drive race: Bob's lock file (made a moment earlier) appears after Alice wrote hers."""
    _shared(alice, bob)
    real_list = alice.backend.list_locks
    calls = {"n": 0}

    def list_locks_with_race():
        calls["n"] += 1
        if calls["n"] == 2:  # the re-read after Alice wrote her lock
            bob.backend.write_lock(Lock("A.ipt", bob.user.id, "Bob", "2000-01-01T00:00:00.000Z"))
        return real_list()

    alice.backend.list_locks = list_locks_with_race
    res = alice.lock(["A.ipt"])
    assert not res.ok and "Bob" in res.errors["A.ipt"]
    alice.backend.list_locks = real_list
    st = bob.status()[0]
    assert st.locked_by_me
    # Alice's losing lock record was cleaned up.
    assert len(bob.backend.list_locks()) == 1


def test_lock_out_of_date_file_warns(alice, bob):
    _shared(alice, bob)
    write(alice, "A.ipt", "v2")
    alice.commit(["A.ipt"], "v2")
    res = bob.lock(["A.ipt"])
    assert res.ok and any("Pull" in w for w in res.warnings)


def test_lock_unknown_file(alice):
    res = alice.lock(["Nope.ipt"])
    assert "no such file" in res.errors["Nope.ipt"]


def test_unlock_warns_about_uncommitted_changes(alice):
    write(alice, "A.ipt", "v1")
    alice.commit(["A.ipt"], "add")
    alice.lock(["A.ipt"])
    write(alice, "A.ipt", "v2")
    res = alice.unlock(["A.ipt"])
    assert any("uncommitted" in w for w in res.warnings)


def test_unlock_not_locked(alice):
    write(alice, "A.ipt", "v1")
    res = alice.unlock(["A.ipt"])
    assert res.skipped == {"A.ipt": "not locked"}


def test_lock_folder(alice):
    write(alice, "Intake/A.ipt", "a")
    write(alice, "Intake/B.ipt", "b")
    alice.commit(["Intake"], "add")
    res = alice.lock(["Intake"])
    assert sorted(res.done) == ["Intake/A.ipt", "Intake/B.ipt"]
    assert sorted(alice.unlock(["Intake"]).done) == ["Intake/A.ipt", "Intake/B.ipt"]
