import pytest

from cadsync.ignore import IgnoreRules
from tests.conftest import states, write


@pytest.mark.parametrize(
    "path",
    [
        "OldVersions/Bracket.0003.ipt",
        "Drivetrain/OldVersions/Gearbox.0001.iam",
        "Drivetrain/oldversions/x.ipt",  # case-insensitive
        "~Bracket.ipt",
        "Parts/~$notes.docx",
        "Robot.ipj.lck",
        "Lock.lck",
        ".cadsync/state.json",
        "Parts/thumbs.db",
        "desktop.ini",
        "~cadsync-1234.tmp",
    ],
)
def test_default_ignored(path):
    assert IgnoreRules().is_ignored(path)


@pytest.mark.parametrize(
    "path",
    ["Bracket.ipt", "Drivetrain/Drivetrain.iam", "Drawings/Base.idw", "Robot.ipj", "Exploded.ipn", "Specs/motor.stp"],
)
def test_inventor_files_tracked(path):
    assert not IgnoreRules().is_ignored(path)


def test_ignored_folders_by_trailing_slash():
    rules = IgnoreRules()
    assert rules.is_ignored("OldVersions/")
    assert not rules.is_ignored("Parts/")


def test_custom_patterns():
    rules = IgnoreRules.from_text("# comment\n*.stp\nRenders/\nArchive/*.ipt\nScratch*/\n")
    assert rules.is_ignored("Vendor/motor.stp")
    assert rules.is_ignored("Renders/shot.png")
    assert rules.is_ignored("A/Renders/shot.png")
    assert rules.is_ignored("Archive/old.ipt")
    assert not rules.is_ignored("Archive/old.iam")
    assert rules.is_ignored("Scratch_Alex/test.ipt")
    assert not rules.is_ignored("Parts/Bracket.ipt")


def test_status_skips_ignored_files(alice):
    write(alice, "Bracket.ipt", "v1")
    write(alice, "OldVersions/Bracket.0001.ipt", "old")
    write(alice, "~Bracket.ipt", "temp")
    write(alice, "Bracket.ipt.lck", "lock")
    assert states(alice) == {"Bracket.ipt": "new"}


def test_team_ignore_file_on_remote(alice, remote_dir):
    (remote_dir / ".cadsyncignore").write_text("*.png\n")
    write(alice, "render.png", "img")
    write(alice, "Part.ipt", "p")
    assert states(alice) == {"Part.ipt": "new"}
